using System.Security.Cryptography;
using System.Text;
using Aiursoft.DMS.Client;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows;
using Aiursoft.DMS.Workflows.Operations;

namespace Aiursoft.DMS.Tests;

[TestClass]
public class MailcowWorkflowTests
{
    private const string DovecotContainerId = "1111111111111111111111111111111111111111111111111111111111111111";
    private const string OtherContainerId = "2222222222222222222222222222222222222222222222222222222222222222";

    private static async Task<OperationResult> RunAsync<TInput>(
        MachineWorkflowDefinition<TInput, OperationResult> definition,
        TInput input,
        OperationHost host,
        List<WorkflowEvent>? traces = null)
    {
        var registry = new MachineWorkflowRegistry();
        var agent = new AgentEnvironment(Guid.NewGuid(), "1.0.0", 0, 0, Operations: host);
        var workflow = registry.Create(definition.Name, definition.Serialize(input), agent);
        var context = new MachineWorkflowContext(
            Guid.NewGuid(),
            null,
            entry =>
            {
                traces?.Add(entry);
                return Task.CompletedTask;
            },
            agent,
            registry);
        return definition.ReadResult(await context.RunAsync(workflow, CancellationToken.None));
    }

    private static string Sha256Hex(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    [TestMethod]
    public void InputValidationRejectsUnsafeMailboxesFoldersAndArguments()
    {
        Assert.Throws<ArgumentException>(() => new MailcowSieveGetInput("-flag@example.com").Validate());
        Assert.Throws<ArgumentException>(() => new MailcowSieveGetInput("not-an-email").Validate());
        Assert.Throws<ArgumentException>(() => new MailcowSieveGetInput("user@example.com", Script: "../evil").Validate());
        Assert.Throws<ArgumentException>(() => new MailcowSieveGetInput("user@example.com", Container: "short").Validate());

        Assert.Throws<ArgumentException>(() => new MailcowInspectSenderInput("user@example.com", "bad sender").Validate());
        Assert.Throws<ArgumentException>(() => new MailcowInspectSenderInput("user@example.com", "sender@example.com", Limit: 0).Validate());
        Assert.Throws<ArgumentException>(() => new MailcowInspectSenderInput("user@example.com", "sender@example.com", Limit: 21).Validate());
        Assert.Throws<ArgumentException>(() => new MailcowInspectSenderInput("user@example.com", "sender@example.com", Folder: "INBOX/*").Validate());

        Assert.Throws<ArgumentException>(() => new MailcowMarkAsJunkInput("user@example.com", []).Validate());
        Assert.Throws<ArgumentException>(() => new MailcowMarkAsJunkInput("user@example.com", ["spam@example.com"], Folder: "INBOX/../Trash").Validate());
        Assert.Throws<ArgumentException>(() => new MailcowMarkAsJunkInput("user@example.com", ["spam@example.com"], Folder: "-bad").Validate());
        Assert.Throws<ArgumentException>(() => new MailcowMarkAsJunkInput("user@example.com", ["spam@example.com"], Folder: "INBOX", SourceFolder: "INBOX", MoveExisting: true).Validate());
        Assert.Throws<ArgumentException>(() => new MailcowMarkAsJunkInput("user@example.com", ["spam@example.com"], ExpectedSha256: "not-a-sha").Validate());

        // Same folder is allowed when MoveExisting is false
        new MailcowMarkAsJunkInput("user@example.com", ["spam@example.com"], Folder: "INBOX", SourceFolder: "INBOX", MoveExisting: false).Validate();

        Assert.Throws<ArgumentException>(() => new MailcowUnmarkJunkInput("user@example.com", ["spam@example.com"], Folder: "INBOX", RestoreFolder: "INBOX", MoveBack: true).Validate());
        Assert.Throws<ArgumentException>(() => new MailcowFolderRuleInput("user@example.com", "INBOX/Lockbox").Validate());
        Assert.Throws<ArgumentException>(() => new MailcowFolderRuleInput("user@example.com", "INBOX/Lockbox", SubjectContains: ["bad\nline"]).Validate());
        Assert.Throws<ArgumentException>(() => new MailcowFolderRuleInput("user@example.com", "INBOX", SubjectContains: ["[DMS]"], MoveExisting: true, SourceFolder: "INBOX").Validate());

        // Valid folder names with spaces (real Mailcow folder)
        new MailcowMarkAsJunkInput("anduin@aiursoft.com", ["ines@markelio.es"], Folder: "INBOX/From annoying person").Validate();
    }

    [TestMethod]
    public void SieveEditorAddsRemovesAndDeduplicatesPreservingStructure()
    {
        var initial = """
            require ["fileinto", "reject"];

            if address :is "from" [
              "alpha@example.net",
              "beta@example.net"
            ] {
              fileinto "INBOX/From annoying person";
              stop;
            }
            """;

        var summary = MailcowSieveEditor.SummarizeSenderRules(initial);
        Assert.HasCount(1, summary);
        Assert.AreEqual("INBOX/From annoying person", summary[0].Folder);
        Assert.AreEqual(2, summary[0].SenderCount);

        var added = MailcowSieveEditor.AddSenders(initial, "INBOX/From annoying person",
            ["ALPHA@example.net", "gamma@example.net"]);
        Assert.IsTrue(added.Changed);
        CollectionAssert.AreEqual(new[] { "gamma@example.net" }, added.AddedSenders.ToArray());
        CollectionAssert.AreEqual(new[] { "alpha@example.net" }, added.AlreadyPresentSenders.ToArray());
        Assert.AreEqual(3, added.TotalSendersInRule);
        StringAssert.Contains(added.Script, "\"gamma@example.net\"");
        StringAssert.Contains(added.Script, "require [\"fileinto\", \"reject\"];");

        // Re-adding the same sender is a no-op
        var idempotent = MailcowSieveEditor.AddSenders(added.Script, "INBOX/From annoying person", ["gamma@example.net"]);
        Assert.IsFalse(idempotent.Changed);
        Assert.HasCount(0, idempotent.AddedSenders);
        Assert.AreEqual(3, idempotent.TotalSendersInRule);

        // Removing two senders leaves one
        var removed = MailcowSieveEditor.RemoveSenders(added.Script, "INBOX/From annoying person",
            ["alpha@example.net", "missing@example.net", "gamma@example.net"]);
        Assert.IsTrue(removed.Changed);
        CollectionAssert.AreEqual(new[] { "alpha@example.net", "gamma@example.net" }, removed.RemovedSenders.ToArray());
        CollectionAssert.AreEqual(new[] { "missing@example.net" }, removed.NotFoundSenders.ToArray());
        Assert.AreEqual(1, removed.RemainingSendersInRule);
        StringAssert.Contains(removed.Script, "\"beta@example.net\"");
        Assert.IsFalse(removed.Script.Contains("alpha@example.net", StringComparison.OrdinalIgnoreCase));

        // Removing the final sender removes the entire if block cleanly
        var emptied = MailcowSieveEditor.RemoveSenders(removed.Script, "INBOX/From annoying person", ["beta@example.net"]);
        Assert.IsTrue(emptied.Changed);
        Assert.AreEqual(0, emptied.RemainingSendersInRule);
        Assert.IsFalse(emptied.Script.Contains("INBOX/From annoying person", StringComparison.Ordinal));
        StringAssert.Contains(emptied.Script, "require [\"fileinto\", \"reject\"];");
    }

    [TestMethod]
    public void SieveEditorHandlesSogoAnyOfSingleStringAndRequireUpgrade()
    {
        var sogoScript = """
            require "vacation";

            if anyof (address :is "from" "one@example.net", address :is "from" "two@example.net") {
              fileinto "INBOX/From annoying person";
            }
            """;

        var added = MailcowSieveEditor.AddSenders(sogoScript, "INBOX/From annoying person", ["three@example.net"]);
        Assert.IsTrue(added.Changed);
        StringAssert.Contains(added.Script, "require [\"vacation\", \"fileinto\"];");
        StringAssert.Contains(added.Script, "address :is \"from\" \"three@example.net\"");
        Assert.AreEqual(3, added.TotalSendersInRule);

        // Upsert managed folder rule, then replace it in place idempotently
        var upserted = MailcowSieveEditor.UpsertFolderRule(
            added.Script,
            "INBOX/Lockbox",
            fromAddresses: null,
            subjectContains: ["[DMS Lockbox]"]);
        Assert.IsTrue(upserted.Changed);
        Assert.IsFalse(upserted.ReplacedExisting);
        StringAssert.Contains(upserted.Script, "# dms-mailcow-folder-rule:start INBOX/Lockbox");
        StringAssert.Contains(upserted.Script, "header :contains \"subject\" [");
        StringAssert.Contains(upserted.Script, "\"[DMS Lockbox]\"");
        StringAssert.Contains(upserted.Script, "fileinto \"INBOX/Lockbox\";");

        var sameAgain = MailcowSieveEditor.UpsertFolderRule(
            upserted.Script,
            "INBOX/Lockbox",
            fromAddresses: null,
            subjectContains: ["[DMS Lockbox]"]);
        Assert.IsFalse(sameAgain.Changed);
        Assert.IsTrue(sameAgain.ReplacedExisting);

        var updatedRule = MailcowSieveEditor.UpsertFolderRule(
            upserted.Script,
            "INBOX/Lockbox",
            fromAddresses: ["dms@aiursoft.com"],
            subjectContains: ["[DMS Lockbox]", "[Lockbox]"]);
        Assert.IsTrue(updatedRule.Changed);
        Assert.IsTrue(updatedRule.ReplacedExisting);
        StringAssert.Contains(updatedRule.Script, "allof (");
        StringAssert.Contains(updatedRule.Script, "\"dms@aiursoft.com\"");
        StringAssert.Contains(updatedRule.Script, "\"[Lockbox]\"");
        // Original SOGo rule must still be intact
        StringAssert.Contains(updatedRule.Script, "three@example.net");
    }

    [TestMethod]
    public void MimeInspectorDecodesHeadersAndSanitizesOpaqueUrlTokens()
    {
        var rawHeaders =
            "From: \"=?UTF-8?B?SW5lcyBUZXN0?=\" <Ines@Markelio.ES>\r\n" +
            "Reply-To: reply@markelio.es\r\n" +
            "Return-Path: <bounce@markelio.es>\r\n" +
            "To: anduin@aiursoft.com\r\n" +
            "Subject: [DMS Lockbox]\r\n" +
            " =?UTF-8?Q?Approval_request_for_test?=\r\n" +
            "Date: Tue, 08 Dec 2026 10:00:00 +0000\r\n" +
            "Message-ID: <msg-1@markelio.es>\r\n" +
            "Authentication-Results: mail.aiursoft.com; spf=pass; dkim=pass; dmarc=pass\r\n" +
            "DKIM-Signature: v=1; a=rsa-sha256; d=markelio.es; s=s1; bh=abc; b=def\r\n" +
            "X-Spamd-Result: default: False [1.20 / 15.00]\r\n";

        var parsed = MailcowMimeInspector.ParseHeaders(rawHeaders);
        Assert.AreEqual("\"Ines Test\" <Ines@Markelio.ES>", parsed.From);
        CollectionAssert.AreEqual(new[] { "ines@markelio.es" }, parsed.FromAddresses.ToArray());
        Assert.AreEqual("[DMS Lockbox] Approval request for test", parsed.Subject);
        Assert.HasCount(1, parsed.AuthenticationResults);
        CollectionAssert.AreEqual(new[] { "d=markelio.es; s=s1; a=rsa-sha256" }, parsed.DkimSummaries.ToArray());
        Assert.AreEqual("default: False [1.20 / 15.00]", parsed.SpamdResult);

        var base64Html = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            "<a href=\"https://portal.example.com/reset/0123456789abcdef0123456789abcdef?token=supersecret&amp;user=alice\">Reset</a>"));
        var rawBody =
            "Content-Transfer-Encoding: quoted-printable\r\n\r\n" +
            "Visit https://tracker.example.net/c/AbCdEfGhIjKlMnOpQrStUvWxYz123456/click?id=3D999&sig=3Dsecret\r\n" +
            "Or mailto:unsubscribe@markelio.es?subject=secret\r\n" +
            "Ignore javascript:alert(1)\r\n" +
            "--boundary\r\n" +
            "Content-Type: text/html; charset=utf-8\r\n" +
            "Content-Transfer-Encoding: base64\r\n\r\n" +
            base64Html + "\r\n--boundary--";

        var links = MailcowMimeInspector.ExtractSanitizedLinks(rawBody);
        CollectionAssert.Contains(links.ToArray(), "https://tracker.example.net/c/<redacted>/click?id=<redacted>&sig=<redacted>");
        CollectionAssert.Contains(links.ToArray(), "mailto:unsubscribe@markelio.es");
        CollectionAssert.Contains(links.ToArray(), "https://portal.example.com/reset/<redacted>?token=<redacted>&user=<redacted>");
        Assert.IsFalse(links.Any(l => l.Contains("supersecret", StringComparison.Ordinal)));
        Assert.IsFalse(links.Any(l => l.Contains("999", StringComparison.Ordinal)));
        Assert.IsFalse(links.Any(l => l.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)));

        var plainLinks = MailcowMimeInspector.ExtractSanitizedLinks("Plain link: https://example.org/p?id=999&sig=abc");
        CollectionAssert.AreEqual(new[] { "https://example.org/p?id=<redacted>&sig=<redacted>" }, plainLinks.ToArray());
    }

    [TestMethod]
    public async Task SieveGetAndInspectSenderRunEndToEndWithAutoDiscoveredContainer()
    {
        var sieveScript = "require [\"fileinto\"];\n\nif address :is \"from\" [\n  \"spam@example.net\"\n] {\n  fileinto \"INBOX/From annoying person\";\n  stop;\n}\n";
        var host = CreateFakeMailcowHost(
            sieveScript: sieveScript,
            folders: ["INBOX", "INBOX/From annoying person", "Trash"],
            searchResults: [
                ("guid-inbox", 101, "From: Spammer <spam@example.net>\r\nSubject: Offer\r\nAuthentication-Results: spf=fail\r\n",
                    "Click https://phish.example.net/login?secret=topsecret123"),
                ("guid-trash", 202, "From: Spammer <spam@example.net>\r\nSubject: Second\r\n",
                    "No links here")
            ]);

        var sieveResult = await RunAsync(
            OperationsWorkflows.MailcowSieveGet,
            new MailcowSieveGetInput("anduin@aiursoft.com"),
            host);

        Assert.IsTrue(sieveResult.Complete);
        Assert.AreEqual(DovecotContainerId, sieveResult.Facts!.Value.GetProperty("Container").GetProperty("Id").GetString());
        Assert.AreEqual("sogo", sieveResult.Facts!.Value.GetProperty("ScriptName").GetString());
        Assert.AreEqual(Sha256Hex(sieveScript), sieveResult.Facts!.Value.GetProperty("ScriptSha256").GetString());
        Assert.AreEqual(3, sieveResult.Facts!.Value.GetProperty("Folders").GetArrayLength());

        var inspectResult = await RunAsync(
            OperationsWorkflows.MailcowInspectSender,
            new MailcowInspectSenderInput("anduin@aiursoft.com", "spam@example.net", Limit: 1, IncludeLinks: true),
            host);

        Assert.IsFalse(inspectResult.Complete); // 2 total matches > Limit 1
        Assert.AreEqual(2, inspectResult.Facts!.Value.GetProperty("TotalMatches").GetInt32());
        Assert.AreEqual(1, inspectResult.Facts!.Value.GetProperty("InspectedCount").GetInt32());
        Assert.AreEqual(1, inspectResult.Facts!.Value.GetProperty("FolderCounts").GetProperty("INBOX").GetInt32());
        Assert.AreEqual(1, inspectResult.Facts!.Value.GetProperty("FolderCounts").GetProperty("Trash").GetInt32());

        // Inspect with limit 10 checks sanitized links and never returns raw secret
        var fullInspect = await RunAsync(
            OperationsWorkflows.MailcowInspectSender,
            new MailcowInspectSenderInput("anduin@aiursoft.com", "spam@example.net", Limit: 10, IncludeLinks: true),
            host);
        Assert.IsTrue(fullInspect.Complete);
        var json = fullInspect.Facts!.Value.GetRawText();
        var links = fullInspect.Facts!.Value.GetProperty("Messages")
            .EnumerateArray()
            .SelectMany(m => m.GetProperty("SanitizedLinks").EnumerateArray().Select(l => l.GetString()!))
            .ToArray();
        CollectionAssert.Contains(links, "https://phish.example.net/login?secret=<redacted>");
        Assert.IsFalse(json.Contains("topsecret123", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task MarkAsJunkValidatesSieveMovesOnlyExactSendersAndVerifiesReadBack()
    {
        var initialSieve = "require [\"fileinto\"];\n\nif address :is \"from\" [\n  \"old@example.net\"\n] {\n  fileinto \"INBOX/From annoying person\";\n  stop;\n}\n";
        var state = new FakeMailcowState(
            initialSieve,
            ["INBOX", "INBOX/From annoying person"],
            [
                new FakeMessage("INBOX", "guid-inbox", 10, "From: Ines <ines@markelio.es>\r\nSubject: Pitch 1\r\n", "Hi"),
                // Substring trap: doveadm FROM search may return this, but exact From verification must NOT move it!
                new FakeMessage("INBOX", "guid-inbox", 11, "From: Other <not-ines@markelio.es>\r\nSubject: Legit\r\n", "Legit"),
                new FakeMessage("INBOX", "guid-inbox", 12, "From: ines@markelio.es\r\nSubject: Pitch 2\r\n", "Hi 2")
            ]);

        var result = await RunAsync(
            OperationsWorkflows.MailcowMarkAsJunk,
            new MailcowMarkAsJunkInput(
                "anduin@aiursoft.com",
                ["ines@markelio.es"],
                ExpectedSha256: Sha256Hex(initialSieve)),
            state.CreateHost());

        Assert.IsTrue(result.Complete);
        Assert.IsTrue(result.Facts!.Value.GetProperty("SieveChanged").GetBoolean());
        Assert.AreEqual(2, result.Facts!.Value.GetProperty("ValidationProbesPassed").GetInt32());
        Assert.AreEqual(2, result.Facts!.Value.GetProperty("MovedMessageCount").GetInt32());
        var movedUids = result.Facts!.Value.GetProperty("MovedUids").EnumerateArray().Select(e => e.GetUInt32()).ToArray();
        CollectionAssert.AreEqual(new uint[] { 10, 12 }, movedUids);

        // Verify UID 11 stayed in INBOX while 10 and 12 moved to target folder
        CollectionAssert.AreEqual(new uint[] { 11 }, state.Messages.Where(m => m.Folder == "INBOX").Select(m => m.Uid).ToArray());
        CollectionAssert.AreEqual(new uint[] { 10, 12 }, state.Messages.Where(m => m.Folder == "INBOX/From annoying person").Select(m => m.Uid).ToArray());
        StringAssert.Contains(state.SieveContent, "\"ines@markelio.es\"");
        Assert.IsFalse(state.SieveContent.StartsWith("sieve script:", StringComparison.Ordinal));
        var validationCmd = state.Commands.Single(c => c.Arguments.Contains("vmail") && c.Arguments.Contains("sh"));
        var dashDash = validationCmd.Arguments.ToList().IndexOf("--");
        Assert.IsGreaterThanOrEqualTo(0, dashDash);
        Assert.AreEqual("anduin@aiursoft.com", validationCmd.Arguments[dashDash + 1]);
    }

    [TestMethod]
    public async Task MarkAsJunkAbortsBeforeWriteOnMissingFolderShaMismatchConcurrencyOrValidationFailure()
    {
        var initialSieve = "require [\"fileinto\"];\n";

        // 1. Missing folder without --create-folder
        var missingFolder = new FakeMailcowState(initialSieve, ["INBOX"], []);
        var missingErr = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(
            OperationsWorkflows.MailcowMarkAsJunk,
            new MailcowMarkAsJunkInput("anduin@aiursoft.com", ["ines@markelio.es"], CreateFolder: false),
            missingFolder.CreateHost()));
        StringAssert.Contains(missingErr.Message, "does not exist");
        Assert.IsFalse(missingFolder.SievePutCalled);

        // 2. ExpectedSha256 mismatch
        var shaMismatch = new FakeMailcowState(initialSieve, ["INBOX", "INBOX/From annoying person"], []);
        var shaErr = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(
            OperationsWorkflows.MailcowMarkAsJunk,
            new MailcowMarkAsJunkInput("anduin@aiursoft.com", ["ines@markelio.es"], ExpectedSha256: new string('0', 64)),
            shaMismatch.CreateHost()));
        StringAssert.Contains(shaErr.Message, "SHA-256 mismatch");
        Assert.IsFalse(shaMismatch.SievePutCalled);

        // 3. Concurrent modification between validation and write
        var concurrent = new FakeMailcowState(initialSieve, ["INBOX", "INBOX/From annoying person"], [])
        {
            MutateOnValidation = true
        };
        var concErr = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(
            OperationsWorkflows.MailcowMarkAsJunk,
            new MailcowMarkAsJunkInput("anduin@aiursoft.com", ["ines@markelio.es"]),
            concurrent.CreateHost()));
        StringAssert.Contains(concErr.Message, "Concurrent modification detected");
        Assert.IsFalse(concurrent.SievePutCalled);

        // 4. Dry-run sieve-test failure aborts before doveadm sieve put
        var dryRunFail = new FakeMailcowState(initialSieve, ["INBOX", "INBOX/From annoying person"], [])
        {
            ForceDryRunFailure = true
        };
        var dryErr = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(
            OperationsWorkflows.MailcowMarkAsJunk,
            new MailcowMarkAsJunkInput("anduin@aiursoft.com", ["ines@markelio.es"]),
            dryRunFail.CreateHost()));
        StringAssert.Contains(dryErr.Message, "Sieve dry-run verification failed");
        Assert.IsFalse(dryRunFail.SievePutCalled);
    }

    [TestMethod]
    public async Task UnmarkJunkAndFolderRuleExecuteCleanly()
    {
        var initialSieve = "require [\"fileinto\"];\n\nif address :is \"from\" [\n  \"keep@example.net\",\n  \"unblock@example.net\"\n] {\n  fileinto \"INBOX/From annoying person\";\n  stop;\n}\n";
        var state = new FakeMailcowState(
            initialSieve,
            ["INBOX", "INBOX/From annoying person"],
            [
                new FakeMessage("INBOX/From annoying person", "guid-junk", 42, "From: unblock@example.net\r\nSubject: Sorry\r\n", "Hi"),
                new FakeMessage("INBOX", "guid-inbox", 50, "From: dms@aiursoft.com\r\nSubject: [DMS Lockbox]\r\n Request 123\r\n", "Approve"),
                new FakeMessage("INBOX", "guid-inbox", 51, "From: dms@aiursoft.com\r\nSubject: Regular mail\r\n", "Normal")
            ]);

        var unmark = await RunAsync(
            OperationsWorkflows.MailcowUnmarkJunk,
            new MailcowUnmarkJunkInput("anduin@aiursoft.com", ["unblock@example.net"], MoveBack: true),
            state.CreateHost());

        Assert.IsTrue(unmark.Complete);
        Assert.AreEqual(1, unmark.Facts!.Value.GetProperty("RemainingSendersInRule").GetInt32());
        Assert.AreEqual(1, unmark.Facts!.Value.GetProperty("MovedBackCount").GetInt32());
        Assert.AreEqual(2, unmark.Facts!.Value.GetProperty("ValidationProbesPassed").GetInt32()); // removed + retained
        Assert.IsTrue(state.Messages.Any(m => m.Uid == 42 && m.Folder == "INBOX"));

        var folderRule = await RunAsync(
            OperationsWorkflows.MailcowFolderRule,
            new MailcowFolderRuleInput(
                "anduin@aiursoft.com",
                "INBOX/Lockbox",
                SubjectContains: ["[DMS Lockbox]"],
                CreateFolder: true,
                MoveExisting: true),
            state.CreateHost());

        Assert.IsTrue(folderRule.Complete);
        Assert.IsTrue(folderRule.Facts!.Value.GetProperty("FolderCreated").GetBoolean());
        Assert.IsTrue(folderRule.Facts!.Value.GetProperty("SieveChanged").GetBoolean());
        Assert.AreEqual(1, folderRule.Facts!.Value.GetProperty("MovedMessageCount").GetInt32());
        CollectionAssert.Contains(state.Folders, "INBOX/Lockbox");
        Assert.IsTrue(state.Messages.Any(m => m.Uid == 50 && m.Folder == "INBOX/Lockbox"));
        Assert.IsTrue(state.Messages.Any(m => m.Uid == 51 && m.Folder == "INBOX"));
        StringAssert.Contains(state.SieveContent, "# dms-mailcow-folder-rule:start INBOX/Lockbox");
    }

    [TestMethod]
    public async Task ContainerDiscoveryFailsOnZeroOrMultipleCandidatesUnlessExplicitlySelected()
    {
        var zeroHost = new OperationHost(native: (_, _) =>
            Task.FromResult(new NativeResult(0, $"{OtherContainerId}\tnginx:latest\tweb\n", "")));
        var zeroErr = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(
            OperationsWorkflows.MailcowSieveGet,
            new MailcowSieveGetInput("anduin@aiursoft.com"),
            zeroHost));
        StringAssert.Contains(zeroErr.Message, "No running Mailcow Dovecot container");

        var multiHost = new OperationHost(native: (_, _) =>
            Task.FromResult(new NativeResult(0,
                $"{DovecotContainerId}\tmailcow/dovecot:2.3\tmailcowdockerized-dovecot-mailcow-1\n" +
                $"{OtherContainerId}\tmailcow/dovecot:2.3\tmailcowdockerized-dovecot-mailcow-2\n",
                "")));
        var multiErr = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(
            OperationsWorkflows.MailcowSieveGet,
            new MailcowSieveGetInput("anduin@aiursoft.com"),
            multiHost));
        StringAssert.Contains(multiErr.Message, "Pass --container to select one");
    }

    [TestMethod]
    public void ParseSieveGetOutputStripsDovecotPagerPrefixAndFormFeed()
    {
        const string rawScript = "require [\"fileinto\"];\n\nif address :is \"from\" \"a@b.test\" {\n  fileinto \"INBOX/Junk\";\n}\n";

        Assert.AreEqual(rawScript, MailcowOperations.ParseSieveGetOutput("sieve script:\n" + rawScript));
        Assert.AreEqual(rawScript, MailcowOperations.ParseSieveGetOutput("sieve script:\r\n" + rawScript.Replace("\n", "\r\n", StringComparison.Ordinal)));
        Assert.AreEqual(rawScript, MailcowOperations.ParseSieveGetOutput("sieve script:\n" + rawScript + "\f\n"));
        Assert.AreEqual(rawScript, MailcowOperations.ParseSieveGetOutput("sieve script:\n" + rawScript + "\f"));
        Assert.AreEqual(rawScript, MailcowOperations.ParseSieveGetOutput(rawScript));
        Assert.AreEqual("require [\"fileinto\"];\n", MailcowOperations.ParseSieveGetOutput("sieve script: require [\"fileinto\"];\n"));
        Assert.AreEqual(string.Empty, MailcowOperations.ParseSieveGetOutput("sieve script:"));
        Assert.AreEqual(string.Empty, MailcowOperations.ParseSieveGetOutput("sieve script:\n"));
    }

    [TestMethod]
    public async Task MarkAsJunkTracesSievecDiagnosticsOnCompilationFailure()
    {
        var initialSieve = "require [\"fileinto\"];\n";
        var state = new FakeMailcowState(initialSieve, ["INBOX", "INBOX/From annoying person"], [])
        {
            ForceSievecFailure = true
        };
        var traces = new List<WorkflowEvent>();

        var err = await Assert.ThrowsAsync<IOException>(() => RunAsync(
            OperationsWorkflows.MailcowMarkAsJunk,
            new MailcowMarkAsJunkInput("anduin@aiursoft.com", ["ines@markelio.es"]),
            state.CreateHost(),
            traces));

        StringAssert.Contains(err.Message, "89");
        Assert.IsFalse(state.SievePutCalled);
        Assert.IsTrue(traces.Any(t => t.Source == "stderr" && t.Message.Contains("failed to compile sieve script", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task CliExposesMailcowGroupSubcommandsAndAliases()
    {
        var cli = DmsCommandApp.Create();
        var groupHelp = await cli.TestRunAsync(["machine", "mailcow", "--help"]);
        Assert.AreEqual(0, groupHelp.ProgramReturn, groupHelp.StdErr);
        StringAssert.Contains(groupHelp.StdOut, "sieve-get");
        StringAssert.Contains(groupHelp.StdOut, "inspect-sender");
        StringAssert.Contains(groupHelp.StdOut, "mark-as-junk");
        StringAssert.Contains(groupHelp.StdOut, "unmark-junk");
        StringAssert.Contains(groupHelp.StdOut, "folder-rule");

        var markHelp = await cli.TestRunAsync(["machine", "mailcow", "mark-as-junk", "--help"]);
        var blockAliasHelp = await cli.TestRunAsync(["machine", "mailcow", "block-sender", "--help"]);
        Assert.AreEqual(0, blockAliasHelp.ProgramReturn, blockAliasHelp.StdErr);
        Assert.AreEqual(markHelp.StdOut, blockAliasHelp.StdOut);

        var unmarkHelp = await cli.TestRunAsync(["machine", "mailcow", "unmark-junk", "--help"]);
        var unblockAliasHelp = await cli.TestRunAsync(["machine", "mailcow", "unblock-sender", "--help"]);
        Assert.AreEqual(0, unblockAliasHelp.ProgramReturn, unblockAliasHelp.StdErr);
        Assert.AreEqual(unmarkHelp.StdOut, unblockAliasHelp.StdOut);
    }

    private sealed class FakeMessage(string folder, string mailboxGuid, uint uid, string headers, string body)
    {
        public string Folder { get; set; } = folder;
        public string MailboxGuid { get; set; } = mailboxGuid;
        public uint Uid { get; } = uid;
        public string Headers { get; } = headers;
        public string Body { get; } = body;
    }

    private sealed class FakeMailcowState(
        string initialSieve,
        IEnumerable<string> initialFolders,
        IEnumerable<FakeMessage> initialMessages)
    {
        public string SieveContent { get; private set; } = initialSieve;
        public List<string> Folders { get; } = [.. initialFolders];
        public List<FakeMessage> Messages { get; } = [.. initialMessages];
        public List<NativeCommand> Commands { get; } = [];
        public bool SievePutCalled { get; private set; }
        public bool MutateOnValidation { get; set; }
        public bool ForceDryRunFailure { get; set; }
        public bool ForceSievecFailure { get; set; }

        public OperationHost CreateHost() => new(native: (cmd, _) =>
        {
            Commands.Add(cmd);
            return Task.FromResult(Execute(cmd));
        });

        private NativeResult Execute(NativeCommand cmd)
        {
            if (cmd.Executable != "docker")
                return new NativeResult(1, "", $"Unexpected executable: {cmd.Executable}");

            var args = cmd.Arguments;
            if (args.Contains("ps") && !args.Contains("exec"))
            {
                return new NativeResult(0,
                    $"{DovecotContainerId}\tmailcow/dovecot:2.3\tmailcowdockerized-dovecot-mailcow-1\n",
                    "");
            }

            // Validation dry-run: docker exec -i -u vmail <id> sh -eu -c <script> -- <recipient> <probe1> ...
            if (args.Contains("vmail") && args.Contains("sh"))
            {
                var dashDash = args.ToList().IndexOf("--");
                var probeB64s = dashDash >= 0 ? args.Skip(dashDash + 2).ToArray() : [];
                var candidate = cmd.StandardInput ?? string.Empty;
                if (ForceSievecFailure || candidate.StartsWith("sieve script:", StringComparison.Ordinal))
                {
                    return new NativeResult(
                        89,
                        "",
                        "candidate: line 1: error: syntax error, unexpected ':', expecting ';'\n" +
                        "sievec(vmail): Fatal: failed to compile sieve script '/tmp/dms-sieve.fake/candidate.sieve'\n");
                }
                if (MutateOnValidation)
                    SieveContent += "\n# concurrent edit\n";

                var sb = new StringBuilder();
                foreach (var b64 in probeB64s)
                {
                    var rawMsg = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                    var headers = MailcowMimeInspector.ParseHeaders(rawMsg);
                    var matchedFolder = ForceDryRunFailure ? null : SimulateSieveRoute(candidate, headers);

                    sb.AppendLine("===DMS_PROBE_BEGIN===");
                    sb.AppendLine("Performed actions:");
                    if (matchedFolder != null)
                        sb.AppendLine($" * store message in folder: {matchedFolder}");
                    else
                        sb.AppendLine("  (none)");
                    sb.AppendLine();
                    sb.AppendLine("Implicit keep:");
                    sb.AppendLine(matchedFolder == null ? " * store message in folder: INBOX" : "  (none)");
                    sb.AppendLine("===DMS_PROBE_END===");
                }

                return new NativeResult(0, sb.ToString(), "");
            }

            var doveadmIdx = args.ToList().IndexOf("doveadm");
            if (doveadmIdx < 0)
                return new NativeResult(1, "", "Unsupported docker exec invocation");

            var sub = args.Skip(doveadmIdx + 1).ToArray();
            if (sub.Length >= 2 && sub[0] == "mailbox" && sub[1] == "list")
                return new NativeResult(0, string.Join('\n', Folders) + "\n", "");

            if (sub.Length >= 2 && sub[0] == "mailbox" && sub[1] == "create")
            {
                var folder = sub[^1];
                if (!Folders.Any(f => string.Equals(f, folder, StringComparison.Ordinal)))
                    Folders.Add(folder);
                return new NativeResult(0, "", "");
            }

            if (sub.Length >= 2 && sub[0] == "mailbox" && sub[1] == "status")
            {
                var lines = Folders.Select(f => $"{f} guid={GuidForFolder(f)}");
                return new NativeResult(0, string.Join('\n', lines) + "\n", "");
            }

            if (sub.Length >= 2 && sub[0] == "sieve" && sub[1] == "list")
                return new NativeResult(0, "sogo ACTIVE\n", "");

            if (sub.Length >= 2 && sub[0] == "sieve" && sub[1] == "get")
                return new NativeResult(0, "sieve script:\n" + SieveContent, "");

            if (sub.Length >= 2 && sub[0] == "sieve" && sub[1] == "put")
            {
                SievePutCalled = true;
                SieveContent = cmd.StandardInput ?? string.Empty;
                return new NativeResult(0, "", "");
            }

            if (sub.Length >= 1 && sub[0] == "search")
            {
                // doveadm search -u <mailbox> [mailbox <folder>] [FROM <sender> | SUBJECT <subj> | mailbox-guid <g> uid <set>]
                var query = sub.Skip(3).ToArray();
                IEnumerable<FakeMessage> candidates = Messages;
                for (var i = 0; i < query.Length; i++)
                {
                    if (query[i] == "mailbox" && i + 1 < query.Length)
                    {
                        var folder = query[++i];
                        candidates = candidates.Where(m => string.Equals(m.Folder, folder, StringComparison.Ordinal));
                    }
                    else if (query[i] == "mailbox-guid" && i + 1 < query.Length)
                    {
                        var guid = query[++i];
                        candidates = candidates.Where(m => string.Equals(m.MailboxGuid, guid, StringComparison.Ordinal));
                    }
                    else if (query[i] == "uid" && i + 1 < query.Length)
                    {
                        var uids = query[++i].Split(',').Select(uint.Parse).ToHashSet();
                        candidates = candidates.Where(m => uids.Contains(m.Uid));
                    }
                    else if (query[i] == "FROM" && i + 1 < query.Length)
                    {
                        var needle = query[++i];
                        // Intentionally substring match like real Dovecot doveadm search FROM!
                        candidates = candidates.Where(m => m.Headers.Contains(needle, StringComparison.OrdinalIgnoreCase));
                    }
                    else if (query[i] == "SUBJECT" && i + 1 < query.Length)
                    {
                        var needle = query[++i];
                        candidates = candidates.Where(m => m.Headers.Contains(needle, StringComparison.OrdinalIgnoreCase));
                    }
                }

                var output = string.Join('\n', candidates.Select(m => $"{m.MailboxGuid} {m.Uid}"));
                return new NativeResult(0, output.Length > 0 ? output + "\n" : "", "");
            }

            if (sub.Length >= 1 && sub[0] == "fetch")
            {
                var fields = sub[3];
                var guid = sub[5];
                var uid = uint.Parse(sub[7]);
                var msg = Messages.First(m => m.MailboxGuid == guid && m.Uid == uid);
                if (fields == "body")
                    return new NativeResult(0, $"body:\n{msg.Body}\n\f\n", "");

                var fetchOut =
                    $"uid: {msg.Uid}\n" +
                    $"guid: msg-guid-{msg.Uid}\n" +
                    $"flags: \\Seen\n" +
                    $"date.received: 2026-12-08 10:00:00\n" +
                    $"size.physical: 1024\n" +
                    $"hdr:\n{msg.Headers}\n\f\n";
                return new NativeResult(0, fetchOut, "");
            }

            if (sub.Length >= 1 && sub[0] == "move")
            {
                var targetFolder = sub[3];
                var guid = sub[5];
                var uids = sub[7].Split(',').Select(uint.Parse).ToHashSet();
                var targetGuid = GuidForFolder(targetFolder);
                foreach (var msg in Messages.Where(m => m.MailboxGuid == guid && uids.Contains(m.Uid)))
                {
                    msg.Folder = targetFolder;
                    msg.MailboxGuid = targetGuid;
                }
                return new NativeResult(0, "", "");
            }

            return new NativeResult(1, "", $"Unhandled doveadm command: {string.Join(' ', sub)}");
        }

        private static string GuidForFolder(string folder) => folder switch
        {
            "INBOX" => "guid-inbox",
            "INBOX/From annoying person" => "guid-junk",
            "Trash" => "guid-trash",
            _ => "guid-" + folder.Replace('/', '-').ToLowerInvariant()
        };

        private static string? SimulateSieveRoute(string script, MailcowMimeInspector.ParsedHeaders headers)
        {
            foreach (var rule in MailcowSieveEditor.SummarizeSenderRules(script))
            {
                if (headers.FromAddresses.Any(addr => rule.Senders.Contains(addr, StringComparer.OrdinalIgnoreCase)))
                    return rule.Folder;
            }

            // Simulate fenced managed folder rules
            var lines = script.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                const string prefix = "# dms-mailcow-folder-rule:start ";
                if (!lines[i].StartsWith(prefix, StringComparison.Ordinal)) continue;
                var folder = lines[i][prefix.Length..].Trim();
                var blockLines = new List<string>();
                for (var j = i + 1; j < lines.Length && !lines[j].StartsWith("# dms-mailcow-folder-rule:end ", StringComparison.Ordinal); j++)
                    blockLines.Add(lines[j]);
                var block = string.Join('\n', blockLines);
                if (block.Contains("header :contains \"subject\"", StringComparison.Ordinal) &&
                    headers.Subject != null &&
                    headers.Subject.Contains("[DMS Lockbox]", StringComparison.OrdinalIgnoreCase))
                {
                    return folder;
                }
            }

            return null;
        }
    }

    private static OperationHost CreateFakeMailcowHost(
        string sieveScript,
        IEnumerable<string> folders,
        IEnumerable<(string Guid, uint Uid, string Headers, string Body)> searchResults)
    {
        var messages = searchResults.Select(r => new FakeMessage(
            r.Guid == "guid-inbox" ? "INBOX" : "Trash",
            r.Guid,
            r.Uid,
            r.Headers,
            r.Body));
        return new FakeMailcowState(sieveScript, folders, messages).CreateHost();
    }
}
