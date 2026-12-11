using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Aiursoft.AiurProtocol.Models;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.SDK;
using Aiursoft.DMS.Services.Authentication;
using Aiursoft.DMS.Services.Dms;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DMS.Tests.IntegrationTests;

[TestClass]
public sealed class SshAuthenticationApiTests : TestBase
{
    protected override string[] ServerArguments =>
        ["--environment=Development", "Dms:SshAuthentication:Enabled=true", "Dms:SshAuthentication:Audience=https://dms.test/"];

    [TestMethod]
    public async Task SignatureLoginWorksWithoutCookieAndAuditIsLinkedAndRevocationWins()
    {
        var directory = Directory.CreateTempSubdirectory("dms-auth-api-");
        try
        {
            var path = Path.Combine(directory.FullName, "key");
            await RunAsync("-q", "-t", "ed25519", "-N", "", "-f", path);
            Guid keyId;
            string userId;
            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var user = new User { UserName = "ssh-user", DisplayName = "SSH user", SecurityStamp = "test-stamp" };
                var key = new PersonalSshKey { UserId = user.Id, Name = "Test", PublicKey = await File.ReadAllTextAsync(path + ".pub"),
                    Fingerprint = "fixture", Slot = 1, VerifiedAt = DateTime.UtcNow };
                db.Users.Add(user);
                db.PersonalSshKeys.Add(key);
                await db.SaveChangesAsync();
                keyId = key.Id;
                userId = user.Id;
            }
            using var challengeResponse = await Http.PostAsJsonAsync("/api/v1/dms/auth/ssh/challenge", new { KeyId = keyId });
            Assert.AreEqual(HttpStatusCode.OK, challengeResponse.StatusCode);
            Assert.IsTrue(challengeResponse.Headers.CacheControl?.NoStore);
            var challengeEnvelope = JObject.Parse(await challengeResponse.Content.ReadAsStringAsync());
            Assert.AreEqual((int)Code.ResultShown, challengeEnvelope["Code"]!.Value<int>());
            Assert.IsFalse(string.IsNullOrWhiteSpace(challengeEnvelope["Message"]!.ToString()));
            var challenge = challengeEnvelope["Data"]!;
            var message = Path.Combine(directory.FullName, "message");
            await File.WriteAllTextAsync(message, challenge["Message"]!.ToString());
            await RunAsync("-Y", "sign", "-n", challenge["Namespace"]!.ToString(), "-f", path, message);
            var exchange = new { ChallengeId = challenge["ChallengeId"]!.ToString(), Signature = await File.ReadAllTextAsync(message + ".sig") };
            using var reply = await Http.PostAsJsonAsync("/api/v1/dms/auth/ssh/session", exchange);
            Assert.AreEqual(HttpStatusCode.OK, reply.StatusCode);
            var sessionEnvelope = JObject.Parse(await reply.Content.ReadAsStringAsync());
            Assert.AreEqual((int)Code.ResultShown, sessionEnvelope["Code"]!.Value<int>());
            Assert.IsTrue(reply.Headers.CacheControl?.NoStore);
            var raw = sessionEnvelope["Data"]!["AccessToken"]!.ToString();
            Assert.StartsWith(SshAuthenticationService.TokenPrefix, raw);
            Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", raw);
            using var whoami = await Http.GetAsync("/api/v1/dms/access/identity");
            Assert.AreEqual(HttpStatusCode.OK, whoami.StatusCode);
            Assert.AreEqual(userId, JObject.Parse(await whoami.Content.ReadAsStringAsync())["Data"]!["Id"]!.ToString());
            using var replay = await Http.PostAsJsonAsync("/api/v1/dms/auth/ssh/session", exchange);
            Assert.AreEqual(HttpStatusCode.Unauthorized, replay.StatusCode);
            var replayEnvelope = JObject.Parse(await replay.Content.ReadAsStringAsync());
            Assert.AreEqual((int)Code.Unauthorized, replayEnvelope["Code"]!.Value<int>());
            Assert.IsFalse(string.IsNullOrWhiteSpace(replayEnvelope["Message"]!.ToString()));
            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                db.UserClaims.Add(new Microsoft.AspNetCore.Identity.IdentityUserClaim<string>
                {
                    UserId = userId, ClaimType = Authorization.AppPermissions.Type,
                    ClaimValue = Authorization.AppPermissionNames.CanReadDmsOperations
                });
                await db.SaveChangesAsync();
            }
            var updates = Http.GetAsync("/api/v1/dms/lockboxes/review/updates");
            await Task.Delay(300);
            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var audit = await db.AuditEvents.SingleAsync(a => a.Action == "access.identity" && a.ActorId == userId);
                StringAssert.Contains(audit.Detail, "AuthenticationEventId");
                StringAssert.Contains(audit.Detail, "SshSignature");
                var key = await db.PersonalSshKeys.SingleAsync(k => k.Id == keyId);
                key.RevokedAt = DateTime.UtcNow;
                await db.SaveChangesAsync();
            }
            using (var revokedUpdates = await updates)
                Assert.AreEqual(HttpStatusCode.Unauthorized, revokedUpdates.StatusCode);
            using var revoked = await Http.GetAsync("/api/v1/dms/access/identity");
            Assert.AreEqual(HttpStatusCode.Unauthorized, revoked.StatusCode);
        }
        finally { directory.Delete(true); }
    }

    [TestMethod]
    public async Task SshSessionAuthenticatesArtifactUploadGetDownloadAndRevocationWins()
    {
        var directory = Directory.CreateTempSubdirectory("dms-auth-artifact-");
        try
        {
            var owner = await CreateSshSessionAsync(directory.FullName, "owner", "ssh-artifact-owner-" + Guid.NewGuid().ToString("N"));
            var other = await CreateSshSessionAsync(directory.FullName, "other", "ssh-artifact-other-" + Guid.NewGuid().ToString("N"));

            var sourcePath = Path.Combine(directory.FullName, "bcache-info.json");
            const string payload = "{\"devices\":[\"bcache0\"],\"cache_mode\":\"writeback\"}\n";
            await File.WriteAllTextAsync(sourcePath, payload);

            var ownerArtifacts = new DmsArtifactClient(Http.BaseAddress!.ToString(), owner.Token);
            var uploaded = await ownerArtifacts.UploadAsync(sourcePath, "bcache-info.json", "file");
            var fetched = await ownerArtifacts.GetAsync(uploaded.Id);
            Assert.AreEqual(uploaded, fetched);

            var downloadedPath = Path.Combine(directory.FullName, "downloaded.json");
            await ownerArtifacts.DownloadAsync(fetched, downloadedPath);
            Assert.AreEqual(payload, await File.ReadAllTextAsync(downloadedPath));

            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var auditActions = await db.AuditEvents
                    .Where(a => a.ActorId == owner.UserId && a.ResourceId == uploaded.Id)
                    .ToListAsync();
                foreach (var expectedAction in new[] { "artifact.upload-start", "artifact.upload-complete", "artifact.download" })
                {
                    var entry = auditActions.Single(a => a.Action == expectedAction);
                    StringAssert.Contains(entry.Detail, "AuthenticationEventId");
                    StringAssert.Contains(entry.Detail, "SshSignature");
                }
            }

            // Another SSH-authenticated user without approval access cannot read or download private artifacts.
            var otherArtifacts = new DmsArtifactClient(Http.BaseAddress!.ToString(), other.Token);
            var forbiddenGet = await Assert.ThrowsAsync<HttpRequestException>(() => otherArtifacts.GetAsync(uploaded.Id));
            Assert.AreEqual(HttpStatusCode.Forbidden, forbiddenGet.StatusCode);

            // Revoking the SSH key immediately revokes artifact access for the session token.
            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var key = await db.PersonalSshKeys.SingleAsync(k => k.Id == owner.KeyId);
                key.RevokedAt = DateTime.UtcNow;
                await db.SaveChangesAsync();
            }

            var revokedGet = await Assert.ThrowsAsync<HttpRequestException>(() => ownerArtifacts.GetAsync(uploaded.Id));
            Assert.AreEqual(HttpStatusCode.Unauthorized, revokedGet.StatusCode);
            var revokedDownload = await Assert.ThrowsAsync<HttpRequestException>(() =>
                ownerArtifacts.DownloadAsync(fetched, Path.Combine(directory.FullName, "revoked.json")));
            Assert.AreEqual(HttpStatusCode.Unauthorized, revokedDownload.StatusCode);
        }
        finally { directory.Delete(true); }
    }

    [TestMethod]
    public async Task SshSessionCoversArtifactUploadStatusAndRejectsAgentKeys()
    {
        var directory = Directory.CreateTempSubdirectory("dms-auth-endpoints-");
        try
        {
            var owner = await CreateSshSessionAsync(directory.FullName, "owner", "ssh-endpoints-owner-" + Guid.NewGuid().ToString("N"));
            var bytes = "upload-status-check"u8.ToArray();
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            var reference = new ArtifactReference(Guid.NewGuid(), hash, bytes.Length, "file", "status.txt");

            Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", owner.Token);

            // Verify every DmsArtifactsController upload endpoint including GET /uploads/{id} accepts SSH sessions.
            using (var begin = await Http.PostAsJsonAsync("/api/v1/dms/artifacts/uploads", reference))
                Assert.AreEqual(HttpStatusCode.OK, begin.StatusCode);
            using (var status = await Http.GetAsync($"/api/v1/dms/artifacts/uploads/{reference.Id:D}"))
                Assert.AreEqual(HttpStatusCode.OK, status.StatusCode);
            using (var append = await Http.PutAsync($"/api/v1/dms/artifacts/uploads/{reference.Id:D}?offset=0", new ByteArrayContent(bytes)))
                Assert.AreEqual(HttpStatusCode.OK, append.StatusCode);
            using (var complete = await Http.PostAsync($"/api/v1/dms/artifacts/uploads/{reference.Id:D}/complete", new ByteArrayContent([])))
                Assert.AreEqual(HttpStatusCode.OK, complete.StatusCode);

            // Agent keys must not satisfy DmsHuman on /api/v1/dms/artifacts.
            var agentKey = DmsKeyAuthenticationHandler.CreateKey(machine: true);
            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                db.Machines.Add(new Machine
                {
                    Name = "guardrail-agent-" + Guid.NewGuid().ToString("N"),
                    KeyHash = DmsKeyAuthenticationHandler.Hash(agentKey)
                });
                await db.SaveChangesAsync();
            }
            Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", agentKey);
            using var agentRejected = await Http.GetAsync($"/api/v1/dms/artifacts/{reference.Id:D}");
            Assert.AreEqual(HttpStatusCode.Forbidden, agentRejected.StatusCode);
        }
        finally { directory.Delete(true); }
    }

    [TestMethod]
    public async Task SshSessionAuthenticatesBoxAndDatabaseSecretsOverHttpsAndEnforcesGuardrails()
    {
        var directory = Directory.CreateTempSubdirectory("dms-auth-secrets-");
        try
        {
            var owner = await CreateSshSessionAsync(directory.FullName, "secret-owner", "ssh-secret-owner-" + Guid.NewGuid().ToString("N"));
            var agentKey = DmsKeyAuthenticationHandler.CreateKey(machine: true);
            Guid targetId;
            Guid revealBoxId;
            const string boxSetValue = "ssh-session-box-set-value-1";
            const string boxRevealValue = "ssh-session-box-reveal-value-2";
            const string dbSecretValue = "ssh-session-db-secret-value-3";

            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var workflows = scope.ServiceProvider.GetRequiredService<WorkflowService>();
                var approver = new User { UserName = "ssh-secret-approver-" + Guid.NewGuid().ToString("N"), DisplayName = "Approver" };
                var target = new Machine { Name = "ssh-secret-target-" + Guid.NewGuid().ToString("N"), KeyHash = DmsKeyAuthenticationHandler.Hash(agentKey) };
                db.Users.Add(approver);
                db.Machines.Add(target);
                DmsTestPermissions.Risk(db, owner.UserId, RiskLevel.High, request: true, automatic: true);
                DmsTestPermissions.Risk(db, owner.UserId, RiskLevel.VeryHigh, request: true, automatic: true);
                DmsTestPermissions.Risk(db, approver.Id, RiskLevel.VeryHigh, approve: true);
                await db.SaveChangesAsync();
                targetId = target.Id;

                // Prepare an independently approved box secret reveal request for the SSH-authenticated owner.
                var revealBox = await workflows.SubmitAsync(owner.UserId,
                    MachineWorkflows.BoxGetSecretRaw.Request(new BoxSecretInput("CLOUDFLARE_API_TOKEN"), "SSH reveal test", [target.Id]));
                revealBox = await workflows.DecideAsync(approver.Id, revealBox.Id, approve: true, "Approved for SSH reveal");
                var revealTask = new WorkflowRun
                {
                    ParentId = revealBox.WorkflowId,
                    RootId = revealBox.WorkflowId!.Value,
                    LockboxId = revealBox.Id,
                    MachineId = target.Id,
                    IsMachineTask = true,
                    Definition = revealBox.Definition,
                    Version = revealBox.Version,
                    State = RunState.Running,
                    Input = JsonSerializer.Deserialize<OperationRequest>(revealBox.Parameters)!.Input
                };
                db.WorkflowRuns.Add(revealTask);
                await db.SaveChangesAsync();

                using var published = await PostSecretAsync($"/api/agent/box-secrets/{revealTask.Id:D}/publish-raw", agentKey, new BoxSecretValue(boxRevealValue));
                Assert.AreEqual(HttpStatusCode.NoContent, published.StatusCode);

                revealTask.State = RunState.Succeeded;
                var revealRoot = await db.WorkflowRuns.SingleAsync(r => r.Id == revealTask.RootId);
                revealRoot.State = RunState.Succeeded;
                await db.SaveChangesAsync();
                revealBoxId = revealBox.Id;
            }

            // 1. Box secret set succeeds over HTTPS with an SSH session and links the SSH session in audit.
            var boxSubmission = new BoxSecretSubmission(targetId, "SSH set secret", BoxSetSecretInput.Create("SSH_TEST_SECRET", "2027-06-01", "SSH session test"), boxSetValue);
            using (var insecureSet = await PostSecretAsync("/api/v1/dms/box-secrets/set", owner.Token, boxSubmission, secure: false))
                Assert.AreEqual(HttpStatusCode.Forbidden, insecureSet.StatusCode);
            using (var agentSet = await PostSecretAsync("/api/v1/dms/box-secrets/set", agentKey, boxSubmission))
                Assert.AreEqual(HttpStatusCode.Forbidden, agentSet.StatusCode);

            Guid setBoxId;
            using (var setResponse = await PostSecretAsync("/api/v1/dms/box-secrets/set", owner.Token, boxSubmission))
            {
                Assert.AreEqual(HttpStatusCode.OK, setResponse.StatusCode);
                var data = JObject.Parse(await setResponse.Content.ReadAsStringAsync())["Data"]!;
                Assert.IsTrue(LockboxId.TryParse(data["LockboxId"]!.ToString(), out var parsed));
                setBoxId = parsed.Value;
            }

            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var box = await db.Lockboxes.SingleAsync(b => b.Id == setBoxId);
                Assert.IsFalse(box.Parameters.Contains(boxSetValue, StringComparison.Ordinal));
                var submitAudit = await db.AuditEvents.SingleAsync(a => a.Action == "lockbox.submit" && a.ResourceId == setBoxId);
                StringAssert.Contains(submitAudit.Detail, "SshSignature");
                StringAssert.Contains(submitAudit.Detail, "AuthenticationEventId");

                var setTask = new WorkflowRun
                {
                    ParentId = box.WorkflowId,
                    RootId = box.WorkflowId!.Value,
                    LockboxId = box.Id,
                    MachineId = targetId,
                    IsMachineTask = true,
                    Definition = box.Definition,
                    Version = box.Version,
                    State = RunState.Running,
                    Input = JsonSerializer.Deserialize<OperationRequest>(box.Parameters)!.Input
                };
                db.WorkflowRuns.Add(setTask);
                await db.SaveChangesAsync();

                using var taken = await PostSecretAsync($"/api/agent/box-secrets/{setTask.Id:D}/take-set", agentKey);
                Assert.AreEqual(HttpStatusCode.OK, taken.StatusCode);
                Assert.AreEqual(new BoxSecretValue(boxSetValue), await taken.Content.ReadFromJsonAsync<BoxSecretValue>());
            }

            // 2. Box secret reveal succeeds once over HTTPS with an SSH session and links the SSH session in audit.
            var revealPath = $"/api/v1/dms/box-secrets/{revealBoxId:D}/reveal";
            using (var insecureReveal = await PostSecretAsync(revealPath, owner.Token, secure: false))
                Assert.AreEqual(HttpStatusCode.Forbidden, insecureReveal.StatusCode);
            using (var agentReveal = await PostSecretAsync(revealPath, agentKey))
                Assert.AreEqual(HttpStatusCode.Forbidden, agentReveal.StatusCode);
            using (var revealed = await PostSecretAsync(revealPath, owner.Token))
            {
                Assert.AreEqual(HttpStatusCode.OK, revealed.StatusCode);
                var data = JObject.Parse(await revealed.Content.ReadAsStringAsync())["Data"]!;
                Assert.AreEqual(boxRevealValue, data["Value"]!.ToString());
            }
            using (var replayed = await PostSecretAsync(revealPath, owner.Token))
                Assert.AreEqual(HttpStatusCode.Gone, replayed.StatusCode);

            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var revealAudit = await db.AuditEvents.SingleAsync(a => a.Action == "box.secret.reveal" && a.ResourceId == revealBoxId);
                StringAssert.Contains(revealAudit.Detail, "CLOUDFLARE_API_TOKEN");
                StringAssert.Contains(revealAudit.Detail, "SshSignature");
                StringAssert.Contains(revealAudit.Detail, "AuthenticationEventId");
            }

            // 3. Database secret upsert succeeds over HTTPS with an SSH session and links the SSH session in audit.
            var upsertInput = new DatabaseUpsertInput(
                null,
                "appdb",
                "Settings",
                ["CfgKey"],
                new Dictionary<string, JsonElement>
                {
                    ["CfgKey"] = JsonSerializer.SerializeToElement("ZeroTrustApi"),
                    ["Enabled"] = JsonSerializer.SerializeToElement(true)
                },
                SecretColumns: ["ApiKey"],
                Container: new string('a', 64));
            var dbSubmission = new DatabaseUpsertSubmission(
                targetId,
                "SSH database secret upsert",
                OperationsWorkflows.DatabaseUpsert.Serialize(upsertInput),
                new Dictionary<string, string> { ["ApiKey"] = dbSecretValue });

            using (var insecureDb = await PostSecretAsync("/api/v1/dms/database-secrets/upsert", owner.Token, dbSubmission, secure: false))
                Assert.AreEqual(HttpStatusCode.Forbidden, insecureDb.StatusCode);
            using (var agentDb = await PostSecretAsync("/api/v1/dms/database-secrets/upsert", agentKey, dbSubmission))
                Assert.AreEqual(HttpStatusCode.Forbidden, agentDb.StatusCode);

            Guid dbBoxId;
            using (var dbResponse = await PostSecretAsync("/api/v1/dms/database-secrets/upsert", owner.Token, dbSubmission))
            {
                Assert.AreEqual(HttpStatusCode.OK, dbResponse.StatusCode);
                var data = JObject.Parse(await dbResponse.Content.ReadAsStringAsync())["Data"]!;
                Assert.IsTrue(LockboxId.TryParse(data["LockboxId"]!.ToString(), out var parsed));
                dbBoxId = parsed.Value;
            }

            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var box = await db.Lockboxes.SingleAsync(b => b.Id == dbBoxId);
                Assert.IsFalse(box.Parameters.Contains(dbSecretValue, StringComparison.Ordinal));
                var submitAudit = await db.AuditEvents.SingleAsync(a => a.Action == "lockbox.submit" && a.ResourceId == dbBoxId);
                StringAssert.Contains(submitAudit.Detail, "SshSignature");
                StringAssert.Contains(submitAudit.Detail, "AuthenticationEventId");

                var dbTask = new WorkflowRun
                {
                    ParentId = box.WorkflowId,
                    RootId = box.WorkflowId!.Value,
                    LockboxId = box.Id,
                    MachineId = targetId,
                    IsMachineTask = true,
                    Definition = box.Definition,
                    Version = box.Version,
                    State = RunState.Running,
                    Input = JsonSerializer.Deserialize<OperationRequest>(box.Parameters)!.Input
                };
                db.WorkflowRuns.Add(dbTask);
                await db.SaveChangesAsync();

                using var taken = await PostSecretAsync($"/api/agent/database-secrets/{dbTask.Id:D}/take", agentKey);
                Assert.AreEqual(HttpStatusCode.OK, taken.StatusCode);
                var payload = await taken.Content.ReadFromJsonAsync<DatabaseUpsertSecretsPayload>();
                Assert.IsNotNull(payload);
                Assert.AreEqual(dbSecretValue, payload.Secrets["ApiKey"]);
            }

            // 4. Revoking the SSH key immediately invalidates secret endpoints for the session token.
            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var key = await db.PersonalSshKeys.SingleAsync(k => k.Id == owner.KeyId);
                key.RevokedAt = DateTime.UtcNow;
                await db.SaveChangesAsync();
            }

            foreach (var secretRoute in new[]
                     {
                         "/api/v1/dms/box-secrets/set",
                         revealPath,
                         "/api/v1/dms/database-secrets/upsert"
                     })
            {
                using var revoked = await PostSecretAsync(secretRoute, owner.Token, new { });
                Assert.AreEqual(HttpStatusCode.Unauthorized, revoked.StatusCode, $"Expected 401 after key revocation on {secretRoute}.");
            }
        }
        finally { directory.Delete(true); }
    }

    private async Task<HttpResponseMessage> PostSecretAsync(string path, string token, object? value = null, bool secure = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (secure) request.Headers.Add("X-Forwarded-Proto", "https");
        if (value != null) request.Content = JsonContent.Create(value);
        return await Http.SendAsync(request);
    }

    private async Task<(string UserId, Guid KeyId, string Token)> CreateSshSessionAsync(string directory, string prefix, string userName)
    {
        var keyPath = Path.Combine(directory, prefix + "-key");
        await RunAsync("-q", "-t", "ed25519", "-N", "", "-f", keyPath);
        Guid keyId;
        string userId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var user = new User { UserName = userName, DisplayName = userName, SecurityStamp = "test-stamp" };
            var key = new PersonalSshKey
            {
                UserId = user.Id,
                Name = prefix,
                PublicKey = await File.ReadAllTextAsync(keyPath + ".pub"),
                Fingerprint = "fixture-" + prefix,
                Slot = 1,
                VerifiedAt = DateTime.UtcNow
            };
            db.Users.Add(user);
            db.PersonalSshKeys.Add(key);
            db.UserClaims.Add(new Microsoft.AspNetCore.Identity.IdentityUserClaim<string>
            {
                UserId = user.Id,
                ClaimType = Authorization.AppPermissions.Type,
                ClaimValue = Authorization.AppPermissionNames.CanReadDmsOperations
            });
            await db.SaveChangesAsync();
            keyId = key.Id;
            userId = user.Id;
        }
        using var challengeResponse = await Http.PostAsJsonAsync("/api/v1/dms/auth/ssh/challenge", new { KeyId = keyId });
        Assert.AreEqual(HttpStatusCode.OK, challengeResponse.StatusCode);
        var challenge = JObject.Parse(await challengeResponse.Content.ReadAsStringAsync())["Data"]!;
        var messagePath = Path.Combine(directory, prefix + "-message");
        await File.WriteAllTextAsync(messagePath, challenge["Message"]!.ToString());
        await RunAsync("-Y", "sign", "-n", challenge["Namespace"]!.ToString(), "-f", keyPath, messagePath);
        using var sessionResponse = await Http.PostAsJsonAsync("/api/v1/dms/auth/ssh/session",
            new { ChallengeId = challenge["ChallengeId"]!.ToString(), Signature = await File.ReadAllTextAsync(messagePath + ".sig") });
        Assert.AreEqual(HttpStatusCode.OK, sessionResponse.StatusCode);
        var token = JObject.Parse(await sessionResponse.Content.ReadAsStringAsync())["Data"]!["AccessToken"]!.ToString();
        Assert.StartsWith(SshAuthenticationService.TokenPrefix, token);
        return (userId, keyId, token);
    }

    [TestMethod]
    public async Task InvalidInputUsesTheStandardErrorEnvelope()
    {
        using var response = await Http.PostAsJsonAsync("/api/v1/dms/auth/ssh/session",
            new { ChallengeId = Guid.NewGuid(), Signature = new string('A', 16385) });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var envelope = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual((int)Code.InvalidInput, envelope["Code"]!.Value<int>());
        Assert.IsFalse(string.IsNullOrWhiteSpace(envelope["Message"]!.ToString()));
    }

    [TestMethod]
    public async Task PublicKeyLookupRequiresUniqueVerifiedRegistrationAndDoesNotRevealAccounts()
    {
        const string publicKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIHpyp+C8Ia2B6RVM1UCr5HG+EtGR2xz5OF05P9kPz84D";
        var canonical = SshPublicKey.Parse(publicKey);
        Guid keyId;
        Guid duplicateId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var first = new User { UserName = "lookup-first-" + Guid.NewGuid(), DisplayName = "First" };
            var second = new User { UserName = "lookup-second-" + Guid.NewGuid(), DisplayName = "Second" };
            db.Users.AddRange(first, second);
            var key = new PersonalSshKey { UserId = first.Id, Name = "Lookup", PublicKey = canonical.Key,
                Fingerprint = canonical.Fingerprint, Slot = 1, VerifiedAt = DateTime.UtcNow };
            var duplicate = new PersonalSshKey { UserId = second.Id, Name = "Pending", PublicKey = canonical.Key,
                Fingerprint = canonical.Fingerprint, Slot = 0 };
            db.PersonalSshKeys.AddRange(key, duplicate);
            await db.SaveChangesAsync();
            keyId = key.Id;
            duplicateId = duplicate.Id;
        }
        using var unique = await Http.PostAsJsonAsync("/api/v1/dms/auth/ssh/challenge", new { PublicKey = publicKey + " comment" });
        Assert.AreEqual(HttpStatusCode.OK, unique.StatusCode);
        var data = JObject.Parse(await unique.Content.ReadAsStringAsync())["Data"]!;
        StringAssert.Contains(data["Message"]!.ToString(), $"key:{keyId:D}");
        using (var scope = Server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var duplicate = await db.PersonalSshKeys.FindAsync(duplicateId);
            duplicate!.Slot = 1;
            duplicate.VerifiedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        using var ambiguous = await Http.PostAsJsonAsync("/api/v1/dms/auth/ssh/challenge", new { PublicKey = publicKey });
        Assert.AreEqual(HttpStatusCode.Conflict, ambiguous.StatusCode);
        var error = await ambiguous.Content.ReadAsStringAsync();
        StringAssert.Contains(error, "--ssh-key-id");
        Assert.DoesNotContain("lookup-first-", error);
        Assert.DoesNotContain("lookup-second-", error);
        Assert.DoesNotContain(keyId.ToString(), error);
        using var explicitSelection = await Http.PostAsJsonAsync("/api/v1/dms/auth/ssh/challenge", new { PublicKey = publicKey, KeyId = keyId });
        Assert.AreEqual(HttpStatusCode.OK, explicitSelection.StatusCode);
        var unmatchedKey = publicKey.Replace("z84D", "z84E", StringComparison.Ordinal);
        using var noMatch = await Http.PostAsJsonAsync("/api/v1/dms/auth/ssh/challenge", new { PublicKey = unmatchedKey });
        Assert.AreEqual(HttpStatusCode.Unauthorized, noMatch.StatusCode);
        using var mismatchedSelection = await Http.PostAsJsonAsync("/api/v1/dms/auth/ssh/challenge", new { PublicKey = unmatchedKey, KeyId = keyId });
        Assert.AreEqual(HttpStatusCode.Unauthorized, mismatchedSelection.StatusCode);
        using (var scope = Server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            foreach (var id in new[] { keyId, duplicateId })
            {
                var key = await db.PersonalSshKeys.FindAsync(id);
                key!.RevokedAt = DateTime.UtcNow;
            }
            await db.SaveChangesAsync();
        }
        using var revoked = await Http.PostAsJsonAsync("/api/v1/dms/auth/ssh/challenge", new { PublicKey = publicKey });
        Assert.AreEqual(HttpStatusCode.Unauthorized, revoked.StatusCode);
        using var malformed = await Http.PostAsJsonAsync("/api/v1/dms/auth/ssh/challenge", new { PublicKey = "not-a-key" });
        Assert.AreEqual(HttpStatusCode.BadRequest, malformed.StatusCode);
        using var missing = await Http.PostAsJsonAsync("/api/v1/dms/auth/ssh/challenge", new { });
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
    }

    private static async Task RunAsync(params string[] args)
    {
        var start = new ProcessStartInfo("/usr/bin/ssh-keygen") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode, await process.StandardError.ReadToEndAsync());
    }
}

[TestClass]
public sealed class ProductionSshAuthenticationApiTests : TestBase
{
    protected override string[] ServerArguments =>
        ["--environment=Production", "Dms:SshAuthentication:Enabled=true", "Dms:SshAuthentication:Audience=https://dms.test/"];

    [TestMethod]
    public async Task ProductionRejectsPlainHttpAuthenticationRequests()
    {
        using var response = await Http.PostAsJsonAsync("/api/v1/dms/auth/ssh/challenge", new { KeyId = Guid.NewGuid() });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        var envelope = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual((int)Code.Unauthorized, envelope["Code"]!.Value<int>());
        Assert.AreEqual("HTTPS is required for SSH authentication.", envelope["Message"]!.ToString());
    }
}

[TestClass]
public sealed class DisabledSshAuthenticationApiTests : TestBase
{
    protected override string[] ServerArguments => ["--environment=Development", "Dms:SshAuthentication:Enabled=false"];

    [TestMethod]
    public async Task DefaultConfigurationDoesNotEnableSignatureLogin()
    {
        using var response = await Http.PostAsJsonAsync("/api/v1/dms/auth/ssh/challenge", new { KeyId = Guid.NewGuid() });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        var envelope = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual((int)Code.NotFound, envelope["Code"]!.Value<int>());
        Assert.IsFalse(string.IsNullOrWhiteSpace(envelope["Message"]!.ToString()));
    }
}
