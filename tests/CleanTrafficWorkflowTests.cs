using System.Net;
using System.Text.Json;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows;
using Aiursoft.DMS.Workflows.Operations;

namespace Aiursoft.DMS.Tests;

[TestClass]
public class CleanTrafficWorkflowTests
{
    private static async Task<(OperationResult Result, List<WorkflowEvent> Traces, bool HasWarnings)> RunAsync<TInput>(
        MachineWorkflowDefinition<TInput, OperationResult> definition,
        TInput input,
        OperationHost host,
        LockboxContext? lockbox = null)
    {
        var traces = new List<WorkflowEvent>();
        var registry = new MachineWorkflowRegistry();
        var agent = new AgentEnvironment(Guid.NewGuid(), "1.0.0", 0, 0, Operations: host);
        var workflow = registry.Create(definition.Name, definition.Serialize(input), agent);
        var context = new MachineWorkflowContext(
            Guid.NewGuid(),
            null,
            entry =>
            {
                traces.Add(entry);
                return Task.CompletedTask;
            },
            agent,
            registry,
            lockbox ?? new LockboxContext(
                new LockboxId(Guid.Parse("11111111-2222-3333-4444-555555555555")),
                "user-cici",
                "Cici",
                "Confirmed abuse traffic",
                definition.Risk,
                new DateTime(2026, 12, 13, 4, 0, 0, DateTimeKind.Utc)));
        var result = definition.ReadResult(await context.RunAsync(workflow, CancellationToken.None));
        return (result, traces, context.HasWarnings);
    }

    private static string CreateInstalledRoot()
    {
        var dir = Directory.CreateTempSubdirectory("dms-ct-test-").FullName;
        Directory.CreateDirectory(Path.Combine(dir, "etc/ufw"));
        Directory.CreateDirectory(Path.Combine(dir, "etc/cron.daily"));
        File.WriteAllText(Path.Combine(dir, "etc/ufw/after.init"), "#!/bin/bash\n");
        File.WriteAllText(Path.Combine(dir, "etc/cron.daily/auto-blacklist-update"),
            "https://raw.githubusercontent.com/Anduin2017/ShameList-HackersIPs/refs/heads/master/list\n");
        return dir;
    }

    private sealed class FakeCleanTrafficMachine
    {
        public HashSet<string> V4 { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> V6 { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool Attached { get; set; } = true;
        public int EstablishedV6Sockets { get; set; }
        public List<NativeCommand> Commands { get; } = [];
        public Action<FakeCleanTrafficMachine>? OnRefresh { get; set; }
        public bool FailReadBackTest { get; set; }
        public bool LeaveEntryAfterFlush { get; set; }
        public bool SetsExist { get; set; } = true;
        public bool UfwActive { get; set; } = true;
        public bool FailUfwReload { get; set; }
        public string? JournalOutput { get; set; }
        public HashSet<string> InstalledPackages { get; } = new(["ufw", "ipset", "curl"], StringComparer.Ordinal);

        public OperationHost BuildHost(string root) => new(root, HandleCommand);

        private Task<NativeResult> HandleCommand(NativeCommand command, CancellationToken token)
        {
            Commands.Add(command);
            var args = command.Arguments;

            if (command.Executable == "ipset" && args.Count >= 2)
            {
                var action = args[0];
                var setName = args[1];
                var set = setName == CleanTrafficValidation.Ipv4SetName ? V4
                    : setName == CleanTrafficValidation.Ipv6SetName ? V6
                    : null;
                if (set == null || !SetsExist)
                    return Task.FromResult(new NativeResult(1, "", $"ipset v7.19: The set with the given name does not exist: {setName}"));

                if (action == "list" && args.Contains("-terse"))
                {
                    var family = setName == CleanTrafficValidation.Ipv4SetName ? "inet" : "inet6";
                    return Task.FromResult(new NativeResult(0,
                        $"Name: {setName}\nType: hash:net\nHeader: family {family} hashsize 1024 maxelem 65536\nNumber of entries: {set.Count}\n",
                        ""));
                }

                if (action == "list")
                {
                    var members = string.Join('\n', set.OrderBy(s => s, StringComparer.Ordinal));
                    return Task.FromResult(new NativeResult(0,
                        $"Name: {setName}\nType: hash:net\nNumber of entries: {set.Count}\nMembers:\n{members}\n",
                        ""));
                }

                if (action == "test" && args.Count >= 3)
                {
                    if (FailReadBackTest)
                        return Task.FromResult(new NativeResult(1, "", $"{args[2]} is NOT in set {setName}."));
                    var ip = IPAddress.Parse(args[2]);
                    var matched = set.Any(member =>
                        CleanTrafficValidation.TryParseCidrToken(member, out var parsed) &&
                        parsed != null &&
                        parsed.Contains(ip));
                    return Task.FromResult(matched
                        ? new NativeResult(0, $"{args[2]} is in set {setName}.\n", "")
                        : new NativeResult(1, "", $"{args[2]} is NOT in set {setName}.\n"));
                }

                if (action == "add" && args.Count >= 3)
                {
                    var added = set.Add(args[2]);
                    return Task.FromResult(added
                        ? new NativeResult(0, "", "")
                        : new NativeResult(1, "", "ipset v7.19: Element cannot be added to the set: it's already added"));
                }

                if (action == "del" && args.Count >= 3)
                {
                    var removed = set.Remove(args[2]);
                    return Task.FromResult(removed
                        ? new NativeResult(0, "", "")
                        : new NativeResult(1, "", "ipset v7.19: Element cannot be deleted from the set: it's not added"));
                }

                if (action == "flush")
                {
                    set.Clear();
                    if (LeaveEntryAfterFlush)
                        set.Add(setName == CleanTrafficValidation.Ipv4SetName ? "198.51.100.1" : "2001:db8::1");
                    return Task.FromResult(new NativeResult(0, "", ""));
                }
            }

            if (command.Executable is "iptables" or "ip6tables")
            {
                if (args.Contains("--list-rules"))
                {
                    var parent = args[^1];
                    var target = parent == "INPUT" ? "ufw-blocklist-input" : "ufw-blocklist-forward";
                    var setName = command.Executable == "iptables"
                        ? CleanTrafficValidation.Ipv4SetName
                        : CleanTrafficValidation.Ipv6SetName;
                    var line = Attached
                        ? $"-A {parent} -m conntrack --ctstate NEW -m set --match-set {setName} src -j {target}\n"
                        : "";
                    return Task.FromResult(new NativeResult(0, line, ""));
                }

                if (args.Contains("--list"))
                {
                    return Task.FromResult(new NativeResult(0,
                        $"Chain {args[1]} (1 references)\n pkts bytes target prot opt in out source destination\n 10 800 DROP all -- * * ::/0 ::/0\n",
                        ""));
                }

                Assert.Fail($"Unexpected mutating {command.Executable} call: {string.Join(' ', args)}");
            }

            if (command.Executable == "journalctl")
                return Task.FromResult(new NativeResult(0, JournalOutput ?? "[UFW BLOCKLIST FORWARD v6] SRC=2001:db8::1\n", ""));

            if (command.Executable == "ss")
            {
                var isKill = args.Contains("-K");
                var isV6 = args.Contains("-6");
                if (isKill && isV6)
                {
                    var killed = EstablishedV6Sockets;
                    EstablishedV6Sockets = 0;
                    return Task.FromResult(new NativeResult(0, killed > 0 ? $"ESTAB 0 0 [::]:443 [2001:db8::1]:54321\n" : "", ""));
                }

                var count = isV6 ? EstablishedV6Sockets : 0;
                var lines = Enumerable.Range(1, count).Select(i => $"ESTAB 0 0 [::]:443 [2001:db8::{i}]:5000{i}");
                return Task.FromResult(new NativeResult(0, string.Join('\n', lines), ""));
            }

            if (command.Executable == CleanTrafficValidation.UpdateScriptPath)
            {
                OnRefresh?.Invoke(this);
                return Task.FromResult(new NativeResult(0, "[  OK  ] Finished updating sets.\n", ""));
            }

            if (command.Executable == CleanTrafficValidation.AfterInitPath && args.SequenceEqual(["flush-all"]))
            {
                V4.Clear();
                V6.Clear();
                if (LeaveEntryAfterFlush)
                    V6.Add("2001:db8::1");
                return Task.FromResult(new NativeResult(0, "Flushing all blocklists and resetting counters...\n", ""));
            }

            if (command.Executable == CleanTrafficValidation.AfterInitPath && args.SequenceEqual(["stop"]))
            {
                V4.Clear();
                V6.Clear();
                SetsExist = false;
                Attached = false;
                return Task.FromResult(new NativeResult(0, "", ""));
            }

            if (command.Executable == "dpkg-query" && args.Count >= 3)
            {
                var pkg = args[^1];
                return Task.FromResult(InstalledPackages.Contains(pkg)
                    ? new NativeResult(0, "install ok installed", "")
                    : new NativeResult(1, "", $"dpkg-query: no packages found matching {pkg}"));
            }

            if (command.Executable == "apt-get")
            {
                if (args.Count > 0 && args[0] == "update")
                    return Task.FromResult(new NativeResult(0, "Hit:1 http://archive.ubuntu.com/ubuntu noble InRelease\n", ""));
                if (args.Count > 0 && args[0] == "install")
                {
                    foreach (var pkg in args.SkipWhile(a => a == "install" || a.StartsWith('-')))
                        InstalledPackages.Add(pkg);
                    return Task.FromResult(new NativeResult(0, "Setting up packages...\n", ""));
                }
            }

            if (command.Executable == "ufw")
            {
                if (args.SequenceEqual(["status"]))
                    return Task.FromResult(new NativeResult(0, UfwActive ? "Status: active\n" : "Status: inactive\n", ""));
                if (args.SequenceEqual(["reload"]))
                {
                    if (FailUfwReload)
                        return Task.FromResult(new NativeResult(1, "", "ERROR: problem running ufw-init"));
                    SetsExist = true;
                    Attached = true;
                    V4.Clear();
                    V6.Clear();
                    return Task.FromResult(new NativeResult(0, "Firewall reloaded\n", ""));
                }
                Assert.Fail($"Unexpected ufw command: ufw {string.Join(' ', args)}");
            }

            if (command.Executable == "run-parts")
                return Task.FromResult(new NativeResult(0, "/etc/cron.daily/auto-blacklist-update\n", ""));

            return Task.FromResult(new NativeResult(1, "", $"Unhandled fake command: {command.Executable} {string.Join(' ', args)}"));
        }
    }

    [TestMethod]
    public void InputValidationEnforcesCanonicalCidrsAndSelfLockoutGuardrails()
    {
        var v4Host = CleanTrafficValidation.ParseCidr("198.51.100.7", enforceBanGuardrails: true);
        Assert.AreEqual("198.51.100.7", v4Host.CanonicalEntry);
        Assert.AreEqual("198.51.100.7/32", v4Host.CanonicalCidr);
        Assert.AreEqual("v4", v4Host.Family);
        Assert.AreEqual(CleanTrafficValidation.Ipv4SetName, v4Host.SetName);

        var v6Net = CleanTrafficValidation.ParseCidr("240E:0946:6002:0200::/64", enforceBanGuardrails: true);
        Assert.AreEqual("240e:946:6002:200::/64", v6Net.CanonicalEntry);
        Assert.AreEqual("240e:946:6002:200::", v6Net.RepresentativeIp);
        Assert.AreEqual("v6", v6Net.Family);
        Assert.AreEqual(CleanTrafficValidation.Ipv6SetName, v6Net.SetName);

        // Host bits set rejected
        Assert.Throws<ArgumentException>(() => new CleanTrafficBanInput("198.51.100.5/24").Validate());
        Assert.Throws<ArgumentException>(() => new CleanTrafficBanInput("240e:946:6002:200::1/64").Validate());

        // Default routes and overly broad prefixes rejected
        Assert.Throws<ArgumentException>(() => new CleanTrafficBanInput("0.0.0.0/0").Validate());
        Assert.Throws<ArgumentException>(() => new CleanTrafficBanInput("::/0").Validate());
        Assert.Throws<ArgumentException>(() => new CleanTrafficBanInput("198.51.0.0/15").Validate());
        Assert.Throws<ArgumentException>(() => new CleanTrafficBanInput("2001:db8::/47").Validate());

        // Private / loopback / CGNAT / link-local / multicast rejected for ban
        foreach (var unsafeTarget in new[]
                 {
                     "10.0.0.1", "10.1.0.0/16", "172.16.0.0/16", "192.168.1.0/24",
                     "100.64.1.0/24", "127.0.0.1", "169.254.1.0/24", "224.0.0.0/24",
                     "::1", "::/128", "fc00::/64", "fd12:3456:789a::/48", "fe80::/64", "ff02::/64",
                     "::ffff:198.51.100.1", "fe80::1%eth0", "198.51.100"
                 })
        {
            Assert.Throws<ArgumentException>(() => new CleanTrafficBanInput(unsafeTarget).Validate(), unsafeTarget);
        }

        // Unban allows removing previously added wider/reserved canonical ranges, still rejects 0.0.0.0/0 and host bits
        new CleanTrafficUnbanInput("192.168.1.0/24").Validate();
        new CleanTrafficUnbanInput("2001:db8::/32").Validate();
        Assert.Throws<ArgumentException>(() => new CleanTrafficUnbanInput("0.0.0.0/0").Validate());
        Assert.Throws<ArgumentException>(() => new CleanTrafficUnbanInput("198.51.100.5/24").Validate());

        // Flush requires matching confirmation
        new CleanTrafficFlushInput("v6", "v6").Validate();
        new CleanTrafficFlushInput("all", "ALL").Validate();
        Assert.Throws<ArgumentException>(() => new CleanTrafficFlushInput("v6", "all").Validate());
        Assert.Throws<ArgumentException>(() => new CleanTrafficFlushInput("invalid", "invalid").Validate());

        // List validation
        Assert.Throws<ArgumentException>(() => new CleanTrafficListInput("v4", Contains: "2001:db8::1").Validate());
        Assert.Throws<ArgumentException>(() => new CleanTrafficListInput(Source: "bogus").Validate());
        Assert.Throws<ArgumentException>(() => new CleanTrafficListInput(Limit: 0).Validate());
        Assert.Throws<ArgumentException>(() => new CleanTrafficListInput(Limit: 2001).Validate());
    }

    [TestMethod]
    public async Task StatusReportsUninstalledCleanly()
    {
        var dir = Directory.CreateTempSubdirectory("dms-ct-empty-").FullName;
        try
        {
            var host = new OperationHost(dir);
            var (result, _, _) = await RunAsync(OperationsWorkflows.CleanTrafficStatus, new EmptyInput(), host);
            Assert.IsFalse(result.Complete);
            Assert.IsFalse(result.Facts!.Value.GetProperty("Installed").GetBoolean());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task BanListTestAndUnbanMaintainLedgerAndVerifyReadBack()
    {
        var dir = CreateInstalledRoot();
        try
        {
            var machine = new FakeCleanTrafficMachine { EstablishedV6Sockets = 3 };
            machine.V6.Add("2001:db8:aaaa::/64");
            var host = machine.BuildHost(dir);

            // Ban without --kill-existing warns about open established sockets (OperationWorkflow sets Complete=false when warnings exist)
            var (banResult, traces, hasWarnings) = await RunAsync(
                OperationsWorkflows.CleanTrafficBan,
                new CleanTrafficBanInput("240e:946:6002:200::/64", Incident: "88e98341", KillExisting: false),
                host);
            Assert.IsFalse(banResult.Complete);
            Assert.IsTrue(hasWarnings);
            Assert.IsFalse(banResult.Facts!.Value.GetProperty("AlreadyPresent").GetBoolean());
            Assert.IsTrue(banResult.Facts!.Value.GetProperty("VerifiedBlocked").GetBoolean());
            Assert.AreEqual(3, banResult.Facts!.Value.GetProperty("EstablishedConnections").GetProperty("Before").GetInt32());
            Assert.IsFalse(banResult.Facts!.Value.GetProperty("EstablishedConnections").GetProperty("KillExecuted").GetBoolean());
            Assert.IsTrue(traces.Any(t => t.Message.Contains("--kill-existing", StringComparison.Ordinal)));
            Assert.IsTrue(traces.Any(t => t.Message.Contains("ShameList", StringComparison.Ordinal)));

            // Idempotent re-ban with --kill-existing kills the 3 established sockets using bounded ss -K
            var (ban2Result, _, hasWarnings2) = await RunAsync(
                OperationsWorkflows.CleanTrafficBan,
                new CleanTrafficBanInput("240e:946:6002:200::/64", Incident: "88e98341", KillExisting: true),
                host);
            Assert.IsTrue(ban2Result.Complete);
            Assert.IsFalse(hasWarnings2);
            Assert.IsTrue(ban2Result.Facts!.Value.GetProperty("AlreadyPresent").GetBoolean());
            Assert.IsTrue(ban2Result.Facts!.Value.GetProperty("EstablishedConnections").GetProperty("KillExecuted").GetBoolean());
            Assert.AreEqual(0, ban2Result.Facts!.Value.GetProperty("EstablishedConnections").GetProperty("After").GetInt32());
            Assert.IsTrue(machine.Commands.Any(c =>
                c.Executable == "ss" &&
                c.Arguments.SequenceEqual(["-6", "-tnH", "-K", "state", "established", "dst", "240e:946:6002:200::/64"])));

            // List distinguishes manual vs upstream and supports --contains
            var (listAll, _, _) = await RunAsync(
                OperationsWorkflows.CleanTrafficList,
                new CleanTrafficListInput("v6", Contains: "240e:946:6002:200::b3", Source: "manual", Limit: 50),
                host);
            var entries = listAll.Facts!.Value.GetProperty("Entries");
            Assert.AreEqual(1, entries.GetArrayLength());
            Assert.AreEqual("240e:946:6002:200::/64", entries[0].GetProperty("Entry").GetString());
            Assert.AreEqual("manual", entries[0].GetProperty("Source").GetString());
            Assert.AreEqual("88e98341", entries[0].GetProperty("Incident").GetString());
            Assert.AreEqual("Cici", entries[0].GetProperty("AddedByName").GetString());

            var (listUpstream, _, _) = await RunAsync(
                OperationsWorkflows.CleanTrafficList,
                new CleanTrafficListInput("v6", Source: "upstream", Limit: 50),
                host);
            Assert.AreEqual(1, listUpstream.Facts!.Value.GetProperty("ReturnedCount").GetInt32());
            Assert.AreEqual("2001:db8:aaaa::/64", listUpstream.Facts!.Value.GetProperty("Entries")[0].GetProperty("Entry").GetString());

            // Test hits banned CIDR and returns matching ledger record
            var (testHit, _, _) = await RunAsync(
                OperationsWorkflows.CleanTrafficTest,
                new CleanTrafficTestInput("240e:946:6002:200::b3"),
                host);
            Assert.IsTrue(testHit.Facts!.Value.GetProperty("Blocked").GetBoolean());
            Assert.AreEqual(1, testHit.Facts!.Value.GetProperty("MatchingLedgerEntries").GetArrayLength());

            var (testMiss, _, _) = await RunAsync(
                OperationsWorkflows.CleanTrafficTest,
                new CleanTrafficTestInput("2001:db8:ffff::1"),
                host);
            Assert.IsFalse(testMiss.Facts!.Value.GetProperty("Blocked").GetBoolean());

            // Unban removes entry and verifies read-back
            var (unbanResult, _, unbanWarnings) = await RunAsync(
                OperationsWorkflows.CleanTrafficUnban,
                new CleanTrafficUnbanInput("240e:946:6002:200::/64"),
                host);
            Assert.IsTrue(unbanResult.Facts!.Value.GetProperty("WasPresent").GetBoolean());
            Assert.IsFalse(unbanResult.Facts!.Value.GetProperty("StillBlockedByOverlappingRule").GetBoolean());
            Assert.IsFalse(unbanWarnings);

            // Idempotent second unban reports WasPresent = false
            var (unbanAgain, _, _) = await RunAsync(
                OperationsWorkflows.CleanTrafficUnban,
                new CleanTrafficUnbanInput("240e:946:6002:200::/64"),
                host);
            Assert.IsFalse(unbanAgain.Facts!.Value.GetProperty("WasPresent").GetBoolean());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task BanFailsWhenHooksDetachedOrReadBackFails()
    {
        var dir = CreateInstalledRoot();
        try
        {
            var detached = new FakeCleanTrafficMachine { Attached = false };
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RunAsync(OperationsWorkflows.CleanTrafficBan, new CleanTrafficBanInput("198.51.100.0/24"), detached.BuildHost(dir)));

            var badReadback = new FakeCleanTrafficMachine { FailReadBackTest = true };
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RunAsync(OperationsWorkflows.CleanTrafficBan, new CleanTrafficBanInput("198.51.100.0/24"), badReadback.BuildHost(dir)));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task RefreshDetectsDroppedAndPromotedManualEntriesAndWarns()
    {
        var dir = CreateInstalledRoot();
        try
        {
            var machine = new FakeCleanTrafficMachine();
            var host = machine.BuildHost(dir);

            await RunAsync(OperationsWorkflows.CleanTrafficBan,
                new CleanTrafficBanInput("240e:946:6002:200::/64", Incident: "inc-dropped"), host);
            await RunAsync(OperationsWorkflows.CleanTrafficBan,
                new CleanTrafficBanInput("198.51.100.0/24", Incident: "inc-promoted"), host);

            // Simulate daily refresh swapping sets: v4 CIDR was merged into ShameList, v6 CIDR was not yet merged!
            machine.OnRefresh = m =>
            {
                m.V4.Clear();
                m.V4.Add("198.51.100.0/24");
                m.V4.Add("203.0.113.10");
                m.V6.Clear();
                m.V6.Add("2001:db8:cafe::/64");
            };

            var (refresh, _, hasWarnings) = await RunAsync(OperationsWorkflows.CleanTrafficRefresh, new EmptyInput(), host);
            Assert.IsFalse(refresh.Complete);
            Assert.IsTrue(hasWarnings);

            var dropped = refresh.Facts!.Value.GetProperty("DroppedManualEntries");
            var promoted = refresh.Facts!.Value.GetProperty("PromotedManualEntries");
            Assert.AreEqual(1, dropped.GetArrayLength());
            Assert.AreEqual("240e:946:6002:200::/64", dropped[0].GetProperty("Entry").GetString());
            Assert.AreEqual(1, promoted.GetArrayLength());
            Assert.AreEqual("198.51.100.0/24", promoted[0].GetProperty("Entry").GetString());

            // Verify ledger persisted states accurately
            var ledgerJson = await File.ReadAllTextAsync(Path.Combine(dir, "var/lib/aiursoft-dms-clean-traffic/entries.json"));
            using var doc = JsonDocument.Parse(ledgerJson);
            var states = doc.RootElement.GetProperty("Entries").EnumerateArray()
                .ToDictionary(e => e.GetProperty("Entry").GetString()!, e => e.GetProperty("State").GetString()!);
            Assert.AreEqual(CleanTrafficLedgerStates.DroppedByRefresh, states["240e:946:6002:200::/64"]);
            Assert.AreEqual(CleanTrafficLedgerStates.PromotedUpstream, states["198.51.100.0/24"]);

            // Subsequent refresh with no active manual entries completes cleanly without warnings
            var (cleanRefresh, _, cleanWarnings) = await RunAsync(OperationsWorkflows.CleanTrafficRefresh, new EmptyInput(), host);
            Assert.IsTrue(cleanRefresh.Complete);
            Assert.IsFalse(cleanWarnings);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task StatusDetectsDriftedManualEntryAfterExternalReset()
    {
        var dir = CreateInstalledRoot();
        try
        {
            var machine = new FakeCleanTrafficMachine();
            var host = machine.BuildHost(dir);

            await RunAsync(OperationsWorkflows.CleanTrafficBan,
                new CleanTrafficBanInput("240e:946:6002:200::/64", Incident: "88e98341"), host);

            // Clean status before drift completes without warnings
            var (cleanStatus, _, cleanStatusWarnings) = await RunAsync(OperationsWorkflows.CleanTrafficStatus, new EmptyInput(), host);
            Assert.IsTrue(cleanStatus.Complete);
            Assert.IsFalse(cleanStatusWarnings);

            // Simulate unattended reboot or cron clearing the ipset behind DMS's back
            machine.V6.Clear();

            var (status, _, hasWarnings) = await RunAsync(OperationsWorkflows.CleanTrafficStatus, new EmptyInput(), host);
            Assert.IsFalse(status.Complete);
            Assert.IsTrue(hasWarnings);
            var drifted = status.Facts!.Value.GetProperty("Ledger").GetProperty("DriftedManualEntries");
            Assert.AreEqual(1, drifted.GetArrayLength());
            Assert.AreEqual("240e:946:6002:200::/64", drifted[0].GetProperty("Entry").GetString());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task FlushUsesStandardCommandsVerifiesZeroAndUpdatesLedger()
    {
        var dir = CreateInstalledRoot();
        try
        {
            var machine = new FakeCleanTrafficMachine();
            var host = machine.BuildHost(dir);

            await RunAsync(OperationsWorkflows.CleanTrafficBan, new CleanTrafficBanInput("198.51.100.7"), host);
            await RunAsync(OperationsWorkflows.CleanTrafficBan, new CleanTrafficBanInput("240e:946:6002:200::/64"), host);

            // Flush v6 only
            var (flushV6, _, _) = await RunAsync(
                OperationsWorkflows.CleanTrafficFlush,
                new CleanTrafficFlushInput("v6", "v6"),
                host);
            Assert.IsTrue(flushV6.Complete);
            Assert.IsEmpty(machine.V6);
            Assert.HasCount(1, machine.V4);
            Assert.IsTrue(machine.Commands.Any(c => c.Executable == "ipset" && c.Arguments.SequenceEqual(["flush", CleanTrafficValidation.Ipv6SetName])));

            // Flush all uses /etc/ufw/after.init flush-all
            var (flushAll, _, _) = await RunAsync(
                OperationsWorkflows.CleanTrafficFlush,
                new CleanTrafficFlushInput("all", "all"),
                host);
            Assert.IsTrue(flushAll.Complete);
            Assert.IsEmpty(machine.V4);
            Assert.IsTrue(machine.Commands.Any(c => c.Executable == CleanTrafficValidation.AfterInitPath && c.Arguments.SequenceEqual(["flush-all"])));

            // Non-zero post-flush read-back fails verification
            machine.LeaveEntryAfterFlush = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RunAsync(OperationsWorkflows.CleanTrafficFlush, new CleanTrafficFlushInput("all", "all"), host));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public void BundledCleanTrafficScriptsMatchPinnedChecksums()
    {
        var (afterInit, updateScript) = CleanTrafficOperations.LoadVerifiedBundledScripts();
        Assert.AreEqual(CleanTrafficOperations.BundledAfterInitSha256, CleanTrafficOperations.ComputeSha256Hex(afterInit));
        Assert.AreEqual(CleanTrafficOperations.BundledUpdateScriptSha256, CleanTrafficOperations.ComputeSha256Hex(updateScript));
    }

    [TestMethod]
    public async Task InstallInstallsMissingPackagesDeploysVerifiedScriptsAndVerifiesReadBack()
    {
        var dir = Directory.CreateTempSubdirectory("dms-ct-install-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "etc/ufw"));
            var originalSample = "#!/bin/sh\n# stock ufw sample after.init\n";
            await File.WriteAllTextAsync(Path.Combine(dir, "etc/ufw/after.init"), originalSample);

            var machine = new FakeCleanTrafficMachine
            {
                SetsExist = false,
                Attached = false,
                OnRefresh = m =>
                {
                    m.V4.Add("198.51.100.10");
                    m.V6.Add("2001:db8::/64");
                }
            };
            machine.InstalledPackages.Remove("ipset");
            var host = machine.BuildHost(dir);

            var (result, _, hasWarnings) = await RunAsync(
                OperationsWorkflows.CleanTrafficInstall,
                new CleanTrafficInstallInput(),
                host);

            Assert.IsTrue(result.Complete);
            Assert.IsFalse(hasWarnings);
            var facts = result.Facts!.Value;
            Assert.AreEqual("installed", facts.GetProperty("Action").GetString());
            Assert.AreEqual(CleanTrafficOperations.BundledReleaseCommit, facts.GetProperty("BundledCommit").GetString());
            Assert.IsTrue(facts.GetProperty("OriginalAfterInitBackedUp").GetBoolean());
            Assert.AreEqual(1, facts.GetProperty("Ipv4Count").GetInt32());
            Assert.AreEqual(1, facts.GetProperty("Ipv6Count").GetInt32());
            Assert.IsTrue(facts.GetProperty("Verified").GetBoolean());

            Assert.IsTrue(File.Exists(Path.Combine(dir, "etc/ufw/after.init.orig")));
            Assert.AreEqual(originalSample, await File.ReadAllTextAsync(Path.Combine(dir, "etc/ufw/after.init.orig")));
            Assert.IsTrue(machine.Commands.Any(c => c.Executable == "apt-get" && c.Arguments.Contains("ipset")));
            Assert.IsTrue(machine.Commands.Any(c => c.Executable == "ufw" && c.Arguments.SequenceEqual(["reload"])));
            Assert.IsTrue(machine.Commands.Any(c => c.Executable == CleanTrafficValidation.UpdateScriptPath));

            if (OperatingSystem.IsLinux())
            {
                Assert.AreEqual(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute,
                    File.GetUnixFileMode(Path.Combine(dir, "etc/ufw/after.init")));
                Assert.AreEqual(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute,
                    File.GetUnixFileMode(Path.Combine(dir, "etc/cron.daily/auto-blacklist-update")));
            }

            var (status, _, _) = await RunAsync(OperationsWorkflows.CleanTrafficStatus, new EmptyInput(), host);
            Assert.IsTrue(status.Complete);
            Assert.IsTrue(status.Facts!.Value.GetProperty("ScriptsMatchBundledRelease").GetBoolean());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task InstallRejectsInactiveUfwWithoutEnablingOrModifyingHooks()
    {
        var dir = Directory.CreateTempSubdirectory("dms-ct-ufw-off-").FullName;
        try
        {
            var machine = new FakeCleanTrafficMachine { UfwActive = false, SetsExist = false, Attached = false };
            var host = machine.BuildHost(dir);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RunAsync(OperationsWorkflows.CleanTrafficInstall, new CleanTrafficInstallInput(), host));

            StringAssert.Contains(ex.Message, "UFW is not active");
            Assert.IsFalse(File.Exists(Path.Combine(dir, "etc/ufw/after.init")));
            Assert.IsFalse(machine.Commands.Any(c => c.Executable == "ufw" && c.Arguments.Contains("enable")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task InstallRollsBackPreviousHooksWhenUfwReloadFails()
    {
        var dir = CreateInstalledRoot();
        try
        {
            var previousAfterInit = "#!/bin/bash\n# ufw-blocklist previous version\n";
            var previousUpdate = "#!/bin/bash\n# ufw-blocklist previous update\n";
            await File.WriteAllTextAsync(Path.Combine(dir, "etc/ufw/after.init"), previousAfterInit);
            await File.WriteAllTextAsync(Path.Combine(dir, "etc/cron.daily/auto-blacklist-update"), previousUpdate);

            var machine = new FakeCleanTrafficMachine { FailUfwReload = true };
            var host = machine.BuildHost(dir);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RunAsync(OperationsWorkflows.CleanTrafficInstall, new CleanTrafficInstallInput(), host));

            Assert.AreEqual(previousAfterInit, await File.ReadAllTextAsync(Path.Combine(dir, "etc/ufw/after.init")));
            Assert.AreEqual(previousUpdate, await File.ReadAllTextAsync(Path.Combine(dir, "etc/cron.daily/auto-blacklist-update")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task InstallUpgradeSkipsAptAndWarnsOnClearedManualLedgerEntries()
    {
        var dir = CreateInstalledRoot();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "etc/ufw/after.init"), "#!/bin/bash\n# old ufw-blocklist\n");
            var machine = new FakeCleanTrafficMachine
            {
                OnRefresh = m =>
                {
                    m.V4.Add("198.51.100.99");
                }
            };
            var host = machine.BuildHost(dir);

            await RunAsync(OperationsWorkflows.CleanTrafficBan, new CleanTrafficBanInput("240e:946:6002:200::/64"), host);

            var (result, _, hasWarnings) = await RunAsync(
                OperationsWorkflows.CleanTrafficInstall,
                new CleanTrafficInstallInput(),
                host);

            Assert.IsFalse(result.Complete);
            Assert.IsTrue(hasWarnings);
            Assert.IsFalse(machine.Commands.Any(c => c.Executable == "apt-get"));
            var facts = result.Facts!.Value;
            Assert.AreEqual("upgraded", facts.GetProperty("Action").GetString());
            Assert.AreEqual(1, facts.GetProperty("DroppedManualEntries").GetArrayLength());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task UninstallValidatesConfirmStopsHooksRemovesFilesAndVerifiesClean()
    {
        Assert.Throws<ArgumentException>(() => new CleanTrafficUninstallInput("").Validate());
        Assert.Throws<ArgumentException>(() => new CleanTrafficUninstallInput("yes").Validate());

        var dir = CreateInstalledRoot();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "etc/ufw/after.init"), "#!/bin/bash\n# ufw-blocklist\n");
            await File.WriteAllTextAsync(Path.Combine(dir, "etc/cron.daily/auto-blacklist-update"), "#!/bin/bash\n# ufw-blocklist-ipsum\n");
            var machine = new FakeCleanTrafficMachine();
            var host = machine.BuildHost(dir);

            await RunAsync(OperationsWorkflows.CleanTrafficBan, new CleanTrafficBanInput("198.51.100.7"), host);

            var (result, _, hasWarnings) = await RunAsync(
                OperationsWorkflows.CleanTrafficUninstall,
                new CleanTrafficUninstallInput("uninstall"),
                host);

            Assert.IsTrue(result.Complete);
            Assert.IsFalse(hasWarnings);
            Assert.IsFalse(File.Exists(Path.Combine(dir, "etc/ufw/after.init")));
            Assert.IsFalse(File.Exists(Path.Combine(dir, "etc/cron.daily/auto-blacklist-update")));
            Assert.IsTrue(machine.Commands.Any(c => c.Executable == CleanTrafficValidation.AfterInitPath && c.Arguments.SequenceEqual(["stop"])));
            Assert.IsFalse(machine.Commands.Any(c => c.Executable == "apt-get"));

            var ledger = new CleanTrafficLedger(host).ReadReadOnly();
            Assert.IsTrue(ledger.Entries.All(e => e.State == CleanTrafficLedgerStates.Uninstalled));

            // Idempotent second uninstall call
            var (second, _, _) = await RunAsync(
                OperationsWorkflows.CleanTrafficUninstall,
                new CleanTrafficUninstallInput("uninstall"),
                host);
            Assert.IsTrue(second.Complete);
            Assert.AreEqual("already-uninstalled", second.Facts!.Value.GetProperty("Action").GetString());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task UninstallRefusesToDeleteUnrelatedAfterInitScript()
    {
        var dir = CreateInstalledRoot();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "etc/ufw/after.init"), "#!/bin/bash\n# custom firewall rules\n");
            var machine = new FakeCleanTrafficMachine();
            var host = machine.BuildHost(dir);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RunAsync(OperationsWorkflows.CleanTrafficUninstall, new CleanTrafficUninstallInput("uninstall"), host));

            StringAssert.Contains(ex.Message, "does not appear to be a Clean Traffic script");
            Assert.IsTrue(File.Exists(Path.Combine(dir, "etc/ufw/after.init")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task InstallAndUninstallRejectSymlinkTargets()
    {
        var dir = Directory.CreateTempSubdirectory("dms-ct-symlink-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "etc/ufw"));
            var target = Path.Combine(dir, "target.sh");
            await File.WriteAllTextAsync(target, "#!/bin/bash\n# ufw-blocklist\n");
            File.CreateSymbolicLink(Path.Combine(dir, "etc/ufw/after.init"), target);

            var machine = new FakeCleanTrafficMachine();
            var host = machine.BuildHost(dir);

            var installEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RunAsync(OperationsWorkflows.CleanTrafficInstall, new CleanTrafficInstallInput(), host));
            StringAssert.Contains(installEx.Message, "symbolic link");

            var uninstallEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RunAsync(OperationsWorkflows.CleanTrafficUninstall, new CleanTrafficUninstallInput("uninstall"), host));
            StringAssert.Contains(uninstallEx.Message, "symbolic link");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task StatusCompactsLargeJsonJournalLogsSoInlineFactsStayUnderLimit()
    {
        var dir = CreateInstalledRoot();
        try
        {
            var journalLines = Enumerable.Range(1, 100).Select(i =>
                JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["__CURSOR"] = $"s=d36068e8753e4f0895ad8581a44423c4;i={i:x6};b=6e0c78973f8c40638335e650d3b3a24a;m=af1ea57a813;t=66284e180b351;x=6e07ac74d2de97b1",
                    ["__REALTIME_TIMESTAMP"] = (1797172718000000L + i * 1_000_000L).ToString(),
                    ["_BOOT_ID"] = "6e0c78973f8c40638335e650d3b3a24a",
                    ["_MACHINE_ID"] = "87132c7290464e9497300c19704ce2e8",
                    ["_HOSTNAME"] = "apkg-us",
                    ["SYSLOG_IDENTIFIER"] = "kernel",
                    ["PRIORITY"] = "3",
                    ["MESSAGE"] = $"[UFW BLOCKLIST FORWARD] IN=enp1s0 OUT=br-1f78123cb8d5 SRC=198.51.100.{i % 250} DST=172.18.0.3 PROTO=TCP SPT={40000 + i} DPT=80 SYN"
                }));

            var machine = new FakeCleanTrafficMachine
            {
                JournalOutput = string.Join('\n', journalLines) + "\n"
            };
            machine.V4.Add("198.51.100.1");
            machine.V6.Add("2001:db8::/64");
            var host = machine.BuildHost(dir);

            var (status, _, _) = await RunAsync(OperationsWorkflows.CleanTrafficStatus, new EmptyInput(), host);

            Assert.IsTrue(status.Complete);
            Assert.IsNotNull(status.Facts, "Status inline Facts must stay under 8192 bytes even with 100 JSON journal hits.");
            var facts = status.Facts.Value;
            Assert.IsTrue(facts.GetProperty("Installed").GetBoolean());
            Assert.IsTrue(facts.GetProperty("Running").GetBoolean());
            Assert.AreEqual(100, facts.GetProperty("RecentLoggedBlockCount").GetInt32());
            var recent = facts.GetProperty("RecentLoggedBlocks");
            Assert.AreEqual(10, recent.GetArrayLength());
            var last = recent[9].GetString()!;
            StringAssert.Contains(last, "[UFW BLOCKLIST FORWARD]");
            StringAssert.Contains(last, "SPT=40100");
            Assert.IsFalse(last.Contains("__CURSOR", StringComparison.Ordinal));
            Assert.IsTrue(facts.TryGetProperty("ScriptsMatchBundledRelease", out _));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task InstallWithSkipInitialRefreshWarnsWhenReloadLeavesSetsEmpty()
    {
        var dir = CreateInstalledRoot();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "etc/ufw/after.init"), "#!/bin/bash\n# ufw-blocklist\n");
            var machine = new FakeCleanTrafficMachine();
            var host = machine.BuildHost(dir);

            var (result, traces, hasWarnings) = await RunAsync(
                OperationsWorkflows.CleanTrafficInstall,
                new CleanTrafficInstallInput(SkipInitialRefresh: true),
                host);

            Assert.IsTrue(hasWarnings);
            Assert.IsFalse(result.Complete);
            Assert.IsTrue(traces.Any(t => t.Message.Contains("--skip-initial-refresh", StringComparison.Ordinal)));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
