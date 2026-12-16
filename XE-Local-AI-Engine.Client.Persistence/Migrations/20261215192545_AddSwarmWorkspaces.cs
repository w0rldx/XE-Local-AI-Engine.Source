using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace XE_Local_AI_Engine.Client.Persistence.Migrations.NodeChatDb
{
    /// <inheritdoc />
    public partial class AddSwarmWorkspaces : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "swarm_workspaces",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    owner_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    version = table.Column<long>(type: "INTEGER", nullable: false),
                    is_active = table.Column<bool>(type: "INTEGER", nullable: false),
                    updated_at_utc = table.Column<long>(type: "INTEGER", nullable: false),
                    state_json = table.Column<byte[]>(type: "BLOB", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_swarm_workspaces", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "swarm_events",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    workspace_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    sequence = table.Column<long>(type: "INTEGER", nullable: false),
                    occurred_at_utc = table.Column<long>(type: "INTEGER", nullable: false),
                    kind = table.Column<string>(type: "TEXT", maxLength: 48, nullable: false),
                    participant_id = table.Column<Guid>(type: "TEXT", nullable: true),
                    task_id = table.Column<Guid>(type: "TEXT", nullable: true),
                    attempt_id = table.Column<Guid>(type: "TEXT", nullable: true),
                    invocation_id = table.Column<Guid>(type: "TEXT", nullable: true),
                    revision_id = table.Column<Guid>(type: "TEXT", nullable: true),
                    request_hash = table.Column<byte[]>(type: "BLOB", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_swarm_events", x => x.id);
                    table.ForeignKey(
                        name: "FK_swarm_events_swarm_workspaces_workspace_id",
                        column: x => x.workspace_id,
                        principalTable: "swarm_workspaces",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "workspace_artifact_revisions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    workspace_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    artifact_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    number = table.Column<int>(type: "INTEGER", nullable: false),
                    parent_id = table.Column<Guid>(type: "TEXT", nullable: true),
                    author_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    task_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    operation_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    sequence = table.Column<long>(type: "INTEGER", nullable: false),
                    size_bytes = table.Column<long>(type: "INTEGER", nullable: false),
                    content_hash = table.Column<byte[]>(type: "BLOB", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workspace_artifact_revisions", x => x.id);
                    table.ForeignKey(
                        name: "FK_workspace_artifact_revisions_swarm_workspaces_workspace_id",
                        column: x => x.workspace_id,
                        principalTable: "swarm_workspaces",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ux_swarm_events_sequence",
                table: "swarm_events",
                columns: new[] { "workspace_id", "sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_swarm_workspaces_updated",
                table: "swarm_workspaces",
                columns: new[] { "owner_id", "updated_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ux_swarm_workspaces_active",
                table: "swarm_workspaces",
                column: "is_active",
                unique: true,
                filter: "is_active = 1");

            migrationBuilder.CreateIndex(
                name: "ux_workspace_artifact_revisions_number",
                table: "workspace_artifact_revisions",
                columns: new[] { "workspace_id", "artifact_id", "number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_workspace_artifact_revisions_sequence",
                table: "workspace_artifact_revisions",
                columns: new[] { "workspace_id", "sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_workspace_artifact_revisions_task",
                table: "workspace_artifact_revisions",
                columns: new[] { "workspace_id", "task_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "swarm_events");

            migrationBuilder.DropTable(
                name: "workspace_artifact_revisions");

            migrationBuilder.DropTable(
                name: "swarm_workspaces");
        }
    }
}
