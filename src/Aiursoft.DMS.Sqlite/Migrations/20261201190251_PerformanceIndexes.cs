using System.Diagnostics.CodeAnalysis;
﻿using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.DMS.Sqlite.Migrations
{
    /// <inheritdoc />
    [ExcludeFromCodeCoverage]
    public partial class PerformanceIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_WorkflowRuns_Definition_State_StartedAt",
                table: "WorkflowRuns",
                columns: new[] { "Definition", "State", "StartedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowRuns_MachineId_ScheduleId_ScheduledAt",
                table: "WorkflowRuns",
                columns: new[] { "MachineId", "ScheduleId", "ScheduledAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Lockboxes_ApproverId_Automatic_DecidedAt",
                table: "Lockboxes",
                columns: new[] { "ApproverId", "Automatic", "DecidedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Lockboxes_CreatedAt",
                table: "Lockboxes",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_Lockboxes_Decision_CreatedAt",
                table: "Lockboxes",
                columns: new[] { "Decision", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Lockboxes_Decision_ExpiresAt",
                table: "Lockboxes",
                columns: new[] { "Decision", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Lockboxes_RequesterId_CreatedAt",
                table: "Lockboxes",
                columns: new[] { "RequesterId", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_WorkflowRuns_Definition_State_StartedAt",
                table: "WorkflowRuns");

            migrationBuilder.DropIndex(
                name: "IX_WorkflowRuns_MachineId_ScheduleId_ScheduledAt",
                table: "WorkflowRuns");

            migrationBuilder.DropIndex(
                name: "IX_Lockboxes_ApproverId_Automatic_DecidedAt",
                table: "Lockboxes");

            migrationBuilder.DropIndex(
                name: "IX_Lockboxes_CreatedAt",
                table: "Lockboxes");

            migrationBuilder.DropIndex(
                name: "IX_Lockboxes_Decision_CreatedAt",
                table: "Lockboxes");

            migrationBuilder.DropIndex(
                name: "IX_Lockboxes_Decision_ExpiresAt",
                table: "Lockboxes");

            migrationBuilder.DropIndex(
                name: "IX_Lockboxes_RequesterId_CreatedAt",
                table: "Lockboxes");
        }
    }
}
