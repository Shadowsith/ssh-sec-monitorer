using FluentMigrator;

namespace Monitorer.Migrations;

/// <summary>
/// OS end of life: the cached endoflife.date release cycles, the alert rule switch "include container base images"
/// and a default rule for hosts whose distribution runs out of support within 90 days.
/// </summary>
[Migration(14)]
public class CreateOsEolTable : Migration
{
    public override void Up()
    {
        Create.Table("os_eol_release")
            .WithColumn("product").AsString(100).NotNullable().PrimaryKey("pk_os_eol_release")
            .WithColumn("cycle").AsString(100).NotNullable().PrimaryKey("pk_os_eol_release")
            .WithColumn("product_label").AsString(200).NotNullable()
            .WithColumn("codename").AsString(200).Nullable()
            .WithColumn("label").AsString(300).Nullable()
            .WithColumn("release_date").AsDateTimeOffset().Nullable()
            .WithColumn("is_lts").AsBoolean().NotNullable().WithDefaultValue(false)
            .WithColumn("eol_date").AsDateTimeOffset().Nullable()
            .WithColumn("is_eol").AsBoolean().NotNullable().WithDefaultValue(false)
            .WithColumn("extended_eol_date").AsDateTimeOffset().Nullable()
            .WithColumn("fetched_at").AsDateTimeOffset().NotNullable();

        Alter.Table("alert_rule")
            .AddColumn("include_containers").AsBoolean().NotNullable().WithDefaultValue(false);   // OsEndOfLife

        // default rule: VM operating systems, 90 days ahead, weekly reminder
        Insert.IntoTable("alert_rule")
            .Row(new { name = "Betriebssystem ohne Support", scenario = "OsEndOfLife", threshold_days = 90, delay_minutes = 0,
                       repeat_minutes = 10080, notify_recovery = true, include_containers = false });
    }

    public override void Down()
    {
        Delete.FromTable("alert_rule").Row(new { scenario = "OsEndOfLife" });
        Delete.Column("include_containers").FromTable("alert_rule");
        Delete.Table("os_eol_release");
    }
}
