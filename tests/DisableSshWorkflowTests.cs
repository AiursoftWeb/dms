using System.Text.Json;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows;
using Aiursoft.DMS.Workflows.Operations;

namespace Aiursoft.DMS.Tests;

[TestClass]
public class DisableSshWorkflowTests
{
    [TestMethod]
    public async Task ConcurrentDisablesSerializeAndAReplayLeavesTheNextLeaseAlone()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("SSH disable runs on Linux.");
        using var fixture = new Fixture();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await Task.WhenAll(fixture.RunAsync(first), fixture.RunAsync(second));
        Assert.AreEqual(2, fixture.MaskCount);

        var nextLease = Guid.NewGuid();
        fixture.SeedLease(nextLease);
        var replay = await fixture.RunAsync(first);
        Assert.IsTrue(replay.Facts!.Value.GetProperty("Replayed").GetBoolean());
        Assert.AreEqual(2, fixture.MaskCount);
        Assert.AreEqual(nextLease, fixture.State().GetProperty("Lease").GetProperty("Id").GetGuid());
    }

    [TestMethod]
    public async Task FailedCleanupKeepsAnUnhealthyLeaseForANewDisableToRecover()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("SSH disable runs on Linux.");
        using var fixture = new Fixture();
        var lease = Guid.NewGuid();
        fixture.SeedLease(lease);
        fixture.FailFirewall = true;
        var workflow = Guid.NewGuid();
        await Assert.ThrowsAsync<WorkflowNeedsVerificationException>(() => fixture.RunAsync(workflow));
        Assert.IsFalse(fixture.State().GetProperty("Healthy").GetBoolean());
        Assert.AreEqual(lease, fixture.State().GetProperty("Lease").GetProperty("Id").GetGuid());
        Assert.IsTrue(fixture.Events.Any(item => item.IsTrace &&
            item.Message.Contains("remove lease firewall rules", StringComparison.Ordinal)));

        fixture.FailFirewall = false;
        await Assert.ThrowsAsync<WorkflowNeedsVerificationException>(() => fixture.RunAsync(workflow));
        await fixture.RunAsync(Guid.NewGuid());
        Assert.IsTrue(fixture.State().GetProperty("Healthy").GetBoolean());
        Assert.AreEqual(JsonValueKind.Null, fixture.State().GetProperty("Lease").ValueKind);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task IncompleteClosureReportsListenersAndConnectionsSeparately(bool listener, bool connection)
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("SSH disable runs on Linux.");
        using var fixture = new Fixture
        {
            RemainingListener = listener ? "LISTEN 0 128 0.0.0.0:2222 0.0.0.0:* users:((\"sshd\",pid=101,fd=3))" : "",
            RemainingConnection = connection ? "0 0 192.0.2.10:22 192.0.2.11:42000 users:((\"sshd-session\",pid=102,fd=4))" : ""
        };
        var workflow = Guid.NewGuid();
        await Assert.ThrowsAsync<WorkflowNeedsVerificationException>(() => fixture.RunAsync(workflow));

        var outcome = fixture.Events.Single(item => item.WorkflowId == workflow && item.State == RunState.NeedsVerification);
        var result = JsonSerializer.Deserialize<OperationResult>(outcome.Result)!;
        Assert.IsFalse(result.Complete);
        Assert.IsFalse(fixture.State().GetProperty("Healthy").GetBoolean());
        StringAssert.Contains(result.Summary, "masked and stopped");
        var check = result.Facts!.Value.Deserialize<SshClosureCheck>()!;
        Assert.AreEqual(listener ? 1 : 0, check.ListenerCount);
        Assert.AreEqual(connection ? 1 : 0, check.EstablishedConnectionCount);
        if (listener) StringAssert.Contains(check.ListenerSamples.Single(), ":2222");
        if (connection) StringAssert.Contains(check.EstablishedConnectionSamples.Single(), "192.0.2.11:42000");
    }

    [TestMethod]
    public async Task TemporaryAccountGetsExactlyTheApprovedKeys()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("SSH leases run on Linux.");
        using var fixture = new Fixture();
        await fixture.RunAsync(Guid.NewGuid());
        var first = SshPublicKey.Parse("ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIHpyp+C8Ia2B6RVM1UCr5HG+EtGR2xz5OF05P9kPz84D");
        var second = SshPublicKey.Parse("ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIHpyp+C8Ia2B6RVM1UCr5HG+EtGR2xz5OF05P9kPz84E");
        var key1 = Guid.NewGuid();
        var key2 = Guid.NewGuid();
        var input = new SshOpenInput
        {
            Keys = [new SshApprovedKey(key1, first.Fingerprint), new SshApprovedKey(key2, second.Fingerprint)]
        };
        var authorization = new SshLeaseAuthorization(Guid.Empty, "requester", "")
        {
            Keys = [new SshAuthorizedKey(key1, first.Key), new SshAuthorizedKey(key2, second.Key)]
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.OpenAsync(Guid.NewGuid(), input, authorization with
        {
            Keys = [new SshAuthorizedKey(key1, first.Key), new SshAuthorizedKey(key2, first.Key)]
        }));

        var lease = Guid.NewGuid();
        await fixture.OpenAsync(lease, input, authorization);
        CollectionAssert.AreEqual(new[] { first.Key, second.Key }, fixture.AuthorizedKeys(lease));
        Assert.IsTrue(fixture.State().GetProperty("Healthy").GetBoolean());
    }

    [TestMethod]
    public async Task DelayedRecoveryCannotCloseANewerLease()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("SSH disable runs on Linux.");
        using var fixture = new Fixture();
        var next = Guid.NewGuid();
        fixture.SeedLease(next);
        var result = await fixture.RunAsync(Guid.NewGuid(), expiredLease: Guid.NewGuid());
        StringAssert.Contains(result.Summary, "no longer requires recovery");
        Assert.AreEqual(0, fixture.MaskCount);
        Assert.AreEqual(next, fixture.State().GetProperty("Lease").GetProperty("Id").GetGuid());
    }

    [TestMethod]
    public async Task BaselineRepairsAnUnleasedSshListenerWhileFiveMinuteCheckLeavesItAlone()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("SSH baseline runs on Linux.");
        using var fixture = new Fixture { SshListening = true };

        var periodic = await fixture.CheckAsync(new SshLeaseCheckInput { ReportStatus = true });
        Assert.IsNull(periodic.SshClosed);
        Assert.IsTrue(periodic.Observation?.OrdinaryOpen == true);
        Assert.IsTrue(periodic.Observation?.LeaseKnown == true);
        Assert.IsNull(periodic.Observation?.LeaseId);
        Assert.IsTrue(fixture.SshListening);

        var baseline = await fixture.CheckAsync(new SshLeaseCheckInput(CloseSshWhenNoLease: true));
        Assert.AreEqual(true, baseline.SshClosed);
        Assert.IsFalse(fixture.SshListening);
        Assert.AreEqual(1, fixture.MaskCount);

        var repeated = await fixture.CheckAsync(new SshLeaseCheckInput(CloseSshWhenNoLease: true));
        Assert.AreEqual(true, repeated.SshClosed);
        Assert.AreEqual(1, fixture.MaskCount);

        fixture.SshListening = true;
        await fixture.CheckAsync(new SshLeaseCheckInput(CloseSshWhenNoLease: true));
        Assert.IsFalse(fixture.SshListening);
        Assert.AreEqual(2, fixture.MaskCount);
    }

    [TestMethod]
    public async Task SshObservationDistinguishesLeaseListenerSocketActivationAndMissingListener()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("SSH observation runs on Linux.");
        using var fixture = new Fixture { SshListening = true, LeasePid = 123 };
        var lease = Guid.NewGuid();
        var expiry = DateTimeOffset.UtcNow.AddMinutes(60);
        fixture.SeedLease(lease, expiry);
        var report = new SshLeaseCheckInput { ReportStatus = true };

        var temporary = (await fixture.CheckAsync(report)).Observation!;
        Assert.AreEqual(false, temporary.OrdinaryOpen);
        Assert.AreEqual(lease, temporary.LeaseId);
        Assert.AreEqual(expiry, temporary.ExpiresAtUtc);

        fixture.SocketListening = true;
        var both = (await fixture.CheckAsync(report)).Observation!;
        Assert.AreEqual(true, both.OrdinaryOpen);
        Assert.AreEqual(lease, both.LeaseId);

        fixture.SshListening = false;
        var uncertain = (await fixture.CheckAsync(report)).Observation!;
        Assert.AreEqual(true, uncertain.OrdinaryOpen);
        Assert.IsFalse(uncertain.LeaseKnown);
        Assert.IsNull(uncertain.LeaseId);
        Assert.AreEqual(0, fixture.MaskCount);
    }

    [TestMethod]
    public async Task BaselinePreservesValidLeaseAndPeriodicCheckClosesExpiredLease()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("SSH baseline runs on Linux.");
        using var fixture = new Fixture { SshListening = true };
        var lease = Guid.NewGuid();
        fixture.SeedLease(lease, DateTimeOffset.UtcNow.AddHours(1));

        var result = await fixture.CheckAsync(new SshLeaseCheckInput(CloseSshWhenNoLease: true));
        Assert.AreEqual(false, result.SshClosed);
        Assert.AreEqual(lease, fixture.State().GetProperty("Lease").GetProperty("Id").GetGuid());
        Assert.IsTrue(fixture.SshListening);
        Assert.AreEqual(0, fixture.MaskCount);

        fixture.SeedLease(lease, DateTimeOffset.UtcNow.AddHours(-1));
        var periodic = await fixture.CheckAsync(new SshLeaseCheckInput());
        Assert.AreEqual(true, periodic.SshClosed);
        Assert.IsFalse(fixture.SshListening);
        Assert.AreEqual(JsonValueKind.Null, fixture.State().GetProperty("Lease").ValueKind);
    }

    [TestMethod]
    public async Task ScheduledApplicationSkipsUnconfiguredMachinesAndDefersUfwForAnActiveLease()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("SSH baseline runs on Linux.");
        using var fixture = new Fixture { SshListening = true };
        var settings = new SecurityBaselinePolicy("test", UfwEnabled: true);
        var unconfigured = await fixture.ApplyBaselineAsync(null);
        StringAssert.Contains(unconfigured.Summary, "skipped");
        Assert.IsFalse(unconfigured.Complete);
        Assert.IsTrue(fixture.Events.Any(item => item.IsTrace && item.Source == "warning" && item.Message == unconfigured.Summary));
        Assert.IsTrue(fixture.Events.Any(item => !item.IsTrace && item.Definition == "machine.security.apply-baseline" && item.State == RunState.Warning));
        Assert.AreEqual(0, fixture.MaskCount);

        var lease = Guid.NewGuid();
        fixture.SeedLease(lease, DateTimeOffset.UtcNow.AddHours(1));
        var active = await fixture.ApplyBaselineAsync(settings);
        Assert.IsFalse(active.Complete);
        Assert.IsTrue(active.Facts!.Value.GetProperty("UfwDeferred").GetBoolean());
        Assert.IsFalse(active.Facts!.Value.GetProperty("Ssh").GetProperty("SshClosed").GetBoolean());
        Assert.IsTrue(fixture.SshListening);
        Assert.AreEqual(0, fixture.MaskCount);
    }

    [TestMethod]
    public async Task PeriodicLeaseCheckReportsThatNoLeaseNeedsRecovery()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("SSH baseline runs on Linux.");
        using var fixture = new Fixture();
        var result = await fixture.ReconcileAsync();
        StringAssert.Contains(result.Summary, "No SSH lease needs recovery.");
        Assert.IsTrue(fixture.Events.Any(item => item.IsTrace && item.Message == result.Summary));
        Assert.AreEqual(0, fixture.MaskCount);
    }

    [TestMethod]
    public async Task UfwReturnsToItsPreviousStateWhenTheControllerBecomesUnreachable()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("SSH baseline runs on Linux.");
        using var fixture = new Fixture();
        var policy = new SecurityBaselinePolicy("test", UfwEnabled: true);
        var result = await fixture.ApplyBaselineAsync(policy);
        Assert.IsTrue(result.Complete);
        Assert.IsTrue(fixture.UfwActive);

        fixture.BlockPolicyReadAfterUfwChange = true;
        await Assert.ThrowsAsync<IOException>(() => fixture.ApplyBaselineAsync(policy with { UfwEnabled = false }));
        Assert.IsTrue(fixture.UfwActive);
        Assert.IsTrue(fixture.Events.Any(item => item.IsTrace &&
            item.Message.Contains("previous UFW state was restored", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task DisableStopsUserManagerBeforeSigkillAndUnmountsEphemeralFuseMounts()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("SSH disable runs on Linux.");
        using var fixture = new Fixture();
        var lease = Guid.NewGuid();
        var home = fixture.SeedLeaseWithAccount(lease);
        Directory.CreateDirectory(fixture.HostPath(home + "/.gvfs"));
        Directory.CreateDirectory(fixture.HostPath(home + "/.cache/doc"));
        fixture.SetMountInfo(
            $"226 247 0:69 / {home}/.gvfs rw,nosuid,nodev,relatime shared:712 - fuse.gvfsd-fuse gvfsd-fuse rw,user_id=2400,group_id=2400\n" +
            $"227 247 0:70 / {home}/.cache/doc rw,nosuid,nodev,relatime shared:713 - fuse.portal portal rw,user_id=2400,group_id=2400\n");

        await fixture.RunAsync(Guid.NewGuid());

        Assert.IsTrue(fixture.State().GetProperty("Healthy").GetBoolean());
        Assert.AreEqual(JsonValueKind.Null, fixture.State().GetProperty("Lease").ValueKind);
        Assert.IsFalse(Directory.Exists(fixture.HostPath(home)));

        var stopManagerIndex = fixture.RecordedCommands.FindIndex(cmd =>
            cmd == "systemctl stop user@2400.service user-runtime-dir@2400.service");
        var pkillIndex = fixture.RecordedCommands.FindIndex(cmd => cmd == "pkill --signal KILL --uid 2400");
        Assert.IsGreaterThanOrEqualTo(0, stopManagerIndex, "Expected user manager stop before SIGKILL.");
        Assert.IsGreaterThan(stopManagerIndex, pkillIndex, "Expected user manager stop to run before SIGKILL.");

        CollectionAssert.AreEqual(
            new[] { $"umount -- {home}/.cache/doc", $"umount -- {home}/.gvfs" },
            fixture.RecordedCommands.Where(cmd => cmd.StartsWith("umount ", StringComparison.Ordinal)).ToArray());
    }

    [TestMethod]
    public async Task DisableFallsBackToLazyUnmountWhenEphemeralFuseMountIsBusy()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("SSH disable runs on Linux.");
        using var fixture = new Fixture { FailStandardUmount = true };
        var lease = Guid.NewGuid();
        var home = fixture.SeedLeaseWithAccount(lease);
        Directory.CreateDirectory(fixture.HostPath(home + "/.gvfs"));
        fixture.SetMountInfo(
            $"226 247 0:69 / {home}/.gvfs rw,nosuid,nodev,relatime shared:712 - fuse.gvfsd-fuse gvfsd-fuse rw,user_id=2400,group_id=2400\n");

        await fixture.RunAsync(Guid.NewGuid());

        Assert.IsTrue(fixture.State().GetProperty("Healthy").GetBoolean());
        Assert.IsFalse(Directory.Exists(fixture.HostPath(home)));
        CollectionAssert.AreEqual(
            new[] { $"umount -- {home}/.gvfs", $"umount -l -- {home}/.gvfs" },
            fixture.RecordedCommands.Where(cmd => cmd.StartsWith("umount ", StringComparison.Ordinal)).ToArray());
    }

    [TestMethod]
    public async Task DisableRefusesUnexpectedMountsOrSymlinkedMountParentsWithoutUnmounting()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("SSH disable runs on Linux.");

        // 1. Unexpected filesystem type inside the lease home (even alongside an ephemeral FUSE mount).
        using (var fixture = new Fixture())
        {
            var lease = Guid.NewGuid();
            var home = fixture.SeedLeaseWithAccount(lease);
            Directory.CreateDirectory(fixture.HostPath(home + "/.gvfs"));
            Directory.CreateDirectory(fixture.HostPath(home + "/data"));
            fixture.SetMountInfo(
                $"226 247 0:69 / {home}/.gvfs rw,nosuid,nodev shared:712 - fuse.gvfsd-fuse gvfsd-fuse rw\n" +
                $"228 247 259:5 /var {home}/data rw,noatime master:1 - ext4 /dev/nvme0n1p1 rw\n");

            await Assert.ThrowsAsync<WorkflowNeedsVerificationException>(() => fixture.RunAsync(Guid.NewGuid()));
            Assert.IsFalse(fixture.RecordedCommands.Any(cmd => cmd.StartsWith("umount ", StringComparison.Ordinal)));
            Assert.IsTrue(Directory.Exists(fixture.HostPath(home)));
        }

        // 2. Mount directly on the lease home root itself (even with an ephemeral FUSE type).
        using (var fixture = new Fixture())
        {
            var lease = Guid.NewGuid();
            var home = fixture.SeedLeaseWithAccount(lease);
            fixture.SetMountInfo($"229 247 0:70 / {home} rw shared:714 - fuse.portal portal rw\n");

            await Assert.ThrowsAsync<WorkflowNeedsVerificationException>(() => fixture.RunAsync(Guid.NewGuid()));
            Assert.IsFalse(fixture.RecordedCommands.Any(cmd => cmd.StartsWith("umount ", StringComparison.Ordinal)));
            Assert.IsTrue(Directory.Exists(fixture.HostPath(home)));
        }

        // 3. Intermediate directory between lease home and mount point is a symlink.
        using (var fixture = new Fixture())
        {
            var lease = Guid.NewGuid();
            var home = fixture.SeedLeaseWithAccount(lease);
            var outside = fixture.HostPath("/tmp-outside-target");
            Directory.CreateDirectory(outside);
            Directory.CreateSymbolicLink(fixture.HostPath(home + "/.cache"), outside);
            fixture.SetMountInfo($"230 247 0:70 / {home}/.cache/doc rw shared:715 - fuse.portal portal rw\n");

            await Assert.ThrowsAsync<WorkflowNeedsVerificationException>(() => fixture.RunAsync(Guid.NewGuid()));
            Assert.IsFalse(fixture.RecordedCommands.Any(cmd => cmd.StartsWith("umount ", StringComparison.Ordinal)));
            Assert.IsTrue(Directory.Exists(fixture.HostPath(home)));
        }
    }

    [TestMethod]
    public async Task DisableFailsIfMountStillRemainsAfterUnmount()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("SSH disable runs on Linux.");
        using var fixture = new Fixture { KeepMountAfterUnmount = true };
        var lease = Guid.NewGuid();
        var home = fixture.SeedLeaseWithAccount(lease);
        Directory.CreateDirectory(fixture.HostPath(home + "/.gvfs"));
        fixture.SetMountInfo(
            $"226 247 0:69 / {home}/.gvfs rw,nosuid,nodev shared:712 - fuse.gvfsd-fuse gvfsd-fuse rw\n");

        await Assert.ThrowsAsync<WorkflowNeedsVerificationException>(() => fixture.RunAsync(Guid.NewGuid()));
        Assert.IsTrue(Directory.Exists(fixture.HostPath(home)));
        Assert.IsFalse(fixture.RecordedCommands.Any(cmd => cmd.StartsWith("userdel ", StringComparison.Ordinal)));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("dms-ssh-test-");
        private readonly MachineWorkflowRegistry _registry = new();
        private int _inMask;
        public int MaskCount { get; private set; }
        public bool SshListening { get; set; }
        public bool SocketListening { get; set; }
        public int? LeasePid { get; set; }
        public bool UfwActive { get; private set; }
        public bool BlockPolicyReadAfterUfwChange { get; set; }
        private bool _policyBlocked;
        public bool FailFirewall { get; set; }
        public bool FailStandardUmount { get; set; }
        public bool KeepMountAfterUnmount { get; set; }
        public List<string> RecordedCommands { get; } = [];
        public string RemainingListener { get; init; } = "";
        public string RemainingConnection { get; init; } = "";
        public System.Collections.Concurrent.ConcurrentQueue<WorkflowEvent> Events { get; } = new();
        private string StatePath => Path.Combine(_root.FullName, "var/lib/aiursoft-dms-ssh/state.json");
        private string MountInfoPath => Path.Combine(_root.FullName, "proc/self/mountinfo");
        private string PasswdPath => Path.Combine(_root.FullName, "etc/passwd");

        public string HostPath(string path) => Path.Combine(_root.FullName, path.TrimStart('/'));

        public void SetMountInfo(string content) => File.WriteAllText(MountInfoPath, content);

        public string SeedLeaseWithAccount(Guid id, DateTimeOffset? expires = null)
        {
            SeedLease(id, expires);
            var user = "dms-tmp-user-" + id.ToString("N")[..16];
            var home = "/home/" + user;
            Directory.CreateDirectory(HostPath(home));
            File.WriteAllText(PasswdPath, $"{user}:x:2400:2400::{home}:/bin/bash\n");
            return home;
        }

        public Fixture()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(Path.GetDirectoryName(StatePath)!,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.CreateDirectory(Path.Combine(_root.FullName, "etc"));
            File.WriteAllText(Path.Combine(_root.FullName, "etc/passwd"), "");
            Directory.CreateDirectory(Path.Combine(_root.FullName, "proc/self"));
            File.WriteAllText(Path.Combine(_root.FullName, "proc/self/mountinfo"), "");
        }

        public void SeedLease(Guid id, DateTimeOffset? expires = null) => File.WriteAllText(StatePath, JsonSerializer.Serialize(new
        {
            Healthy = true,
            Lease = new { Id = id, Uid = 2400, Port = 22, Ipv4Rule = true, Ipv6Rule = false, ExpiresAtUtc = expires }
        }));

        public async Task<SshLeaseCheckResult> CheckAsync(SshLeaseCheckInput input)
        {
            var definition = OperationsWorkflows.SshCheckLease;
            return definition.ReadResult(await InvokeAsync(definition.Name, definition.Serialize(input)));
        }

        public async Task<OperationResult> ApplyBaselineAsync(SecurityBaselinePolicy? policy) =>
            JsonSerializer.Deserialize<OperationResult>(await InvokeAsync("machine.security.apply-baseline", "{}", policy))!;

        public async Task<OperationResult> ReconcileAsync() =>
            JsonSerializer.Deserialize<OperationResult>(await InvokeAsync("machine.ssh.reconcile-lease", "{}"))!;

        private async Task<string> InvokeAsync(string name, string input, SecurityBaselinePolicy? policy = null)
        {
            var host = new OperationHost(_root.FullName, NativeAsync);
            var agent = new AgentEnvironment(Guid.NewGuid(), "test", 0, 0, Operations: host,
                GetSecurityBaselinePolicy: _ => _policyBlocked
                    ? Task.FromException<SecurityBaselinePolicy?>(new IOException("Controller unavailable."))
                    : Task.FromResult(policy));
            var context = new MachineWorkflowContext(Guid.NewGuid(), null, item =>
            {
                Events.Enqueue(item);
                return Task.CompletedTask;
            }, agent, _registry);
            return await context.RunAsync(_registry.Create(name, input, agent), CancellationToken.None);
        }

        public JsonElement State() => JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(StatePath));

        public async Task<OperationResult> RunAsync(Guid workflowId, Guid? expiredLease = null)
        {
            var host = new OperationHost(_root.FullName, NativeAsync);
            var agent = new AgentEnvironment(Guid.NewGuid(), "test", 0, 0, Operations: host);
            var context = new MachineWorkflowContext(workflowId, null, item =>
            {
                Events.Enqueue(item);
                return Task.CompletedTask;
            }, agent, _registry);
            if (expiredLease is { } expected)
            {
                var recovery = OperationsWorkflows.SshRecover;
                return recovery.ReadResult(await context.RunAsync(_registry.Create(recovery.Name,
                    recovery.Serialize(new SshRecoveryInput(expected)), agent), CancellationToken.None));
            }
            var disable = OperationsWorkflows.SshDisable;
            return disable.ReadResult(await context.RunAsync(_registry.Create(disable.Name, "{}", agent), CancellationToken.None));
        }

        public string[] AuthorizedKeys(Guid lease) =>
            File.ReadAllLines(Path.Combine(_root.FullName, "etc", "ssh", $"dms-ssh-{lease:N}.pub"));

        public async Task OpenAsync(Guid id, SshOpenInput input, SshLeaseAuthorization authorization)
        {
            var bootFile = Path.Combine(_root.FullName, "proc/sys/kernel/random/boot_id");
            Directory.CreateDirectory(Path.GetDirectoryName(bootFile)!);
            await File.WriteAllTextAsync(bootFile, Guid.NewGuid().ToString());
            Directory.CreateDirectory(Path.Combine(_root.FullName, "etc", "ssh"));
            var agent = new AgentEnvironment(Guid.NewGuid(), "test", 0, 0,
                AuthorizeSshLease: (_, _) => Task.FromResult(authorization), Operations: new OperationHost(_root.FullName, NativeAsync));
            var context = new MachineWorkflowContext(id, null, _ => Task.CompletedTask);
            await context.RunAsync(new OpenTemporarySshWorkflow(input, agent), CancellationToken.None);
        }

        private async Task<NativeResult> NativeAsync(NativeCommand command, CancellationToken token)
        {
            RecordedCommands.Add($"{command.Executable} {string.Join(' ', command.Arguments)}");
            switch (command.Executable)
            {
                case "id":
                    return new NativeResult(0, "0", "");
                case "systemctl" when command.Arguments[0] == "mask":
                    Assert.AreEqual(1, Interlocked.Increment(ref _inMask));
                    await Task.Delay(240, token);
                    MaskCount++;
                    SshListening = false;
                    Interlocked.Decrement(ref _inMask);
                    return new NativeResult(0, "", "");
                case "systemctl" when command.Arguments.Contains("--property=ActiveState,MainPID"):
                    return new NativeResult(0, LeasePid is { } pid ? $"ActiveState=active\nMainPID={pid}\n" : "ActiveState=inactive\nMainPID=0\n", "");
                case "systemctl" when command.Arguments.Contains("--property=ActiveState,SubState"):
                    return new NativeResult(0, SocketListening ? "ActiveState=active\nSubState=listening\n" : "ActiveState=inactive\nSubState=dead\n", "");
                case "systemctl":
                    return new NativeResult(0, SshListening
                        ? "LoadState=loaded\nActiveState=active\n"
                        : "LoadState=masked\nActiveState=inactive\n", "");
                case "ss" when command.Arguments[0] == "-Hltnp":
                    return new NativeResult(0, SshListening ? "LISTEN users:((\"sshd\",pid=123,fd=3))" : RemainingListener, "");
                case "ss":
                    return new NativeResult(0, RemainingConnection, "");
                case "systemd-run":
                    SshListening = true;
                    return new NativeResult(0, "", "");
                case "getent":
                case "useradd":
                case "loginctl":
                    return new NativeResult(0, "", "");
                case "userdel":
                {
                    var user = command.Arguments[^1];
                    var remaining = File.ReadAllLines(PasswdPath)
                        .Where(line => !line.StartsWith(user + ":", StringComparison.Ordinal));
                    File.WriteAllLines(PasswdPath, remaining);
                    return new NativeResult(0, "", "");
                }
                case "umount":
                {
                    var isLazy = command.Arguments.Contains("-l");
                    if (!isLazy && FailStandardUmount)
                        return new NativeResult(32, "", "umount: target is busy.");
                    var target = command.Arguments[^1];
                    if (!KeepMountAfterUnmount)
                    {
                        var remaining = File.ReadAllLines(MountInfoPath)
                            .Where(line => !(line.Split(' ') is [_, _, _, _, var path, ..] && path == target));
                        File.WriteAllLines(MountInfoPath, remaining);
                    }
                    return new NativeResult(0, "", "");
                }
                case "pkill":
                    return new NativeResult(1, "", "");
                case "dpkg-query" when command.Arguments[^1] == "ufw":
                    return new NativeResult(0, "install ok installed", "");
                case "ufw" when command.Arguments[0] == "status":
                    return new NativeResult(0, UfwActive ? "Status: active" : "Status: inactive", "");
                case "ufw" when command.Arguments[0] == "--dry-run":
                    return new NativeResult(0, "", "");
                case "ufw" when command.Arguments[0] == "--force":
                    UfwActive = command.Arguments[1] == "enable";
                    _policyBlocked = BlockPolicyReadAfterUfwChange;
                    return new NativeResult(0, "", "");
                case "iptables":
                    return FailFirewall ? new NativeResult(2, "", "Fixture firewall error.") : new NativeResult(0, "", "");
                default:
                    throw new InvalidOperationException($"Unexpected command {command.Executable}.");
            }
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
