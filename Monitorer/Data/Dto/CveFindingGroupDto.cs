namespace Monitorer.Data.Dto;

/// <summary>
/// The found CVEs of one check + keyword (as alerted). The counts cover every matching CVE of the group;
/// <see cref="Findings"/> holds only the most severe ones when the group is large (see <see cref="IsPartial"/>).
/// </summary>
public class CveFindingGroupDto
{
    /// <summary>CVSS classes counted in the group header: 9 = 9.0–10.0, 8 = 8.0–8.9, ...</summary>
    public static readonly int[] ScoreClasses = [9, 8, 7, 6];

    public int CheckId { get; set; }
    public string CheckName { get; set; } = "";
    public string Keyword { get; set; } = "";
    public int Total { get; set; }
    public int OpenCount { get; set; }
    public int Cvss9 { get; set; }
    public int Cvss8 { get; set; }
    public int Cvss7 { get; set; }
    public int Cvss6 { get; set; }
    public DateTime LastFirstSeenAt { get; set; }

    /// <summary>Ranked by severity (highest first), at most the per-group limit.</summary>
    public List<CveFindingDto> Findings { get; set; } = [];

    public bool IsPartial => Findings.Count < Total;

    /// <summary>Stable element id (keywords may hold any character) - remembers the open groups across reloads.</summary>
    public string ElementId => $"cve-group-{CheckId}-{Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(Keyword)).ToLowerInvariant()}";

    public int CountScoreClass(int scoreClass) => scoreClass switch
    {
        9 => Cvss9,
        8 => Cvss8,
        7 => Cvss7,
        6 => Cvss6,
        _ => 0
    };
}
