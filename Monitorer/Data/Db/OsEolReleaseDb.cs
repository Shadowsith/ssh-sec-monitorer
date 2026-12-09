namespace Monitorer.Data.Db;

/// <summary>
/// Table "os_eol_release": one release cycle of a distribution as published by endoflife.date,
/// e.g. product "ubuntu", cycle "24.04". Cached so the pages and alerts work without internet access.
/// </summary>
public class OsEolReleaseDb
{
    public string Product { get; set; } = "";       // product (endoflife.date slug, e.g. "ubuntu", "rocky-linux")
    public string ProductLabel { get; set; } = "";  // product_label (e.g. "Rocky Linux")
    public string Cycle { get; set; } = "";         // cycle (e.g. "24.04", "12", "3.20")
    public string? Codename { get; set; }           // codename (e.g. "Noble Numbat", "Bookworm")
    public string? Label { get; set; }              // label (e.g. "24.04 'Noble Numbat' (LTS)")
    public DateTime? ReleaseDate { get; set; }      // release_date
    public bool IsLts { get; set; }                 // is_lts
    public DateTime? EolDate { get; set; }          // eol_date (end of regular security support, null = not announced)
    public bool IsEol { get; set; }                 // is_eol (as reported, also when no date is known)
    public DateTime? ExtendedEolDate { get; set; }  // extended_eol_date (end of paid / extended support, e.g. Ubuntu Pro)
    public DateTime FetchedAt { get; set; }         // fetched_at
}
