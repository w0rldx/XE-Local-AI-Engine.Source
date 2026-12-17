using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace XE_Local_AI_Engine.Client.Persistence.Migrations.NodeChatDb
{
    /// <inheritdoc />
    public partial class AddSwarmContinuity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "swarm_archive",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    workspace_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    owner_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    parent_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ordinal = table.Column<long>(type: "INTEGER", nullable: false),
                    sequence = table.Column<long>(type: "INTEGER", nullable: false),
                    payload = table.Column<byte[]>(type: "BLOB", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_swarm_archive", x => x.id);
                    table.ForeignKey(
                        name: "FK_swarm_archive_swarm_workspaces_workspace_id",
                        column: x => x.workspace_id,
                        principalTable: "swarm_workspaces",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "swarm_templates",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    owner_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    version = table.Column<long>(type: "INTEGER", nullable: false),
                    updated_at_utc = table.Column<long>(type: "INTEGER", nullable: false),
                    setup_json = table.Column<byte[]>(type: "BLOB", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_swarm_templates", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_swarm_events_revision",
                table: "swarm_events",
                columns: new[] { "kind", "revision_id" });

            migrationBuilder.CreateIndex(
                name: "ix_swarm_archive_sequence",
                table: "swarm_archive",
                columns: new[] { "workspace_id", "kind", "sequence" });

            migrationBuilder.CreateIndex(
                name: "ux_swarm_archive_ordinal",
                table: "swarm_archive",
                columns: new[] { "workspace_id", "kind", "parent_id", "ordinal" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_swarm_templates_owner",
                table: "swarm_templates",
                columns: new[] { "owner_id", "updated_at_utc", "id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TEMP TABLE swarm_continuity_rollback_guard (lossy INTEGER NOT NULL);
                CREATE TEMP TRIGGER swarm_continuity_refuse_loss BEFORE INSERT ON swarm_continuity_rollback_guard
                BEGIN
                    SELECT RAISE(ABORT, 'Cannot remove saved Swarm sessions or templates. Restore the database snapshot from before the upgrade.');
                END;
                INSERT INTO swarm_continuity_rollback_guard SELECT 1 WHERE EXISTS (SELECT 1 FROM swarm_archive)
                    OR EXISTS (SELECT 1 FROM swarm_templates)
                    OR EXISTS (SELECT 1 FROM workspace_artifact_revisions WHERE number > 2147483647);
                DROP TABLE swarm_continuity_rollback_guard;
                """);

            migrationBuilder.DropTable(
                name: "swarm_archive");

            migrationBuilder.DropTable(
                name: "swarm_templates");

            migrationBuilder.DropIndex(
                name: "ix_swarm_events_revision",
                table: "swarm_events");
        }
    }
}
