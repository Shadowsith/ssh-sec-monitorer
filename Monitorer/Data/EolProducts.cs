using Monitorer.Data.Monitoring;

namespace Monitorer.Data;

/// <summary>
/// Maps an os-release file (ID / VERSION_ID / VERSION_CODENAME) to the matching endoflife.date product and
/// the release cycles to try, most specific first. Rolling distributions (Arch, Manjaro, Gentoo, …) have no
/// end of life and are not mapped.
/// </summary>
public static class EolProducts
{
    /// <summary>os-release ID → endoflife.date product slug.</summary>
    private static readonly Dictionary<string, string> ProductById = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ubuntu"] = "ubuntu",
        ["debian"] = "debian",
        ["raspbian"] = "debian",        // Raspberry Pi OS follows the Debian releases (VERSION_ID 11, 12, …)
        ["alpine"] = "alpine-linux",
        ["rhel"] = "rhel",
        ["centos"] = "centos",
        ["rocky"] = "rocky-linux",
        ["almalinux"] = "almalinux",
        ["ol"] = "oracle-linux",
        ["fedora"] = "fedora",
        ["amzn"] = "amazon-linux",
        ["opensuse-leap"] = "opensuse",
        ["sles"] = "sles",
        ["linuxmint"] = "linuxmint",
    };

    /// <summary>The endoflife.date product for this distribution, or null if it has no lifecycle data (rolling / unknown).</summary>
    public static string? ProductFor(OsReleaseDto? os)
    {
        if (os?.Id is not { Length: > 0 } id || !ProductById.TryGetValue(id.Trim(), out var product))
            return null;
        // CentOS Stream reports ID=centos as well
        if (product == "centos" && os.PrettyName?.Contains("Stream", StringComparison.OrdinalIgnoreCase) == true)
            return "centos-stream";
        return product;
    }

    /// <summary>All products this class can map, e.g. for documentation and tests.</summary>
    public static IEnumerable<string> All => ProductById.Values.Append("centos-stream").Distinct();

    /// <summary>
    /// Cycle names to try, most specific first: "3.20.3" → "3.20.3", "3.20", "3".
    /// Ubuntu "24.04" stays "24.04", Debian "12" stays "12", Rocky "9.4" falls back to "9".
    /// </summary>
    public static IEnumerable<string> CycleCandidates(string? versionId)
    {
        if (string.IsNullOrWhiteSpace(versionId))
            yield break;
        var parts = versionId.Trim().Split('.');
        for (var n = parts.Length; n >= 1; n--)
            yield return string.Join('.', parts.Take(n));
    }

    /// <summary>
    /// True if the os-release codename names this release: "noble" ~ "Noble Numbat", "bookworm" ~ "Bookworm".
    /// Used when VERSION_ID is missing (e.g. Debian testing images).
    /// </summary>
    public static bool CodenameMatches(string? versionCodename, string? releaseCodename)
    {
        if (string.IsNullOrWhiteSpace(versionCodename) || string.IsNullOrWhiteSpace(releaseCodename))
            return false;
        var first = releaseCodename.Trim().Split(' ', 2)[0];
        return string.Equals(first, versionCodename.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
