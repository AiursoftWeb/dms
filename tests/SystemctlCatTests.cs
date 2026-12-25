using System.Collections.Concurrent;
using System.Text.Json;
using Aiursoft.DMS.Client;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows;
using Aiursoft.DMS.Workflows.Operations;

namespace Aiursoft.DMS.Tests;

[TestClass]
public class SystemctlCatTests
{
    private static async Task<(OperationResult Result, WorkflowEvent[] Events)> RunAsync(
        SystemctlCatInput input,
        OperationHost host)
    {
        var registry = new MachineWorkflowRegistry();
        var agent = new AgentEnvironment(Guid.NewGuid(), "1.0.0", 0, 0, Operations: host);
        var workflow = registry.Create(OperationsWorkflows.SystemctlCat.Name, OperationsWorkflows.SystemctlCat.Serialize(input), agent);
        var events = new ConcurrentQueue<WorkflowEvent>();
        var context = new MachineWorkflowContext(Guid.NewGuid(), null, e =>
        {
            events.Enqueue(e);
            return Task.CompletedTask;
        }, agent, registry);
        var raw = await context.RunAsync(workflow, CancellationToken.None);
        return (OperationsWorkflows.SystemctlCat.ReadResult(raw), events.ToArray());
    }

    [TestMethod]
    [DataRow("nginx.service")]
    [DataRow("stathub-update.timer")]
    [DataRow("ssh.socket")]
    [DataRow("getty@tty1.service")]
    [DataRow("multi-user.target")]
    public void SystemctlCatAcceptsValidUnitNames(string unit)
    {
        var json = OperationsWorkflows.SystemctlCat.Serialize(new SystemctlCatInput(unit, 200));
        var parsed = OperationsWorkflows.SystemctlCat.ReadInput(json);
        Assert.AreEqual(unit, parsed.Service);
        Assert.AreEqual(200, parsed.MaxLines);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("nginx")]
    [DataRow("../etc/shadow.service")]
    [DataRow("--all.service")]
    [DataRow("bad unit.service")]
    [DataRow("foo.env")]
    public void SystemctlCatRejectsInvalidUnitNames(string badUnit)
    {
        Assert.Throws<ArgumentException>(() =>
            OperationsWorkflows.SystemctlCat.Serialize(new SystemctlCatInput(badUnit)));
    }

    [TestMethod]
    public void SystemctlCatRejectsInvalidMaxLinesAndUnknownFields()
    {
        Assert.Throws<ArgumentException>(() =>
            OperationsWorkflows.SystemctlCat.Serialize(new SystemctlCatInput("nginx.service", MaxLines: 0)));
        Assert.Throws<ArgumentException>(() =>
            OperationsWorkflows.SystemctlCat.Serialize(new SystemctlCatInput("nginx.service", MaxLines: 2001)));
        Assert.Throws<JsonException>(() =>
            OperationsWorkflows.SystemctlCat.ReadInput("{\"Service\":\"nginx.service\",\"ReadEnvFiles\":true}"));
    }

    [TestMethod]
    public async Task SystemctlCatRedactsSecretsAcrossMainUnitAndDropInsWithoutLeakingToTrace()
    {
        Assert.AreEqual(RiskLevel.Low, OperationsWorkflows.SystemctlCat.Risk);

        const string rawUnit =
            "# /usr/lib/systemd/system/sample.service\n" +
            "[Unit]\n" +
            "Description=Sample App\n" +
            "\n" +
            "[Service]\n" +
            "Environment=ASPNETCORE_ENVIRONMENT=Production\n" +
            "Environment=\"DMS_API_KEY=dmsu_SUPERSECRETKEY123456\" \"APP_PORT=5000\"\n" +
            "Environment=DB_PASSWORD=my-db-pass \\\n" +
            "  GITLAB_TOKEN=glpat-abcdef1234567890\n" +
            "EnvironmentFile=/etc/default/sample\n" +
            "SetCredential=api_secret:topsecretvalue\n" +
            "ExecStart=/usr/bin/sample --api-key=secret_cli_val --token \"tok_987654\" \\\n" +
            "  --upstream https://alice:s3cr3t@internal.example.com/api glpat-standalone999999\n" +
            "\n" +
            "# /etc/systemd/system/sample.service.d/10-override.conf\n" +
            "[Service]\n" +
            "Restart=on-failure\n";

        List<NativeCommand> commands = [];
        var host = new OperationHost(native: (cmd, _) =>
        {
            commands.Add(cmd);
            return Task.FromResult(new NativeResult(0, rawUnit, ""));
        });

        var (result, events) = await RunAsync(new SystemctlCatInput("sample.service"), host);

        Assert.IsTrue(result.Complete);
        Assert.HasCount(1, commands);
        CollectionAssert.AreEqual(
            new[] { "cat", "--no-pager", "--", "sample.service" },
            commands[0].Arguments.ToArray());

        var facts = result.Facts!.Value;
        var files = facts.GetProperty("Files").EnumerateArray().Select(e => e.GetString()).ToArray();
        CollectionAssert.AreEqual(
            new[]
            {
                "/usr/lib/systemd/system/sample.service",
                "/etc/systemd/system/sample.service.d/10-override.conf"
            },
            files);

        var content = facts.GetProperty("Content").GetString()!;
        Assert.IsFalse(facts.GetProperty("Truncated").GetBoolean());
        Assert.IsGreaterThanOrEqualTo(7, facts.GetProperty("RedactedCount").GetInt32());

        // Non-sensitive fields remain visible.
        StringAssert.Contains(content, "ASPNETCORE_ENVIRONMENT=Production");
        StringAssert.Contains(content, "\"APP_PORT=5000\"");
        StringAssert.Contains(content, "EnvironmentFile=/etc/default/sample");
        StringAssert.Contains(content, "Restart=on-failure");

        // All secrets are redacted in both result content and every emitted workflow trace event.
        string[] leakedSecrets =
        [
            "dmsu_SUPERSECRETKEY123456",
            "my-db-pass",
            "glpat-abcdef1234567890",
            "topsecretvalue",
            "secret_cli_val",
            "tok_987654",
            "alice:s3cr3t",
            "glpat-standalone999999"
        ];
        foreach (var secret in leakedSecrets)
        {
            Assert.DoesNotContain(secret, content, $"Secret '{secret}' leaked into Content.");
            Assert.IsFalse(
                events.Any(e => e.Message.Contains(secret, StringComparison.Ordinal) ||
                                e.Result.Contains(secret, StringComparison.Ordinal)),
                $"Secret '{secret}' leaked into workflow events.");
        }
    }

    [TestMethod]
    public async Task SystemctlCatTruncatesLongUnitsAndMarksIncompleteWithWarning()
    {
        var rawLines = string.Join('\n',
            new[] { "# /usr/lib/systemd/system/long.service" }
                .Concat(Enumerable.Range(1, 20).Select(i => $"Description=Line {i}"))) + "\n";

        var host = new OperationHost(native: (_, _) => Task.FromResult(new NativeResult(0, rawLines, "")));
        var (result, events) = await RunAsync(new SystemctlCatInput("long.service", MaxLines: 5), host);

        Assert.IsFalse(result.Complete);
        var facts = result.Facts!.Value;
        Assert.IsTrue(facts.GetProperty("Truncated").GetBoolean());
        Assert.AreEqual(21, facts.GetProperty("TotalLines").GetInt32());
        Assert.HasCount(5, facts.GetProperty("Content").GetString()!.Split('\n'));
        Assert.IsTrue(events.Any(e => e.IsTrace && e.Message.Contains("truncated", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task SystemctlCatFailsCleanlyWhenUnitNotFound()
    {
        var host = new OperationHost(native: (_, _) =>
            Task.FromResult(new NativeResult(1, "", "No files found for missing.service.")));

        await Assert.ThrowsAsync<IOException>(() =>
            RunAsync(new SystemctlCatInput("missing.service"), host));
    }

    [TestMethod]
    public async Task CliHelpExposesSystemctlCat()
    {
        var cli = DmsCommandApp.Create();
        var help = await cli.TestRunAsync(["machine", "systemctl", "cat", "--help"]);
        Assert.AreEqual(0, help.ProgramReturn, help.StdErr);
        StringAssert.Contains(help.StdOut, "--service");
        StringAssert.Contains(help.StdOut, "--max-lines");
    }
}
