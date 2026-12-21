using Aiursoft.DMS.Client;
using Aiursoft.DMS.Contracts;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DMS.Tests;

[TestClass]
public class LockboxOutputTests
{
    [TestMethod]
    public void StatusShowsHistoricalContractsAndEscapesUntrustedTerminalText()
    {
        var box = SampleLockbox() with
        {
            Definition = "retired.workflow", Version = "old-version", Reason = "Look harmless\u001b[2J\nApproved!",
            Parameters = """{"Input":"{\"Command\":[\"a\\n\\u001b[2J\"],\"Optional\":null}"}"""
        };
        var status = new LockboxStatus(box.LockboxId, "Requester\u001b[2J", box.CreatedAt,
            box.Decision, box.DecidedAt, "Reviewer", false, [], box.WorkflowId, box.ExpiresAt) { Details = box };
        using var output = new StringWriter();
        DmsOutputWriter.Write(output, new DmsResponse { Data = status }, OutputFormat.Table,
            callstack: false, color: false, width: 60, lockboxStatus: true);
        var text = output.ToString();
        foreach (var expected in new[] { "retired.workflow", "old-version", "Medium", "Unknown machine",
                     "Command", "Optional", "null", "unverified requester statement", "\\u001b[2J", "\\n", "Reviewer" })
            StringAssert.Contains(text, expected);
        Assert.IsFalse(text.Contains('\u001b'));
        StringAssert.Contains(string.Concat(text.Where(character => !char.IsWhiteSpace(character))),
            "69a58ba0-2944-4e24-b34f-32d1d1338155");
    }

    [TestMethod]
    public void StatusKeepsRawHistoricalRequestWhenInputCannotBeParsed()
    {
        var box = SampleLockbox() with { Parameters = "historical request" };
        var status = new LockboxStatus(box.LockboxId, "Requester", box.CreatedAt,
            DecisionState.Pending, null, null, false, [], null, box.ExpiresAt) { Details = box };
        using var output = new StringWriter();
        DmsOutputWriter.Write(output, new DmsResponse { Data = status }, OutputFormat.Table,
            callstack: false, color: false, lockboxStatus: true);
        StringAssert.Contains(output.ToString(), "Unavailable; review the raw request below.");
        StringAssert.Contains(output.ToString(), "historical request");
    }

    private static LockboxDetails SampleLockbox()
    {
        return new LockboxDetails(
            LockboxId: LockboxId.Parse("lb/c522a0a4-e6d7-4379-8dda-9c50999efda3"),
            ClientRequestId: Guid.Parse("fca6e49e-65ed-4ee5-9f35-e28864279369"),
            RequesterId: "157708d8-2514-4c8d-8a00-121aa720f606",
            Definition: "machine.box.configure-git",
            Version: "1",
            Risk: RiskLevel.Medium,
            Parameters: """{"RequestId":"fca6e49e-65ed-4ee5-9f35-e28864279369","Workflow":"machine.box.configure-git","AllMachines":false,"Reason":"configure Git SSH identity for China to pull Box repositories","MachineIds":["69a58ba0-2944-4e24-b34f-32d1d1338155"],"Input":"{\"IdentityFile\":\"/home/cici/.ssh/id_rsa\",\"KnownHostsFile\":\"/home/cici/.ssh/known_hosts\"}"}""",
            TargetMachines: """["69a58ba0-2944-4e24-b34f-32d1d1338155"]""",
            Reason: "configure Git SSH identity for China to pull Box repositories",
            CreatedAt: new DateTime(2026, 11, 24, 7, 0, 0, DateTimeKind.Utc),
            Decision: DecisionState.Approved,
            ApproverId: "f591da20-f307-48ed-ab9c-9c03410d87b4",
            Automatic: false,
            DecidedAt: new DateTime(2026, 11, 24, 7, 3, 50, DateTimeKind.Utc),
            DecisionReason: "approve Git SSH identity for China",
            WorkflowId: Guid.Parse("3249337a-46f4-4deb-a0c7-8ab30a61755f"),
            ExpiresAt: new DateTime(2026, 11, 24, 11, 0, 0, DateTimeKind.Utc)
        );
    }

    [TestMethod]
    public void StatusShowsExpiredRequestWithExpiryDeadline()
    {
        var box = SampleLockbox() with { Decision = DecisionState.Expired, WorkflowId = null };
        var status = new LockboxStatus(box.LockboxId, "Requester", box.CreatedAt, box.Decision,
            box.DecidedAt, null, false, [], null, box.ExpiresAt) { Details = box };
        using var output = new StringWriter();
        DmsOutputWriter.Write(output, new DmsResponse { Data = status }, OutputFormat.Table,
            callstack: false, color: false, width: 80, lockboxStatus: true);
        var text = output.ToString();
        StringAssert.Contains(text, "Expired (no decision within 4 hours)");
        StringAssert.Contains(text, "Expires at");
        StringAssert.Contains(text, "2026-11-24 11:00:00 UTC");
        StringAssert.Contains(text, "System (automatic expiry)");
    }

    [TestMethod]
    public void LockboxDefaultTableHidesParametersAndTargetMachines()
    {
        var box = SampleLockbox();
        var response = new DmsResponse { Message = "Decision recorded.", Data = box };

        using var output = new StringWriter();
        DmsOutputWriter.Write(output, response, OutputFormat.Table, callstack: false, color: false, width: 120, verbose: false);
        var text = output.ToString();

        StringAssert.Contains(text, "lb/c522a0a4-e6d7-4379-8dda-9c50999efda3");
        StringAssert.Contains(text, "fca6e49e-65ed-4ee5-9f35-e28864279369");
        StringAssert.Contains(text, "machine.box.configure-git");
        StringAssert.Contains(text, "Approved");
        StringAssert.Contains(text, "3249337a-46f4-4deb-a0c7-8ab30a61755f");

        Assert.IsFalse(text.Contains("\nParameters\n", StringComparison.Ordinal), "Default output should not contain Parameters table header.");
        Assert.IsFalse(text.Contains("\nTargetMachines\n", StringComparison.Ordinal), "Default output should not contain TargetMachines table header.");
        Assert.IsFalse(text.Contains("\nMachineIds\n", StringComparison.Ordinal), "Default output should not contain nested MachineIds.");
        Assert.IsFalse(text.Contains("\nInput\n", StringComparison.Ordinal), "Default output should not contain nested Input.");
    }

    [TestMethod]
    public void LockboxVerboseTableIncludesParametersAndTargetMachines()
    {
        var box = SampleLockbox();
        var response = new DmsResponse { Message = "Decision recorded.", Data = box };

        using var output = new StringWriter();
        DmsOutputWriter.Write(output, response, OutputFormat.Table, callstack: false, color: false, width: 120, verbose: true);
        var text = output.ToString();

        StringAssert.Contains(text, "lb/c522a0a4-e6d7-4379-8dda-9c50999efda3");
        StringAssert.Contains(text, "Parameters");
        StringAssert.Contains(text, "TargetMachines");
        StringAssert.Contains(text, "MachineIds");
        StringAssert.Contains(text, "Input");
        StringAssert.Contains(text, "/home/cici/.ssh/id_rsa");
    }

    [TestMethod]
    [DataRow(OutputFormat.Table)]
    [DataRow(OutputFormat.Json)]
    [DataRow(OutputFormat.Csv)]
    public void LockboxOutputsExcludeRetiredFieldFromOlderControllers(OutputFormat format)
    {
        const string field = "LegacyApprovalWorkflowId";
        var legacyId = Guid.NewGuid();
        var details = SampleLockbox();
        var oldDetails = JObject.FromObject(details);
        Assert.IsNull(oldDetails[field]);
        oldDetails[field] = legacyId;
        var status = JObject.FromObject(new LockboxStatus(details.LockboxId, "Requester", details.CreatedAt,
            details.Decision, details.DecidedAt, "Reviewer", false, [], details.WorkflowId, details.ExpiresAt));
        status["Details"] = oldDetails.DeepClone();
        var page = new JObject { ["Entries"] = new JArray(oldDetails.DeepClone()) };
        foreach (var (data, isStatus) in new[] { (oldDetails, false), (status, true), (page, false) })
        {
            using var output = new StringWriter();
            DmsOutputWriter.Write(output, new DmsResponse { Message = "Lockbox read.", Data = data }, format,
                callstack: false, color: false, lockboxDetails: !isStatus, lockboxStatus: isStatus);
            Assert.DoesNotContain(field, output.ToString());
            Assert.DoesNotContain(legacyId.ToString(), output.ToString());
            StringAssert.Contains(output.ToString(), details.WorkflowId.ToString()!);
        }
    }

    [TestMethod]
    [DataRow("approve")]
    [DataRow("deny")]
    [DataRow("withdraw")]
    public async Task DecisionCommandsExposeVerboseOption(string action)
    {
        var result = await DmsCommandApp.Create().TestRunAsync(["lockbox", action, "--help"]);
        Assert.AreEqual(0, result.ProgramReturn, result.StdErr);
        StringAssert.Contains(result.StdOut, "--verbose");
        StringAssert.Contains(result.StdOut, "Include full execution parameters and target machines in the output.");
    }

    [TestMethod]
    public async Task GetCommandDoesNotNeedVerboseOption()
    {
        var result = await DmsCommandApp.Create().TestRunAsync(["lockbox", "get", "--help"]);
        Assert.AreEqual(0, result.ProgramReturn, result.StdErr);
        Assert.IsFalse(result.StdOut.Contains("--verbose", StringComparison.Ordinal));
    }

    [TestMethod]
    public void PendingReceiptTableOutputsUnwrappedApprovalUrl()
    {
        var id = LockboxId.Parse("lb/c522a0a4-e6d7-4379-8dda-9c50999efda3");
        const string endpoint = "https://dms.aiursoft.com";
        const string expectedUrl = "https://dms.aiursoft.com/Dms/Lockbox/c522a0a4-e6d7-4379-8dda-9c50999efda3";

        // Both server-provided ApprovalUrl and client-endpoint fallback must produce an unwrapped link even at narrow width.
        var serverReceipt = JObject.FromObject(new LockboxReceipt(id, null) { ApprovalUrl = expectedUrl });
        var legacyReceipt = JObject.FromObject(new LockboxReceipt(id, null));
        foreach (var (data, ep) in new[] { (serverReceipt, (string?)null), (legacyReceipt, endpoint) })
        {
            using var output = new StringWriter();
            DmsOutputWriter.Write(output, new DmsResponse { Data = data }, OutputFormat.Table,
                callstack: false, color: false, width: 60, controllerEndpoint: ep);
            var text = output.ToString();
            StringAssert.Contains(text, "Approval required. Share this link with an approver:");
            Assert.IsTrue(text.Split('\n', StringSplitOptions.TrimEntries).Contains(expectedUrl),
                $"Expected unwrapped URL line '{expectedUrl}' in:\n{text}");
        }
    }

    [TestMethod]
    public void PendingReceiptJsonAndCsvIncludeApprovalUrl()
    {
        var id = LockboxId.Parse("lb/c522a0a4-e6d7-4379-8dda-9c50999efda3");
        const string endpoint = "https://dms.aiursoft.com";
        const string expectedUrl = "https://dms.aiursoft.com/Dms/Lockbox/c522a0a4-e6d7-4379-8dda-9c50999efda3";

        using var jsonOutput = new StringWriter();
        DmsOutputWriter.Write(jsonOutput, new DmsResponse { Message = "Request completed.", Data = JObject.FromObject(new LockboxReceipt(id, null)) },
            OutputFormat.Json, callstack: false, color: false, controllerEndpoint: endpoint);
        var parsed = JObject.Parse(jsonOutput.ToString());
        Assert.AreEqual(expectedUrl, parsed["Data"]?["ApprovalUrl"]?.Value<string>());

        using var csvOutput = new StringWriter();
        DmsOutputWriter.Write(csvOutput, new DmsResponse { Message = "Request completed.", Data = JObject.FromObject(new LockboxReceipt(id, null)) },
            OutputFormat.Csv, callstack: false, color: false, controllerEndpoint: endpoint);
        StringAssert.Contains(csvOutput.ToString(), "ApprovalUrl");
        StringAssert.Contains(csvOutput.ToString(), expectedUrl);
    }

    [TestMethod]
    public void ApprovedReceiptOmitsApprovalUrl()
    {
        var receipt = new LockboxReceipt(LockboxId.Parse("lb/c522a0a4-e6d7-4379-8dda-9c50999efda3"), Guid.NewGuid());
        foreach (var format in new[] { OutputFormat.Table, OutputFormat.Json, OutputFormat.Csv })
        {
            using var output = new StringWriter();
            DmsOutputWriter.Write(output, new DmsResponse { Message = "Request completed.", Data = JObject.FromObject(receipt) }, format,
                callstack: false, color: false, controllerEndpoint: "https://dms.aiursoft.com");
            Assert.DoesNotContain("ApprovalUrl", output.ToString());
            Assert.DoesNotContain("/Dms/Lockbox/", output.ToString());
        }
    }

    [TestMethod]
    public void PendingStatusOutputsApprovalUrlAndApprovedStatusOmitsIt()
    {
        var box = SampleLockbox();
        const string endpoint = "https://dms.aiursoft.com";
        var expectedUrl = box.LockboxId.ApprovalUrl(endpoint);

        var pending = new LockboxStatus(box.LockboxId, "Requester", box.CreatedAt,
            DecisionState.Pending, null, null, false, [], null, box.ExpiresAt) { Details = box };
        using var pendingOutput = new StringWriter();
        DmsOutputWriter.Write(pendingOutput, new DmsResponse { Data = pending }, OutputFormat.Table,
            callstack: false, color: false, width: 60, lockboxStatus: true, controllerEndpoint: endpoint);
        Assert.IsTrue(pendingOutput.ToString().Split('\n', StringSplitOptions.TrimEntries).Contains(expectedUrl),
            $"Expected unwrapped URL line '{expectedUrl}' in:\n{pendingOutput}");

        var approved = new LockboxStatus(box.LockboxId, "Requester", box.CreatedAt,
            DecisionState.Approved, box.DecidedAt, "Reviewer", false, [], box.WorkflowId, box.ExpiresAt) { Details = box };
        using var approvedOutput = new StringWriter();
        DmsOutputWriter.Write(approvedOutput, new DmsResponse { Data = approved }, OutputFormat.Table,
            callstack: false, color: false, width: 60, lockboxStatus: true, controllerEndpoint: endpoint);
        Assert.DoesNotContain(expectedUrl, approvedOutput.ToString());
    }
}
