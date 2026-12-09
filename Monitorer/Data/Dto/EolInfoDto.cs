using Monitorer.Data.Db;

namespace Monitorer.Data.Dto;

/// <summary>Support status of one operating system (host or container base image), looked up in the EOL catalog.</summary>
public class EolInfoDto
{
    public required OsEolReleaseDb Release { get; init; }

    /// <summary>Whole days until the end of regular support (negative = already over), null if no date is known.</summary>
    public int? DaysLeft(DateTime nowUtc) =>
        Release.EolDate is null ? null : (int)Math.Floor((Release.EolDate.Value - nowUtc.Date).TotalDays);

    /// <summary>True once regular support has ended (by date, or as reported when no date is known).</summary>
    public bool IsEol(DateTime nowUtc) => DaysLeft(nowUtc) is { } days ? days < 0 : Release.IsEol;

    /// <summary>Ok | Warning | Critical | Eol, using the warn / critical days of the "Eol" settings.</summary>
    public string Level(DateTime nowUtc, int warnDays, int criticalDays)
    {
        if (IsEol(nowUtc))
            return EolLevels.Eol;
        return DaysLeft(nowUtc) switch
        {
            { } d when d <= criticalDays => EolLevels.Critical,
            { } d when d <= warnDays => EolLevels.Warning,
            _ => EolLevels.Ok
        };
    }
}

/// <summary>Display levels of an <see cref="EolInfoDto"/>.</summary>
public static class EolLevels
{
    public const string Ok = "Ok";
    public const string Warning = "Warning";
    public const string Critical = "Critical";
    public const string Eol = "Eol";

    /// <summary>Bootstrap color for badges.</summary>
    public static string CssClass(string level) => level switch
    {
        Ok => "success",
        Warning => "warning",
        _ => "danger"
    };
}
