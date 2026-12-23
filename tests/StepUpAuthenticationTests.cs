using System.Diagnostics;
using Aiursoft.DMS.Authorization;
using Aiursoft.DMS.Configuration;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.MySql;
using Aiursoft.DMS.Services.Authentication;
using Aiursoft.DMS.Services.Dms;
using Aiursoft.DMS.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Options;

namespace Aiursoft.DMS.Tests;

[TestClass]
public sealed class StepUpAuthenticationTests
{
    private const string SkPublicKey =
        "sk-ssh-ed25519@openssh.com AAAAGnNrLXNzaC1lZDI1NTE5QG9wZW5zc2guY29tAAAAIMxxUhTnONrQn309c/sUQHe6a3U07wG7zXSlQ6yiH293AAAAE3NzaDphaXVyc29mdC1naXRsYWI=";

    [TestMethod]
    public void CounterValidationEnforcesMonotonicIncreaseAndAllowsZeroCounters()
    {
        // Software keys do not report counters.
        Assert.AreEqual((true, (long?)null), SshAuthenticationService.ValidateAndAdvanceCounter(null, null, enforceCounter: true));
        Assert.AreEqual((true, (long?)5), SshAuthenticationService.ValidateAndAdvanceCounter(5, null, enforceCounter: true));

        // Hardware keys that do not implement counters report 0 consistently.
        Assert.AreEqual((true, (long?)0), SshAuthenticationService.ValidateAndAdvanceCounter(null, 0, enforceCounter: true));
        Assert.AreEqual((true, (long?)0), SshAuthenticationService.ValidateAndAdvanceCounter(0, 0, enforceCounter: true));

        // First non-zero counter advances from null or 0, then must strictly increase.
        Assert.AreEqual((true, (long?)10), SshAuthenticationService.ValidateAndAdvanceCounter(null, 10, enforceCounter: true));
        Assert.AreEqual((true, (long?)10), SshAuthenticationService.ValidateAndAdvanceCounter(0, 10, enforceCounter: true));
        Assert.AreEqual((true, (long?)11), SshAuthenticationService.ValidateAndAdvanceCounter(10, 11, enforceCounter: true));

        // Replayed, rolled-back, or zeroed counter after non-zero is rejected when enforced.
        Assert.AreEqual((false, (long?)10), SshAuthenticationService.ValidateAndAdvanceCounter(10, 10, enforceCounter: true));
        Assert.AreEqual((false, (long?)10), SshAuthenticationService.ValidateAndAdvanceCounter(10, 9, enforceCounter: true));
        Assert.AreEqual((false, (long?)10), SshAuthenticationService.ValidateAndAdvanceCounter(10, 0, enforceCounter: true));

        // Disabling enforcement permits non-advancing counters without decreasing the stored high-water mark.
        Assert.AreEqual((true, (long?)10), SshAuthenticationService.ValidateAndAdvanceCounter(10, 9, enforceCounter: false));
        Assert.AreEqual((true, (long?)10), SshAuthenticationService.ValidateAndAdvanceCounter(10, 0, enforceCounter: false));
    }

    [TestMethod]
    public void PayloadHashChangesWhenAnyAuthoritativeContractFieldChanges()
    {
        var baseBox = new LockboxRequest
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            RequesterId = "user-1",
            Definition = MachineWorkflows.BoxDeploy.Name,
            Version = MachineWorkflows.BoxDeploy.Version,
            Risk = RiskLevel.High,
            TargetMachines = "[\"22222222-2222-2222-2222-222222222222\"]",
            Parameters = "{\"Workflow\":\"machine.box.deploy\",\"Input\":\"{}\"}"
        };
        var baseline = StepUpService.ComputePayloadHash(baseBox);
        Assert.AreEqual(64, baseline.Length);
        Assert.AreEqual(baseline, StepUpService.ComputePayloadHash(baseBox));

        Assert.AreNotEqual(baseline, StepUpService.ComputePayloadHash(Clone(baseBox, b => b.Id = Guid.NewGuid())));
        Assert.AreNotEqual(baseline, StepUpService.ComputePayloadHash(Clone(baseBox, b => b.Definition = MachineWorkflows.DockerExec.Name)));
        Assert.AreNotEqual(baseline, StepUpService.ComputePayloadHash(Clone(baseBox, b => b.Version = "9.9")));
        Assert.AreNotEqual(baseline, StepUpService.ComputePayloadHash(Clone(baseBox, b => b.Risk = RiskLevel.VeryHigh)));
        Assert.AreNotEqual(baseline, StepUpService.ComputePayloadHash(Clone(baseBox, b => b.RequesterId = "user-2")));
        Assert.AreNotEqual(baseline, StepUpService.ComputePayloadHash(Clone(baseBox, b => b.TargetMachines = "[]")));
        Assert.AreNotEqual(baseline, StepUpService.ComputePayloadHash(Clone(baseBox, b => b.Parameters = "{}")));

        static LockboxRequest Clone(LockboxRequest source, Action<LockboxRequest> mutate)
        {
            var copy = new LockboxRequest
            {
                Id = source.Id,
                RequesterId = source.RequesterId,
                Definition = source.Definition,
                Version = source.Version,
                Risk = source.Risk,
                TargetMachines = source.TargetMachines,
                Parameters = source.Parameters
            };
            mutate(copy);
            return copy;
        }
    }

    [TestMethod]
    public async Task SshStepUpEnforcesHardwareTouchUserVerificationCounterProgressionAndSingleConsumption()
    {
        await using var db = new SqliteContext(new DbContextOptionsBuilder<SqliteContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.MigrateAsync();

        var user = new User { Id = "approver-1", UserName = "approver", Email = "approver@example.test", DisplayName = "Approver" };
        var skParsed = SshPublicKey.Parse(SkPublicKey);
        var skKey = new PersonalSshKey
        {
            UserId = user.Id,
            Name = "YubiKey 5",
            PublicKey = skParsed.Key,
            Fingerprint = skParsed.Fingerprint,
            Slot = 1,
            VerifiedAt = DateTime.UtcNow
        };
        var lockbox = new LockboxRequest
        {
            RequesterId = "requester-1",
            Definition = MachineWorkflows.BoxDeploy.Name,
            Version = MachineWorkflows.BoxDeploy.Version,
            Risk = RiskLevel.High,
            TargetMachines = "[]",
            Parameters = "{}",
            Decision = DecisionState.Pending,
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        };
        db.Users.Add(user);
        db.PersonalSshKeys.Add(skKey);
        db.Lockboxes.Add(lockbox);
        await db.SaveChangesAsync();

        var stepUpOpts = new StaticMonitor<StepUpOptions>(new StepUpOptions
        {
            Enabled = true,
            Audience = "https://dms.test/",
            RequireHardwareTouch = true,
            RequireUserVerification = false,
            EnforceCounter = true
        });
        var sshOpts = new StaticMonitor<SshAuthenticationOptions>(new SshAuthenticationOptions
        {
            Enabled = true,
            Audience = "https://dms.test/"
        });
        using var gate = new ControllerGate();
        var access = CreateSeededAccess(db, user.Id, AppPermissionNames.CanApproveHighRiskWorkflow);

        var stub = new EvidenceStub();
        var service = new StepUpService(db, access, gate, stepUpOpts, sshOpts)
        {
            SshVerifier = (_, _, _, _, _, _) => Task.FromResult(stub.Next)
        };

        var challenge = await service.CreateSshChallengeAsync(user.Id, lockbox.Id, skKey.Id, null, default);
        Assert.AreEqual(StepUpService.SshSignatureNamespace, challenge.Namespace);
        StringAssert.Contains(challenge.Message, $"lockbox:{lockbox.Id:D}");
        StringAssert.Contains(challenge.Message, $"payload:{challenge.PayloadHash}");

        // 1. UP=false is rejected.
        stub.Next = new SshSigEvidence("sk-ssh-ed25519@openssh.com", UserPresent: false, UserVerified: false, Counter: 10);
        await Assert.ThrowsAsync<DmsException>(() =>
            service.VerifyProofOutsideGateAsync(user.Id, lockbox.Id, new StepUpProof(StepUpService.SshChannel, challenge.ChallengeId, "sig"), default));

        // 2. When RequireUserVerification=true, UV=false is rejected.
        stepUpOpts.CurrentValue.RequireUserVerification = true;
        stub.Next = new SshSigEvidence("sk-ssh-ed25519@openssh.com", UserPresent: true, UserVerified: false, Counter: 10);
        await Assert.ThrowsAsync<DmsException>(() =>
            service.VerifyProofOutsideGateAsync(user.Id, lockbox.Id, new StepUpProof(StepUpService.SshChannel, challenge.ChallengeId, "sig"), default));

        // 3. Valid UP=true & UV=true succeeds and advances LastCounter to 10 on consumption.
        stub.Next = new SshSigEvidence("sk-ssh-ed25519@openssh.com", UserPresent: true, UserVerified: true, Counter: 10);
        var verified = await service.VerifyProofOutsideGateAsync(user.Id, lockbox.Id, new StepUpProof(StepUpService.SshChannel, challenge.ChallengeId, "sig"), default);
        var evidence = await gate.RunAsync(() => service.ConsumeVerifiedProofInsideGateAsync(user.Id, lockbox, verified, default));
        Assert.AreEqual(10, evidence.Counter);
        Assert.AreEqual(10, (await db.PersonalSshKeys.AsNoTracking().SingleAsync(k => k.Id == skKey.Id)).LastCounter);

        // 4. Replaying the consumed challenge is rejected.
        await Assert.ThrowsAsync<DmsException>(() =>
            service.VerifyProofOutsideGateAsync(user.Id, lockbox.Id, new StepUpProof(StepUpService.SshChannel, challenge.ChallengeId, "sig"), default));

        // 5. Next challenge with non-advancing counter (10 <= 10) is rejected, while 11 succeeds.
        var challenge2 = await service.CreateSshChallengeAsync(user.Id, lockbox.Id, skKey.Id, null, default);
        stub.Next = new SshSigEvidence("sk-ssh-ed25519@openssh.com", UserPresent: true, UserVerified: true, Counter: 10);
        await Assert.ThrowsAsync<DmsException>(() =>
            service.VerifyProofOutsideGateAsync(user.Id, lockbox.Id, new StepUpProof(StepUpService.SshChannel, challenge2.ChallengeId, "sig"), default));

        stub.Next = new SshSigEvidence("sk-ssh-ed25519@openssh.com", UserPresent: true, UserVerified: true, Counter: 11);
        var verified2 = await service.VerifyProofOutsideGateAsync(user.Id, lockbox.Id, new StepUpProof(StepUpService.SshChannel, challenge2.ChallengeId, "sig"), default);
        await gate.RunAsync(() => service.ConsumeVerifiedProofInsideGateAsync(user.Id, lockbox, verified2, default));
        Assert.AreEqual(11, (await db.PersonalSshKeys.AsNoTracking().SingleAsync(k => k.Id == skKey.Id)).LastCounter);
    }

    [TestMethod]
    public async Task LoginNamespaceSignatureCannotSatisfyStepUpVerification()
    {
        var dir = Directory.CreateTempSubdirectory("dms-stepup-ns-");
        try
        {
            var keyPath = Path.Combine(dir.FullName, "key");
            await RunSshKeygenAsync("-q", "-t", "ed25519", "-N", "", "-f", keyPath);
            var publicKey = (await File.ReadAllTextAsync(keyPath + ".pub")).Trim();
            var messagePath = Path.Combine(dir.FullName, "msg");
            const string payload = "dms-stepup-v1\nchallenge:test";
            await File.WriteAllTextAsync(messagePath, payload);
            await RunSshKeygenAsync("-Y", "sign", "-n", SshAuthenticationService.SignatureNamespace, "-f", keyPath, messagePath);
            var loginSig = await File.ReadAllTextAsync(messagePath + ".sig");

            Assert.IsNull(await SshSigVerifier.VerifyAsync(publicKey, loginSig, payload, StepUpService.SshSignatureNamespace, true, default));
            Assert.IsNotNull(await SshSigVerifier.VerifyAsync(publicKey, loginSig, payload, SshAuthenticationService.SignatureNamespace, true, default));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task StepUpMigrationIsAdditiveOnSqliteAndMySqlWithNoPendingModelChanges()
    {
        await using var sqlite = new SqliteContext(new DbContextOptionsBuilder<SqliteContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await sqlite.Database.OpenConnectionAsync();
        await sqlite.Database.MigrateAsync();
        Assert.AreEqual(0, await sqlite.StepUpChallenges.CountAsync());
        Assert.IsFalse(sqlite.Database.HasPendingModelChanges());

        using var mysql = new MySqlContext(new DbContextOptionsBuilder<MySqlContext>()
            .UseMySql("Server=localhost;Database=dms_test;User=test;Password=unused",
                new MySqlServerVersion(new Version(8, 0, 36))).Options);
        Assert.IsFalse(mysql.Database.HasPendingModelChanges());
        var migrations = mysql.Database.GetMigrations().ToArray();
        var latest = Array.FindIndex(migrations, name => name.EndsWith("_AddStepUpAndSshCounter", StringComparison.Ordinal));
        Assert.IsTrue(latest > 0);
        var script = mysql.GetService<IMigrator>().GenerateScript(migrations[latest - 1], migrations[latest]);
        StringAssert.Contains(script, "CREATE TABLE `StepUpChallenges`");
        StringAssert.Contains(script, "ADD `LastCounter` bigint NULL");
        Assert.IsFalse(script.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase));
    }

    private static AccessService CreateSeededAccess(TemplateDbContext db, string userId, params string[] permissions)
    {
        var claims = new List<System.Security.Claims.Claim>
        {
            new(System.Security.Claims.ClaimTypes.NameIdentifier, userId),
            new(System.Security.Claims.ClaimTypes.Name, userId)
        };
        claims.AddRange(permissions.Select(p => new System.Security.Claims.Claim(AppPermissions.Type, p)));
        var principal = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(claims, "Test"));
        var access = new AccessService(db, null!, null!, new ReadAuditBuffer(), new EligibleApproversCache(), new HttpContextAccessor());
        access.SeedPrincipal(userId, principal);
        return access;
    }

    private static async Task RunSshKeygenAsync(params string[] args)
    {
        var start = new ProcessStartInfo("/usr/bin/ssh-keygen") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode, await process.StandardError.ReadToEndAsync());
    }

    private sealed class EvidenceStub
    {
        public SshSigEvidence? Next { get; set; }
    }

    private sealed class StaticMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
