using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.DMS.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddStepUpAndSshCounter : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "LastCounter",
                table: "PersonalSshKeys",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "StepUpChallenges",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    LockboxId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Channel = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    KeyId = table.Column<Guid>(type: "TEXT", nullable: true),
                    PayloadHash = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Audience = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    Nonce = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ConsumedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    Attempts = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StepUpChallenges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_StepUpChallenges_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_StepUpChallenges_PersonalSshKeys_KeyId",
                        column: x => x.KeyId,
                        principalTable: "PersonalSshKeys",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StepUpChallenges_ExpiresAt",
                table: "StepUpChallenges",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_StepUpChallenges_KeyId",
                table: "StepUpChallenges",
                column: "KeyId");

            migrationBuilder.CreateIndex(
                name: "IX_StepUpChallenges_UserId_ExpiresAt",
                table: "StepUpChallenges",
                columns: new[] { "UserId", "ExpiresAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "StepUpChallenges");

            migrationBuilder.DropColumn(
                name: "LastCounter",
                table: "PersonalSshKeys");
        }
    }
}
