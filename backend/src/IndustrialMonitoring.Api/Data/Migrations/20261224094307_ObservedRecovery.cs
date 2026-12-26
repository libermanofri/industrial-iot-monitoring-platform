using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IndustrialMonitoring.Api.Data.Migrations
{
    /// <summary>
    /// The active session is decided by source time, so the previous session is no longer stored; an open
    /// MeasurementInvalid alert remembers its metrics; the "recovered" counter is named after what it counts.
    /// </summary>
    public partial class ObservedRecovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Not DropColumn: EF Core would rebuild the table in several transactions. SQLite can drop an
            // unindexed column itself, so the whole migration stays one transaction.
            migrationBuilder.Sql("ALTER TABLE \"Devices\" DROP COLUMN \"PreviousSessionId\";");

            migrationBuilder.RenameColumn(
                name: "RecoveredSampleCount",
                table: "Devices",
                newName: "OutOfOrderSampleCount");

            migrationBuilder.AddColumn<string>(
                name: "PendingMetricsJson",
                table: "Alerts",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PendingMetricsJson",
                table: "Alerts");

            migrationBuilder.RenameColumn(
                name: "OutOfOrderSampleCount",
                table: "Devices",
                newName: "RecoveredSampleCount");

            migrationBuilder.AddColumn<string>(
                name: "PreviousSessionId",
                table: "Devices",
                type: "TEXT",
                nullable: true);
        }
    }
}
