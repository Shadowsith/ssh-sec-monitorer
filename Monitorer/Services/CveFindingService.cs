using Microsoft.Extensions.Localization;
using Monitorer.Data.Dto;
using Monitorer.Extensions;
using Monitorer.Data.Result;
using Monitorer.Repository;
using Monitorer.Services.Cve;

namespace Monitorer.Services;

/// <summary>Found CVEs: list for the page, acknowledge single CVEs or whole groups (ends the alarm in every check that found them).</summary>
public class CveFindingService
{
    /// <summary>Max. CVEs listed per check + keyword (the most severe ones; the search narrows down).</summary>
    private const int GroupLimit = 100;
    private const int MaxSearchLength = 200;

    private readonly CveFindingRepository _repo;
    private readonly LiveUpdateService _live;
    private readonly IStringLocalizer _l;

    public CveFindingService(CveFindingRepository repo, LiveUpdateService live, IStringLocalizer l)
    {
        _repo = repo;
        _live = live;
        _l = l;
    }

    /// <summary>
    /// Found CVEs for the page, clustered by check + keyword: groups with open CVEs first, then the newest; within a
    /// group the most severe first, or with <paramref name="sortByDate"/> the newest (at most <see cref="GroupLimit"/>
    /// rows, the counts are exact).
    /// Only open (alarmed) CVEs unless <paramref name="showAll"/>; then acknowledged ones too, and the baseline if
    /// asked for or when searching (a search term or minimum severity then covers all stored CVEs).
    /// <paramref name="minCvss"/> keeps those with a CVSS score >= N (values outside 1-10 are ignored),
    /// <paramref name="since"/> those published (without a date: first seen) on or after that day (Berlin time).
    /// </summary>
    public async Task<ServiceResult<List<CveFindingGroupDto>>> GetForPage(bool showAll = false, bool includeBaseline = false,
        string? search = null, int? minCvss = null, DateOnly? since = null, bool sortByDate = false)
    {
        search = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        if (search is { Length: > MaxSearchLength })
            search = search[..MaxSearchLength];
        if (minCvss is < 1 or > 10)
            minCvss = null;
        var sinceUtc = since?.ToDateTime(TimeOnly.MinValue).ToUtcFromBerlin();
        var filter = new CveFindingRepository.PageFilter(
            showAll && (includeBaseline || search is not null || minCvss is not null || since is not null), search, !showAll, minCvss, sinceUtc);

        var groups = (await _repo.SelectGroupsForPage(filter)).ToList();
        var rows = (await _repo.SelectForPage(filter, sortByDate, GroupLimit)).ToLookup(f => (f.CheckId, f.Keyword));
        foreach (var group in groups)
            group.Findings = rows[(group.CheckId, group.Keyword)].ToList();
        return ServiceResult<List<CveFindingGroupDto>>.Ok(groups
            .OrderByDescending(g => g.OpenCount > 0)
            .ThenByDescending(g => g.LastFirstSeenAt)
            .ThenBy(g => g.Keyword)
            .ToList());
    }

    /// <summary>POST api/cve-checks/findings/{cveId}/acknowledge.</summary>
    public async Task<ServiceResult<int>> Acknowledge(string cveId, string userName)
    {
        cveId = CveText.Normalize(cveId ?? "");
        if (!CveText.IsCveId(cveId))
            return ServiceResult<int>.InvalidValue(_l["cveChecks.invalidCveId"].Value);
        var rows = await _repo.Acknowledge(cveId, string.IsNullOrWhiteSpace(userName) ? "?" : userName, DateTime.UtcNow);
        if (rows == 0)
            return ServiceResult<int>.NotFound(_l["cveChecks.findingNotOpen", cveId].Value);
        await _live.Publish(LiveUpdateService.Cves, LiveUpdateService.Alerts);
        return ServiceResult<int>.Ok(rows);
    }

    /// <summary>
    /// POST api/cve-checks/{id}/acknowledge[?keyword=…]: acknowledges all open CVEs of a check or of one of its
    /// keywords (ends that group's alarm). Returns the number of findings acknowledged.
    /// </summary>
    public async Task<ServiceResult<int>> AcknowledgeGroup(int checkId, string? keyword, string userName)
    {
        keyword = string.IsNullOrWhiteSpace(keyword) ? null : keyword.Trim();
        var rows = await _repo.AcknowledgeGroup(checkId, keyword, string.IsNullOrWhiteSpace(userName) ? "?" : userName, DateTime.UtcNow);
        if (rows == 0)
            return ServiceResult<int>.NotFound(_l["cveChecks.groupNotOpen"].Value);
        await _live.Publish(LiveUpdateService.Cves, LiveUpdateService.Alerts);
        return ServiceResult<int>.Ok(rows);
    }
}
