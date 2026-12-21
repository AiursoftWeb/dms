using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Aiursoft.AiurProtocol;
using Aiursoft.AiurProtocol.Exceptions;
using Aiursoft.AiurProtocol.Services;
using Aiursoft.DMS.Agent;
using Aiursoft.DMS.Authorization;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.SDK;
using Aiursoft.DMS.Services.Authentication;
using Aiursoft.DMS.Services.Dms;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DMS.Tests.IntegrationTests;

[TestClass]
public class ArtifactWorkflowTests : TestBase
{
    [TestMethod]
    public async Task ArtifactListIsOpenAndReturnsOnlyTheOwnersPublishedUnexpiredMetadata()
    {
        var setup = await SetupAsync();
        var store = Server!.Services.GetRequiredService<DmsArtifactStore>();
        var configuration = Server.Services.GetRequiredService<IConfiguration>();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Array.Empty<byte>()));
        async Task<Guid> PublishAsync(string owner, string name, bool complete = true)
        {
            var reference = new ArtifactReference(Guid.NewGuid(), hash, 0, Name: name);
            await store.BeginUploadAsync(reference, owner, null, CancellationToken.None);
            if (complete) await store.CompleteUploadAsync(reference.Id, CancellationToken.None);
            return reference.Id;
        }

        var older = await PublishAsync(setup.User, "older.txt");
        var latest = await PublishAsync(setup.User, "latest.txt");
        await PublishAsync(setup.Reviewer, "reviewer-private.txt");
        await PublishAsync(setup.User, "unfinished.txt", complete: false);
        var expired = await PublishAsync(setup.User, "expired.txt");
        var manifest = Path.Combine(configuration["Dms:StatePath"]!, "artifacts", expired.ToString("N"), "artifact.json");
        await File.WriteAllTextAsync(manifest, JsonSerializer.Serialize(store.Get(expired) with { ExpiresAt = DateTime.UtcNow.AddDays(-1) }));

        await DatabaseAsync(async db =>
        {
            DmsTestPermissions.Set(db, setup.User, AppPermissionNames.CanReadDmsOperations, false);
            return await db.SaveChangesAsync();
        });

        var requestId = Guid.NewGuid();
        string[] args = ["artifact", "ls", "--dms-server-endpoint", Http.BaseAddress!.ToString(), "--api-key", setup.Key];
        var first = await Client.DmsCommandApp.Create().TestRunAsync([..args, "--limit", "1",
            "--output-format", "json", "--request-id", requestId.ToString()]);
        Assert.AreEqual(0, first.ProgramReturn, first.StdErr);
        var row = JArray.Parse(first.StdOut).Single();
        var artifact = row.ToObject<ArtifactListItem>()!;
        Assert.AreEqual(latest, artifact.Id);
        Assert.AreEqual("latest.txt", artifact.Name);
        Assert.AreEqual(0L, artifact.Bytes);
        Assert.IsTrue(artifact.ExpiresAt > DateTime.UtcNow);
        Assert.IsNull(row["Sha256"]);
        var box = await DatabaseAsync(db => db.Lockboxes.SingleAsync(item => item.ClientRequestId == requestId));
        Assert.AreEqual(RiskLevel.Open, box.Risk);
        Assert.AreEqual(DecisionState.Approved, box.Decision);
        Assert.IsTrue(box.Automatic);
        Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", setup.StrangerKey);
        foreach (var suffix in new[] { "", "/callstack" })
        {
            using var investigation = await Http.GetAsync($"/api/v1/dms/operations/{box.WorkflowId}{suffix}");
            Assert.AreEqual(HttpStatusCode.OK, investigation.StatusCode);
            Assert.DoesNotContain("latest.txt", await investigation.Content.ReadAsStringAsync());
        }
        using var otherResult = await Http.GetAsync($"/api/v1/dms/lockboxes/{new LockboxId(box.Id)}/result");
        Assert.AreEqual(HttpStatusCode.NotFound, otherResult.StatusCode);
        var second = await Client.DmsCommandApp.Create().TestRunAsync([..args, "--limit", "1", "--offset", "1", "--output-format", "csv"]);
        Assert.AreEqual(0, second.ProgramReturn, second.StdErr);
        StringAssert.Contains(second.StdOut, older.ToString());
        Assert.HasCount(2, second.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        var empty = await Client.DmsCommandApp.Create().TestRunAsync([..args, "--offset", "2", "--output-format", "json"]);
        Assert.AreEqual(0, empty.ProgramReturn, empty.StdErr);
        Assert.IsEmpty(JArray.Parse(empty.StdOut));

        var table = await Client.DmsCommandApp.Create().TestRunAsync(args);
        Assert.AreEqual(0, table.ProgramReturn, table.StdErr);
        StringAssert.Contains(table.StdOut, "latest.txt");
        Assert.DoesNotContain("reviewer-private.txt", table.StdOut);
        Assert.DoesNotContain("unfinished.txt", table.StdOut);
        Assert.DoesNotContain("expired.txt", table.StdOut);

        var denied = await Client.DmsCommandApp.Create().TestRunAsync(["artifact", "ls", "--dms-server-endpoint",
            Http.BaseAddress.ToString(), "--api-key", setup.ReviewerKey]);
        Assert.AreNotEqual(0, denied.ProgramReturn);
        Assert.IsTrue(string.IsNullOrWhiteSpace(denied.StdOut));

        await DatabaseAsync(async db =>
        {
            DmsTestPermissions.Set(db, setup.User, AppPermissionNames.CanReadDmsOperations);
            return await db.SaveChangesAsync();
        });
        var directory = Directory.CreateTempSubdirectory("dms-artifact-download-from-list-");
        try
        {
            var destination = Path.Combine(directory.FullName, artifact.Name);
            var download = await Client.DmsCommandApp.Create().TestRunAsync(["artifact", "download",
                "--id", artifact.Id.ToString(), "--file", destination, "--dms-server-endpoint", Http.BaseAddress!.ToString(),
                "--api-key", setup.Key]);
            Assert.AreEqual(0, download.ProgramReturn, download.StdErr);
            Assert.AreEqual(artifact.Bytes, new FileInfo(destination).Length);
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task DirectoryResultsUseOneRootIdForLargeBoundedListsEmptyDirectoriesAndFailures()
    {
        var setup = await SetupAsync();
        var secondKey = DmsKeyAuthenticationHandler.CreateKey(true);
        var second = new Machine { Name = "Second fixture", KeyHash = DmsKeyAuthenticationHandler.Hash(secondKey) };
        await DatabaseAsync(async db => { db.Machines.Add(second); return await db.SaveChangesAsync(); });

        var directory = Directory.CreateTempSubdirectory("dms-list-results-").FullName;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = stop.Token;
        using var firstJournal = new TaskJournal(Path.Combine(directory, "first-journal"));
        using var secondJournal = new TaskJournal(Path.Combine(directory, "second-journal"));
        var firstAgent = new AgentClient(Http.BaseAddress!, setup.AgentKey, firstJournal).RunAsync(stop.Token);
        var secondAgent = new AgentClient(Http.BaseAddress!, secondKey, secondJournal).RunAsync(stop.Token);
        try
        {
            var listing = Directory.CreateDirectory(Path.Combine(directory, "listing")).FullName;
            for (var i = 0; i < 56; i++)
                await File.WriteAllTextAsync(Path.Combine(listing, $"file-{i:D2}, \"quoted\".txt"), "123", stop.Token);
            var empty = Directory.CreateDirectory(Path.Combine(directory, "empty")).FullName;

            async Task<string> RunCliAsync(string key, params string[] args)
            {
                var output = await Client.DmsCommandApp.Create().TestRunAsync([.. args, "--dms-server-endpoint", Http.BaseAddress!.ToString(), "--api-key", key]);
                Assert.AreEqual(0, output.ProgramReturn, output.StdErr);
                return output.StdOut;
            }

            string[] SubmitArgs(string path, int limit, Guid requestId) =>
                ["machine", "filesystem", "ls", "--machine-id", setup.Machine.ToString(), second.Id.ToString(),
                    "--path", path, "--limit", limit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "--reason", "List fixture", "--request-id", requestId.ToString()];

            static string[] NextCommand(string output, string expected)
            {
                var line = output.Split('\n', StringSplitOptions.TrimEntries)
                    .Single(line => line.Contains(expected, StringComparison.Ordinal));
                return line[line.IndexOf("dms ", StringComparison.Ordinal)..].Split(' ')[1..];
            }

            async Task<Guid> RunListingAsync(string path, int limit = 200)
            {
                var requestId = Guid.NewGuid();
                var submission = SubmitArgs(path, limit, requestId);
                var receipt = await RunCliAsync(setup.Key, submission);
                var status = NextCommand(receipt, "dms lockbox status");
                var expectedApprovalUrl = LockboxId.Parse(status[^1]).ApprovalUrl(Http.BaseAddress!.ToString());
                StringAssert.Contains(receipt, expectedApprovalUrl);
                var waiting = await RunCliAsync(setup.Key, status);
                StringAssert.Contains(waiting, "Awaiting approval");
                StringAssert.Contains(waiting, expectedApprovalUrl);
                Assert.DoesNotContain("dms workflow result", waiting);
                var approval = await RunCliAsync(setup.ReviewerKey, "lockbox", "approve", "--id", status[^1]);
                var approved = await RunCliAsync(setup.Key, status);
                var resultCommand = NextCommand(approved, "dms workflow result");
                CollectionAssert.AreEqual(resultCommand, NextCommand(approval, "dms workflow result"));
                var id = Guid.Parse(resultCommand[^1]);
                var retry = await RunCliAsync(setup.Key, submission);
                CollectionAssert.AreEqual(resultCommand, NextCommand(retry, "dms workflow result"));
                var jsonReceipt = await RunCliAsync(setup.Key, [.. submission, "--output-format", "json"]);
                var receiptFields = JObject.Parse(jsonReceipt)["Data"]!.ToObject<LockboxReceipt>()!;
                Assert.AreEqual(id, receiptFields.WorkflowId);
                Assert.IsNull(receiptFields.ApprovalUrl);
                var jsonStatus = JObject.Parse(await RunCliAsync(setup.Key, [.. status, "--output-format", "json"]));
                Assert.IsNull(jsonStatus["Data"]!["Definition"]);
                var csvStatus = await RunCliAsync(setup.Key, [.. status, "--output-format", "csv"]);
                Assert.DoesNotContain("Definition", csvStatus.Split('\n')[0]);
                Assert.DoesNotContain("dms workflow result", csvStatus);
                while (true)
                {
                    var state = await DatabaseAsync(db => db.WorkflowRuns.AsNoTracking().Where(item => item.Id == id)
                        .Select(item => item.State).SingleAsync(token));
                    if (state.Terminal())
                    {
                        StringAssert.Contains(await RunCliAsync(setup.Key, resultCommand), "Second fixture");
                        return id;
                    }
                    await Task.Delay(100, token);
                }
            }

            string[] Args(Guid id, string format) => ["workflow", "result", id.ToString(), "--output-format", format,
                "--dms-server-endpoint", Http.BaseAddress!.ToString(), "--api-key", setup.Key];
            var root = await RunListingAsync(listing, 50);
            var json = await Client.DmsCommandApp.Create().TestRunAsync(Args(root, "json"));
            Assert.AreEqual(0, json.ProgramReturn, json.StdErr);
            var result = JObject.Parse(json.StdOut).ToObject<FilesystemListResult>()!;
            Assert.AreEqual(root, result.WorkflowId);
            Assert.HasCount(2, result.Machines);
            foreach (var machine in result.Machines)
            {
                Assert.AreEqual(false, machine.Complete);
                Assert.HasCount(50, machine.Entries!);
                Assert.AreEqual(3L, machine.Entries![0].Bytes);
                Assert.IsNull(await DatabaseAsync(async db => OperationsWorkflows.FilesystemLs.ReadResult(
                    await db.WorkflowRuns.Where(item => item.Id == machine.WorkflowId).Select(item => item.Result).SingleAsync()).Facts));
            }
            var csv = await Client.DmsCommandApp.Create().TestRunAsync(Args(root, "csv"));
            Assert.AreEqual(0, csv.ProgramReturn, csv.StdErr);
            StringAssert.Contains(csv.StdOut, "\"\"quoted\"\"");
            StringAssert.Contains(csv.StdErr, "listing incomplete");
            Assert.HasCount(101, csv.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries));

            var emptyTable = await Client.DmsCommandApp.Create().TestRunAsync(Args(await RunListingAsync(empty), "table"));
            Assert.AreEqual(0, emptyTable.ProgramReturn, emptyTable.StdErr);
            StringAssert.Contains(emptyTable.StdOut, "Second fixture");
            StringAssert.Contains(emptyTable.StdOut, "empty directory");
            var failure = await Client.DmsCommandApp.Create().TestRunAsync(Args(await RunListingAsync(Path.Combine(directory, "missing")), "table"));
            Assert.AreEqual(0, failure.ProgramReturn, failure.StdErr);
            StringAssert.Contains(failure.StdOut, "[Failed] no directory result");

            var pending = NextCommand(await RunCliAsync(setup.Key, SubmitArgs(empty, 50, Guid.NewGuid())), "dms lockbox status");
            await RunCliAsync(setup.ReviewerKey, "lockbox", "deny", "--id", pending[^1]);
            var rejected = await RunCliAsync(setup.Key, pending);
            StringAssert.Contains(rejected, "Rejected");
            Assert.DoesNotContain("dms workflow result", rejected);

            await DatabaseAsync(async db =>
            {
                DmsTestPermissions.Set(db, setup.User, AppPermissionNames.CanReadDmsOperations, false);
                return await db.SaveChangesAsync();
            });
            var denied = await Client.DmsCommandApp.Create().TestRunAsync(Args(root, "json"));
            Assert.AreNotEqual(0, denied.ProgramReturn);
            Assert.IsTrue(string.IsNullOrWhiteSpace(denied.StdOut));
        }
        finally
        {
            await stop.CancelAsync();
            try { await Task.WhenAll(firstAgent, secondAgent); }
            catch (OperationCanceledException) { }
            Directory.Delete(directory, true);
        }
    }

    [TestMethod]
    public async Task ScriptSubmissionRetriesReuseFrozenBytesAndTheWebReviewerCanInspectThem()
    {
        var setup = await SetupAsync(); var directory = Directory.CreateTempSubdirectory("dms-script-review-").FullName;
        try
        {
            await DatabaseAsync(async db =>
            {
                DmsTestPermissions.Set(db, setup.User, DmsPermissions.Request(RiskLevel.VeryHigh), false);
                DmsTestPermissions.Set(db, setup.Reviewer, DmsPermissions.Approve(RiskLevel.VeryHigh), false);
                return await db.SaveChangesAsync();
            });
            var source = Path.Combine(directory, "approved.sh"); var original = "printf '%s\\n' '<script>alert(1)</script>'\n";
            await File.WriteAllTextAsync(source, original); var requestId = Guid.NewGuid();
            string[] args = ["machine", "system", "execute-script", "--language", "bash", "--script-file", source,
                "--machine-id", setup.Machine.ToString(), "--request-id", requestId.ToString(), "--reason", "Inspect the exact frozen source",
                "--dms-server-endpoint", Http.BaseAddress!.ToString(), "--api-key", setup.Key];
            Assert.AreEqual(0, (await Client.DmsCommandApp.Create().TestRunAsync(args)).ProgramReturn);
            Assert.AreEqual(0, (await Client.DmsCommandApp.Create().TestRunAsync(args)).ProgramReturn);
            var box = await DatabaseAsync(db => db.Lockboxes.SingleAsync(l => l.ClientRequestId == requestId));
            Assert.AreEqual(RiskLevel.High, box.Risk);
            Assert.AreEqual(DecisionState.Pending, box.Decision);
            var request = JsonSerializer.Deserialize<OperationRequest>(box.Parameters)!;
            var input = OperationsWorkflows.SystemExecuteScript.ReadInput(request.Input);
            using (var scope = Server!.Services.CreateScope())
            {
                var record = scope.ServiceProvider.GetRequiredService<DmsArtifactStore>().Get(input.Artifact.Id);
                Assert.IsTrue(record.AuditInput); Assert.IsTrue(record.ExpiresAt > DateTime.UtcNow.AddYears(1));
            }
            await File.WriteAllTextAsync(source, "printf 'changed after submission'\n");
            Assert.AreNotEqual(0, (await Client.DmsCommandApp.Create().TestRunAsync(args)).ProgramReturn);
            Assert.AreEqual(1, await DatabaseAsync(db => db.Lockboxes.CountAsync(l => l.ClientRequestId == requestId)));
            Assert.AreEqual(0, await DatabaseAsync(db => db.WorkflowRuns.CountAsync(r => r.IsMachineTask && r.LockboxId == box.Id)));
            await LoginAsAdmin();
            var lockbox = await Http.GetAsync("/Dms/Lockbox?id=" + box.Id); Assert.AreEqual(HttpStatusCode.OK, lockbox.StatusCode);
            StringAssert.Contains(await lockbox.Content.ReadAsStringAsync(), input.Artifact.Id.ToString());
            var preview = await Http.GetAsync("/Dms/Artifact?id=" + input.Artifact.Id); Assert.AreEqual(HttpStatusCode.OK, preview.StatusCode);
            var html = await preview.Content.ReadAsStringAsync(); StringAssert.Contains(html, "&lt;script&gt;");
            Assert.DoesNotContain("<script>alert(1)</script>", html); Assert.DoesNotContain("changed after submission", html);
            var download = await Http.GetAsync("/Dms/DownloadArtifact?id=" + input.Artifact.Id);
            Assert.AreEqual(HttpStatusCode.OK, download.StatusCode); Assert.AreEqual(original, await download.Content.ReadAsStringAsync());
            Assert.AreEqual("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
            using var approvalScope = Server.Services.CreateScope();
            var workflows = approvalScope.ServiceProvider.GetRequiredService<WorkflowService>();
            var approved = await workflows.DecideAsync(setup.Reviewer, box.Id, true, "Reviewed the frozen script");
            Assert.AreEqual(DecisionState.Approved, approved.Decision);
            Assert.IsNotNull(approved.WorkflowId);
        }
        finally { Directory.Delete(directory, true); }
    }

    [TestMethod]
    public async Task InvalidArtifactManifestsAndOffsetsReturnBadRequest()
    {
        var setup = await SetupAsync(); Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", setup.Key);
        foreach (var json in new[] { "null", "{", "{}", "{\"Length\":-1}" })
        {
            using var response = await Http.PostAsync("/api/v1/dms/artifacts/uploads", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, json);
        }
        foreach (var query in new[] { "", "?offset=invalid", "?offset=-1" })
        {
            using var response = await Http.PutAsync("/api/v1/dms/artifacts/uploads/" + Guid.NewGuid() + query, new ByteArrayContent([]));
            Assert.IsTrue(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound);
        }
    }
    private Task<T> DatabaseAsync<T>(Func<TemplateDbContext, Task<T>> action) => Server!.Services.GetRequiredService<ControllerGate>().RunAsync(async () =>
    {
        using var scope = Server.Services.CreateScope(); return await action(scope.ServiceProvider.GetRequiredService<TemplateDbContext>());
    });
    private async Task<(string User, string Reviewer, string Key, string ReviewerKey, string StrangerKey, Guid Machine, string AgentKey)> SetupAsync()
    {
        return await DatabaseAsync(async db =>
        {
            var users = Enumerable.Range(0, 3).Select(i => new User { UserName = "artifact-" + i + "-" + Guid.NewGuid().ToString("N"), DisplayName = "Artifact fixture" }).ToArray();
            var keys = users.Select(_ => DmsKeyAuthenticationHandler.CreateKey(false)).ToArray(); var agent = DmsKeyAuthenticationHandler.CreateKey(true);
            var machine = new Machine { Name = "Artifact test", KeyHash = DmsKeyAuthenticationHandler.Hash(agent) }; db.Machines.Add(machine); db.Users.AddRange(users);
            for (var i = 0; i < users.Length; i++)
            {
                db.PersonalApiKeys.Add(new PersonalApiKey { UserId = users[i].Id, Name = "Fixture", KeyHash = DmsKeyAuthenticationHandler.Hash(keys[i]), ExpiresAt = DateTime.UtcNow.AddHours(1) });
                foreach (var risk in Enum.GetValues<RiskLevel>()) DmsTestPermissions.Risk(db, users[i].Id, risk, request: i != 1, approve: i == 1);
            }
            await db.SaveChangesAsync(); return (users[0].Id, users[1].Id, keys[0], keys[1], keys[2], machine.Id, agent);
        });
    }
    private async Task<LockboxRequest> SubmitAsync<T>(string user, MachineWorkflowDefinition<T, OperationResult> definition, T input, Guid machine)
    {
        using var scope = Server!.Services.CreateScope(); return await scope.ServiceProvider.GetRequiredService<WorkflowService>().SubmitAsync(user, definition.Request(input, "Artifact acceptance", [machine]));
    }
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SoapWorkflowsFreezeBothArtifactsAndWriteTestsRequireApproval(bool includeOtherNamespaceAndValueKinds)
    {
        var setup = await SetupAsync();
        var store = Server!.Services.GetRequiredService<DmsArtifactStore>();
        async Task<ArtifactReference> PublishAsync(string owner, string name, string text)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            var reference = new ArtifactReference(Guid.NewGuid(), Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length, Name: name);
            await store.BeginUploadAsync(reference, owner, null, CancellationToken.None);
            using var body = new MemoryStream(bytes);
            await store.AppendUploadAsync(reference.Id, 0, body, CancellationToken.None);
            await store.CompleteUploadAsync(reference.Id, CancellationToken.None);
            return reference;
        }

        var rows = includeOtherNamespaceAndValueKinds ? """
            <row><other:status>not the requested field</other:status></row>
            <row><status xsi:nil="true" /><status xsi:nil="1" /></row>
            <row><status> </status></row>
            """ : "<row/>";
        var owned = await PublishAsync(setup.User, "response.xml", $"""
            <response xmlns="https://fixture.example/results" xmlns:r="https://fixture.example/results"
                      xmlns:other="urn:other" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
              <row><r:status>ok</r:status></row>
              {rows}
            </response>
            """);
        var privateSchema = await PublishAsync(setup.Reviewer, "schema.xsd", "<schema/>");
        var args = await PublishAsync(setup.User, "args.json", "{}");
        await DatabaseAsync(async db =>
        {
            DmsTestPermissions.Risk(db, setup.User, RiskLevel.High, request: true, automatic: true);
            return await db.SaveChangesAsync();
        });
        using var scope = Server.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<WorkflowService>();
        var deniedValidation = await Assert.ThrowsAsync<DmsException>(() => service.SubmitAsync(setup.User,
            SoapWorkflows.ValidateXml.Request(new XmlValidateInput(owned, privateSchema), "Check both owners")));
        Assert.AreEqual(403, deniedValidation.StatusCode);
        var deniedDiff = await Assert.ThrowsAsync<DmsException>(() => service.SubmitAsync(setup.User,
            SoapWorkflows.DiffWsdl.Request(new SoapDiffInput(owned, privateSchema), "Check both owners")));
        Assert.AreEqual(403, deniedDiff.StatusCode);
        var write = await service.SubmitAsync(setup.User, SoapWorkflows.CallTest.Request(new SoapCallInput("fixture", "Write", args),
            "Test approval", [setup.Machine]));
        Assert.AreEqual(DecisionState.Pending, write.Decision);
        Assert.IsNull(write.WorkflowId);

        var assertion = await service.SubmitAsync(setup.User, SoapWorkflows.AssertField.Request(
            new XmlAssertInput(owned, "/{https://fixture.example/results}response/{https://fixture.example/results}row/{https://fixture.example/results}status", "nonempty"),
            "Check each matching parent"));
        assertion = await service.DecideAsync(setup.Reviewer, assertion.Id, true, "Approved field check");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var run = await DatabaseAsync(db => db.WorkflowRuns.AsNoTracking().SingleAsync(r => r.Id == assertion.WorkflowId));
            if (run.State.Terminal())
            {
                Assert.AreEqual(RunState.Warning, run.State, run.Result);
                var expected = includeOtherNamespaceAndValueKinds ? new XmlAssertResult(false, 4, 1, 1, 1, 1, Parents: 4, Missing: 1)
                    : new XmlAssertResult(false, 1, 0, 0, 1, 1, Parents: 2, Missing: 1);
                Assert.AreEqual(expected, SoapWorkflows.AssertField.ReadResult(run.Result));
                break;
            }
            await Task.Delay(100, deadline.Token);
        }
    }

    [TestMethod]
    public async Task ApprovedSoapFetchAndQueryUseAnAgentAndProduceDownloadableArtifacts()
    {
        var setup = await SetupAsync();
        var directory = Directory.CreateTempSubdirectory("dms-soap-roundtrip-");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = stop.Token;
        Task? agentLoop = null;
        var journal = new TaskJournal(Path.Combine(directory.FullName, "journal"));
        const string ns = "http://schemas.xmlsoap.org/soap/envelope/";
        using var handler = new SoapFixtureHandler($"<s:Envelope xmlns:s='{ns}'><s:Body><LookupResponse><NewField>ok</NewField><Password>fixture-private</Password></LookupResponse></s:Body></s:Envelope>");
        try
        {
            const string endpoint = "https://soap.example.invalid/service";
            var profile = new Workflows.SoapServiceProfile
            {
                Environment = "test",
                Wsdl = endpoint + "?wsdl",
                WsdlDependencies = [endpoint + "?xsd=1"],
                Endpoint = endpoint,
                Operations = new()
                {
                    ["Lookup"] = new("read-only", "", $"<s:Envelope xmlns:s='{ns}'><s:Body><Lookup><Id>{{{{id}}}}</Id></Lookup></s:Body></s:Envelope>",
                        new() { ["id"] = new("string", MaxLength: 32) })
                }
            };
            var runtime = new Workflows.SoapAgentRuntime(_ => Task.FromResult(new Workflows.SoapProfileFile(new() { ["sample"] = profile })),
                handler.CreateClient);
            agentLoop = new AgentClient(Http.BaseAddress!, setup.AgentKey, journal,
                new Workflows.MachineWorkflowRegistry(runtime)).RunAsync(token);

            var argsPath = Path.Combine(directory.FullName, "args.json");
            await File.WriteAllTextAsync(argsPath, "{\"id\":\"112233\"}", stop.Token);
            var files = new DmsArtifactClient(Http.BaseAddress!.ToString(), setup.Key);
            var args = await files.UploadAsync(argsPath, "args.json", "file", stop.Token);
            using var scope = Server!.Services.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<WorkflowService>();
            var fetch = await service.SubmitAsync(setup.User, SoapWorkflows.FetchWsdl.Request(new("sample"),
                "Fetch the test fixture WSDL", [setup.Machine]));
            Assert.AreEqual(0, handler.Requests);
            fetch = await service.DecideAsync(setup.Reviewer, fetch.Id, true, "Approved one contract fetch");
            var fetchChild = (await WaitAsync(fetch.WorkflowId!.Value)).Single(run => run.Definition == SoapWorkflows.FetchWsdl.Name);
            Assert.AreEqual(setup.Machine, fetchChild.MachineId);
            Assert.AreEqual(RunState.Succeeded, fetchChild.State, fetchChild.Result);
            var fetched = SoapWorkflows.FetchWsdl.ReadResult(fetchChild.Result);
            var bundlePath = Path.Combine(directory.FullName, "soap-contract.json");
            await files.DownloadAsync(fetched.Artifact, bundlePath, token: stop.Token);
            var bundle = JsonSerializer.Deserialize<SoapContractBundle>(await File.ReadAllTextAsync(bundlePath, stop.Token))!;
            Assert.AreEqual(endpoint + "?wsdl", bundle.Root);
            Assert.AreEqual(2, fetched.DocumentCount);
            CollectionAssert.AreEquivalent(new[] { endpoint + "?wsdl", endpoint + "?xsd=1" }, bundle.Documents.Keys.ToArray());

            var query = await service.SubmitAsync(setup.User, SoapWorkflows.Query.Request(new SoapCallInput("sample", "Lookup", args),
                "Query only the test fixture", [setup.Machine]));
            Assert.AreEqual(2, handler.Requests);
            query = await service.DecideAsync(setup.Reviewer, query.Id, true, "Approved one query");
            var runs = await WaitAsync(query.WorkflowId!.Value);
            var child = runs.Single(run => run.Definition == SoapWorkflows.Query.Name);
            Assert.AreEqual(RunState.Succeeded, child.State, child.Result);
            var artifact = SoapWorkflows.Query.ReadResult(child.Result).Artifact!;
            var outputPath = Path.Combine(directory.FullName, "response.xml");
            await files.DownloadAsync(artifact, outputPath, token: stop.Token);
            var xml = await File.ReadAllTextAsync(outputPath, stop.Token);
            StringAssert.Contains(xml, "<NewField>ok</NewField>");
            Assert.DoesNotContain("fixture-private", xml);

            var assertion = await service.SubmitAsync(setup.User, SoapWorkflows.AssertField.Request(
                new(artifact, $"/{{{ns}}}Envelope/{{{ns}}}Body/LookupResponse/NewField", "equals:ok"), "Check the saved field"));
            assertion = await service.DecideAsync(setup.Reviewer, assertion.Id, true, "Approved offline check");
            var asserted = (await WaitAsync(assertion.WorkflowId!.Value)).Single();
            Assert.AreEqual(RunState.Succeeded, asserted.State, asserted.Result);
            Assert.IsTrue(SoapWorkflows.AssertField.ReadResult(asserted.Result).Passed);
            Assert.AreEqual(3, handler.Requests);

            async Task<List<WorkflowRun>> WaitAsync(Guid root)
            {
                while (true)
                {
                    var tree = await DatabaseAsync(db => db.WorkflowRuns.AsNoTracking().Where(run => run.RootId == root).ToListAsync(token));
                    if (tree.Single(run => run.Id == root).State.Terminal()) return tree;
                    await Task.Delay(100, token);
                }
            }
        }
        finally
        {
            try
            {
                await stop.CancelAsync();
                if (agentLoop is not null) { try { await agentLoop; } catch (OperationCanceledException) { } }
            }
            finally
            {
                journal.Dispose();
                directory.Delete(recursive: true);
            }
        }
    }

    private sealed class SoapFixtureHandler(string response) : HttpMessageHandler
    {
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);

        public HttpClient CreateClient() => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref _requests);
            if (request.Method == HttpMethod.Get)
            {
                var metadata = request.RequestUri!.AbsoluteUri switch
                {
                    "https://soap.example.invalid/service?wsdl" => """
                        <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:xs="http://www.w3.org/2001/XMLSchema">
                          <types><xs:schema><xs:include schemaLocation="?xsd=1" /></xs:schema></types>
                        </definitions>
                        """,
                    "https://soap.example.invalid/service?xsd=1" => "<schema xmlns='http://www.w3.org/2001/XMLSchema' />",
                    _ => throw new AssertFailedException("Unexpected SOAP metadata URL.")
                };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(metadata) };
            }
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual("https://soap.example.invalid/service", request.RequestUri!.AbsoluteUri);
            StringAssert.Contains(await request.Content!.ReadAsStringAsync(token), "<Id>112233</Id>");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response) };
        }
    }

    [TestMethod]
    public async Task RealHttpChunkUploadDownloadAndReviewerAccessFollowFrozenRequestOwnership()
    {
        var setup = await SetupAsync(); var path = Directory.CreateTempSubdirectory("dms-artifact-http-").FullName;
        try
        {
            var source = Path.Combine(path, "large.bin"); var bytes = RandomNumberGenerator.GetBytes(17 * 1024 * 1024 + 31); await File.WriteAllBytesAsync(source, bytes);
            var artifacts = new DmsArtifactClient(Http.BaseAddress!.ToString(), setup.Key);
            var reference = await artifacts.UploadAsync(source, "large.bin", "file"); Assert.AreEqual(bytes.Length, reference.Length);
            var downloaded = Path.Combine(path, "downloaded.bin"); await artifacts.DownloadAsync(reference, downloaded);
            Assert.AreEqual(reference.Sha256, Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(downloaded))));
            Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", setup.StrangerKey);
            Assert.AreEqual(HttpStatusCode.Forbidden, (await Http.GetAsync("/api/v1/dms/artifacts/" + reference.Id + "/content")).StatusCode);
            var import = new ImportPathInput(reference, Path.Combine(path, "unapproved-target"));
            Assert.AreEqual(403, (await Assert.ThrowsAsync<DmsException>(() => SubmitAsync(setup.Reviewer, OperationsWorkflows.FilesystemImport, import, setup.Machine))).StatusCode);
            using (var provider = new ServiceCollection().AddLogging().AddAiurProtocolClient().BuildServiceProvider())
            {
                var other = new DmsApiClient(provider.GetRequiredService<AiurProtocolClient>(), Http.BaseAddress.ToString(), setup.StrangerKey);
                await Assert.ThrowsAsync<AiurUnexpectedServerResponseException>(() => other.SubmitAsync(OperationsWorkflows.FilesystemImport, import, "Cannot steal another user's artifact", [setup.Machine]));
            }
            Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", setup.ReviewerKey);
            Assert.AreEqual(HttpStatusCode.Forbidden, (await Http.GetAsync("/api/v1/dms/artifacts/" + reference.Id + "/content")).StatusCode);
            var box = await SubmitAsync(setup.User, OperationsWorkflows.FilesystemImport, import, setup.Machine); Assert.AreEqual(DecisionState.Pending, box.Decision);
            var review = await Http.GetAsync("/api/v1/dms/artifacts/" + reference.Id + "/content"); Assert.AreEqual(HttpStatusCode.OK, review.StatusCode);
            Assert.AreEqual(reference.Length, (await review.Content.ReadAsByteArrayAsync()).LongLength);
            Assert.IsFalse(File.Exists(import.Path));
            Assert.AreEqual(0, await DatabaseAsync(db => db.WorkflowRuns.CountAsync(r => r.LockboxId == box.Id && r.IsMachineTask)));
        }
        finally { Directory.Delete(path, true); }
    }
    [TestMethod]
    public async Task ApprovedExportUsesActualAgentOutboundHttpAndPreservesWorkflowIdentity()
    {
        var setup = await SetupAsync(); var path = Directory.CreateTempSubdirectory("dms-artifact-agent-").FullName;
        var journalPath = Path.Combine(path, "journal"); var journal = new TaskJournal(journalPath);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45)); Task? running = null;
        try
        {
            var source = Path.Combine(path, "source.bin"); var bytes = RandomNumberGenerator.GetBytes(9 * 1024 * 1024 + 7); await File.WriteAllBytesAsync(source, bytes);
            if (OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(path, (UnixFileMode)0x1ED);
                File.SetUnixFileMode(source, (UnixFileMode)0x1A4);
            }
            var box = await SubmitAsync(setup.User, OperationsWorkflows.FilesystemExport, new ExportPathInput(source), setup.Machine);
            using (var scope = Server!.Services.CreateScope())
            {
                box = await scope.ServiceProvider.GetRequiredService<WorkflowService>().DecideAsync(setup.Reviewer, box.Id, true, "Export exactly this fixture file");
            }
            running = new AgentClient(Http.BaseAddress!, setup.AgentKey, journal).RunAsync(stop.Token);
            List<WorkflowRun> tree;
            while (true)
            {
                tree = await DatabaseAsync(db => db.WorkflowRuns.AsNoTracking().Where(r => r.RootId == box.WorkflowId).ToListAsync(stop.Token));
                if (tree.Single(r => r.Id == box.WorkflowId).State.Terminal()) break;
                await Task.Delay(100, stop.Token);
            }
            Assert.AreEqual(RunState.Succeeded, tree.Single(r => r.Id == box.WorkflowId).State, JsonSerializer.Serialize(tree.Select(r => new { r.Definition, r.State, r.Result })));
            var machine = tree.Single(r => r.Definition == OperationsWorkflows.FilesystemExport.Name);
            var result = OperationsWorkflows.FilesystemExport.ReadResult(machine.Result); Assert.IsNotNull(result.Artifact);
            Assert.AreEqual(bytes.Length, result.Artifact.Length); Assert.AreEqual(box.WorkflowId, machine.RootId); Assert.IsNotNull(machine.ParentId);
            var destination = Path.Combine(path, "download.bin"); await new DmsArtifactClient(Http.BaseAddress!.ToString(), setup.Key).DownloadAsync(result.Artifact, destination);
            Assert.AreEqual(Convert.ToHexStringLower(SHA256.HashData(bytes)), Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(destination))));
            Assert.IsTrue(tree.All(r => r.State == RunState.Succeeded));
            var imported = Path.Combine(path, "imported.bin");
            var importBox = await SubmitAsync(setup.User, OperationsWorkflows.FilesystemImport, new ImportPathInput(result.Artifact, imported), setup.Machine);
            Assert.IsFalse(File.Exists(imported));
            using (var scope = Server!.Services.CreateScope())
            {
                importBox = await scope.ServiceProvider.GetRequiredService<WorkflowService>().DecideAsync(setup.Reviewer, importBox.Id, true, "Import only the frozen exported bytes");
            }
            while (true)
            {
                var state = await DatabaseAsync(db => db.WorkflowRuns.Where(r => r.Id == importBox.WorkflowId).Select(r => r.State).SingleAsync(stop.Token));
                if (state.Terminal()) { Assert.AreEqual(RunState.Succeeded, state); break; }
                await Task.Delay(100, stop.Token);
            }
            Assert.AreEqual(result.Artifact.Sha256, Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(imported))));
            Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", setup.AgentKey);
            Assert.AreEqual(HttpStatusCode.Forbidden, (await Http.GetAsync("/api/agent/artifacts/" + result.Artifact.Id + "/content?taskId=" + Guid.NewGuid())).StatusCode);
        }
        finally
        {
            await stop.CancelAsync(); if (running != null) { try { await running; } catch (OperationCanceledException) { } }
            journal.Dispose(); Directory.Delete(path, true);
        }
    }
}
