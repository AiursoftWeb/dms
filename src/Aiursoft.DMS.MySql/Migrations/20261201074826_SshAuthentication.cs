using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.DMS.MySql.Migrations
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
                    Id = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                    KeyId = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                    UserId = table.Column<string>(type: "varchar(450)", maxLength: 450, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Audience = table.Column<string>(type: "varchar(2048)", maxLength: 2048, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Nonce = table.Column<string>(type: "varchar(128)", maxLength: 128, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    ExpiresAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    ConsumedAt = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    Attempts = table.Column<int>(type: "int", nullable: false)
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
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "SshAuthenticationSessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                    KeyId = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                    UserId = table.Column<string>(type: "varchar(450)", maxLength: 450, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    TokenHash = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Audience = table.Column<string>(type: "varchar(2048)", maxLength: 2048, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    SecurityStamp = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    ExpiresAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    RevokedAt = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    AuthenticationEventId = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                    KeyType = table.Column<string>(type: "varchar(100)", maxLength: 100, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    UserPresent = table.Column<bool>(type: "tinyint(1)", nullable: true),
                    UserVerified = table.Column<bool>(type: "tinyint(1)", nullable: true),
                    Counter = table.Column<long>(type: "bigint", nullable: true)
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
                })
                .Annotation("MySql:CharSet", "utf8mb4");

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
