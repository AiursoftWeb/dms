using System.Diagnostics;
using System.Text;
using Aiursoft.DMS.Configuration;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.Services.Authentication;
using Aiursoft.DMS.Services.Dms;
using Aiursoft.DMS.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Aiursoft.DMS.Tests;

[TestClass]
public sealed class SshAuthenticationTests
{
    [TestMethod]
    public async Task SignedChallengeExchangesOnceAndRevocationLockoutExpiryAndDisableAreEnforced()
    {
        using var fixture = await Fixture.CreateAsync();
        await using var db = fixture.Context();
        using var gate = new ControllerGate();
        var service = new SshAuthenticationService(db, fixture.Settings, gate);
        var challenge = await service.ChallengeAsync(fixture.KeyId, default);
        Assert.AreEqual(SshAuthenticationService.SignatureNamespace, challenge.Namespace);
        Assert.IsTrue(challenge.ExpiresAt > DateTime.UtcNow);
        Assert.IsTrue(challenge.ExpiresAt <= DateTime.UtcNow.AddSeconds(fixture.Settings.Value.ChallengeSeconds));
        var signature = await fixture.SignAsync(challenge.Message, challenge.Namespace);
        var reply = await service.ExchangeAsync(challenge.ChallengeId, signature, default);
        Assert.AreEqual("Bearer", reply.TokenType);
        Assert.IsTrue(reply.ExpiresAt > DateTime.UtcNow);
        Assert.IsTrue(reply.ExpiresAt <= DateTime.UtcNow.AddMinutes(fixture.Settings.Value.SessionMinutes));
        var session = await service.ReadSessionAsync(reply.AccessToken, default);
        Assert.IsNotNull(session);
        Assert.AreEqual(reply.ExpiresAt, session.ExpiresAt);
        Assert.AreNotEqual(reply.AccessToken, session.TokenHash);
        Assert.IsNull(session.UserPresent);
        await Assert.ThrowsAsync<DmsException>(() => service.ExchangeAsync(challenge.ChallengeId, signature, default));
        Assert.AreEqual(1, await db.SshAuthenticationSessions.CountAsync());
        Assert.AreEqual(1, await db.AuditEvents.CountAsync(a => a.Action == "ssh-auth.succeeded"));

        fixture.Settings.Value.Enabled = false;
        Assert.IsNull(await service.ReadSessionAsync(reply.AccessToken, default));
        fixture.Settings.Value.Enabled = true;
        var user = await db.Users.SingleAsync();
        user.LockoutEnabled = true;
        user.LockoutEnd = DateTimeOffset.UtcNow.AddMinutes(5);
        await db.SaveChangesAsync();
        Assert.IsNull(await service.ReadSessionAsync(reply.AccessToken, default));
        user.LockoutEnd = null;
        await db.SaveChangesAsync();
        Assert.IsNotNull(await service.ReadSessionAsync(reply.AccessToken, default));
        var key = await db.PersonalSshKeys.SingleAsync();
        key.RevokedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        Assert.IsNull(await service.ReadSessionAsync(reply.AccessToken, default));
        key.RevokedAt = null;
        await db.SaveChangesAsync();
        await db.SshAuthenticationSessions.ExecuteUpdateAsync(s => s.SetProperty(row => row.ExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
        Assert.IsNull(await service.ReadSessionAsync(reply.AccessToken, default));
    }

    [TestMethod]
    public async Task ConcurrentExchangesAcrossIndependentContextsProduceOnlyOneSession()
    {
        using var fixture = await Fixture.CreateAsync();
        SshChallengeReply challenge;
        await using (var setup = fixture.Context())
        {
            using var gate = new ControllerGate();
            challenge = await new SshAuthenticationService(setup, fixture.Settings, gate).ChallengeAsync(fixture.KeyId, default);
        }
        var signature = await fixture.SignAsync(challenge.Message);
        var attempts = new[]
        {
            ExchangeOnceAsync(fixture, challenge.ChallengeId, signature),
            ExchangeOnceAsync(fixture, challenge.ChallengeId, signature)
        };
        Assert.AreEqual(1, (await Task.WhenAll(attempts)).Count(success => success));
        await using var verify = fixture.Context();
        Assert.AreEqual(1, await verify.SshAuthenticationSessions.CountAsync());
        Assert.AreEqual(1, await verify.AuditEvents.CountAsync(a => a.Action == "ssh-auth.succeeded"));
    }

    [TestMethod]
    public async Task WrongNamespaceAttemptsAreBoundedAndExpiredChallengesFail()
    {
        using var fixture = await Fixture.CreateAsync();
        await using var db = fixture.Context();
        using var gate = new ControllerGate();
        var service = new SshAuthenticationService(db, fixture.Settings, gate);
        var challenge = await service.ChallengeAsync(fixture.KeyId, default);
        var wrong = await fixture.SignAsync(challenge.Message, "other-namespace");
        for (var i = 0; i < 3; i++)
            await Assert.ThrowsAsync<DmsException>(() => service.ExchangeAsync(challenge.ChallengeId, wrong, default));
        var valid = await fixture.SignAsync(challenge.Message);
        await Assert.ThrowsAsync<DmsException>(() => service.ExchangeAsync(challenge.ChallengeId, valid, default));
        var expired = await service.ChallengeAsync(fixture.KeyId, default);
        await db.SshAuthenticationChallenges.Where(c => c.Id == expired.ChallengeId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
        await Assert.ThrowsAsync<DmsException>(() => service.ExchangeAsync(expired.ChallengeId, valid, default));
        Assert.AreEqual(0, await db.SshAuthenticationSessions.CountAsync());
    }

    [TestMethod]
    public async Task SessionTransactionWorksWithARetryingExecutionStrategy()
    {
        using var fixture = await Fixture.CreateAsync();
        await using var db = fixture.Context(retrying: true);
        using var gate = new ControllerGate();
        Assert.IsTrue(db.Database.CreateExecutionStrategy().RetriesOnFailure);
        var service = new SshAuthenticationService(db, fixture.Settings, gate);
        var challenge = await service.ChallengeAsync(fixture.KeyId, default);
        var signature = await fixture.SignAsync(challenge.Message, challenge.Namespace);
        var session = await service.ExchangeAsync(challenge.ChallengeId, signature, default);
        Assert.IsNotNull(await service.ReadSessionAsync(session.AccessToken, default));
        Assert.AreEqual(1, await db.SshAuthenticationSessions.CountAsync());
        Assert.AreEqual(1, await db.AuditEvents.CountAsync(a => a.Action == "ssh-auth.succeeded"));
    }

    private sealed class TestRetryingStrategy(Microsoft.EntityFrameworkCore.Storage.ExecutionStrategyDependencies dependencies)
        : Microsoft.EntityFrameworkCore.Storage.ExecutionStrategy(dependencies, 1, TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => false;
    }

    private static async Task<bool> ExchangeOnceAsync(Fixture fixture, Guid challengeId, string signature)
    {
        await using var db = fixture.Context();
        using var gate = new ControllerGate();
        try
        {
            await new SshAuthenticationService(db, fixture.Settings, gate).ExchangeAsync(challengeId, signature, default);
            return true;
        }
        catch (DmsException) { return false; }
    }

    public sealed class SettingsMonitor : IOptionsMonitor<SshAuthenticationOptions>
    {
        public SshAuthenticationOptions Value { get; } = new() { Enabled = true, Audience = "https://dms.test/" };
        public SshAuthenticationOptions CurrentValue => Value;
        public SshAuthenticationOptions Get(string? name) => Value;
        public IDisposable? OnChange(Action<SshAuthenticationOptions, string?> listener) => null;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("dms-ssh-auth-test-");
        public SettingsMonitor Settings { get; } = new();
        public Guid KeyId { get; private set; }
        private string KeyPath => Path.Combine(_directory.FullName, "key");
        public SqliteContext Context(bool retrying = false) => new(new DbContextOptionsBuilder<SqliteContext>()
            .UseSqlite($"Data Source={Path.Combine(_directory.FullName, "test.db")};Pooling=False", sqlite =>
            {
                if (retrying) sqlite.ExecutionStrategy(dependencies => new TestRetryingStrategy(dependencies));
            }).Options);

        public static async Task<Fixture> CreateAsync()
        {
            var result = new Fixture();
            await RunAsync("-q", "-t", "ed25519", "-N", "", "-f", result.KeyPath);
            await using var db = result.Context();
            await db.Database.EnsureCreatedAsync();
            var user = new User { UserName = "fixture-user", DisplayName = "Fixture", SecurityStamp = "fixture-stamp" };
            var key = new PersonalSshKey { UserId = user.Id, Name = "Fixture", Slot = 1, VerifiedAt = DateTime.UtcNow,
                PublicKey = await File.ReadAllTextAsync(result.KeyPath + ".pub"), Fingerprint = "fixture" };
            db.Users.Add(user);
            db.PersonalSshKeys.Add(key);
            await db.SaveChangesAsync();
            result.KeyId = key.Id;
            return result;
        }

        public async Task<string> SignAsync(string message, string ns = SshAuthenticationService.SignatureNamespace)
        {
            var file = Path.Combine(_directory.FullName, Guid.NewGuid().ToString("N"));
            await File.WriteAllTextAsync(file, message, new UTF8Encoding(false));
            await RunAsync("-Y", "sign", "-n", ns, "-f", KeyPath, file);
            return await File.ReadAllTextAsync(file + ".sig");
        }

        private static async Task RunAsync(params string[] args)
        {
            var start = new ProcessStartInfo("/usr/bin/ssh-keygen") { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            await process.WaitForExitAsync();
            Assert.AreEqual(0, process.ExitCode, await process.StandardError.ReadToEndAsync());
        }
        public void Dispose() => _directory.Delete(true);
    }
}
