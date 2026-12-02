using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Aiursoft.AiurProtocol.Models;
using Aiursoft.DMS.Entities;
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
    public async Task InvalidInputUsesTheStandardErrorEnvelope()
    {
        using var response = await Http.PostAsJsonAsync("/api/v1/dms/auth/ssh/session",
            new { ChallengeId = Guid.NewGuid(), Signature = new string('A', 16385) });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var envelope = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual((int)Code.InvalidInput, envelope["Code"]!.Value<int>());
        Assert.IsFalse(string.IsNullOrWhiteSpace(envelope["Message"]!.ToString()));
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
