namespace Monitorer.Data.Monitoring;

/// <summary>Distribution from an os-release file (host or container image), e.g. "Ubuntu 26.04 LTS".</summary>
public class OsReleaseDto
{
    public string? PrettyName { get; set; }
    public string? Id { get; set; }
    public string? VersionId { get; set; }
    public string? VersionCodename { get; set; }
}
