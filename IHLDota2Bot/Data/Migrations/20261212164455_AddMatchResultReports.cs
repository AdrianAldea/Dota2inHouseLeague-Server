using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IHLDota2Bot.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddMatchResultReports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ReportedAt",
                table: "MatchPlayers",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReportedWinner",
                table: "MatchPlayers",
                type: "int",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ReportedAt",
                table: "MatchPlayers");

            migrationBuilder.DropColumn(
                name: "ReportedWinner",
                table: "MatchPlayers");
        }
    }
}
