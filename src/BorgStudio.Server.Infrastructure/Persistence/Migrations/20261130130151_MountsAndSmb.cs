using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BorgStudio.Server.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MountsAndSmb : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MountIdleMinutes",
                table: "ServerSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: 60);

            migrationBuilder.CreateTable(
                name: "ArchiveMounts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    RepositoryId = table.Column<Guid>(type: "TEXT", nullable: false),
                    BorgId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    ArchiveName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    ShareName = table.Column<string>(type: "TEXT", maxLength: 63, nullable: true),
                    MountedByUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    MountedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    ExpiresAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ArchiveMounts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ArchiveMounts_Repositories_RepositoryId",
                        column: x => x.RepositoryId,
                        principalTable: "Repositories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SmbAccounts",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    SetAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SmbAccounts", x => x.UserId);
                    table.ForeignKey(
                        name: "FK_SmbAccounts_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.UpdateData(
                table: "ServerSettings",
                keyColumn: "Id",
                keyValue: 1,
                column: "MountIdleMinutes",
                value: 60);

            migrationBuilder.CreateIndex(
                name: "IX_ArchiveMounts_RepositoryId",
                table: "ArchiveMounts",
                column: "RepositoryId");

            migrationBuilder.CreateIndex(
                name: "IX_ArchiveMounts_ShareName",
                table: "ArchiveMounts",
                column: "ShareName",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ArchiveMounts");

            migrationBuilder.DropTable(
                name: "SmbAccounts");

            migrationBuilder.DropColumn(
                name: "MountIdleMinutes",
                table: "ServerSettings");
        }
    }
}
