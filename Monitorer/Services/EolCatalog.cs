using Monitorer.Data;
using Monitorer.Data.Db;
using Monitorer.Data.Dto;
using Monitorer.Data.Monitoring;

namespace Monitorer.Services;

/// <summary>
/// In-memory copy of the cached endoflife.date release cycles (table "os_eol_release"), shared by the pages and
/// the alert rules. Filled from the database on startup and replaced product by product after each download.
/// </summary>
public class EolCatalog
{
    private volatile Dictionary<string, ProductEntry> _products = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _write = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _failedAt = new(StringComparer.OrdinalIgnoreCase);

    private sealed record ProductEntry(IReadOnlyList<OsEolReleaseDb> Releases, DateTime FetchedAt);

    /// <summary>True once the database copy has been loaded (before that, lookups simply find nothing).</summary>
    public bool Loaded { get; private set; }

    /// <summary>Replaces the whole catalog, e.g. with the rows from the database.</summary>
    public void Load(IEnumerable<OsEolReleaseDb> rows)
    {
        var products = rows.GroupBy(r => r.Product, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new ProductEntry(g.ToList(), g.Min(r => r.FetchedAt)), StringComparer.OrdinalIgnoreCase);
        lock (_write)
        {
            _products = products;
            Loaded = true;
        }
    }

    /// <summary>Replaces the cycles of one product after a successful download.</summary>
    public void SetProduct(string product, IReadOnlyList<OsEolReleaseDb> releases, DateTime fetchedAt)
    {
        lock (_write)
        {
            _products = new Dictionary<string, ProductEntry>(_products, StringComparer.OrdinalIgnoreCase)
            {
                [product] = new ProductEntry(releases, fetchedAt)
            };
        }
        _failedAt.TryRemove(product, out _);
    }

    /// <summary>Remembers a failed download, so it is retried later instead of on every run.</summary>
    public void SetFailed(string product, DateTime nowUtc) => _failedAt[product] = nowUtc;

    /// <summary>When the last download of the product failed (cleared by a successful one), null if it did not.</summary>
    public DateTime? FailedAt(string product) => _failedAt.TryGetValue(product, out var at) ? at : null;

    /// <summary>When the product's data was downloaded last, null if never.</summary>
    public DateTime? FetchedAt(string product) => _products.TryGetValue(product, out var entry) ? entry.FetchedAt : null;

    /// <summary>
    /// The release cycle of this distribution: VERSION_ID from most to least specific ("3.20.3" → "3.20" → "3"),
    /// then VERSION_CODENAME. Null for rolling / unknown distributions and products not downloaded yet.
    /// </summary>
    public EolInfoDto? Lookup(OsReleaseDto? os)
    {
        if (EolProducts.ProductFor(os) is not { } product || !_products.TryGetValue(product, out var entry))
            return null;
        foreach (var cycle in EolProducts.CycleCandidates(os!.VersionId))
        {
            var release = entry.Releases.FirstOrDefault(r => string.Equals(r.Cycle, cycle, StringComparison.OrdinalIgnoreCase));
            if (release is not null)
                return new EolInfoDto { Release = release };
        }
        if (string.IsNullOrWhiteSpace(os.VersionId))
        {
            var byCodename = entry.Releases.FirstOrDefault(r => EolProducts.CodenameMatches(os.VersionCodename, r.Codename));
            if (byCodename is not null)
                return new EolInfoDto { Release = byCodename };
        }
        return null;
    }
}
