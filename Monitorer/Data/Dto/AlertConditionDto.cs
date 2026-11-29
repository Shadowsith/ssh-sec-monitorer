namespace Monitorer.Data.Dto;

/// <summary>A currently fulfilled alert condition (one affected VM / service / container).</summary>
public class AlertConditionDto
{
    public string SubjectKey { get; set; } = "";
    public string SubjectName { get; set; } = "";
    public string Message { get; set; } = "";

    /// <summary>
    /// Grouped conditions only (e.g. the CVEs of a check + keyword): rises when new items join the group.
    /// A higher value than the active alert's starts it over as a new alarm. Null = not grouped.
    /// </summary>
    public int? Revision { get; set; }
}
