using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Aiursoft.DMS.Authorization;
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
public sealed class PersonalApiKeyGlobalDisableTests : TestBase
{
    protected override string[] ServerArguments =>
    [
        "--environment=Development",
        "Dms:SshAuthentication:Enabled=true",
        "Dms:SshAuthentication:Audience=https://dms.test/",
        "Dms:PersonalApiKeys:Disabled=true"
    ];

    [TestMethod]
    public async Task GlobalDisableRejectsPersonalKeysPreservesMachineAndSshAuthAndAllowsRevokingLegacyKeys()
    {
        var (email, _) = await RegisterAndLoginAsync();
        var directory = Directory.CreateTempSubdirectory("dms-global-disable-");
        try
        {
            var keyPath = Path.Combine(directory.FullName, "key");
            await RunSshKeygenAsync("-q", "-t", "ed25519", "-N", "", "-f", keyPath);

            string userId;
            Guid legacyPersonalKeyId;
            string legacyPersonalKey;
            Guid sshKeyId;
            string agentKey;
            string joinKey;
            string receiptKey;

            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var user = await db.Users.SingleAsync(u => u.Email == email);
                userId = user.Id;

                legacyPersonalKey = DmsKeyAuthenticationHandler.CreateKey(machine: false);
                var personalKey = new PersonalApiKey
                {
                    UserId = userId,
                    Name = "Legacy Key",
                    KeyHash = DmsKeyAuthenticationHandler.Hash(legacyPersonalKey),
                    Prefix = legacyPersonalKey[..15],
                    CreatedAt = DateTime.UtcNow,
                    ExpiresAt = DateTime.UtcNow.AddDays(30)
                };
                db.PersonalApiKeys.Add(personalKey);

                var parsed = SshPublicKey.Parse(await File.ReadAllTextAsync(keyPath + ".pub"));
                var sshKey = new PersonalSshKey
                {
                    UserId = userId,
                    Name = "SSH Key",
                    PublicKey = parsed.Key,
                    Fingerprint = parsed.Fingerprint,
                    Slot = 1,
                    VerifiedAt = DateTime.UtcNow
                };
                db.PersonalSshKeys.Add(sshKey);

                agentKey = DmsKeyAuthenticationHandler.CreateKey(machine: true);
                db.Machines.Add(new Machine
                {
                    Name = "policy-agent",
                    KeyHash = DmsKeyAuthenticationHandler.Hash(agentKey)
                });

                joinKey = "dmsj_" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                var join = new JoinKey
                {
                    IssuerId = userId,
                    Name = "policy-join",
                    KeyHash = DmsKeyAuthenticationHandler.Hash(joinKey),
                    ExpiresAt = DateTime.UtcNow.AddDays(1)
                };
                db.JoinKeys.Add(join);

                receiptKey = "dmsr_" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                db.AgentEnrollments.Add(new AgentEnrollment
                {
                    JoinKeyId = join.Id,
                    InstallationId = Guid.NewGuid(),
                    MachineName = "policy-enroll",
                    ReceiptHash = DmsKeyAuthenticationHandler.Hash(receiptKey),
                    AgentKeyHash = DmsKeyAuthenticationHandler.Hash(DmsKeyAuthenticationHandler.CreateKey(machine: true)),
                    LockboxId = Guid.NewGuid(),
                    MachineId = null
                });

                await db.SaveChangesAsync();
                legacyPersonalKeyId = personalKey.Id;
                sshKeyId = sshKey.Id;
            }

            // 1. Mobile config advertises SupportsPersonalApiKey = false.
            using (var configResp = await Http.GetAsync("/api/v1/config"))
            {
                Assert.AreEqual(HttpStatusCode.OK, configResp.StatusCode);
                var json = JObject.Parse(await configResp.Content.ReadAsStringAsync());
                Assert.AreEqual(false, json["SupportsPersonalApiKey"]?.Value<bool>());
            }

            // 2. Human personal API key (dmsu_) is rejected across human APIs and does not increment usage.
            using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/dms/access/identity"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", legacyPersonalKey);
                using var resp = await Http.SendAsync(req);
                Assert.AreEqual(HttpStatusCode.Unauthorized, resp.StatusCode);
            }
            using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/dms/box-secrets/set"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", legacyPersonalKey);
                req.Headers.Add("X-Forwarded-Proto", "https");
                req.Content = JsonContent.Create(new { });
                using var resp = await Http.SendAsync(req);
                Assert.AreEqual(HttpStatusCode.Unauthorized, resp.StatusCode);
            }
            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var tracked = await db.PersonalApiKeys.AsNoTracking().SingleAsync(k => k.Id == legacyPersonalKeyId);
                Assert.AreEqual(0, tracked.TotalUses);
                Assert.IsNull(tracked.LastUsedAt);
            }

            // 3. SSH session authentication still works normally for the same user.
            var sshToken = await CreateSshSessionTokenAsync(sshKeyId, keyPath, directory.FullName);
            using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/dms/access/identity"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sshToken);
                using var resp = await Http.SendAsync(req);
                Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
                Assert.AreEqual(userId, JObject.Parse(await resp.Content.ReadAsStringAsync())["Data"]!["Id"]!.ToString());
            }

            // 4. Machine (dmsa_), join (dmsj_), and enrollment receipt (dmsr_) keys remain unaffected.
            using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/agent/scheduled-upgrade"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", agentKey);
                using var resp = await Http.SendAsync(req);
                Assert.AreNotEqual(HttpStatusCode.Unauthorized, resp.StatusCode);
            }
            using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agent/enrollment"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", joinKey);
                req.Content = JsonContent.Create(new { });
                using var resp = await Http.SendAsync(req);
                Assert.AreEqual(HttpStatusCode.BadRequest, resp.StatusCode);
            }
            using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agent/enrollment"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", receiptKey);
                using var resp = await Http.SendAsync(req);
                Assert.AreNotEqual(HttpStatusCode.Unauthorized, resp.StatusCode);
            }

            // 5. Web UI shows retirement notice, blocks creating/editing keys, adapts KeyUsage and CliSetup, and still allows revoking legacy keys.
            var keysHtml = await Http.GetStringAsync("/DmsAccess/Keys");
            StringAssert.Contains(keysHtml, "Legacy Key");
            StringAssert.Contains(keysHtml, "/SshKeys");
            Assert.DoesNotContain("/DmsAccess/CreateKey", keysHtml);
            Assert.DoesNotContain($"/DmsAccess/EditKey/{legacyPersonalKeyId}", keysHtml);

            var keyUsageHtml = await Http.GetStringAsync($"/DmsAccess/KeyUsage/{legacyPersonalKeyId}");
            StringAssert.Contains(keyUsageHtml, "/SshKeys");
            StringAssert.Contains(keyUsageHtml, $"/DmsAccess/DeleteKey/{legacyPersonalKeyId}");
            Assert.DoesNotContain($"/DmsAccess/EditKey/{legacyPersonalKeyId}", keyUsageHtml);
            Assert.DoesNotContain("YOUR_API_KEY", keyUsageHtml);

            var cliSetupHtml = await Http.GetStringAsync("/Dashboard/CliSetup");
            StringAssert.Contains(cliSetupHtml, "Open SSH public keys");
            Assert.DoesNotContain("Open API Keys", cliSetupHtml);
            Assert.DoesNotContain("--legacy-api-key", cliSetupHtml);

            var deletePageUrl = $"/DmsAccess/DeleteKey/{legacyPersonalKeyId}";
            using (var getCreate = await Http.GetAsync("/DmsAccess/CreateKey"))
                Assert.AreEqual(HttpStatusCode.Forbidden, getCreate.StatusCode);
            using (var postCreate = await PostForm("/DmsAccess/CreateKey", new Dictionary<string, string>
            {
                ["Name"] = "Blocked",
                ["ExpirationDays"] = "30"
            }, tokenUrl: deletePageUrl))
                Assert.AreEqual(HttpStatusCode.Forbidden, postCreate.StatusCode);

            using (var getEdit = await Http.GetAsync($"/DmsAccess/EditKey/{legacyPersonalKeyId}"))
                Assert.AreEqual(HttpStatusCode.Forbidden, getEdit.StatusCode);
            using (var postEdit = await PostForm($"/DmsAccess/EditKey/{legacyPersonalKeyId}", new Dictionary<string, string>
            {
                ["Name"] = "Extended",
                ["ExpirationTime"] = DateTime.UtcNow.AddDays(60).ToString("O", CultureInfo.InvariantCulture)
            }, tokenUrl: deletePageUrl))
                Assert.AreEqual(HttpStatusCode.Forbidden, postEdit.StatusCode);

            using (var revoke = await PostForm($"/DmsAccess/RevokeKey/{legacyPersonalKeyId}", new Dictionary<string, string>(), tokenUrl: deletePageUrl))
                AssertRedirect(revoke, "/DmsAccess/Keys");

            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                Assert.IsFalse(await db.PersonalApiKeys.AnyAsync(k => k.Id == legacyPersonalKeyId));
            }
        }
        finally { directory.Delete(true); }
    }

    private async Task<string> CreateSshSessionTokenAsync(Guid keyId, string keyPath, string directory)
    {
        using var challengeResp = await Http.PostAsJsonAsync("/api/v1/dms/auth/ssh/challenge", new { KeyId = keyId });
        Assert.AreEqual(HttpStatusCode.OK, challengeResp.StatusCode);
        var challenge = JObject.Parse(await challengeResp.Content.ReadAsStringAsync())["Data"]!;
        var messagePath = Path.Combine(directory, "challenge-msg");
        await File.WriteAllTextAsync(messagePath, challenge["Message"]!.ToString());
        await RunSshKeygenAsync("-Y", "sign", "-n", challenge["Namespace"]!.ToString(), "-f", keyPath, messagePath);
        using var sessionResp = await Http.PostAsJsonAsync("/api/v1/dms/auth/ssh/session",
            new { ChallengeId = challenge["ChallengeId"]!.ToString(), Signature = await File.ReadAllTextAsync(messagePath + ".sig") });
        Assert.AreEqual(HttpStatusCode.OK, sessionResp.StatusCode);
        return JObject.Parse(await sessionResp.Content.ReadAsStringAsync())["Data"]!["AccessToken"]!.ToString();
    }

    private static async Task RunSshKeygenAsync(params string[] args)
    {
        var start = new ProcessStartInfo("/usr/bin/ssh-keygen") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode, await process.StandardError.ReadToEndAsync());
    }
}

[TestClass]
public sealed class PersonalApiKeyRoleDisableTests : TestBase
{
    protected override string[] ServerArguments =>
    [
        "--environment=Development",
        "Dms:SshAuthentication:Enabled=true",
        "Dms:SshAuthentication:Audience=https://dms.test/",
        "Dms:PersonalApiKeys:Disabled=false",
        "Dms:PersonalApiKeys:DisabledRoles:0=RetiredOperators"
    ];

    [TestMethod]
    public async Task DisabledRolesBlocksTargetedRoleCaseInsensitivelyWhileOtherRolesContinueWorking()
    {
        var (retiredEmail, _) = await RegisterAndLoginAsync();

        string retiredKey;
        string allowedKey;
        Guid retiredKeyId;

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
            var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();

            // Use different casing than config to verify case-insensitive role matching.
            var retiredRole = new IdentityRole("retiredoperators");
            Assert.IsTrue((await roles.CreateAsync(retiredRole)).Succeeded);
            var retiredUser = await users.FindByEmailAsync(retiredEmail);
            Assert.IsNotNull(retiredUser);
            Assert.IsTrue((await users.AddToRoleAsync(retiredUser, retiredRole.Name!)).Succeeded);

            var allowedUser = new User { UserName = "allowed-" + Guid.NewGuid().ToString("N"), Email = $"allowed-{Guid.NewGuid():N}@example.test", DisplayName = "Allowed" };
            Assert.IsTrue((await users.CreateAsync(allowedUser)).Succeeded);
            db.UserClaims.Add(new IdentityUserClaim<string>
            {
                UserId = allowedUser.Id,
                ClaimType = AppPermissions.Type,
                ClaimValue = AppPermissionNames.CanReadDmsOperations
            });

            retiredKey = DmsKeyAuthenticationHandler.CreateKey(machine: false);
            var retiredRecord = new PersonalApiKey
            {
                UserId = retiredUser.Id,
                Name = "Retired Role Key",
                KeyHash = DmsKeyAuthenticationHandler.Hash(retiredKey),
                Prefix = retiredKey[..15],
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(30)
            };
            allowedKey = DmsKeyAuthenticationHandler.CreateKey(machine: false);
            var allowedRecord = new PersonalApiKey
            {
                UserId = allowedUser.Id,
                Name = "Allowed Role Key",
                KeyHash = DmsKeyAuthenticationHandler.Hash(allowedKey),
                Prefix = allowedKey[..15],
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(30)
            };
            db.PersonalApiKeys.AddRange(retiredRecord, allowedRecord);
            await db.SaveChangesAsync();
            retiredKeyId = retiredRecord.Id;
        }

        // Mobile config still advertises SupportsPersonalApiKey = true when only specific roles are disabled.
        using (var configResp = await Http.GetAsync("/api/v1/config"))
        {
            Assert.AreEqual(HttpStatusCode.OK, configResp.StatusCode);
            var json = JObject.Parse(await configResp.Content.ReadAsStringAsync());
            Assert.AreEqual(true, json["SupportsPersonalApiKey"]?.Value<bool>());
        }

        // Retired role user's personal API key is rejected and web CreateKey/EditKey return 403.
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/dms/access/identity"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", retiredKey);
            using var resp = await Http.SendAsync(req);
            Assert.AreEqual(HttpStatusCode.Unauthorized, resp.StatusCode);
        }
        using (var create = await Http.GetAsync("/DmsAccess/CreateKey"))
            Assert.AreEqual(HttpStatusCode.Forbidden, create.StatusCode);
        using (var edit = await Http.GetAsync($"/DmsAccess/EditKey/{retiredKeyId}"))
            Assert.AreEqual(HttpStatusCode.Forbidden, edit.StatusCode);
        using (var revoke = await PostForm($"/DmsAccess/RevokeKey/{retiredKeyId}", new Dictionary<string, string>(), tokenUrl: $"/DmsAccess/DeleteKey/{retiredKeyId}"))
            AssertRedirect(revoke, "/DmsAccess/Keys");

        // Non-retired user's personal API key continues to work normally.
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/dms/access/identity"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", allowedKey);
            using var resp = await Http.SendAsync(req);
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
        }

        // Live toggle of global Disabled terminates an in-flight ReviewUpdates long-poll authenticated via dmsu_.
        using var pollRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/dms/lockboxes/review/updates");
        pollRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", allowedKey);
        var pollTask = Http.SendAsync(pollRequest);
        await Task.Delay(300);
        using (var scope = Server!.Services.CreateScope())
        {
            var policy = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<PersonalApiKeyOptions>>();
            policy.CurrentValue.Disabled = true;
            scope.ServiceProvider.GetRequiredService<Services.Dms.LockboxReviewSignal>().Pulse();
        }
        using var pollResponse = await pollTask;
        Assert.AreEqual(HttpStatusCode.Unauthorized, pollResponse.StatusCode);
    }

    [TestMethod]
    public async Task CliWithSavedLegacyApiKeyFailsAfterGlobalDisableAndRecoversWithDefaultSshLogin()
    {
        var directory = Directory.CreateTempSubdirectory("dms-cli-retire-transition-");
        var cliHome = Directory.CreateDirectory(Path.Combine(directory.FullName, "home")).FullName;
        try
        {
            var identity = Path.Combine(directory.FullName, "identity");
            await RunSshKeygenAsync("-q", "-t", "ed25519", "-N", "", "-f", identity);
            var parsed = SshPublicKey.Parse(await File.ReadAllTextAsync(identity + ".pub"));

            var audience = new UriBuilder(Http.BaseAddress!) { Scheme = "https", Port = Http.BaseAddress!.Port }.Uri.AbsoluteUri;
            string userName;
            string legacyKey;
            using (var scope = Server!.Services.CreateScope())
            {
                var sshMonitor = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<SshAuthenticationOptions>>();
                sshMonitor.CurrentValue.Audience = audience;

                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
                userName = "transition-" + Guid.NewGuid().ToString("N")[..8];
                var user = new User { UserName = userName, Email = userName + "@example.test", DisplayName = "Transition User" };
                Assert.IsTrue((await users.CreateAsync(user)).Succeeded);

                legacyKey = DmsKeyAuthenticationHandler.CreateKey(machine: false);
                db.PersonalApiKeys.Add(new PersonalApiKey
                {
                    UserId = user.Id,
                    Name = "Pre-Retirement CLI Key",
                    KeyHash = DmsKeyAuthenticationHandler.Hash(legacyKey),
                    Prefix = legacyKey[..15],
                    CreatedAt = DateTime.UtcNow,
                    ExpiresAt = DateTime.UtcNow.AddDays(30)
                });
                db.PersonalSshKeys.Add(new PersonalSshKey
                {
                    UserId = user.Id,
                    Name = "Transition SSH Key",
                    PublicKey = parsed.Key,
                    Fingerprint = parsed.Fingerprint,
                    Slot = 1,
                    VerifiedAt = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
            }

            var endpoint = Http.BaseAddress!.ToString();

            // 1. Before retirement: user logs in with --legacy-api-key and `access whoami` succeeds.
            var legacyLogin = await RunCliAsync(cliHome, ["login", "--legacy-api-key", "--dms-server-endpoint", endpoint], $"{legacyKey}\n");
            Assert.AreEqual(0, legacyLogin.Code, legacyLogin.Error);
            var beforeDisable = await RunCliAsync(cliHome, ["access", "whoami"]);
            Assert.AreEqual(0, beforeDisable.Code, beforeDisable.Error);
            StringAssert.Contains(beforeDisable.Output, userName);

            // 2. Server enables global retirement switch -> saved legacy auth.json is rejected.
            using (var scope = Server.Services.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<IOptionsMonitor<PersonalApiKeyOptions>>().CurrentValue.Disabled = true;
            }
            var afterDisable = await RunCliAsync(cliHome, ["access", "whoami"]);
            Assert.AreEqual(1, afterDisable.Code);

            // 3. Running default SSH `dms login` switches the CLI to SSH sessions and immediately recovers.
            var sshLogin = await RunCliAsync(cliHome, ["login", "--dms-server-endpoint", endpoint, "--identity", identity]);
            Assert.AreEqual(0, sshLogin.Code, sshLogin.Error);
            var recovered = await RunCliAsync(cliHome, ["access", "whoami"]);
            Assert.AreEqual(0, recovered.Code, recovered.Error);
            StringAssert.Contains(recovered.Output, userName);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task RunSshKeygenAsync(params string[] args)
    {
        var start = new ProcessStartInfo("/usr/bin/ssh-keygen") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode, await process.StandardError.ReadToEndAsync());
    }

    private static async Task<(int Code, string Output, string Error)> RunCliAsync(string home, string[] arguments, string input = "")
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
        await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        return (process.ExitCode, await output, await error);
    }
}
