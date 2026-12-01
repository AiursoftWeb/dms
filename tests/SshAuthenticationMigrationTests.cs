using Aiursoft.DMS.Entities;
using Aiursoft.DMS.MySql;
using Aiursoft.DMS.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Aiursoft.DMS.Tests;

[TestClass]
public sealed class SshAuthenticationMigrationTests
{
    [TestMethod]
    public void NavigationAnnotationsDoNotChangeEitherProviderModel()
    {
        using var sqlite = new SqliteContext(new DbContextOptionsBuilder<SqliteContext>()
            .UseSqlite("Data Source=:memory:").Options);
        using var mysql = new MySqlContext(new DbContextOptionsBuilder<MySqlContext>()
            .UseMySql("Server=localhost;Database=dms_test;User=test;Password=unused",
                new MySqlServerVersion(new Version(8, 0, 36))).Options);
        Assert.IsFalse(sqlite.Database.HasPendingModelChanges());
        Assert.IsFalse(mysql.Database.HasPendingModelChanges());
    }

    [TestMethod]
    public async Task SqliteMigrationsCreateAuthenticationTablesAndPreserveExistingSchema()
    {
        await using var db = new SqliteContext(new DbContextOptionsBuilder<SqliteContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.MigrateAsync();
        Assert.AreEqual(0, await db.SshAuthenticationChallenges.CountAsync());
        Assert.AreEqual(0, await db.SshAuthenticationSessions.CountAsync());
        Assert.AreEqual(0, await db.PersonalSshKeys.CountAsync());
        Assert.IsFalse(db.Database.HasPendingModelChanges());
    }

    [TestMethod]
    public void MySqlMigrationContainsOnlyAdditiveAuthenticationChanges()
    {
        using var db = new MySqlContext(new DbContextOptionsBuilder<MySqlContext>()
            .UseMySql("Server=localhost;Database=dms_test;User=test;Password=unused", new MySqlServerVersion(new Version(8, 0, 36))).Options);
        Assert.IsFalse(db.Database.HasPendingModelChanges());
        var migrations = db.Database.GetMigrations().ToArray();
        var latest = Array.FindIndex(migrations, name => name.EndsWith("_SshAuthentication", StringComparison.Ordinal));
        Assert.IsTrue(latest > 0);
        var script = db.GetService<IMigrator>().GenerateScript(migrations[latest - 1], migrations[latest]);
        StringAssert.Contains(script, "CREATE TABLE `SshAuthenticationChallenges`");
        StringAssert.Contains(script, "CREATE TABLE `SshAuthenticationSessions`");
        Assert.IsFalse(script.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(script.Contains("ALTER TABLE", StringComparison.OrdinalIgnoreCase));
    }
}
