using Monitorer.Data;
using Monitorer.Data.Db;
using Monitorer.Data.Dto;
using Monitorer.Data.Monitoring;
using Monitorer.Services;

namespace Monitorer.Tests;

public class EolProductsTests
{
    [Theory]
    [InlineData("ubuntu", null, "ubuntu")]
    [InlineData("debian", null, "debian")]
    [InlineData("raspbian", null, "debian")]
    [InlineData("alpine", null, "alpine-linux")]
    [InlineData("rocky", null, "rocky-linux")]
    [InlineData("amzn", null, "amazon-linux")]
    [InlineData("centos", "CentOS Linux 7 (Core)", "centos")]
    [InlineData("centos", "CentOS Stream 9", "centos-stream")]
    public void Maps_os_release_id_to_product(string id, string? prettyName, string expected) =>
        Assert.Equal(expected, EolProducts.ProductFor(new OsReleaseDto { Id = id, PrettyName = prettyName }));

    [Theory]
    [InlineData("arch")]
    [InlineData("manjaro")]
    [InlineData("")]
    public void Rolling_or_unknown_distributions_have_no_product(string id) =>
        Assert.Null(EolProducts.ProductFor(new OsReleaseDto { Id = id }));

    [Fact]
    public void Null_os_has_no_product() => Assert.Null(EolProducts.ProductFor(null));

    [Fact]
    public void Cycle_candidates_go_from_specific_to_general() =>
        Assert.Equal(["3.20.3", "3.20", "3"], EolProducts.CycleCandidates("3.20.3"));

    [Fact]
    public void Cycle_candidates_are_empty_without_version() =>
        Assert.Empty(EolProducts.CycleCandidates(null));

    [Theory]
    [InlineData("noble", "Noble Numbat", true)]
    [InlineData("bookworm", "Bookworm", true)]
    [InlineData("jammy", "Noble Numbat", false)]
    [InlineData(null, "Bookworm", false)]
    public void Codename_matches_first_word(string? versionCodename, string releaseCodename, bool expected) =>
        Assert.Equal(expected, EolProducts.CodenameMatches(versionCodename, releaseCodename));
}

public class EolParseTests
{
    private static readonly DateTime Now = new(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Parses_v1_product_answer()
    {
        const string json = """
            {
              "schema_version": "1.2.0",
              "result": {
                "name": "ubuntu",
                "label": "Ubuntu",
                "releases": [
                  { "name": "24.04", "codename": "Noble Numbat", "label": "24.04 'Noble Numbat' (LTS)", "releaseDate": "2024-04-25",
                    "isLts": true, "isEol": false, "eolFrom": "2029-05-31", "isEoes": false, "eoesFrom": "2036-04-25" },
                  { "name": "23.10", "codename": "Mantic Minotaur", "releaseDate": "2023-10-12",
                    "isLts": false, "isEol": true, "eolFrom": "2024-07-11", "eoesFrom": null },
                  { "name": "26.04", "isEol": false, "eolFrom": null }
                ]
              }
            }
            """;
        var rows = EolRefreshService.Parse("ubuntu", json, Now);

        Assert.Equal(3, rows.Count);
        var noble = rows[0];
        Assert.Equal("ubuntu", noble.Product);
        Assert.Equal("Ubuntu", noble.ProductLabel);
        Assert.Equal("24.04", noble.Cycle);
        Assert.Equal("Noble Numbat", noble.Codename);
        Assert.True(noble.IsLts);
        Assert.False(noble.IsEol);
        Assert.Equal(new DateTime(2029, 5, 31, 0, 0, 0, DateTimeKind.Utc), noble.EolDate);
        Assert.Equal(DateTimeKind.Utc, noble.EolDate!.Value.Kind);
        Assert.Equal(new DateTime(2036, 4, 25, 0, 0, 0, DateTimeKind.Utc), noble.ExtendedEolDate);
        Assert.True(rows[1].IsEol);
        Assert.Null(rows[1].ExtendedEolDate);
        Assert.Null(rows[2].EolDate);
        Assert.All(rows, r => Assert.Equal(Now, r.FetchedAt));
    }

    [Fact]
    public void Parses_v0_array_answer_with_boolean_eol()
    {
        const string json = """
            [
              { "cycle": "3.20", "releaseDate": "2024-05-22", "eol": "2026-04-01" },
              { "cycle": "edge", "eol": false },
              { "cycle": "2.7", "eol": true }
            ]
            """;
        var rows = EolRefreshService.Parse("alpine-linux", json, Now);

        Assert.Equal(3, rows.Count);
        Assert.Equal(new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc), rows[0].EolDate);
        Assert.True(rows[0].IsEol);      // date in the past, no isEol flag
        Assert.False(rows[1].IsEol);
        Assert.Null(rows[1].EolDate);
        Assert.True(rows[2].IsEol);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{ "result": { "releases": "x" } }""")]
    [InlineData("""{ "result": { "releases": [ { "isEol": true } ] } }""")]
    public void Unusable_answers_give_no_rows(string json) =>
        Assert.Empty(EolRefreshService.Parse("debian", json, Now));

    [Fact]
    public void Duplicate_cycles_are_dropped()
    {
        const string json = """{ "result": { "releases": [ { "name": "12" }, { "name": "12" } ] } }""";
        Assert.Single(EolRefreshService.Parse("debian", json, Now));
    }
}

public class EolCatalogTests
{
    private static readonly DateTime Now = new(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);

    private static OsEolReleaseDb Release(string product, string cycle, string? codename = null, DateTime? eol = null) =>
        new() { Product = product, ProductLabel = product, Cycle = cycle, Codename = codename, EolDate = eol, FetchedAt = Now };

    private static EolCatalog Catalog()
    {
        var catalog = new EolCatalog();
        catalog.Load([
            Release("alpine-linux", "3.20", eol: new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc)),
            Release("rocky-linux", "9", eol: new DateTime(2032, 5, 31, 0, 0, 0, DateTimeKind.Utc)),
            Release("debian", "13", "Trixie"),
            Release("ubuntu", "24.04", "Noble Numbat")
        ]);
        return catalog;
    }

    [Fact]
    public void Finds_cycle_by_shortened_version()
    {
        var catalog = Catalog();
        Assert.Equal("3.20", catalog.Lookup(new OsReleaseDto { Id = "alpine", VersionId = "3.20.3" })?.Release.Cycle);
        Assert.Equal("9", catalog.Lookup(new OsReleaseDto { Id = "rocky", VersionId = "9.4" })?.Release.Cycle);
    }

    [Fact]
    public void Falls_back_to_codename_without_version()
    {
        var info = Catalog().Lookup(new OsReleaseDto { Id = "debian", VersionCodename = "trixie" });
        Assert.Equal("13", info?.Release.Cycle);
    }

    [Fact]
    public void Unknown_cycle_product_or_distribution_gives_null()
    {
        var catalog = Catalog();
        Assert.Null(catalog.Lookup(new OsReleaseDto { Id = "ubuntu", VersionId = "22.04" }));
        Assert.Null(catalog.Lookup(new OsReleaseDto { Id = "fedora", VersionId = "41" }));
        Assert.Null(catalog.Lookup(new OsReleaseDto { Id = "arch" }));
        Assert.Null(catalog.Lookup(null));
    }

    [Fact]
    public void Set_product_replaces_its_cycles_and_fetch_time()
    {
        var catalog = Catalog();
        var later = Now.AddDays(1);
        catalog.SetProduct("ubuntu", [Release("ubuntu", "22.04")], later);

        Assert.NotNull(catalog.Lookup(new OsReleaseDto { Id = "ubuntu", VersionId = "22.04" }));
        Assert.Null(catalog.Lookup(new OsReleaseDto { Id = "ubuntu", VersionId = "24.04" }));
        Assert.Equal(later, catalog.FetchedAt("ubuntu"));
        Assert.Null(catalog.FetchedAt("fedora"));
    }
}

public class EolInfoTests
{
    private static readonly DateTime Now = new(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);

    private static EolInfoDto Info(DateTime? eol, bool isEol = false) =>
        new() { Release = new OsEolReleaseDb { Product = "ubuntu", Cycle = "x", EolDate = eol, IsEol = isEol } };

    [Theory]
    [InlineData(400, EolLevels.Ok)]
    [InlineData(180, EolLevels.Warning)]
    [InlineData(31, EolLevels.Warning)]
    [InlineData(30, EolLevels.Critical)]
    [InlineData(0, EolLevels.Critical)]
    [InlineData(-1, EolLevels.Eol)]
    public void Level_follows_days_left(int days, string expected) =>
        Assert.Equal(expected, Info(Now.Date.AddDays(days)).Level(Now, 180, 30));

    [Fact]
    public void Days_left_counts_whole_days_from_today()
    {
        Assert.Equal(0, Info(Now.Date).DaysLeft(Now));   // last supported day
        Assert.Equal(1, Info(Now.Date.AddDays(1)).DaysLeft(Now));
    }

    [Fact]
    public void Without_date_the_reported_flag_counts()
    {
        Assert.Equal(EolLevels.Ok, Info(null).Level(Now, 180, 30));
        Assert.Equal(EolLevels.Eol, Info(null, isEol: true).Level(Now, 180, 30));
        Assert.Null(Info(null).DaysLeft(Now));
    }
}
