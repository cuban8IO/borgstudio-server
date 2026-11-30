using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BorgStudio.Server.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ServerMaintenance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MaintenancePolicies",
                columns: table => new
                {
                    RepositoryId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CheckEveryDays = table.Column<int>(type: "INTEGER", nullable: true),
                    VerifyDataEveryDays = table.Column<int>(type: "INTEGER", nullable: true),
                    CompactAfterDeleting = table.Column<bool>(type: "INTEGER", nullable: false),
                    WindowStartHour = table.Column<int>(type: "INTEGER", nullable: true),
                    WindowEndHour = table.Column<int>(type: "INTEGER", nullable: true),
                    PruneRules = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MaintenancePolicies", x => x.RepositoryId);
                    table.ForeignKey(
                        name: "FK_MaintenancePolicies_Repositories_RepositoryId",
                        column: x => x.RepositoryId,
                        principalTable: "Repositories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MaintenanceRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    RepositoryId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Kind = table.Column<int>(type: "INTEGER", nullable: false),
                    State = table.Column<int>(type: "INTEGER", nullable: false),
                    Outcome = table.Column<int>(type: "INTEGER", nullable: true),
                    RequestedByUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: true),
                    RequestedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    StartedAt = table.Column<long>(type: "INTEGER", nullable: true),
                    EndedAt = table.Column<long>(type: "INTEGER", nullable: true),
                    Progress = table.Column<double>(type: "REAL", nullable: true),
                    Message = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    Archives = table.Column<string>(type: "TEXT", nullable: true),
                    DeletedArchives = table.Column<int>(type: "INTEGER", nullable: true),
                    FreedBytes = table.Column<long>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MaintenanceRuns", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MaintenanceRuns_Repositories_RepositoryId",
                        column: x => x.RepositoryId,
                        principalTable: "Repositories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MaintenanceRuns_RepositoryId_RequestedAt",
                table: "MaintenanceRuns",
                columns: new[] { "RepositoryId", "RequestedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_MaintenanceRuns_State",
                table: "MaintenanceRuns",
                column: "State");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MaintenancePolicies");

            migrationBuilder.DropTable(
                name: "MaintenanceRuns");
        }
    }
}
