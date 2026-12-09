using Dapper;
using Monitorer.Data;
using Monitorer.Data.Db;

namespace Monitorer.Repository;

/// <summary>SQL for table "os_eol_release".</summary>
public class OsEolReleaseRepository
{
    private readonly DbConnectionFactory _factory;

    public OsEolReleaseRepository(DbConnectionFactory factory) => _factory = factory;

    public async Task<IEnumerable<OsEolReleaseDb>> Select()
    {
        using var conn = _factory.Create();
        return await conn.QueryAsync<OsEolReleaseDb>("SELECT * FROM os_eol_release ORDER BY product, cycle");
    }

    /// <summary>Replaces all cycles of one product in one transaction (cycles that vanished upstream are dropped).</summary>
    public async Task ReplaceProduct(string product, IReadOnlyCollection<OsEolReleaseDb> rows)
    {
        using var conn = _factory.Create();
        conn.Open();
        using var tx = conn.BeginTransaction();
        await conn.ExecuteAsync("DELETE FROM os_eol_release WHERE product = @product", new { product }, tx);
        await conn.ExecuteAsync(
            """
            INSERT INTO os_eol_release (product, product_label, cycle, codename, label, release_date, is_lts,
                                        eol_date, is_eol, extended_eol_date, fetched_at)
            VALUES (@Product, @ProductLabel, @Cycle, @Codename, @Label, @ReleaseDate, @IsLts,
                    @EolDate, @IsEol, @ExtendedEolDate, @FetchedAt)
            ON CONFLICT (product, cycle) DO NOTHING
            """,
            rows, tx);
        tx.Commit();
    }
}
