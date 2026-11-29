using Dapper;
using Monitorer.Data;
using Monitorer.Data.Db;
using Monitorer.Data.Dto;

namespace Monitorer.Repository;

/// <summary>SQL for table "cve_finding".</summary>
public class CveFindingRepository
{
    private const string SelectWithCheck =
        "SELECT f.*, c.name AS check_name FROM cve_finding f JOIN cve_check c ON c.id = f.check_id";

    private readonly DbConnectionFactory _factory;

    public CveFindingRepository(DbConnectionFactory factory) => _factory = factory;

    /// <summary>
    /// Score for ranking and the severity filter - same as <see cref="CveSeverity.FilterScore"/>: CVSS, otherwise the
    /// rating's highest possible score, NULL = unknown.
    /// </summary>
    private const string ScoreSql =
        "COALESCE(f.cvss, CASE f.severity WHEN 'Critical' THEN 10.0 WHEN 'High' THEN 8.9 WHEN 'Medium' THEN 6.9 WHEN 'Low' THEN 3.9 END)";

    /// <summary>
    /// Filter of the page (parameters: <see cref="PageFilter"/>). Baseline rows only if asked for; Search is a
    /// case-insensitive substring of CVE ID, title, description, keyword or check name (strpos instead of ILIKE: no
    /// escaping of % and _); OnlyOpen = alarmed (not acknowledged); MinCvss = score >= N, unknown severity never matches;
    /// SinceUtc = published (without a date: first seen) at or after that instant - the same date as the "by date" order.
    /// </summary>
    private const string PageWhereSql =
        $"""
        WHERE (@IncludeBaseline OR NOT f.is_baseline)
          AND (NOT @OnlyOpen OR f.acknowledged_at IS NULL)
          AND (@Search::text IS NULL OR strpos(lower(concat_ws(' ', f.cve_id, f.title, f.description, f.keyword, c.name)), lower(@Search::text)) > 0)
          AND (@MinCvss::int IS NULL OR {ScoreSql} >= @MinCvss::int)
          AND (@SinceUtc::timestamptz IS NULL OR COALESCE(f.published_at, f.first_seen_at) >= @SinceUtc::timestamptz)
        """;

    public record PageFilter(bool IncludeBaseline, string? Search, bool OnlyOpen, int? MinCvss, DateTime? SinceUtc);

    /// <summary>Per check + keyword: exact counts of the matching findings (for the group headers).</summary>
    public async Task<IEnumerable<CveFindingGroupDto>> SelectGroupsForPage(PageFilter filter)
    {
        using var conn = _factory.Create();
        return await conn.QueryAsync<CveFindingGroupDto>(
            $"""
            SELECT f.check_id, c.name AS check_name, f.keyword,
                   count(*)::int AS total,
                   (count(*) FILTER (WHERE f.acknowledged_at IS NULL))::int AS open_count,
                   (count(*) FILTER (WHERE f.cvss >= 9))::int AS cvss9,
                   (count(*) FILTER (WHERE f.cvss >= 8 AND f.cvss < 9))::int AS cvss8,
                   (count(*) FILTER (WHERE f.cvss >= 7 AND f.cvss < 8))::int AS cvss7,
                   (count(*) FILTER (WHERE f.cvss >= 6 AND f.cvss < 7))::int AS cvss6,
                   max(f.first_seen_at) AS last_first_seen_at
            FROM cve_finding f JOIN cve_check c ON c.id = f.check_id
            {PageWhereSql}
            GROUP BY f.check_id, c.name, f.keyword
            """,
            filter);
    }

    /// <summary>
    /// The matching findings, at most <paramref name="perGroupLimit"/> per check + keyword, ordered by group, then rank:
    /// the most severe first (then open before acknowledged, then the newest), or with <paramref name="byDate"/> the
    /// newest first (published, otherwise first seen).
    /// </summary>
    public async Task<IEnumerable<CveFindingDto>> SelectForPage(PageFilter filter, bool byDate, int perGroupLimit)
    {
        var rank = byDate
            ? $"COALESCE(f.published_at, f.first_seen_at) DESC, {ScoreSql} DESC NULLS LAST, f.cve_id DESC"
            : $"{ScoreSql} DESC NULLS LAST, (f.acknowledged_at IS NULL) DESC, f.first_seen_at DESC, f.cve_id DESC";
        using var conn = _factory.Create();
        var parameters = new DynamicParameters(filter);
        parameters.Add("perGroupLimit", perGroupLimit);
        return await conn.QueryAsync<CveFindingDto>(
            $"""
            SELECT * FROM (
                SELECT f.*, c.name AS check_name,
                       row_number() OVER (PARTITION BY f.check_id, f.keyword ORDER BY {rank}) AS group_rank
                FROM cve_finding f JOIN cve_check c ON c.id = f.check_id
                {PageWhereSql}
            ) ranked
            WHERE group_rank <= @perGroupLimit
            ORDER BY check_id, keyword, group_rank
            """,
            parameters);
    }

    /// <summary>Open findings of enabled checks (for the alert rules).</summary>
    public async Task<IEnumerable<CveFindingDto>> SelectOpen()
    {
        using var conn = _factory.Create();
        return await conn.QueryAsync<CveFindingDto>(
            $"{SelectWithCheck} WHERE f.acknowledged_at IS NULL AND c.enabled ORDER BY f.cve_id");
    }

    /// <summary>All rows (of every check) for these CVE IDs.</summary>
    public async Task<IEnumerable<CveFindingDb>> SelectByCveIds(IReadOnlyCollection<string> cveIds)
    {
        if (cveIds.Count == 0)
            return [];
        using var conn = _factory.Create();
        // Postgres array parameter (Dapper does not expand "IN @list" for Npgsql)
        return await conn.QueryAsync<CveFindingDb>(
            "SELECT * FROM cve_finding WHERE cve_id = ANY(@cveIds)", new { cveIds = cveIds.ToArray() });
    }

    /// <summary>Rows of a check that still lack details from the opencve-kb.</summary>
    public async Task<IEnumerable<CveFindingDb>> SelectNotEnriched(int checkId, int limit)
    {
        using var conn = _factory.Create();
        return await conn.QueryAsync<CveFindingDb>(
            "SELECT * FROM cve_finding WHERE check_id = @checkId AND enriched_at IS NULL ORDER BY first_seen_at DESC LIMIT @limit",
            new { checkId, limit });
    }

    /// <summary>check id → number of open findings.</summary>
    public async Task<Dictionary<int, int>> CountOpenByCheck()
    {
        using var conn = _factory.Create();
        var rows = await conn.QueryAsync<(int CheckId, int Count)>(
            "SELECT check_id, count(*)::int FROM cve_finding WHERE acknowledged_at IS NULL GROUP BY check_id");
        return rows.ToDictionary(r => r.CheckId, r => r.Count);
    }

    public async Task<int> Insert(CveFindingDb row)
    {
        using var conn = _factory.Create();
        return await conn.ExecuteScalarAsync<int>(
            """
            INSERT INTO cve_finding (check_id, cve_id, providers, keyword, title, severity, url, first_seen_at,
                                     last_seen_at, acknowledged_at, acknowledged_by, is_baseline)
            VALUES (@CheckId, @CveId, @Providers, @Keyword, @Title, @Severity, @Url, @FirstSeenAt,
                    @LastSeenAt, @AcknowledgedAt, @AcknowledgedBy, @IsBaseline)
            ON CONFLICT (check_id, cve_id) DO NOTHING
            RETURNING id
            """,
            row);
    }

    /// <summary>UPDATE — seen again (possibly by more sources).</summary>
    public async Task UpdateSeen(CveFindingDb row)
    {
        using var conn = _factory.Create();
        await conn.ExecuteAsync(
            """
            UPDATE cve_finding
            SET providers = @Providers,
                last_seen_at = @LastSeenAt,
                title = COALESCE(title, @Title),
                severity = COALESCE(severity, @Severity),
                url = COALESCE(url, @Url)
            WHERE id = @Id
            """,
            row);
    }

    /// <summary>UPDATE — details from the opencve-kb (EnrichedAt is set even if nothing was found).</summary>
    public async Task UpdateEnrichment(CveFindingDb row)
    {
        using var conn = _factory.Create();
        await conn.ExecuteAsync(
            """
            UPDATE cve_finding
            SET title = @Title,
                description = @Description,
                severity = @Severity,
                cvss = @Cvss,
                published_at = @PublishedAt,
                enriched_at = @EnrichedAt
            WHERE id = @Id
            """,
            row);
    }

    /// <summary>Acknowledges the CVE in every check that found it. Returns the number of rows changed.</summary>
    public async Task<int> Acknowledge(string cveId, string by, DateTime at)
    {
        using var conn = _factory.Create();
        return await conn.ExecuteAsync(
            "UPDATE cve_finding SET acknowledged_at = @at, acknowledged_by = @by WHERE cve_id = @cveId AND acknowledged_at IS NULL",
            new { cveId, by, at });
    }

    /// <summary>
    /// Acknowledges every open CVE of a check (optionally only those of one keyword) - like
    /// <see cref="Acknowledge"/>, in every check that found them. Returns the number of rows changed.
    /// </summary>
    public async Task<int> AcknowledgeGroup(int checkId, string? keyword, string by, DateTime at)
    {
        using var conn = _factory.Create();
        return await conn.ExecuteAsync(
            """
            UPDATE cve_finding SET acknowledged_at = @at, acknowledged_by = @by
            WHERE acknowledged_at IS NULL
              AND cve_id IN (SELECT cve_id FROM cve_finding
                             WHERE check_id = @checkId AND (@keyword::text IS NULL OR keyword = @keyword::text)
                               AND acknowledged_at IS NULL)
            """,
            new { checkId, keyword, by, at });
    }
}
