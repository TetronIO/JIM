using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JIM.PostgresData.Migrations
{
    /// <summary>
    /// The Synchronisation Pause row (#1619): at most one, present only while synchronisation is paused, with a check
    /// constraint that keeps it to the one fixed key. The table gains a notification trigger so the portal learns of a
    /// pause, a resume or a counter change by a row change rather than by a poll, following AddExchangeChangeQueue; its
    /// channel name must match Constants.NotificationChannels.SynchronisationStateChange.
    /// </summary>
    public partial class AddSynchronisationPause : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SynchronisationPauses",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    PausedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PausedByType = table.Column<int>(type: "integer", nullable: false),
                    PausedById = table.Column<Guid>(type: "uuid", nullable: true),
                    PausedByName = table.Column<string>(type: "text", nullable: true),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    WarnAfter = table.Column<TimeSpan>(type: "interval", nullable: true),
                    PauseActivityId = table.Column<Guid>(type: "uuid", nullable: true),
                    SkippedScheduleRuns = table.Column<int>(type: "integer", nullable: false),
                    RunsStartedByAdministrators = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SynchronisationPauses", x => x.Id);
                    table.CheckConstraint("CK_SynchronisationPauses_SingleRow", "\"Id\" = 1");
                });

            // Every change to the row wakes the portal: an insert (paused), an update (a counter moved) and a delete
            // (resumed). The payload is the operation, as text; consumers re-read the state rather than trusting it,
            // as every consumer of these channels does. NOTIFY is delivered on commit.
            migrationBuilder.Sql("""
                CREATE OR REPLACE FUNCTION jim_notify_synchronisation_state_change() RETURNS trigger AS $$
                BEGIN
                    PERFORM pg_notify('jim_synchronisation_state_change', lower(TG_OP));
                    RETURN NULL;
                END;
                $$ LANGUAGE plpgsql;
                """);

            migrationBuilder.Sql("""
                CREATE TRIGGER trg_synchronisation_pauses_notify
                AFTER INSERT OR UPDATE OR DELETE ON "SynchronisationPauses"
                FOR EACH ROW EXECUTE FUNCTION jim_notify_synchronisation_state_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""DROP TRIGGER IF EXISTS trg_synchronisation_pauses_notify ON "SynchronisationPauses";""");
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS jim_notify_synchronisation_state_change();");

            migrationBuilder.DropTable(
                name: "SynchronisationPauses");
        }
    }
}
