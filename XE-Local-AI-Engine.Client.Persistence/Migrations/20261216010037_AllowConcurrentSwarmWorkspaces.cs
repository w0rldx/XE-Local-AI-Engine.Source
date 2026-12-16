using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace XE_Local_AI_Engine.Client.Persistence.Migrations.NodeChatDb
{
    /// <inheritdoc />
    public partial class AllowConcurrentSwarmWorkspaces : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_swarm_workspaces_active",
                table: "swarm_workspaces");

            migrationBuilder.CreateIndex(
                name: "ix_swarm_workspaces_ready",
                table: "swarm_workspaces",
                columns: new[] { "is_active", "updated_at_utc", "id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_swarm_workspaces_ready",
                table: "swarm_workspaces");

            migrationBuilder.CreateIndex(
                name: "ux_swarm_workspaces_active",
                table: "swarm_workspaces",
                column: "is_active",
                unique: true,
                filter: "is_active = 1");
        }
    }
}
