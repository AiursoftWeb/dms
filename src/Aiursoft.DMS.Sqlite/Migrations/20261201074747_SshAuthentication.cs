using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.DMS.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class SshAuthentication : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SshAuthenticationChallenges",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    KeyId = table.Column<Guid>(type: "TEXT", nullable: false),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    Audience = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    Nonce = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ConsumedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    Attempts = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SshAuthenticationChallenges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SshAuthenticationChallenges_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_SshAuthenticationChallenges_PersonalSshKeys_KeyId",
                        column: x => x.KeyId,
                        principalTable: "PersonalSshKeys",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SshAuthenticationSessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    KeyId = table.Column<Guid>(type: "TEXT", nullable: false),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    TokenHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Audience = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    SecurityStamp = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    RevokedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    AuthenticationEventId = table.Column<Guid>(type: "TEXT", nullable: false),
                    KeyType = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    UserPresent = table.Column<bool>(type: "INTEGER", nullable: true),
                    UserVerified = table.Column<bool>(type: "INTEGER", nullable: true),
                    Counter = table.Column<long>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SshAuthenticationSessions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SshAuthenticationSessions_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_SshAuthenticationSessions_PersonalSshKeys_KeyId",
                        column: x => x.KeyId,
                        principalTable: "PersonalSshKeys",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SshAuthenticationChallenges_ExpiresAt",
                table: "SshAuthenticationChallenges",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_SshAuthenticationChallenges_KeyId",
                table: "SshAuthenticationChallenges",
                column: "KeyId");

            migrationBuilder.CreateIndex(
                name: "IX_SshAuthenticationChallenges_UserId",
                table: "SshAuthenticationChallenges",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_SshAuthenticationSessions_ExpiresAt",
                table: "SshAuthenticationSessions",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_SshAuthenticationSessions_KeyId",
                table: "SshAuthenticationSessions",
                column: "KeyId");

            migrationBuilder.CreateIndex(
                name: "IX_SshAuthenticationSessions_TokenHash",
                table: "SshAuthenticationSessions",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SshAuthenticationSessions_UserId",
                table: "SshAuthenticationSessions",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SshAuthenticationChallenges");

            migrationBuilder.DropTable(
                name: "SshAuthenticationSessions");
        }
    }
}
