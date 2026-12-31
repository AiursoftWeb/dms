using System.Collections.Concurrent;
using System.Text.Json;
using Aiursoft.DMS.Client;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows;
using Aiursoft.DMS.Workflows.Operations;

namespace Aiursoft.DMS.Tests;

[TestClass]
public class FilesystemDuTopTests
{
    private static async Task<(OperationResult Result, WorkflowEvent[] Events)> RunAsync(
        FilesystemDuTopInput input,
        OperationHost host)
    {
        var registry = new MachineWorkflowRegistry();
        var agent = new AgentEnvironment(Guid.NewGuid(), "1.0.0", 0, 0, Operations: host);
        var workflow = registry.Create(OperationsWorkflows.FilesystemDuTop.Name,
            OperationsWorkflows.FilesystemDuTop.Serialize(input), agent);
        var events = new ConcurrentQueue<WorkflowEvent>();
        var context = new MachineWorkflowContext(Guid.NewGuid(), null, e =>
        {
            events.Enqueue(e);
            return Task.CompletedTask;
        }, agent, registry);
        var raw = await context.RunAsync(workflow, CancellationToken.None);
        return (OperationsWorkflows.FilesystemDuTop.ReadResult(raw), events.ToArray());
    }

    [TestMethod]
    public void FilesystemDuTopValidatesInputBoundsAndUnknownFields()
    {
        var json = OperationsWorkflows.FilesystemDuTop.Serialize(new FilesystemDuTopInput("/var", Depth: 2, Limit: 25));
        var parsed = OperationsWorkflows.FilesystemDuTop.ReadInput(json);
        Assert.AreEqual("/var", parsed.Path);
        Assert.AreEqual(2, parsed.Depth);
        Assert.AreEqual(25, parsed.Limit);

        Assert.Throws<ArgumentException>(() =>
            OperationsWorkflows.FilesystemDuTop.Serialize(new FilesystemDuTopInput("relative/path")));
        Assert.Throws<ArgumentException>(() =>
            OperationsWorkflows.FilesystemDuTop.Serialize(new FilesystemDuTopInput("/var", Depth: -1)));
        Assert.Throws<ArgumentException>(() =>
            OperationsWorkflows.FilesystemDuTop.Serialize(new FilesystemDuTopInput("/var", Depth: 7)));
        Assert.Throws<ArgumentException>(() =>
            OperationsWorkflows.FilesystemDuTop.Serialize(new FilesystemDuTopInput("/var", Limit: 0)));
        Assert.Throws<ArgumentException>(() =>
            OperationsWorkflows.FilesystemDuTop.Serialize(new FilesystemDuTopInput("/var", Limit: 201)));
        Assert.Throws<ArgumentException>(() =>
            OperationsWorkflows.FilesystemDuTop.Serialize(new FilesystemDuTopInput("/var", TimeoutSeconds: 4)));
        Assert.Throws<ArgumentException>(() =>
            OperationsWorkflows.FilesystemDuTop.Serialize(new FilesystemDuTopInput("/var", TimeoutSeconds: 301)));
        Assert.Throws<JsonException>(() =>
            OperationsWorkflows.FilesystemDuTop.ReadInput("{\"Path\":\"/var\",\"FollowSymlinks\":true}"));
    }

    [TestMethod]
    public async Task FilesystemDuTopSortsDescendingFormatsHumanSizesAndTruncatesToLimit()
    {
        Assert.AreEqual(RiskLevel.Low, OperationsWorkflows.FilesystemDuTop.Risk);

        const string duOutput =
            "512\t/var/empty\n" +
            "5540507648\t/var/log/journal\n" +
            "12360564736\t/var/lib/docker\n" +
            "19461570560\t/var\n";

        List<NativeCommand> commands = [];
        var host = new OperationHost(native: (cmd, _) =>
        {
            commands.Add(cmd);
            return Task.FromResult(new NativeResult(0, duOutput, ""));
        });

        var (result, events) = await RunAsync(new FilesystemDuTopInput("/var", Depth: 2, Limit: 2), host);

        Assert.IsFalse(result.Complete);
        Assert.HasCount(1, commands);
        Assert.AreEqual("/usr/bin/nice", commands[0].Executable);
        CollectionAssert.AreEqual(
            new[]
            {
                "-n", "19",
                "/usr/bin/ionice", "-c", "3",
                "/usr/bin/timeout", "--kill-after=5s", "60s",
                "/usr/bin/du",
                "--one-file-system", "--no-dereference", "--block-size=1",
                "--max-depth=2",
                "--", "/var"
            },
            commands[0].Arguments.ToArray());

        var facts = result.Facts!.Value;
        Assert.AreEqual(19461570560L, facts.GetProperty("RootBytes").GetInt64());
        Assert.AreEqual("18.13 GiB", facts.GetProperty("RootHumanSize").GetString());
        Assert.AreEqual(4, facts.GetProperty("TotalEntriesObserved").GetInt32());
        Assert.IsTrue(facts.GetProperty("Truncated").GetBoolean());

        var entries = facts.GetProperty("Entries");
        Assert.AreEqual(2, entries.GetArrayLength());
        Assert.AreEqual("/var", entries[0].GetProperty("Path").GetString());
        Assert.AreEqual("/var/lib/docker", entries[1].GetProperty("Path").GetString());
        Assert.AreEqual("11.51 GiB", entries[1].GetProperty("HumanSize").GetString());
        Assert.IsTrue(events.Any(e => e.IsTrace && e.Message.Contains("top 2 largest", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow(1, "du: cannot access '/var/lib/clickhouse/tmp_merge': No such file or directory", false)]
    [DataRow(124, "timeout: sending signal TERM", true)]
    public async Task FilesystemDuTopWarnsAndRetainsPartialEntriesAndStderrOnPartialExit(
        int exitCode,
        string stderrText,
        bool expectedTimedOut)
    {
        const string partialOutput =
            "5880000000\t/var/lib/clickhouse/data\n" +
            "6000000000\t/var/lib/clickhouse\n";

        List<NativeCommand> commands = [];
        var host = new OperationHost(native: (cmd, _) =>
        {
            commands.Add(cmd);
            return Task.FromResult(new NativeResult(exitCode, partialOutput, stderrText + "\n"));
        });

        var (result, events) = await RunAsync(
            new FilesystemDuTopInput("/var/lib/clickhouse", Depth: 1, Limit: 10, TimeoutSeconds: 120),
            host);

        Assert.IsFalse(result.Complete);
        Assert.AreEqual(RunState.Warning, events.Last(e => !e.IsTrace).State);
        Assert.HasCount(1, commands);
        CollectionAssert.Contains(commands[0].Arguments.ToArray(), "120s");
        Assert.AreEqual(135, commands[0].TimeoutSeconds);

        var facts = result.Facts!.Value;
        Assert.AreEqual(exitCode, facts.GetProperty("ExitCode").GetInt32());
        Assert.IsTrue(facts.GetProperty("Partial").GetBoolean());
        Assert.AreEqual(expectedTimedOut, facts.GetProperty("TimedOut").GetBoolean());
        Assert.IsTrue(facts.GetProperty("StderrPresent").GetBoolean());
        StringAssert.Contains(facts.GetProperty("AccountingNote").GetString(), "Btrfs");
        Assert.AreEqual(2, facts.GetProperty("Entries").GetArrayLength());
        Assert.IsTrue(events.Any(e => e.IsTrace && e.Source == "stderr" && e.Message.Contains(stderrText, StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task FilesystemDuTopFailsCleanlyOnTimeoutOrError()
    {
        var host = new OperationHost(native: (_, _) =>
            Task.FromResult(new NativeResult(124, "", "timeout: sending signal TERM")));

        await Assert.ThrowsAsync<IOException>(() =>
            RunAsync(new FilesystemDuTopInput("/var"), host));
    }

    [TestMethod]
    public async Task CliHelpExposesFilesystemDuTopAndUnifiedWaitOptionsWithoutConflicts()
    {
        var cli = DmsCommandApp.Create();

        var duTopHelp = await cli.TestRunAsync(["machine", "filesystem", "du-top", "--help"]);
        Assert.AreEqual(0, duTopHelp.ProgramReturn, duTopHelp.StdErr);
        StringAssert.Contains(duTopHelp.StdOut, "--path");
        StringAssert.Contains(duTopHelp.StdOut, "--depth");
        StringAssert.Contains(duTopHelp.StdOut, "--limit");
        StringAssert.Contains(duTopHelp.StdOut, "--timeout-seconds");
        StringAssert.Contains(duTopHelp.StdOut, "--wait");
        StringAssert.Contains(duTopHelp.StdOut, "--wait-timeout");

        var duHelp = await cli.TestRunAsync(["machine", "filesystem", "du", "--help"]);
        Assert.AreEqual(0, duHelp.ProgramReturn, duHelp.StdErr);
        StringAssert.Contains(duHelp.StdOut, "--timeout-seconds");

        var dfHelp = await cli.TestRunAsync(["machine", "layout", "df", "--help"]);
        Assert.AreEqual(0, dfHelp.ProgramReturn, dfHelp.StdErr);
        StringAssert.Contains(dfHelp.StdOut, "--path");

        var inodesHelp = await cli.TestRunAsync(["machine", "layout", "inodes", "--help"]);
        Assert.AreEqual(0, inodesHelp.ProgramReturn, inodesHelp.StdErr);
        StringAssert.Contains(inodesHelp.StdOut, "--path");

        var systemDfHelp = await cli.TestRunAsync(["machine", "docker", "system-df", "--help"]);
        Assert.AreEqual(0, systemDfHelp.ProgramReturn, systemDfHelp.StdErr);
        StringAssert.Contains(systemDfHelp.StdOut, "--wait");
        StringAssert.Contains(systemDfHelp.StdOut, "--wait-timeout");

        // Ensure commands that already have --wait-seconds (e.g. bcache-flush) do not conflict with --wait-timeout.
        var bcacheHelp = await cli.TestRunAsync(["machine", "layout", "bcache-flush", "--help"]);
        Assert.AreEqual(0, bcacheHelp.ProgramReturn, bcacheHelp.StdErr);
        StringAssert.Contains(bcacheHelp.StdOut, "--wait-seconds");
        StringAssert.Contains(bcacheHelp.StdOut, "--wait-timeout");
    }
}
