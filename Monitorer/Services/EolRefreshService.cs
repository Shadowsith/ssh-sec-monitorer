using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Monitorer.Data;
using Monitorer.Data.Db;
using Monitorer.Data.Monitoring;
using Monitorer.Repository;

namespace Monitorer.Services;

/// <summary>
/// Downloads the release cycles of the distributions that the agents report (hosts and container base images)
/// from endoflife.date, at most every Eol:RefreshHours per product, and stores them in the database and the
/// <see cref="EolCatalog"/>. Only products actually in use are requested; a failed download keeps the old data.
/// </summary>
public class EolRefreshService
{
    public const string HttpClientName = "eol";
    /// <summary>A failed download is retried after this time (not on every run).</summary>
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(1);

    private readonly OsEolReleaseRepository _repo;
    private readonly AgentRepository _agents;
    private readonly AgentSnapshotRepository _snapshots;
    private readonly MonitoringEvaluationService _evaluation;
    private readonly EolCatalog _catalog;
    private readonly IHttpClientFactory _http;
    private readonly EolSettings _settings;
    private readonly ILogger<EolRefreshService> _logger;

    public EolRefreshService(OsEolReleaseRepository repo, AgentRepository agents, AgentSnapshotRepository snapshots,
        MonitoringEvaluationService evaluation, EolCatalog catalog, IHttpClientFactory http, IOptions<EolSettings> settings,
        ILogger<EolRefreshService> logger)
    {
        _repo = repo;
        _agents = agents;
        _snapshots = snapshots;
        _evaluation = evaluation;
        _catalog = catalog;
        _http = http;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <summary>Loads the database copy into the catalog.</summary>
    public async Task LoadCache() => _catalog.Load(await _repo.Select());

    /// <summary>Loads the database copy into the catalog (once), then downloads every product in use whose data is due.</summary>
    public async Task RunDue(CancellationToken ct)
    {
        if (!_catalog.Loaded)
            await LoadCache();
        if (!_settings.Enabled)
            return;

        var now = DateTime.UtcNow;
        var refreshAfter = TimeSpan.FromHours(Math.Max(1, _settings.RefreshHours));
        foreach (var product in await ProductsInUse())
        {
            if (_catalog.FetchedAt(product) is { } fetchedAt && now - fetchedAt < refreshAfter)
                continue;
            if (_catalog.FailedAt(product) is { } failedAt && now - failedAt < RetryAfterFailure)
                continue;
            if (!await Refresh(product, now, ct))
                _catalog.SetFailed(product, now);
        }
    }

    /// <summary>endoflife.date products of all OS releases in the latest monitoring.json of the enabled agents.</summary>
    public async Task<HashSet<string>> ProductsInUse()
    {
        var enabled = (await _agents.SelectEnabled()).Select(a => a.Id).ToHashSet();
        var products = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var snapshot in await _snapshots.SelectWithPayload())
        {
            if (!enabled.Contains(snapshot.AgentId) || string.IsNullOrEmpty(snapshot.Payload))
                continue;
            MonitoringFileDto file;
            try
            {
                file = _evaluation.Parse(snapshot.Payload);
            }
            catch (JsonException)
            {
                continue;
            }
            var releases = (file.Docker?.Containers ?? []).Select(c => c.BaseImage).Append(file.Host?.Current?.Os);
            foreach (var os in releases)
            {
                if (EolProducts.ProductFor(os) is { } product)
                    products.Add(product);
            }
        }
        return products;
    }

    /// <summary>True if the product's data was downloaded and stored.</summary>
    private async Task<bool> Refresh(string product, DateTime now, CancellationToken ct)
    {
        var url = $"{_settings.BaseUrl.TrimEnd('/')}/products/{Uri.EscapeDataString(product)}";
        try
        {
            var client = _http.CreateClient(HttpClientName);
            using var response = await client.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("EOL data for {Product}: {Url} answered {Status}", product, url, (int)response.StatusCode);
                return false;
            }
            var json = await response.Content.ReadAsStringAsync(ct);
            var releases = Parse(product, json, now);
            if (releases.Count == 0)
            {
                _logger.LogWarning("EOL data for {Product}: no release cycles in the answer of {Url}", product, url);
                return false;
            }
            await _repo.ReplaceProduct(product, releases);
            _catalog.SetProduct(product, releases, now);
            _logger.LogInformation("EOL data for {Product} updated: {Count} release cycles", product, releases.Count);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning("EOL data for {Product} could not be downloaded from {Url}: {Error}", product, url, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Parses GET /api/v1/products/{product}:
    /// <c>{ "result": { "label": "Ubuntu", "releases": [ { "name": "24.04", "codename": "Noble Numbat", "label": "…",
    /// "releaseDate": "2024-04-25", "isLts": true, "isEol": false, "eolFrom": "2029-05-31", "eoesFrom": "2036-04-25" } ] } }</c>.
    /// The older v0 format (a plain array with "cycle", "eol" = date or bool, "extendedSupport", "lts") is accepted as well.
    /// </summary>
    public static List<OsEolReleaseDb> Parse(string product, string json, DateTime fetchedAt)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var label = product;
        JsonElement releases;
        if (root.ValueKind == JsonValueKind.Array)
            releases = root;
        else if (root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
                 && result.TryGetProperty("releases", out releases) && releases.ValueKind == JsonValueKind.Array)
            label = String(result, "label") ?? product;
        else
            return [];

        var rows = new List<OsEolReleaseDb>();
        foreach (var r in releases.EnumerateArray())
        {
            if (r.ValueKind != JsonValueKind.Object || (String(r, "name") ?? String(r, "cycle")) is not { Length: > 0 } cycle)
                continue;
            var eolDate = Date(r, "eolFrom") ?? Date(r, "eol");
            rows.Add(new OsEolReleaseDb
            {
                Product = product,
                ProductLabel = label,
                Cycle = cycle,
                Codename = String(r, "codename"),
                Label = String(r, "label"),
                ReleaseDate = Date(r, "releaseDate"),
                IsLts = Bool(r, "isLts") ?? Bool(r, "lts") ?? false,
                EolDate = eolDate,
                IsEol = Bool(r, "isEol") ?? Bool(r, "eol") ?? (eolDate is not null && eolDate.Value < fetchedAt.Date),
                ExtendedEolDate = Date(r, "eoesFrom") ?? Date(r, "extendedSupport"),
                FetchedAt = fetchedAt
            });
        }
        // the same cycle twice would break the primary key - keep the first one
        return rows.DistinctBy(r => r.Cycle, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string? String(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    /// <summary>"2029-05-31" → 2029-05-31 00:00 UTC; anything else (null, true / false) → null.</summary>
    private static DateTime? Date(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
        && DateTime.TryParseExact(v.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var date)
            ? DateTime.SpecifyKind(date, DateTimeKind.Utc)
            : null;
}
