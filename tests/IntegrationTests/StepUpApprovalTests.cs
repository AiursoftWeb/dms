using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Aiursoft.DMS.Configuration;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.Services.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DMS.Tests.IntegrationTests;

[TestClass]
public sealed class StepUpHardwareTouchPolicyTests : TestBase
{
    protected override string[] ServerArguments =>
    [
        "--environment=Development",
        "Dms:SshAuthentication:Enabled=true",
        "Dms:SshAuthentication:Audience=https://localhost/",
        "Dms:StepUp:Enabled=true",
        "Dms:StepUp:RequireHardwareTouch=true"
    ];

    [TestMethod]
    public async Task HighRiskAutoApproveBecomesPendingRequires428StepUpAndRejectsSoftwareKeysWhileDenyAndLowRiskProceed()
    {
        var dir = Directory.CreateTempSubdirectory("dms-stepup-hw-");
        var cliHome = Directory.CreateDirectory(Path.Combine(dir.FullName, "home")).FullName;
        try
        {
            var audience = new UriBuilder(Http.BaseAddress!) { Scheme = "https", Port = Http.BaseAddress!.Port }.Uri.AbsoluteUri;
            var softIdentity = Path.Combine(dir.FullName, "soft-id");
            await RunSshKeygenAsync("-q", "-t", "ed25519", "-N", "", "-f", softIdentity);
            var softParsed = SshPublicKey.Parse(await File.ReadAllTextAsync(softIdentity + ".pub"));

            Guid machineId;
            string adminKey;
            string testEmail;
            const string testPassword = "StepUp-Password-123!";
            using (var scope = Server!.Services.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<IOptionsMonitor<SshAuthenticationOptions>>().CurrentValue.Audience = audience;
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
                var userName = "stepup-hw-" + Guid.NewGuid().ToString("N")[..8];
                testEmail = userName + "@example.test";
                var actor = new User { UserName = userName, Email = testEmail, DisplayName = "StepUp Hardware Admin" };
                Assert.IsTrue((await users.CreateAsync(actor, testPassword)).Succeeded);
                Assert.IsTrue((await users.AddToRoleAsync(actor, "Administrators")).Succeeded);

                var machine = new Machine { Name = "stepup-box-" + Guid.NewGuid().ToString("N")[..6], KeyHash = DmsKeyAuthenticationHandler.Hash(DmsKeyAuthenticationHandler.CreateKey(true)) };
                db.Machines.Add(machine);
                adminKey = DmsKeyAuthenticationHandler.CreateKey(machine: false);
                db.PersonalApiKeys.Add(new PersonalApiKey
                {
                    UserId = actor.Id,
                    Name = "StepUp Admin Test Key",
                    KeyHash = DmsKeyAuthenticationHandler.Hash(adminKey),
                    Prefix = adminKey[..15],
                    CreatedAt = DateTime.UtcNow,
                    ExpiresAt = DateTime.UtcNow.AddDays(1)
                });
                db.PersonalSshKeys.Add(new PersonalSshKey
                {
                    UserId = actor.Id,
                    Name = "Soft SSH Key",
                    PublicKey = softParsed.Key,
                    Fingerprint = softParsed.Fingerprint,
                    Slot = 1,
                    VerifiedAt = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
                machineId = machine.Id;
            }

            // 1. Workflow definitions report AutoApprove=false for High/VeryHigh while Low remains AutoApprove=true.
            using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/dms/workflow-definitions"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminKey);
                using var resp = await Http.SendAsync(req);
                Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
                var defs = JObject.Parse(await resp.Content.ReadAsStringAsync())["Data"]!["Definitions"]!;
                var highDef = defs.Single(d => d["Name"]!.ToString() == MachineWorkflows.BoxDeploy.Name);
                Assert.IsFalse(highDef["AutoApprove"]!.Value<bool>());
                var lowDef = defs.Single(d => d["Name"]!.ToString() == MachineWorkflows.BoxInspect.Name);
                Assert.IsTrue(lowDef["AutoApprove"]!.Value<bool>());
            }

            // 1b. Low-risk submission still auto-approves normally when Step-Up is enabled.
            using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/dms/lockboxes"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminKey);
                req.Content = JsonContent.Create(MachineWorkflows.BoxInspect.Request(new EmptyInput(), "low risk inspect", [machineId]));
                using var resp = await Http.SendAsync(req);
                Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
                var data = JObject.Parse(await resp.Content.ReadAsStringAsync())["Data"]!;
                Assert.IsNotNull(data["WorkflowId"]);
                Assert.AreNotEqual(JTokenType.Null, data["WorkflowId"]!.Type);
            }

            // 2. High-risk submission by Administrators does NOT auto-approve; stays Pending.
            Guid highLockboxId;
            using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/dms/lockboxes"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminKey);
                req.Content = JsonContent.Create(MachineWorkflows.BoxDeploy.Request(new BoxDeployInput(), "planned deploy", [machineId]));
                using var resp = await Http.SendAsync(req);
                Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
                var data = JObject.Parse(await resp.Content.ReadAsStringAsync())["Data"]!;
                highLockboxId = LockboxId.Parse(data["LockboxId"]!.ToString()).Value;
                Assert.IsTrue(data["WorkflowId"] == null || data["WorkflowId"]!.Type == JTokenType.Null,
                    "High-risk Lockbox must remain Pending instead of auto-approving when Step-Up is enabled.");
            }

            // 3. Approving without step-up proof returns HTTP 428 Precondition Required.
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/dms/lockboxes/{highLockboxId:D}/decision"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminKey);
                req.Content = JsonContent.Create(new { Approve = true, Reason = "no proof" });
                using var resp = await Http.SendAsync(req);
                Assert.AreEqual(HttpStatusCode.PreconditionRequired, resp.StatusCode);
            }

            // 4. Web UI direct POST /Dms/Decide without step-up proof cannot bypass Step-Up.
            var loginResponse = await PostForm("/Account/Login", new Dictionary<string, string>
            {
                ["EmailOrUserName"] = testEmail,
                ["Password"] = testPassword
            });
            Assert.AreEqual(HttpStatusCode.Found, loginResponse.StatusCode);
            using (var webDecide = await PostForm("/Dms/Decide", new Dictionary<string, string>
            {
                ["id"] = new LockboxId(highLockboxId).ToString(),
                ["approve"] = "true",
                ["reason"] = "web bypass attempt"
            }, tokenUrl: $"/Dms/Lockbox/{highLockboxId:D}"))
            {
                AssertRedirect(webDecide, "/Dms/Lockbox", exact: false);
            }
            using (var scope = Server.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var box = await db.Lockboxes.AsNoTracking().SingleAsync(b => b.Id == highLockboxId);
                Assert.AreEqual(DecisionState.Pending, box.Decision);
            }

            // 5. Requesting SSH step-up challenge with a software SSH key is rejected with 403.
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/dms/lockboxes/{highLockboxId:D}/step-up/ssh/challenge"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminKey);
                req.Content = JsonContent.Create(new { PublicKey = softParsed.Key });
                using var resp = await Http.SendAsync(req);
                Assert.AreEqual(HttpStatusCode.Forbidden, resp.StatusCode);
            }

            // 6. Real CLI with software SSH key fails cleanly and does not approve the high-risk Lockbox.
            var endpoint = Http.BaseAddress!.ToString();
            var cliLogin = await RunCliAsync(cliHome, ["login", "--dms-server-endpoint", endpoint, "--identity", softIdentity]);
            Assert.AreEqual(0, cliLogin.Code, cliLogin.Error);
            var cliApprove = await RunCliAsync(cliHome, ["lockbox", "approve", new LockboxId(highLockboxId).ToString(), "--reason", "soft key"]);
            Assert.AreEqual(1, cliApprove.Code);

            // 7. Denying the same high-risk Lockbox requires NO step-up and succeeds.
            var cliDeny = await RunCliAsync(cliHome, ["lockbox", "deny", new LockboxId(highLockboxId).ToString(), "--reason", "not needed"]);
            Assert.AreEqual(0, cliDeny.Code, cliDeny.Error);
            using (var scope = Server.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var box = await db.Lockboxes.AsNoTracking().SingleAsync(b => b.Id == highLockboxId);
                Assert.AreEqual(DecisionState.Denied, box.Decision);
            }
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private static async Task RunSshKeygenAsync(params string[] args)
    {
        var start = new ProcessStartInfo("/usr/bin/ssh-keygen") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode, await process.StandardError.ReadToEndAsync());
    }

    private static async Task<(int Code, string Output, string Error)> RunCliAsync(string home, string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Aiursoft.DMS.sln"))) root = root.Parent;
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        start.ArgumentList.Add(Path.Combine(root!.FullName, "src", "Aiursoft.DMS.Client", "bin", configuration, "net10.0", "dms.dll"));
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["HOME"] = home;
        start.Environment["USERPROFILE"] = home;
        start.Environment["DOTNET_CLI_HOME"] = home;
        start.Environment.Remove("DMS_SERVER");
        start.Environment.Remove("DMS_API_KEY");
        start.Environment.Remove("DMS_SSH_IDENTITY");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        return (process.ExitCode, await output, await error);
    }
}

[TestClass]
public sealed class StepUpCliEndToEndTests : TestBase
{
    protected override string[] ServerArguments =>
    [
        "--environment=Development",
        "Dms:SshAuthentication:Enabled=true",
        "Dms:SshAuthentication:Audience=https://localhost/",
        "Dms:StepUp:Enabled=true",
        "Dms:StepUp:RequireHardwareTouch=false"
    ];

    [TestMethod]
    public async Task CliAutomaticallyPerformsSshStepUpSigningApprovesHighRiskLockboxRecordsAuditAndBlocksReplay()
    {
        var dir = Directory.CreateTempSubdirectory("dms-stepup-cli-");
        var cliHome = Directory.CreateDirectory(Path.Combine(dir.FullName, "home")).FullName;
        try
        {
            var audience = new UriBuilder(Http.BaseAddress!) { Scheme = "https", Port = Http.BaseAddress!.Port }.Uri.AbsoluteUri;
            var identity = Path.Combine(dir.FullName, "approver-id");
            await RunSshKeygenAsync("-q", "-t", "ed25519", "-N", "", "-f", identity);
            var parsed = SshPublicKey.Parse(await File.ReadAllTextAsync(identity + ".pub"));

            Guid machineId;
            string adminKey;
            using (var scope = Server!.Services.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<IOptionsMonitor<SshAuthenticationOptions>>().CurrentValue.Audience = audience;
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
                var userName = "stepup-cli-" + Guid.NewGuid().ToString("N")[..8];
                var actor = new User { UserName = userName, Email = userName + "@example.test", DisplayName = "StepUp CLI Admin" };
                Assert.IsTrue((await users.CreateAsync(actor, "StepUp-Password-123!")).Succeeded);
                Assert.IsTrue((await users.AddToRoleAsync(actor, "Administrators")).Succeeded);

                var machine = new Machine { Name = "stepup-cli-box-" + Guid.NewGuid().ToString("N")[..6], KeyHash = DmsKeyAuthenticationHandler.Hash(DmsKeyAuthenticationHandler.CreateKey(true)) };
                db.Machines.Add(machine);
                adminKey = DmsKeyAuthenticationHandler.CreateKey(machine: false);
                db.PersonalApiKeys.Add(new PersonalApiKey
                {
                    UserId = actor.Id,
                    Name = "StepUp CLI Helper Key",
                    KeyHash = DmsKeyAuthenticationHandler.Hash(adminKey),
                    Prefix = adminKey[..15],
                    CreatedAt = DateTime.UtcNow,
                    ExpiresAt = DateTime.UtcNow.AddDays(1)
                });
                db.PersonalSshKeys.Add(new PersonalSshKey
                {
                    UserId = actor.Id,
                    Name = "CLI Approver Key",
                    PublicKey = parsed.Key,
                    Fingerprint = parsed.Fingerprint,
                    Slot = 1,
                    VerifiedAt = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
                machineId = machine.Id;
            }

            // 1. Submit two high-risk Lockboxes (both must stay Pending).
            async Task<Guid> SubmitHighRiskAsync(string reason)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/dms/lockboxes");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminKey);
                req.Content = JsonContent.Create(MachineWorkflows.BoxDeploy.Request(new BoxDeployInput(), reason, [machineId]));
                using var resp = await Http.SendAsync(req);
                Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
                return LockboxId.Parse(JObject.Parse(await resp.Content.ReadAsStringAsync())["Data"]!["LockboxId"]!.ToString()).Value;
            }

            var firstBoxId = await SubmitHighRiskAsync("first high-risk reboot");
            var secondBoxId = await SubmitHighRiskAsync("second high-risk reboot");

            // 2. CLI logs in with SSH and approves firstBoxId -> automatically completes 428 step-up signing.
            var endpoint = Http.BaseAddress!.ToString();
            var login = await RunCliAsync(cliHome, ["login", "--dms-server-endpoint", endpoint, "--identity", identity]);
            Assert.AreEqual(0, login.Code, login.Error);

            var approve = await RunCliAsync(cliHome, ["lockbox", "approve", new LockboxId(firstBoxId).ToString(), "--reason", "approved with step-up"]);
            Assert.AreEqual(0, approve.Code, approve.Error);
            StringAssert.Contains(approve.Error, "step-up confirmation");

            // 3. Verify approval committed, challenge consumed, and audit event records StepUp evidence and PayloadHash.
            Guid consumedChallengeId;
            using (var scope = Server.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var box = await db.Lockboxes.AsNoTracking().SingleAsync(b => b.Id == firstBoxId);
                Assert.AreEqual(DecisionState.Approved, box.Decision);
                Assert.IsFalse(box.Automatic);
                Assert.IsNotNull(box.WorkflowId);

                var challenge = await db.StepUpChallenges.AsNoTracking().SingleAsync(c => c.LockboxId == firstBoxId);
                Assert.IsNotNull(challenge.ConsumedAt);
                Assert.AreEqual(StepUpService.ComputePayloadHash(box), challenge.PayloadHash);
                consumedChallengeId = challenge.Id;

                var audit = await db.AuditEvents.AsNoTracking().SingleAsync(a => a.Action == "lockbox.approve" && a.ResourceId == firstBoxId);
                StringAssert.Contains(audit.Detail, "StepUp");
                StringAssert.Contains(audit.Detail, challenge.PayloadHash);
                StringAssert.Contains(audit.Detail, StepUpService.SshChannel);
            }

            // 4. Replaying the consumed challenge against another Lockbox is rejected with 401.
            using (var replayReq = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/dms/lockboxes/{secondBoxId:D}/decision"))
            {
                replayReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminKey);
                replayReq.Content = JsonContent.Create(new
                {
                    Approve = true,
                    Reason = "replay attempt",
                    StepUpChallengeId = consumedChallengeId,
                    StepUpSignature = "-----BEGIN SSH SIGNATURE-----\nfake\n-----END SSH SIGNATURE-----"
                });
                using var replayResp = await Http.SendAsync(replayReq);
                Assert.AreEqual(HttpStatusCode.Unauthorized, replayResp.StatusCode);
            }

            // 5. CLI using --api-key cannot perform SSH step-up and gets a clear message.
            var apiKeyApprove = await RunCliAsync(cliHome,
                ["lockbox", "approve", new LockboxId(secondBoxId).ToString(), "--api-key", adminKey, "--dms-server-endpoint", endpoint, "--reason", "api key"]);
            Assert.AreEqual(1, apiKeyApprove.Code);
            StringAssert.Contains(apiKeyApprove.Error, "step-up");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private static async Task RunSshKeygenAsync(params string[] args)
    {
        var start = new ProcessStartInfo("/usr/bin/ssh-keygen") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode, await process.StandardError.ReadToEndAsync());
    }

    private static async Task<(int Code, string Output, string Error)> RunCliAsync(string home, string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Aiursoft.DMS.sln"))) root = root.Parent;
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        start.ArgumentList.Add(Path.Combine(root!.FullName, "src", "Aiursoft.DMS.Client", "bin", configuration, "net10.0", "dms.dll"));
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["HOME"] = home;
        start.Environment["USERPROFILE"] = home;
        start.Environment["DOTNET_CLI_HOME"] = home;
        start.Environment.Remove("DMS_SERVER");
        start.Environment.Remove("DMS_API_KEY");
        start.Environment.Remove("DMS_SSH_IDENTITY");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        return (process.ExitCode, await output, await error);
    }
}
