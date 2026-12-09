using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Monitorer.Data;
using Monitorer.Data.Db;
using Monitorer.Data.Dto;
using Monitorer.Data.Monitoring;
using Monitorer.Services;

namespace Monitorer.Tests;

public class OsEndOfLifeAlertTests
{
    private static readonly DateTime Now = new(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);
    private static DateTime Day(int daysFromNow) => Now.Date.AddDays(daysFromNow);

    /// <summary>Returns "key|arg1|arg2" so the tests can see which message was chosen; date formats stay usable.</summary>
    private sealed class KeyLocalizer : IStringLocalizer
    {
        public LocalizedString this[string name] => new(name, name == "format.date" ? "yyyy-MM-dd" : name);
        public LocalizedString this[string name, params object[] arguments] =>
            new(name, string.Join("|", new[] { name }.Concat(arguments.Select(a => a?.ToString() ?? ""))));
        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }

    private static AlertConditionService Service(EolCatalog catalog) =>
        // only the catalog, the settings and the localizer are used to evaluate this scenario
        new(null!, null!, null!, null!, null!, null!, null!, catalog, Options.Create(new MonitoringSettings()), new KeyLocalizer());

    private static EolCatalog Catalog()
    {
        var catalog = new EolCatalog();
        catalog.Load([
            new OsEolReleaseDb { Product = "ubuntu", ProductLabel = "Ubuntu", Cycle = "20.04", EolDate = Day(-200), IsEol = true, FetchedAt = Now },
            new OsEolReleaseDb { Product = "ubuntu", ProductLabel = "Ubuntu", Cycle = "22.04", EolDate = Day(60), FetchedAt = Now },
            new OsEolReleaseDb { Product = "ubuntu", ProductLabel = "Ubuntu", Cycle = "24.04", EolDate = Day(900), FetchedAt = Now },
            new OsEolReleaseDb { Product = "alpine-linux", ProductLabel = "Alpine Linux", Cycle = "3.18", EolDate = Day(-30), IsEol = true, FetchedAt = Now },
        ]);
        return catalog;
    }

    private static OsReleaseDto Os(string id, string version, string pretty) => new() { Id = id, VersionId = version, PrettyName = pretty };

    private static AlertContextDto Context(OsReleaseDto hostOs, params ContainerDto[] containers) => new()
    {
        Agents = [new AgentDb { Id = 1, Name = "vm-web-01", CreatedAt = Now.AddDays(-10) }],
        Snapshots = new() { [1] = new AgentSnapshotDb { AgentId = 1, Status = MonitorStatus.Ok } },
        Monitoring = new()
        {
            [1] = new MonitoringFileDto
            {
                SchemaVersion = 1,
                GeneratedAt = Now.AddSeconds(-20),
                Host = new HostSectionDto { Current = new HostCurrentDto { Os = hostOs } },
                Docker = new DockerSectionDto { Available = true, Containers = containers.ToList() }
            }
        }
    };

    private static ContainerDto Container(string name, OsReleaseDto? baseImage) =>
        new() { Id = name + "-id", Name = name, Image = name + ":latest", BaseImage = baseImage };

    private static AlertRuleDb Rule(int days = 90, bool containers = false, string? pattern = null) => new()
    {
        Id = 1, Name = "eol", Scenario = AlertScenarios.OsEndOfLife, ThresholdDays = days, IncludeContainers = containers, ContainerPattern = pattern
    };

    [Fact]
    public void Host_within_threshold_alerts_with_days_left()
    {
        var conditions = Service(Catalog()).GetConditions(Rule(), Context(Os("ubuntu", "22.04", "Ubuntu 22.04.5 LTS")), Now).ToList();

        var c = Assert.Single(conditions);
        Assert.Equal("agent:1/os", c.SubjectKey);
        Assert.Equal("vm-web-01", c.SubjectName);
        Assert.StartsWith("condition.eolSoon|Ubuntu 22.04.5 LTS|60|", c.Message);
        Assert.Equal(1, AlertConditionService.AgentIdFromKey(c.SubjectKey));
    }

    [Fact]
    public void Host_beyond_threshold_does_not_alert() =>
        Assert.Empty(Service(Catalog()).GetConditions(Rule(days: 30), Context(Os("ubuntu", "22.04", "Ubuntu 22.04")), Now));

    [Fact]
    public void Host_past_end_of_life_always_alerts()
    {
        var c = Assert.Single(Service(Catalog()).GetConditions(Rule(days: 1), Context(Os("ubuntu", "20.04", "Ubuntu 20.04")), Now));
        Assert.StartsWith("condition.eolReached|Ubuntu 20.04|", c.Message);
    }

    [Fact]
    public void Unknown_or_rolling_distribution_never_alerts()
    {
        var service = Service(Catalog());
        Assert.Empty(service.GetConditions(Rule(), Context(Os("arch", "", "Arch Linux")), Now));
        Assert.Empty(service.GetConditions(Rule(), Context(Os("fedora", "41", "Fedora 41")), Now));
    }

    [Fact]
    public void Containers_only_with_include_containers_and_matching_pattern()
    {
        var context = Context(Os("ubuntu", "24.04", "Ubuntu 24.04"),
            Container("web", Os("alpine", "3.18.4", "Alpine Linux v3.18")),
            Container("db", Os("ubuntu", "22.04", "Ubuntu 22.04")),
            Container("static", null));
        var service = Service(Catalog());

        Assert.Empty(service.GetConditions(Rule(), context, Now));

        var all = service.GetConditions(Rule(containers: true), context, Now).ToList();
        Assert.Equal(["agent:1/container:db/os", "agent:1/container:web/os"], all.Select(c => c.SubjectKey).Order());
        Assert.All(all, c => Assert.StartsWith("condition.eolContainer|", c.Message));
        Assert.Contains(all, c => c.SubjectName == "vm-web-01 / web");

        var filtered = service.GetConditions(Rule(containers: true, pattern: "we*"), context, Now).ToList();
        Assert.Equal("agent:1/container:web/os", Assert.Single(filtered).SubjectKey);
    }

    [Fact]
    public void Stale_agent_data_is_suppressed()
    {
        var context = Context(Os("ubuntu", "20.04", "Ubuntu 20.04"));
        context.Monitoring[1].GeneratedAt = Now.AddHours(-2);
        var service = Service(Catalog());

        Assert.Empty(service.GetConditions(Rule(), context, Now));
        Assert.Contains(1, service.SuppressedAgents(Rule(), context, Now));
    }
}
