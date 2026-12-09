using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Aiursoft.AiurProtocol.Models;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.SDK;
using Aiursoft.DMS.Services.Authentication;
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
            using var secret = await Http.PostAsJsonAsync("/api/v1/dms/box-secrets/set", new { });
            Assert.AreEqual(HttpStatusCode.Unauthorized, secret.StatusCode);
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
    public async Task SshSessionCoversUploadStatusAndSecretEndpointsRemainDmsKeyOnly()
    {
        var directory = Directory.CreateTempSubdirectory("dms-auth-endpoints-");
        try
        {
            var owner = await CreateSshSessionAsync(directory.FullName, "owner", "ssh-endpoints-owner-" + Guid.NewGuid().ToString("N"));
            var bytes = "upload-status-check"u8.ToArray();
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            var reference = new Contracts.ArtifactReference(Guid.NewGuid(), hash, bytes.Length, "file", "status.txt");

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

            // Secret-only human controllers must continue rejecting SSH sessions with 401 Unauthorized.
            foreach (var secretRoute in new[]
                     {
                         "/api/v1/dms/box-secrets/set",
                         $"/api/v1/dms/box-secrets/{Guid.NewGuid():D}/reveal",
                         "/api/v1/dms/database-secrets/upsert"
                     })
            {
                using var rejected = await Http.PostAsJsonAsync(secretRoute, new { });
                Assert.AreEqual(HttpStatusCode.Unauthorized, rejected.StatusCode, $"Expected 401 for SSH session on {secretRoute}.");
            }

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
        var canonical = Contracts.SshPublicKey.Parse(publicKey);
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
