using FluentMigrator;

namespace Monitorer.Migrations;

/// <summary>
/// CVE alerts: one alert per CVE check + keyword instead of one per CVE, and a minimum severity per rule
/// (the default rule: CVSS >= 9).
/// Grouped alerts carry a rising revision; a higher one means new items joined the group and it is sent again.
/// The old per-CVE alert states are dropped so no "resolved" mails go out for them; the grouped alerts replace
/// them on the next evaluation.
/// </summary>
[Migration(13)]
public class AddCveAlertGrouping : Migration
{
    public override void Up()
    {
        Alter.Table("alert_state").AddColumn("revision").AsInt32().Nullable();
        Alter.Table("alert_rule").AddColumn("min_cvss").AsInt32().Nullable();   // CveFound: CVSS >= N, null = any
        Execute.Sql("DELETE FROM alert_state WHERE subject_key LIKE 'cve:%'");
        // the default rule (migration 012) only reports critical CVEs (CVSS 9.0-10.0)
        Execute.Sql("UPDATE alert_rule SET min_cvss = 9 WHERE scenario = 'CveFound' AND name = 'Neue CVE gefunden'");
    }

    public override void Down()
    {
        Delete.Column("revision").FromTable("alert_state");
        Delete.Column("min_cvss").FromTable("alert_rule");
    }
}
