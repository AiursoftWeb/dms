using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows;
using Aiursoft.DMS.Workflows.Operations;

namespace Aiursoft.DMS.Tests;

[TestClass]
public class OperationHostDrainTests
{
    private static string Trace(IEnumerable<WorkflowEvent> events) =>
        string.Join("", events.Where(e => e.IsTrace).Select(e => e.Message));

    [TestMethod]
    public async Task StderrAbove64KiBDoesNotKillProcessAndRetainsFullOutput()
    {
        var tempDir = Directory.CreateTempSubdirectory("dms-drain-64k-");
        try
        {
            var marker = Path.Combine(tempDir.FullName, "completed.marker");
            const int payloadLength = 120_000;
            var script = $"""
                          python3 -c 'import sys; sys.stderr.write("START_ERR\n" + ("E" * {payloadLength}) + "\nEND_ERR\n")'
                          echo "AFTER_STDERR_OK" > "{marker}"
                          echo "STDOUT_DONE"
                          """;

            var result = await OperationHost.Default.RunAsync(
                new NativeCommand("bash", ["--noprofile", "--norc", "-s"], TimeoutSeconds: 30, StandardInput: script),
                CancellationToken.None);

            Assert.AreEqual(0, result.ExitCode);
            Assert.IsTrue(File.Exists(marker), "Process must complete after writing >64 KiB to stderr.");
            Assert.AreEqual("AFTER_STDERR_OK", (await File.ReadAllTextAsync(marker)).Trim());
            Assert.IsFalse(result.OutputTruncated);
            Assert.IsFalse(result.ErrorTruncated);
            StringAssert.Contains(result.Output, "STDOUT_DONE");
            StringAssert.StartsWith(result.Error, "START_ERR\n");
            StringAssert.EndsWith(result.Error, "\nEND_ERR\n");
            Assert.IsGreaterThan(payloadLength, result.Error.Length);
            Assert.AreEqual(result.Error.Length, result.TotalErrorCharacters);
        }
        finally
        {
            tempDir.Delete(true);
        }
    }

    [TestMethod]
    public async Task ExcessiveStdoutAndStderrDrainToEofWithHeadTailRetentionWithoutKillingProcess()
    {
        var tempDir = Directory.CreateTempSubdirectory("dms-drain-overflow-");
        try
        {
            var marker = Path.Combine(tempDir.FullName, "overflow-done.marker");
            var script = $"""
                          python3 -c '
                          import sys
                          sys.stdout.write("HEAD_OUT:" + ("A" * 50000) + ":TAIL_OUT\n")
                          sys.stderr.write("HEAD_ERR:" + ("B" * 40000) + ":TAIL_ERR\n")
                          '
                          echo "SURVIVED_OVERFLOW" > "{marker}"
                          """;

            var result = await OperationHost.Default.RunAsync(
                new NativeCommand("bash", ["--noprofile", "--norc", "-s"], TimeoutSeconds: 30, StandardInput: script,
                    MaxCharacters: 4000, MaxErrorCharacters: 2000),
                CancellationToken.None);

            Assert.AreEqual(0, result.ExitCode);
            Assert.IsTrue(File.Exists(marker), "Process must NOT be killed when stdout/stderr exceed retention limits.");
            Assert.AreEqual("SURVIVED_OVERFLOW", (await File.ReadAllTextAsync(marker)).Trim());

            Assert.IsTrue(result.OutputTruncated);
            Assert.IsTrue(result.ErrorTruncated);
            Assert.AreEqual(50000 + "HEAD_OUT:".Length + ":TAIL_OUT\n".Length, result.TotalOutputCharacters);
            Assert.AreEqual(40000 + "HEAD_ERR:".Length + ":TAIL_ERR\n".Length, result.TotalErrorCharacters);

            StringAssert.StartsWith(result.Output, "HEAD_OUT:");
            StringAssert.EndsWith(result.Output, ":TAIL_OUT\n");
            StringAssert.Contains(result.Output, "DMS output truncated");
            Assert.IsLessThan(5000, result.Output.Length);

            StringAssert.StartsWith(result.Error, "HEAD_ERR:");
            StringAssert.EndsWith(result.Error, ":TAIL_ERR\n");
            StringAssert.Contains(result.Error, "DMS output truncated");
            Assert.IsLessThan(3000, result.Error.Length);
        }
        finally
        {
            tempDir.Delete(true);
        }
    }

    [TestMethod]
    public async Task SingleChunkOverflowAndZeroLimitDrainCleanlyWithoutKillingProcess()
    {
        var singleChunk = await OperationHost.Default.RunAsync(
            new NativeCommand("python3", ["-c", "import sys; sys.stdout.write('0123456789ABCDEF'); sys.stderr.write('ZYXWVUTSRQPONMLK')"],
                TimeoutSeconds: 15, MaxCharacters: 8, MaxErrorCharacters: 0),
            CancellationToken.None);

        Assert.AreEqual(0, singleChunk.ExitCode);
        Assert.IsTrue(singleChunk.OutputTruncated);
        Assert.AreEqual(16, singleChunk.TotalOutputCharacters);
        StringAssert.StartsWith(singleChunk.Output, "01");
        StringAssert.EndsWith(singleChunk.Output, "ABCDEF");
        StringAssert.Contains(singleChunk.Output, "omitted 8 of 16 characters");

        Assert.IsTrue(singleChunk.ErrorTruncated);
        Assert.AreEqual(16, singleChunk.TotalErrorCharacters);
        Assert.AreEqual(string.Empty, singleChunk.Error);
    }

    [TestMethod]
    public async Task ExecuteScriptWithVerboseStderrSucceedsWithoutNeedsVerification()
    {
        var tempDir = Directory.CreateTempSubdirectory("dms-script-stderr-");
        try
        {
            var marker = Path.Combine(tempDir.FullName, "script-ok.marker");
            var scriptBody = $$"""
                               set -euo pipefail
                               python3 -c 'import sys; [sys.stderr.write(f"#step {i}: " + ("x" * 120) + "\n") for i in range(900)]'
                               echo "SCRIPT_COMMITTED" > "{{marker}}"
                               echo "BUILD_CONVERGED"
                               """;

            var artifacts = new InMemoryArtifacts();
            var scriptPath = Path.Combine(tempDir.FullName, "script.sh");
            await File.WriteAllTextAsync(scriptPath, scriptBody, Encoding.UTF8);
            var artifactRef = await artifacts.UploadAsync(Guid.NewGuid(), scriptPath, "script.sh", "file", CancellationToken.None);

            var events = new ConcurrentQueue<WorkflowEvent>();
            var registry = new MachineWorkflowRegistry();
            var agent = new AgentEnvironment(Guid.NewGuid(), "test", 0, 0, Artifacts: artifacts, Operations: OperationHost.Default);
            var context = new MachineWorkflowContext(Guid.NewGuid(), null, e => { events.Enqueue(e); return Task.CompletedTask; }, agent, registry);

            var workflow = registry.Create(
                OperationsWorkflows.SystemExecuteScript.Name,
                OperationsWorkflows.SystemExecuteScript.Serialize(new ScriptInput("bash", artifactRef, 30)),
                agent);

            var rawResult = await context.RunAsync(workflow, CancellationToken.None);
            var result = OperationsWorkflows.SystemExecuteScript.ReadResult(rawResult);

            Assert.IsTrue(result.Complete);
            Assert.AreEqual(RunState.Succeeded, events.Last(e => !e.IsTrace).State);
            Assert.IsTrue(File.Exists(marker));
            Assert.AreEqual("SCRIPT_COMMITTED", (await File.ReadAllTextAsync(marker)).Trim());
            StringAssert.Contains(Trace(events), "BUILD_CONVERGED");
        }
        finally
        {
            tempDir.Delete(true);
        }
    }

    [TestMethod]
    public async Task MutatingCommandWithTruncatedOutputCompletesAndRecordsTruncationMetadata()
    {
        var events = new ConcurrentQueue<WorkflowEvent>();
        var host = new OperationHost(native: (_, _) => Task.FromResult(new NativeResult(
            0,
            "HEAD\n... [DMS output truncated] ...\nTAIL",
            "ERR_HEAD\n... [DMS output truncated] ...\nERR_TAIL",
            OutputTruncated: true,
            ErrorTruncated: true,
            TotalOutputCharacters: 5_000_000,
            TotalErrorCharacters: 2_000_000)));
        var agent = new AgentEnvironment(Guid.NewGuid(), "test", 0, 0, Operations: host);
        var context = new MachineWorkflowContext(Guid.NewGuid(), null, e => { events.Enqueue(e); return Task.CompletedTask; }, agent);
        var workflow = new OperationWorkflow<FilesystemScopeInput>(OperationsWorkflows.LayoutInodes, new FilesystemScopeInput(),
            async (c, _, env, token) =>
            {
                await OperationOutput.CommandAsync(c, env, "fixture", [], token, change: true);
                return new OperationResult("Completed cleanly.");
            }, agent);

        await context.RunAsync(workflow, CancellationToken.None);
        var trace = Trace(events);
        Assert.AreEqual(RunState.Succeeded, events.Last(e => !e.IsTrace).State);
        StringAssert.Contains(trace, "stdout_truncated=True");
        StringAssert.Contains(trace, "stderr_truncated=True");
        StringAssert.Contains(trace, "total_stdout_characters=5000000");
        StringAssert.Contains(trace, "total_stderr_characters=2000000");
    }

    [TestMethod]
    public async Task MutatingCommandTimeoutTracesLimitBeforeNeedsVerification()
    {
        var events = new ConcurrentQueue<WorkflowEvent>();
        var agent = new AgentEnvironment(Guid.NewGuid(), "test", 0, 0, Operations: OperationHost.Default);
        var context = new MachineWorkflowContext(Guid.NewGuid(), null, e => { events.Enqueue(e); return Task.CompletedTask; }, agent);
        var workflow = new OperationWorkflow<FilesystemScopeInput>(OperationsWorkflows.LayoutInodes, new FilesystemScopeInput(),
            async (c, _, env, token) =>
            {
                await OperationOutput.CommandAsync(c, env, "sleep", ["5"], token, change: true, seconds: 1);
                return new OperationResult("Unexpected completion.");
            }, agent);

        await Assert.ThrowsAsync<WorkflowNeedsVerificationException>(() => context.RunAsync(workflow, CancellationToken.None));
        var trace = Trace(events);
        Assert.AreEqual(RunState.NeedsVerification, events.Last(e => !e.IsTrace).State);
        StringAssert.Contains(trace, "its 1-second native process limit was reached");
        StringAssert.Contains(trace, "The change did not confirm completion.");
    }

    private sealed class InMemoryArtifacts : IAgentArtifactTransport
    {
        private readonly Dictionary<Guid, byte[]> _data = [];

        public async Task<ArtifactReference> UploadAsync(Guid workflowId, string file, string name, string kind, CancellationToken token)
        {
            var bytes = await File.ReadAllBytesAsync(file, token);
            var id = Guid.NewGuid();
            _data[id] = bytes;
            return new ArtifactReference(id, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length, kind, name);
        }

        public Task DownloadAsync(ArtifactReference artifact, string file, CancellationToken token) =>
            File.WriteAllBytesAsync(file, _data[artifact.Id], token);
    }
}
