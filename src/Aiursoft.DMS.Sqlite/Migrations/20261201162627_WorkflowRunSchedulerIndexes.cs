using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.DMS.Sqlite.Migrations
{
    /// <inheritdoc />
    [ExcludeFromCodeCoverage]
    public partial class WorkflowRunSchedulerIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_WorkflowRuns_ParentId",
                table: "WorkflowRuns",
                column: "ParentId");

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowRuns_State_MachineId_IsMachineTask",
                table: "WorkflowRuns",
                columns: new[] { "State", "MachineId", "IsMachineTask" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_WorkflowRuns_ParentId",
                table: "WorkflowRuns");

            migrationBuilder.DropIndex(
                name: "IX_WorkflowRuns_State_MachineId_IsMachineTask",
                table: "WorkflowRuns");
        }
    }
}
