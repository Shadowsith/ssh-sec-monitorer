using System.Text.Json;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Monitorer.Data;
using Monitorer.Data.Db;
using Monitorer.Data.Dto;
using Monitorer.Data.Monitoring;
using Monitorer.Extensions;
using Monitorer.Repository;

namespace Monitorer.Services;

/// <summary>
/// Determines which alert conditions of a rule are currently fulfilled.
/// Alerts are layered: if a VM is unreachable only "VM unreachable" fires; if the VM is reachable but
/// its monitoring.json is stale only "agent stopped reporting" fires - status and container alerts
/// based on old data are suppressed (and neither resolved nor repeated) until the data is fresh again.
/// </summary>
public class AlertConditionService
{
    private const int DefaultStaleMinutes = 10;

    private readonly AgentRepository _agents;
    private readonly AgentSnapshotRepository _snapshots;
    private readonly LiveCheckRepository _liveChecks;
    private readonly CertCheckRepository _certChecks;
    private readonly CveFindingRepository _cveFindings;
    private readonly MonitoringEvaluationService _evaluation;
    private readonly KnownContainerService _known;
    private readonly EolCatalog _eol;
    private readonly MonitoringSettings _settings;
    private readonly IStringLocalizer _l;

    public AlertConditionService(AgentRepository agents, AgentSnapshotRepository snapshots, LiveCheckRepository liveChecks,
        CertCheckRepository certChecks, CveFindingRepository cveFindings, MonitoringEvaluationService evaluation, KnownContainerService known, EolCatalog eol,
        IOptions<MonitoringSettings> settings, IStringLocalizer l)
    {
        _eol = eol;
        _l = l;
        _settings = settings.Value;
        _agents = agents;
        _snapshots = snapshots;
        _liveChecks = liveChecks;
        _certChecks = certChecks;
        _cveFindings = cveFindings;
        _evaluation = evaluation;
        _known = known;
    }

    /// <summary>Loads agents, snapshots, parsed monitoring.json files, live checks and certificate checks once.</summary>
    public async Task<AlertContextDto> LoadContext()
    {
        var context = new AlertContextDto
        {
            Agents = (await _agents.SelectEnabled()).ToList(),
            Snapshots = (await _snapshots.SelectWithPayload()).ToDictionary(s => s.AgentId),
            LiveChecks = (await _liveChecks.SelectEnabled()).ToList(),
            CertChecks = (await _certChecks.SelectEnabled()).ToList(),
            CveFindings = (await _cveFindings.SelectOpen()).ToList()
        };
        foreach (var (agentId, snapshot) in context.Snapshots)
        {
            if (string.IsNullOrEmpty(snapshot.Payload))
                continue;
            try
            {
                context.Monitoring[agentId] = _evaluation.Parse(snapshot.Payload);
            }
            catch (JsonException)
            {
                // unreadable file: the AgentStatus / AgentStale rules still see the snapshot
            }
            snapshot.Payload = null;
        }
        context.MissingContainers = await _known.GetMissing(
            context.Agents.ToDictionary(a => a.Id, a => context.Monitoring.GetValueOrDefault(a.Id)?.Docker));
        return context;
    }

    public IEnumerable<AlertConditionDto> GetConditions(AlertRuleDb rule, AlertContextDto context, DateTime nowUtc)
    {
        var suppressed = SuppressedAgents(rule, context, nowUtc);
        var agents = AgentsInScope(rule, context).Where(a => !suppressed.Contains(a.Id)).ToList();
        return rule.Scenario switch
        {
            AlertScenarios.AgentUnreachable => agents.SelectMany(a => Unreachable(a, context)),
            AlertScenarios.AgentStale => agents.SelectMany(a => Stale(rule, a, context, nowUtc)),
            AlertScenarios.AgentStatus => agents.SelectMany(a => BadStatus(rule, a, context)),
            AlertScenarios.LiveCheckDown => LiveChecksDown(rule, context),
            AlertScenarios.ContainerDown => agents.SelectMany(a => ContainersDown(rule, a, context)),
            AlertScenarios.ContainerMissing => agents.SelectMany(a => ContainersMissing(rule, a, context)),
            AlertScenarios.CertExpiring => CertsExpiring(rule, context, nowUtc),
            AlertScenarios.CveFound => CvesFound(rule, context),
            AlertScenarios.OsEndOfLife => agents.SelectMany(a => OsEndOfLife(rule, a, context, nowUtc)),
            _ => Enumerable.Empty<AlertConditionDto>()
        };
    }

    /// <summary>
    /// Agents whose alerts of this rule are on hold because a more basic problem exists:
    /// VM unreachable → everything except "VM unreachable";
    /// data stale (agent not writing) → status and container alerts.
    /// Active alerts of these agents are kept as they are (no reminder, no recovery mail).
    /// </summary>
    public HashSet<int> SuppressedAgents(AlertRuleDb rule, AlertContextDto context, DateTime nowUtc)
    {
        if (rule.Scenario == AlertScenarios.AgentUnreachable || !AlertScenarios.UsesAgent(rule.Scenario))
            return new HashSet<int>();
        var result = new HashSet<int>();
        foreach (var agent in context.Agents)
        {
            var snapshot = context.Snapshots.GetValueOrDefault(agent.Id);
            if (snapshot?.Status == MonitorStatus.Unreachable)
            {
                result.Add(agent.Id);
                continue;
            }
            if (rule.Scenario == AlertScenarios.AgentStale)
                continue;
            var generatedAt = context.Monitoring.GetValueOrDefault(agent.Id)?.GeneratedAt;
            if (generatedAt is null || (nowUtc - generatedAt.Value).TotalSeconds > _settings.StaleAfterSeconds)
                result.Add(agent.Id);
        }
        return result;
    }

    /// <summary>"agent:3" / "agent:3/container:web" → 3; null for live / certificate checks.</summary>
    public static int? AgentIdFromKey(string subjectKey)
    {
        if (!subjectKey.StartsWith("agent:", StringComparison.Ordinal))
            return null;
        var end = subjectKey.IndexOf('/');
        var id = end < 0 ? subjectKey[6..] : subjectKey[6..end];
        return int.TryParse(id, out var value) ? value : null;
    }

    private static IEnumerable<AgentDb> AgentsInScope(AlertRuleDb rule, AlertContextDto context) =>
        context.Agents.Where(a => rule.AgentId is null || a.Id == rule.AgentId);

    private IEnumerable<AlertConditionDto> Unreachable(AgentDb agent, AlertContextDto context)
    {
        if (context.Snapshots.GetValueOrDefault(agent.Id) is { Status: MonitorStatus.Unreachable } snapshot)
            yield return Condition($"agent:{agent.Id}", agent.Name,
                agent.IsLocal()
                    ? _l["condition.localUnreadable", agent.Target(_l), snapshot.Message ?? ""].Value
                    : _l["condition.unreachable", agent.Target(_l), snapshot.Message ?? ""].Value);
    }

    private IEnumerable<AlertConditionDto> Stale(AlertRuleDb rule, AgentDb agent, AlertContextDto context, DateTime nowUtc)
    {
        var minutes = rule.ThresholdMinutes ?? DefaultStaleMinutes;
        var snapshot = context.Snapshots.GetValueOrDefault(agent.Id);
        // the agent's own timestamp; without a readable file the time of the last successful fetch
        var lastUpdate = context.Monitoring.GetValueOrDefault(agent.Id)?.GeneratedAt ?? snapshot?.FetchedAt;
        var reference = lastUpdate ?? agent.CreatedAt;
        if ((nowUtc - reference).TotalMinutes < minutes)
            yield break;
        yield return Condition($"agent:{agent.Id}", agent.Name, lastUpdate is null
            ? _l["condition.neverReceived"].Value
            : _l["condition.stale", (int)(nowUtc - lastUpdate.Value).TotalMinutes, lastUpdate.Value.ToBerlinString(_l), minutes].Value);
    }

    private IEnumerable<AlertConditionDto> BadStatus(AlertRuleDb rule, AgentDb agent, AlertContextDto context)
    {
        var minimum = rule.MinStatus == MonitorStatus.Critical ? MonitorStatus.Critical : MonitorStatus.Warning;
        if (context.Snapshots.GetValueOrDefault(agent.Id) is { } snapshot
            && snapshot.Status is MonitorStatus.Warning or MonitorStatus.Critical
            && MonitorStatus.Severity(snapshot.Status) >= MonitorStatus.Severity(minimum))
            yield return Condition($"agent:{agent.Id}", agent.Name, _l["condition.status", _l[MonitorStatus.TextKey(snapshot.Status)].Value, snapshot.Message ?? ""].Value);
    }

    private static IEnumerable<AlertConditionDto> LiveChecksDown(AlertRuleDb rule, AlertContextDto context) =>
        context.LiveChecks
            .Where(c => (rule.LiveCheckId is null || c.Id == rule.LiveCheckId) && c.LastStatus == MonitorStatus.Down)
            .Select(c => Condition($"livecheck:{c.Id}", c.Name, $"{c.Target}: {c.LastMessage}"));

    /// <summary>
    /// Uses the last known certificate: if the host is unreachable meanwhile, the alert neither resolves nor
    /// changes - it ends when a renewed certificate is read (or the rule's threshold is lowered).
    /// </summary>
    private IEnumerable<AlertConditionDto> CertsExpiring(AlertRuleDb rule, AlertContextDto context, DateTime nowUtc)
    {
        var threshold = rule.ThresholdDays ?? 14;
        foreach (var c in context.CertChecks.Where(c => rule.CertCheckId is null || c.Id == rule.CertCheckId))
        {
            if (c.DaysLeft(nowUtc) is not { } days || days > threshold)
                continue;
            var until = c.NotAfter.ToBerlinString(_l);
            yield return Condition($"certcheck:{c.Id}", c.Name, c.NotAfter < nowUtc
                ? _l["condition.certExpired", c.Target, until].Value
                : _l["condition.certExpiring", c.Target, days, until, threshold].Value);
        }
    }

    /// <summary>Max. CVEs listed in one alert message (the CVE page shows all of them).</summary>
    private const int MaxCvesPerMessage = 50;

    /// <summary>
    /// One condition per CVE check + keyword: all open CVEs (at or above the rule's minimum severity) of the group are one alert with one mail listing them.
    /// The revision is the newest finding id - CVEs found later raise it, so the group is alerted again once
    /// (with all of its open CVEs); acknowledging never raises it. The alert lasts until all are acknowledged.
    /// </summary>
    private IEnumerable<AlertConditionDto> CvesFound(AlertRuleDb rule, AlertContextDto context) =>
        context.CveFindings
            .Where(f => rule.CveCheckId is null || f.CheckId == rule.CveCheckId)
            .Where(f => MatchesMinCvss(rule, f))
            .GroupBy(f => (f.CheckId, f.Keyword))
            .Select(g =>
            {
                var findings = g.OrderByDescending(f => f.Score ?? -1).ThenByDescending(f => f.FirstSeenAt).ThenByDescending(f => f.CveId).ToList();
                var lines = findings.Take(MaxCvesPerMessage).Select(CveLine).ToList();
                if (findings.Count > MaxCvesPerMessage)
                    lines.Add(_l["condition.cveMore", findings.Count - MaxCvesPerMessage].Value);
                var header = _l["condition.cveGroup", findings.Count, g.Key.Keyword, findings[0].CheckName].Value;
                return new AlertConditionDto
                {
                    SubjectKey = $"cve:{g.Key.CheckId}:{g.Key.Keyword}",
                    SubjectName = $"{findings[0].CheckName} · {g.Key.Keyword}",
                    Message = header + "\n" + string.Join("\n", lines),
                    Revision = findings.Max(f => f.Id)
                };
            });

    /// <summary>Rule filter "CVSS >= N". CVEs of unknown severity always match - better one mail too many.</summary>
    private static bool MatchesMinCvss(AlertRuleDb rule, CveFindingDto f) =>
        rule.MinCvss is null || f.Score is not { } score || score >= rule.MinCvss.Value;

    private string CveLine(CveFindingDto f)
    {
        var severity = f.Cvss is null
            ? f.Severity ?? "–"
            : $"{f.Severity} (CVSS {f.Cvss.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)})";
        var providers = string.Join(", ", CveProviders.Parse(f.Providers).Select(CveProviders.DisplayName));
        return _l["condition.cveLine", f.CveId, f.Title ?? "–", severity, providers, f.Link].Value;
    }

    private const int DefaultEolDays = 90;

    /// <summary>
    /// The VM's distribution (and with "include containers" every matching container's base image) whose regular
    /// support ends within the rule's days or has ended. Distributions without lifecycle data (rolling, unknown,
    /// not downloaded yet) never alert.
    /// </summary>
    private IEnumerable<AlertConditionDto> OsEndOfLife(AlertRuleDb rule, AgentDb agent, AlertContextDto context, DateTime nowUtc)
    {
        if (context.Monitoring.GetValueOrDefault(agent.Id) is not { } file)
            yield break;
        var threshold = rule.ThresholdDays ?? DefaultEolDays;
        if (EolMessage(file.Host?.Current?.Os, threshold, nowUtc) is { } hostMessage)
            yield return Condition($"agent:{agent.Id}/os", agent.Name, hostMessage);
        if (!rule.IncludeContainers || file.Docker is not { Available: true } docker)
            yield break;
        foreach (var c in docker.Containers.Where(c => c.Name.MatchesWildcard(rule.ContainerPattern)))
        {
            if (EolMessage(c.BaseImage, threshold, nowUtc) is { } message)
                yield return Condition($"agent:{agent.Id}/container:{c.Name}/os", $"{agent.Name} / {c.Name}",
                    _l["condition.eolContainer", c.Image ?? "", message].Value);
        }
    }

    private string? EolMessage(OsReleaseDto? os, int threshold, DateTime nowUtc)
    {
        if (_eol.Lookup(os) is not { } info)
            return null;
        var name = os!.PrettyName ?? $"{info.Release.ProductLabel} {info.Release.Cycle}";
        var until = info.Release.EolDate.ToBerlinString(_l, "format.date");
        if (info.IsEol(nowUtc))
            return info.Release.EolDate is null
                ? _l["condition.eolReachedNoDate", name].Value
                : _l["condition.eolReached", name, until].Value;
        if (info.DaysLeft(nowUtc) is not { } days || days > threshold)
            return null;
        return _l["condition.eolSoon", name, days, until, threshold].Value;
    }

    private IEnumerable<AlertConditionDto> ContainersDown(AlertRuleDb rule, AgentDb agent, AlertContextDto context)
    {
        if (context.Monitoring.GetValueOrDefault(agent.Id)?.Docker is not { Available: true } docker)
            yield break;
        foreach (var c in docker.Containers.Where(c => c.Name.MatchesWildcard(rule.ContainerPattern)))
        {
            var problem = DownReason(c, rule.IgnoreCleanExit);
            if (problem is not null)
                yield return Condition($"agent:{agent.Id}/container:{c.Name}", $"{agent.Name} / {c.Name}", problem);
        }
    }

    private string? DownReason(ContainerDto c, bool ignoreCleanExit)
    {
        if (c.IsUnhealthy)
            return _l["condition.containerUnhealthy"].Value;
        if (c.State is "restarting" or "dead")
            return _l["condition.containerRestarting", c.State ?? "", c.RestartCount ?? 0].Value;
        if (c.IsRunning || c.State is "created" or "paused" && ignoreCleanExit)
            return null;
        if (c.State == "exited" && c.ExitCode is null or 0 && ignoreCleanExit)
            return null;
        return _l["condition.containerNotRunning", c.State ?? "", c.ExitCode?.ToString() ?? "–"].Value;
    }

    private IEnumerable<AlertConditionDto> ContainersMissing(AlertRuleDb rule, AgentDb agent, AlertContextDto context) =>
        (context.MissingContainers.GetValueOrDefault(agent.Id) ?? [])
            .Where(k => k.Name.MatchesWildcard(rule.ContainerPattern))
            .Select(k => Condition($"agent:{agent.Id}/container:{k.Name}", $"{agent.Name} / {k.Name}",
                _l["condition.containerMissing", k.LastSeenAt.ToBerlinString(_l)].Value));

    private static AlertConditionDto Condition(string key, string name, string message) =>
        new() { SubjectKey = key, SubjectName = name, Message = message };
}
