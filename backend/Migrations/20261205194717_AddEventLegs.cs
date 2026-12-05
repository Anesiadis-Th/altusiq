using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AltusIQ.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddEventLegs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "LegArrivalAirport",
                table: "AnomalyEvents",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LegCheckedAt",
                table: "AnomalyEvents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LegDepartureAirport",
                table: "AnomalyEvents",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LegFirstSeenAt",
                table: "AnomalyEvents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LegLastSeenAt",
                table: "AnomalyEvents",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LegArrivalAirport",
                table: "AnomalyEvents");

            migrationBuilder.DropColumn(
                name: "LegCheckedAt",
                table: "AnomalyEvents");

            migrationBuilder.DropColumn(
                name: "LegDepartureAirport",
                table: "AnomalyEvents");

            migrationBuilder.DropColumn(
                name: "LegFirstSeenAt",
                table: "AnomalyEvents");

            migrationBuilder.DropColumn(
                name: "LegLastSeenAt",
                table: "AnomalyEvents");
        }
    }
}
