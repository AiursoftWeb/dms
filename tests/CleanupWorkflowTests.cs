using System.Collections.Concurrent;
using System.Text.Json;
using Aiursoft.DMS.Client;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows;
using Aiursoft.DMS.Workflows.Operations;

namespace Aiursoft.DMS.Tests;

[TestClass]
public class CleanupWorkflowTests
{
    private static async Task<(OperationResult Result, WorkflowEvent[] Events)> RunAsync<TInput>(
        MachineWorkflowDefinition<TInput, OperationResult> definition,
        TInput input,
        OperationHost host)
    {
        var registry = new MachineWorkflowRegistry();
        var agent = new AgentEnvironment(Guid.NewGuid(), "1.0.0", 0, 0, Operations: host);
        var workflow = registry.Create(definition.Name, definition.Serialize(input), agent);
        var events = new ConcurrentQueue<WorkflowEvent>();
        var context = new MachineWorkflowContext(Guid.NewGuid(), null, e =>
        {
            events.Enqueue(e);
            return Task.CompletedTask;
        }, agent, registry);
        var raw = await context.RunAsync(workflow, CancellationToken.None);
        return (definition.ReadResult(raw), events.ToArray());
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("24h")]
    [DataRow("1h30m")]
    [DataRow("500ms")]
    [DataRow("2026-12-01")]
    [DataRow("2026-12-01T00:00:00Z")]
    [DataRow("2026-12-01T08:00:00+08:00")]
    public void DockerImagePruneAcceptsValidUntilValues(string? until)
    {
        var json = OperationsWorkflows.DockerImagePrune.Serialize(new DockerImagePruneInput(All: false, Until: until));
        var parsed = OperationsWorkflows.DockerImagePrune.ReadInput(json);
        Assert.AreEqual(until, parsed.Until);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("0h")]
    [DataRow("0h0m0s")]
    [DataRow("7d")]
    [DataRow("--all")]
    [DataRow("24h; rm -rf /")]
    [DataRow("24h\n--volumes")]
    [DataRow("2026-99-99")]
    [DataRow("2026-12-01T25:00:00Z")]
    public void DockerImagePruneRejectsUnsafeOrInvalidUntilValues(string badUntil)
    {
        Assert.Throws<ArgumentException>(() =>
            OperationsWorkflows.DockerImagePrune.Serialize(new DockerImagePruneInput(Until: badUntil)));
    }

    [TestMethod]
    public void DockerImagePruneRejectsUnknownFields()
    {
        Assert.Throws<JsonException>(() =>
            OperationsWorkflows.DockerImagePrune.ReadInput("{\"All\":false,\"Volumes\":true}"));
    }

    [TestMethod]
    public async Task DockerImagePruneRemovesDanglingImagesByDefaultAndReportsReclaimedSpace()
    {
        Assert.AreEqual(RiskLevel.Medium, OperationsWorkflows.DockerImagePrune.Risk);

        List<NativeCommand> commands = [];
        var dfCalls = 0;
        var host = new OperationHost(native: (cmd, _) =>
        {
            commands.Add(cmd);
            if (cmd.Arguments.Contains("df"))
            {
                dfCalls++;
                var imagesLine = dfCalls == 1
                    ? "{\"Active\":\"18\",\"Reclaimable\":\"10.51GB (60%)\",\"Size\":\"17.44GB\",\"TotalCount\":\"89\",\"Type\":\"Images\"}\n"
                    : "{\"Active\":\"18\",\"Reclaimable\":\"0B (0%)\",\"Size\":\"6.93GB\",\"TotalCount\":\"29\",\"Type\":\"Images\"}\n";
                return Task.FromResult(new NativeResult(0,
                    imagesLine + "{\"Active\":\"18\",\"Reclaimable\":\"0B\",\"Size\":\"50MB\",\"TotalCount\":\"18\",\"Type\":\"Containers\"}\n",
                    ""));
            }

            return Task.FromResult(new NativeResult(0,
                "Deleted Images:\ndeleted: sha256:aaa111\ndeleted: sha256:bbb222\n\nTotal reclaimed space: 10.51GB\n",
                ""));
        });

        var (result, events) = await RunAsync(OperationsWorkflows.DockerImagePrune, new DockerImagePruneInput(), host);

        Assert.IsTrue(result.Complete);
        Assert.AreEqual("Docker image prune completed; reclaimed 10.51GB.", result.Summary);
        Assert.HasCount(3, commands);
        CollectionAssert.AreEqual(
            new[] { "--host", "unix:///var/run/docker.sock", "system", "df", "--format", "{{json .}}" },
            commands[0].Arguments.ToArray());
        CollectionAssert.AreEqual(
            new[] { "--host", "unix:///var/run/docker.sock", "image", "prune", "--force" },
            commands[1].Arguments.ToArray());
        Assert.AreEqual(300, commands[1].TimeoutSeconds);
        CollectionAssert.AreEqual(
            new[] { "--host", "unix:///var/run/docker.sock", "system", "df", "--format", "{{json .}}" },
            commands[2].Arguments.ToArray());

        var facts = result.Facts!.Value;
        Assert.IsFalse(facts.GetProperty("All").GetBoolean());
        Assert.AreEqual(2, facts.GetProperty("DeletedCount").GetInt32());
        Assert.AreEqual(0, facts.GetProperty("UntaggedCount").GetInt32());
        Assert.AreEqual("10.51GB", facts.GetProperty("ReclaimedSpace").GetString());
        Assert.AreEqual("17.44GB", facts.GetProperty("ImagesBefore").GetProperty("Size").GetString());
        Assert.AreEqual("6.93GB", facts.GetProperty("ImagesAfter").GetProperty("Size").GetString());
        Assert.IsTrue(events.Any(e => e.IsTrace && e.Source == "stdout" && e.Message.Contains("sha256:aaa111", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task DockerImagePrunePassesAllAndUntilFilterWhenApproved()
    {
        List<NativeCommand> commands = [];
        var host = new OperationHost(native: (cmd, _) =>
        {
            commands.Add(cmd);
            if (cmd.Arguments.Contains("df"))
                return Task.FromResult(new NativeResult(0, "", ""));
            return Task.FromResult(new NativeResult(0,
                "Deleted Images:\nuntagged: example/app:old\ndeleted: sha256:ccc333\n\nTotal reclaimed space: 512MB\n",
                ""));
        });

        var (result, _) = await RunAsync(
            OperationsWorkflows.DockerImagePrune,
            new DockerImagePruneInput(All: true, Until: "168h"),
            host);

        Assert.IsTrue(result.Complete);
        CollectionAssert.AreEqual(
            new[] { "--host", "unix:///var/run/docker.sock", "image", "prune", "--force", "--all", "--filter", "until=168h" },
            commands[1].Arguments.ToArray());
        Assert.AreEqual(1, result.Facts!.Value.GetProperty("UntaggedCount").GetInt32());
        Assert.AreEqual(1, result.Facts!.Value.GetProperty("DeletedCount").GetInt32());
    }

    [TestMethod]
    public async Task DockerImagePruneFailsCleanlyBeforeMutationIfDaemonUnavailable()
    {
        List<NativeCommand> commands = [];
        var host = new OperationHost(native: (cmd, _) =>
        {
            commands.Add(cmd);
            return Task.FromResult(new NativeResult(1, "", "Cannot connect to the Docker daemon"));
        });

        await Assert.ThrowsAsync<IOException>(() =>
            RunAsync(OperationsWorkflows.DockerImagePrune, new DockerImagePruneInput(), host));
        Assert.HasCount(1, commands);
        Assert.IsFalse(commands[0].Arguments.Contains("prune"));
    }

    [TestMethod]
    public async Task DockerImagePruneFailureDuringMutationRequiresVerificationWithoutRetry()
    {
        var pruneCalls = 0;
        var host = new OperationHost(native: (cmd, _) =>
        {
            if (cmd.Arguments.Contains("prune"))
            {
                pruneCalls++;
                return Task.FromResult(new NativeResult(1, "", "daemon interrupted"));
            }

            return Task.FromResult(new NativeResult(0, "", ""));
        });

        await Assert.ThrowsAsync<WorkflowNeedsVerificationException>(() =>
            RunAsync(OperationsWorkflows.DockerImagePrune, new DockerImagePruneInput(), host));
        Assert.AreEqual(1, pruneCalls);
    }

    [TestMethod]
    public void JournalVacuumRequiresAtLeastOneRetentionLimit()
    {
        Assert.Throws<ArgumentException>(() =>
            OperationsWorkflows.SystemJournalVacuum.Serialize(new JournalVacuumInput()));
    }

    [TestMethod]
    [DataRow("500M", null, null)]
    [DataRow("1G", null, null)]
    [DataRow("1048576B", null, null)]
    [DataRow(null, "7d", null)]
    [DataRow(null, "2weeks", null)]
    [DataRow(null, "1month", null)]
    [DataRow(null, null, 10)]
    [DataRow("500M", "14d", 20)]
    public void JournalVacuumAcceptsValidRetentionLimits(string? size, string? time, int? files)
    {
        var json = OperationsWorkflows.SystemJournalVacuum.Serialize(new JournalVacuumInput(size, time, files));
        var parsed = OperationsWorkflows.SystemJournalVacuum.ReadInput(json);
        Assert.AreEqual(size, parsed.VacuumSize);
        Assert.AreEqual(time, parsed.VacuumTime);
        Assert.AreEqual(files, parsed.VacuumFiles);
        Assert.IsTrue(parsed.Rotate);
    }

    [TestMethod]
    [DataRow("0M", null, null)]
    [DataRow("500m", null, null)]
    [DataRow("-500M", null, null)]
    [DataRow("500M;id", null, null)]
    [DataRow(null, "0d", null)]
    [DataRow(null, "7x", null)]
    [DataRow(null, "--all", null)]
    [DataRow(null, null, 0)]
    [DataRow(null, null, -5)]
    [DataRow(null, null, 10001)]
    public void JournalVacuumRejectsInvalidRetentionLimits(string? size, string? time, int? files)
    {
        Assert.Throws<ArgumentException>(() =>
            OperationsWorkflows.SystemJournalVacuum.Serialize(new JournalVacuumInput(size, time, files)));
    }

    [TestMethod]
    public void JournalVacuumRejectsUnknownFields()
    {
        Assert.Throws<JsonException>(() =>
            OperationsWorkflows.SystemJournalVacuum.ReadInput("{\"VacuumSize\":\"500M\",\"Flush\":true}"));
    }

    [TestMethod]
    public async Task JournalVacuumRotatesByDefaultAndReportsBeforeAfterUsage()
    {
        Assert.AreEqual(RiskLevel.Medium, OperationsWorkflows.SystemJournalVacuum.Risk);

        List<NativeCommand> commands = [];
        var usageCalls = 0;
        var host = new OperationHost(native: (cmd, _) =>
        {
            commands.Add(cmd);
            if (cmd.Arguments.Contains("--disk-usage"))
            {
                usageCalls++;
                return Task.FromResult(new NativeResult(0,
                    usageCalls == 1
                        ? "Archived and active journals take up 8.4G in the file system.\n"
                        : "Archived and active journals take up 480.0M in the file system.\n",
                    ""));
            }

            return Task.FromResult(new NativeResult(0,
                "",
                "Deleted archived journal /var/log/journal/abc/system@001.journal (128.0M).\n" +
                "Deleted archived journal /var/log/journal/abc/system@002.journal (128.0M).\n" +
                "Vacuuming done, freed 7.9G of archived journals from /var/log/journal/abc.\n"));
        });

        var (result, events) = await RunAsync(
            OperationsWorkflows.SystemJournalVacuum,
            new JournalVacuumInput(VacuumSize: "500M"),
            host);

        Assert.IsTrue(result.Complete);
        Assert.AreEqual("Vacuuming done, freed 7.9G of archived journals from /var/log/journal/abc.", result.Summary);
        Assert.HasCount(3, commands);
        Assert.AreEqual("journalctl", commands[0].Executable);
        CollectionAssert.AreEqual(new[] { "--disk-usage" }, commands[0].Arguments.ToArray());
        CollectionAssert.AreEqual(new[] { "--rotate", "--vacuum-size=500M" }, commands[1].Arguments.ToArray());
        Assert.AreEqual(300, commands[1].TimeoutSeconds);
        CollectionAssert.AreEqual(new[] { "--disk-usage" }, commands[2].Arguments.ToArray());

        var facts = result.Facts!.Value;
        Assert.IsTrue(facts.GetProperty("Rotate").GetBoolean());
        Assert.AreEqual(2, facts.GetProperty("DeletedFiles").GetInt32());
        Assert.AreEqual("Archived and active journals take up 8.4G in the file system.",
            facts.GetProperty("UsageBefore").GetString());
        Assert.AreEqual("Archived and active journals take up 480.0M in the file system.",
            facts.GetProperty("UsageAfter").GetString());
        Assert.IsTrue(events.Any(e => e.IsTrace && e.Source == "stderr" && e.Message.Contains("freed 7.9G", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task JournalVacuumRespectsNoRotateAndMultipleLimits()
    {
        List<NativeCommand> commands = [];
        var host = new OperationHost(native: (cmd, _) =>
        {
            commands.Add(cmd);
            return Task.FromResult(new NativeResult(0,
                cmd.Arguments.Contains("--disk-usage") ? "Archived and active journals take up 200.0M in the file system.\n" : "",
                ""));
        });

        var (result, _) = await RunAsync(
            OperationsWorkflows.SystemJournalVacuum,
            new JournalVacuumInput(VacuumSize: "1G", VacuumTime: "14d", VacuumFiles: 20, Rotate: false),
            host);

        Assert.IsTrue(result.Complete);
        Assert.AreEqual("Systemd journal vacuum completed.", result.Summary);
        CollectionAssert.AreEqual(
            new[] { "--vacuum-size=1G", "--vacuum-time=14d", "--vacuum-files=20" },
            commands[1].Arguments.ToArray());
    }

    [TestMethod]
    public async Task JournalVacuumFailureDuringMutationRequiresVerificationWithoutRetry()
    {
        var vacuumCalls = 0;
        var host = new OperationHost(native: (cmd, _) =>
        {
            if (cmd.Arguments.Contains("--disk-usage"))
                return Task.FromResult(new NativeResult(0, "Archived and active journals take up 2.0G in the file system.\n", ""));

            vacuumCalls++;
            return Task.FromResult(new NativeResult(1, "", "Failed to vacuum journal"));
        });

        await Assert.ThrowsAsync<WorkflowNeedsVerificationException>(() =>
            RunAsync(OperationsWorkflows.SystemJournalVacuum, new JournalVacuumInput(VacuumTime: "7d"), host));
        Assert.AreEqual(1, vacuumCalls);
    }

    [TestMethod]
    public async Task CliHelpExposesDockerImagePruneAndSystemJournalVacuum()
    {
        var cli = DmsCommandApp.Create();

        var dockerHelp = await cli.TestRunAsync(["machine", "docker", "image", "prune", "--help"]);
        Assert.AreEqual(0, dockerHelp.ProgramReturn, dockerHelp.StdErr);
        StringAssert.Contains(dockerHelp.StdOut, "--all");
        StringAssert.Contains(dockerHelp.StdOut, "--until");

        var journalHelp = await cli.TestRunAsync(["machine", "system", "journal-vacuum", "--help"]);
        Assert.AreEqual(0, journalHelp.ProgramReturn, journalHelp.StdErr);
        StringAssert.Contains(journalHelp.StdOut, "--vacuum-size");
        StringAssert.Contains(journalHelp.StdOut, "--vacuum-time");
        StringAssert.Contains(journalHelp.StdOut, "--vacuum-files");
        StringAssert.Contains(journalHelp.StdOut, "--no-rotate");

        var systemDfHelp = await cli.TestRunAsync(["machine", "docker", "system-df", "--help"]);
        Assert.AreEqual(0, systemDfHelp.ProgramReturn, systemDfHelp.StdErr);
        StringAssert.Contains(systemDfHelp.StdOut, "--verbose");
        StringAssert.Contains(systemDfHelp.StdOut, "--limit");

        var builderPruneHelp = await cli.TestRunAsync(["machine", "docker", "builder", "prune", "--help"]);
        Assert.AreEqual(0, builderPruneHelp.ProgramReturn, builderPruneHelp.StdErr);
        StringAssert.Contains(builderPruneHelp.StdOut, "--all");
        StringAssert.Contains(builderPruneHelp.StdOut, "--until");
        StringAssert.Contains(builderPruneHelp.StdOut, "--keep-storage");

        var containerPruneHelp = await cli.TestRunAsync(["machine", "docker", "container", "prune", "--help"]);
        Assert.AreEqual(0, containerPruneHelp.ProgramReturn, containerPruneHelp.StdErr);
        StringAssert.Contains(containerPruneHelp.StdOut, "--until");
    }

    [TestMethod]
    public async Task DockerSystemDfCollectsAllCategoriesAndSupportsVerboseTruncation()
    {
        Assert.AreEqual(RiskLevel.Low, OperationsWorkflows.DockerSystemDf.Risk);
        Assert.Throws<ArgumentException>(() =>
            OperationsWorkflows.DockerSystemDf.Serialize(new DockerSystemDfInput(Limit: 0)));
        Assert.Throws<ArgumentException>(() =>
            OperationsWorkflows.DockerSystemDf.Serialize(new DockerSystemDfInput(Limit: 501)));

        List<NativeCommand> commands = [];
        var host = new OperationHost(native: (cmd, _) =>
        {
            commands.Add(cmd);
            if (cmd.Arguments.Contains("--verbose"))
            {
                return Task.FromResult(new NativeResult(0,
                    "{\"Images\":[{\"Repository\":\"a\"},{\"Repository\":\"b\"},{\"Repository\":\"c\"}],\"Volumes\":[{\"Name\":\"v1\"}]}\n",
                    ""));
            }

            return Task.FromResult(new NativeResult(0,
                "{\"Type\":\"Images\",\"TotalCount\":\"10\",\"Active\":\"5\",\"Size\":\"4GB\",\"Reclaimable\":\"2GB (50%)\"}\n" +
                "{\"Type\":\"Containers\",\"TotalCount\":\"6\",\"Active\":\"5\",\"Size\":\"50MB\",\"Reclaimable\":\"10MB\"}\n" +
                "{\"Type\":\"Local Volumes\",\"TotalCount\":\"8\",\"Active\":\"6\",\"Size\":\"9GB\",\"Reclaimable\":\"1GB\"}\n" +
                "{\"Type\":\"Build Cache\",\"TotalCount\":\"20\",\"Active\":\"0\",\"Size\":\"3GB\",\"Reclaimable\":\"3GB\"}\n",
                ""));
        });

        var (summaryResult, _) = await RunAsync(OperationsWorkflows.DockerSystemDf, new DockerSystemDfInput(), host);
        Assert.IsTrue(summaryResult.Complete);
        Assert.HasCount(1, commands);
        Assert.AreEqual(4, summaryResult.Facts!.Value.GetProperty("Categories").GetArrayLength());

        var (verboseResult, events) = await RunAsync(
            OperationsWorkflows.DockerSystemDf,
            new DockerSystemDfInput(Verbose: true, Limit: 2),
            host);
        Assert.IsFalse(verboseResult.Complete);
        var imagesSection = verboseResult.Facts!.Value.GetProperty("Details").GetProperty("Images");
        Assert.AreEqual(3, imagesSection.GetProperty("TotalCount").GetInt32());
        Assert.IsTrue(imagesSection.GetProperty("Truncated").GetBoolean());
        Assert.AreEqual(2, imagesSection.GetProperty("Items").GetArrayLength());
        Assert.IsTrue(events.Any(e => e.IsTrace && e.Message.Contains("Images", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("500MB")]
    [DataRow("5GB")]
    [DataRow("10GiB")]
    [DataRow("1024B")]
    public void DockerBuilderPruneAcceptsValidKeepStorage(string? keepStorage)
    {
        var json = OperationsWorkflows.DockerBuilderPrune.Serialize(new DockerBuilderPruneInput(KeepStorage: keepStorage));
        var parsed = OperationsWorkflows.DockerBuilderPrune.ReadInput(json);
        Assert.AreEqual(keepStorage, parsed.KeepStorage);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("0GB")]
    [DataRow("-5GB")]
    [DataRow("5GB; rm -rf /")]
    [DataRow("--volumes")]
    public void DockerBuilderPruneRejectsInvalidKeepStorage(string badKeepStorage)
    {
        Assert.Throws<ArgumentException>(() =>
            OperationsWorkflows.DockerBuilderPrune.Serialize(new DockerBuilderPruneInput(KeepStorage: badKeepStorage)));
    }

    [TestMethod]
    public async Task DockerBuilderPrunePassesFiltersAndReportsReclaimedSpace()
    {
        Assert.AreEqual(RiskLevel.Medium, OperationsWorkflows.DockerBuilderPrune.Risk);
        Assert.Throws<JsonException>(() =>
            OperationsWorkflows.DockerBuilderPrune.ReadInput("{\"All\":false,\"Volumes\":true}"));

        List<NativeCommand> commands = [];
        var dfCalls = 0;
        var host = new OperationHost(native: (cmd, _) =>
        {
            commands.Add(cmd);
            if (cmd.Arguments.Contains("df"))
            {
                dfCalls++;
                var line = dfCalls == 1
                    ? "{\"Type\":\"Build Cache\",\"TotalCount\":\"40\",\"Active\":\"0\",\"Size\":\"6.2GB\",\"Reclaimable\":\"6.2GB\"}\n"
                    : "{\"Type\":\"Build Cache\",\"TotalCount\":\"4\",\"Active\":\"0\",\"Size\":\"1.0GB\",\"Reclaimable\":\"0B\"}\n";
                return Task.FromResult(new NativeResult(0, line, ""));
            }

            return Task.FromResult(new NativeResult(0, "ID\tRECLAIMABLE\nTotal:\t5.2GB\n", ""));
        });

        var (result, _) = await RunAsync(
            OperationsWorkflows.DockerBuilderPrune,
            new DockerBuilderPruneInput(All: true, Until: "168h", KeepStorage: "1GB"),
            host);

        Assert.IsTrue(result.Complete);
        Assert.AreEqual("Docker build cache prune completed; reclaimed 5.2GB.", result.Summary);
        CollectionAssert.AreEqual(
            new[]
            {
                "--host", "unix:///var/run/docker.sock",
                "builder", "prune", "--force", "--all",
                "--filter", "until=168h",
                "--keep-storage", "1GB"
            },
            commands[1].Arguments.ToArray());
        Assert.AreEqual(300, commands[1].TimeoutSeconds);
        Assert.AreEqual("5.2GB", result.Facts!.Value.GetProperty("ReclaimedSpace").GetString());
        Assert.AreEqual("6.2GB", result.Facts!.Value.GetProperty("BuildCacheBefore").GetProperty("Size").GetString());
        Assert.AreEqual("1.0GB", result.Facts!.Value.GetProperty("BuildCacheAfter").GetProperty("Size").GetString());
    }

    [TestMethod]
    public async Task DockerBuilderPruneFailureDuringMutationRequiresVerificationWithoutRetry()
    {
        var pruneCalls = 0;
        var host = new OperationHost(native: (cmd, _) =>
        {
            if (cmd.Arguments.Contains("prune"))
            {
                pruneCalls++;
                return Task.FromResult(new NativeResult(1, "", "builder prune failed"));
            }

            return Task.FromResult(new NativeResult(0, "", ""));
        });

        await Assert.ThrowsAsync<WorkflowNeedsVerificationException>(() =>
            RunAsync(OperationsWorkflows.DockerBuilderPrune, new DockerBuilderPruneInput(), host));
        Assert.AreEqual(1, pruneCalls);
    }

    [TestMethod]
    public async Task DockerContainerPruneCountsDeletedContainersAndReportsReclaimedSpace()
    {
        Assert.AreEqual(RiskLevel.Medium, OperationsWorkflows.DockerContainerPrune.Risk);
        Assert.Throws<JsonException>(() =>
            OperationsWorkflows.DockerContainerPrune.ReadInput("{\"Volumes\":true}"));

        List<NativeCommand> commands = [];
        var dfCalls = 0;
        var host = new OperationHost(native: (cmd, _) =>
        {
            commands.Add(cmd);
            if (cmd.Arguments.Contains("df"))
            {
                dfCalls++;
                var line = dfCalls == 1
                    ? "{\"Type\":\"Containers\",\"TotalCount\":\"10\",\"Active\":\"8\",\"Size\":\"300MB\",\"Reclaimable\":\"120MB\"}\n"
                    : "{\"Type\":\"Containers\",\"TotalCount\":\"8\",\"Active\":\"8\",\"Size\":\"180MB\",\"Reclaimable\":\"0B\"}\n";
                return Task.FromResult(new NativeResult(0, line, ""));
            }

            return Task.FromResult(new NativeResult(0,
                "Deleted Containers:\n" +
                "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\n" +
                "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210\n\n" +
                "Total reclaimed space: 120MB\n",
                ""));
        });

        var (result, _) = await RunAsync(
            OperationsWorkflows.DockerContainerPrune,
            new DockerContainerPruneInput(Until: "24h"),
            host);

        Assert.IsTrue(result.Complete);
        Assert.AreEqual("Docker container prune completed; reclaimed 120MB.", result.Summary);
        CollectionAssert.AreEqual(
            new[]
            {
                "--host", "unix:///var/run/docker.sock",
                "container", "prune", "--force",
                "--filter", "until=24h"
            },
            commands[1].Arguments.ToArray());
        Assert.AreEqual(2, result.Facts!.Value.GetProperty("DeletedCount").GetInt32());
        Assert.AreEqual("120MB", result.Facts!.Value.GetProperty("ReclaimedSpace").GetString());
        Assert.AreEqual("300MB", result.Facts!.Value.GetProperty("ContainersBefore").GetProperty("Size").GetString());
        Assert.AreEqual("180MB", result.Facts!.Value.GetProperty("ContainersAfter").GetProperty("Size").GetString());
    }
}
