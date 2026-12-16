using System.Diagnostics;
using System.Text.Json;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.Services.Authentication;
using Microsoft.AspNetCore.Identity;

namespace Aiursoft.DMS.Tests.IntegrationTests;

[TestClass]
public class CliLoginTests : TestBase
{
    protected override string[] ServerArguments =>
        ["--environment=Development", "Dms:SshAuthentication:Enabled=true", "Dms:SshAuthentication:Audience=https://localhost/"];

    private readonly string _home = Directory.CreateTempSubdirectory("DmsLogin-").FullName;
    private string AuthPath => Path.Combine(_home, ".DMS", "auth.json");

    private async Task<string> CreateKeyAsync()
    {
        using var scope = Server!.Services.CreateScope();
        var name = "login-" + Guid.NewGuid().ToString("N");
        var user = new User { UserName = name, Email = name + "@example.test", DisplayName = "CLI login" };
        var created = await scope.ServiceProvider.GetRequiredService<UserManager<User>>().CreateAsync(user);
        Assert.IsTrue(created.Succeeded, string.Join("; ", created.Errors.Select(e => e.Description)));
        var key = DmsKeyAuthenticationHandler.CreateKey(false);
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        db.PersonalApiKeys.Add(new PersonalApiKey { UserId = user.Id, Name = "Login", KeyHash = DmsKeyAuthenticationHandler.Hash(key), ExpiresAt = DateTime.UtcNow.AddHours(1) });
        await db.SaveChangesAsync();
        return key;
    }

    private async Task<(int Code, string Output, string Error)> RunAsync(string[] arguments, string input = "", Dictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Aiursoft.DMS.sln"))) root = root.Parent;
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        start.ArgumentList.Add(Path.Combine(root!.FullName, "src", "Aiursoft.DMS.Client", "bin", configuration, "net10.0", "dms.dll"));
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["HOME"] = _home;
        start.Environment["USERPROFILE"] = _home;
        start.Environment["DOTNET_CLI_HOME"] = _home;
        start.Environment.Remove("DMS_SERVER"); start.Environment.Remove("DMS_API_KEY"); start.Environment.Remove("DMS_SSH_IDENTITY");
        if (environment != null) foreach (var entry in environment) start.Environment[entry.Key] = entry.Value;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(input); process.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        return (process.ExitCode, await output, await error);
    }

    private async Task LoginAsync(string key)
    {
        var result = await RunAsync(["login", "--legacy-api-key"], $"{Http.BaseAddress}\n{key}\n");
        Assert.AreEqual(0, result.Code, result.Error);
        StringAssert.Contains(result.Output, $"{Http.BaseAddress}DmsAccess/Keys");
        Assert.IsFalse((result.Output + result.Error).Contains(key, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task LoginPersistsVerifiedKeyAndNewProcessUsesIt()
    {
        var key = await CreateKeyAsync();
        await LoginAsync(key);
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(AuthPath));
        Assert.AreEqual(key, saved.RootElement.GetProperty("ApiKey").GetString());
        if (!OperatingSystem.IsWindows())
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(AuthPath));
        var whoami = await RunAsync(["access", "whoami"]);
        Assert.AreEqual(0, whoami.Code, whoami.Error);
        StringAssert.Contains(whoami.Output, "login-");
        Assert.IsFalse((whoami.Output + whoami.Error).Contains(key, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task FailedAndAbortedLoginPreservePreviousAuthentication()
    {
        await LoginAsync(await CreateKeyAsync());
        var previous = await File.ReadAllTextAsync(AuthPath);
        var rejected = await RunAsync(["login", "--legacy-api-key", "--dms-server-endpoint", Http.BaseAddress!.ToString()], "invalid-test-key\n");
        Assert.AreEqual(1, rejected.Code);
        Assert.IsFalse((rejected.Output + rejected.Error).Contains("invalid-test-key", StringComparison.Ordinal));
        Assert.AreEqual(previous, await File.ReadAllTextAsync(AuthPath));
        var aborted = await RunAsync(["login", "--legacy-api-key"]);
        Assert.AreEqual(1, aborted.Code);
        Assert.AreEqual(previous, await File.ReadAllTextAsync(AuthPath));
        var whoami = await RunAsync(["access", "whoami"]);
        Assert.AreEqual(0, whoami.Code, whoami.Error);
    }

    [TestMethod]
    public async Task FlagsOverrideEnvironmentWhichOverridesSavedAuthentication()
    {
        var key = await CreateKeyAsync(); await LoginAsync(key);
        var environment = new Dictionary<string, string> { ["DMS_SERVER"] = Http.BaseAddress!.ToString(), ["DMS_API_KEY"] = "invalid-test-key" };
        var rejected = await RunAsync(["access", "whoami"], environment: environment);
        Assert.AreEqual(1, rejected.Code);
        var explicitKey = await RunAsync(["access", "whoami", "--api-key", key], environment: environment);
        Assert.AreEqual(0, explicitKey.Code, explicitKey.Error);
        environment["DMS_SERVER"] = "http://127.0.0.1:1"; environment["DMS_API_KEY"] = key;
        var explicitEndpoint = await RunAsync(["access", "whoami", "--dms-server-endpoint", Http.BaseAddress.ToString()], environment: environment);
        Assert.AreEqual(0, explicitEndpoint.Code, explicitEndpoint.Error);
    }

    [TestMethod]
    public async Task EndpointOverrideCannotReuseKeySavedForAnotherController()
    {
        await LoginAsync(await CreateKeyAsync());
        var result = await RunAsync(["access", "whoami", "--dms-server-endpoint", "http://127.0.0.1:1"]);
        Assert.AreEqual(1, result.Code);
        StringAssert.Contains(result.Error, "for this Controller");
    }

    [TestMethod]
    public async Task EndpointHelpUsesCanonicalNameAndRejectsRemovedServerFlag()
    {
        foreach (var command in new[] { new[] { "login" }, new[] { "artifact", "ls" } })
        {
            var help = await RunAsync([.. command, "--help"]);
            Assert.AreEqual(0, help.Code, help.Error);
            StringAssert.Contains(help.Output, "--dms-server-endpoint");
            Assert.DoesNotContain("--server", help.Output);
        }

        var invalid = await RunAsync(["artifact", "ls", "--dms-server-endpoint", Guid.NewGuid().ToString()]);
        Assert.AreEqual(1, invalid.Code);
        StringAssert.Contains(invalid.Error, "--dms-server-endpoint");
        StringAssert.Contains(invalid.Error, "--machine-id");

        var key = await CreateKeyAsync();
        var endpoint = Http.BaseAddress!.ToString();
        var legacyLogin = await RunAsync(["login", "--server", endpoint], $"{key}\n");
        Assert.AreNotEqual(0, legacyLogin.Code);
        StringAssert.Contains(legacyLogin.Error, "--server");
        Assert.IsFalse(File.Exists(AuthPath));

        var login = await RunAsync(["login", "--legacy-api-key", "--dms-server-endpoint", endpoint], $"{key}\n");
        Assert.AreEqual(0, login.Code, login.Error);

        var legacyCommand = await RunAsync(["access", "whoami", "--server", endpoint]);
        Assert.AreNotEqual(0, legacyCommand.Code);
        StringAssert.Contains(legacyCommand.Error, "--server");

        var mixedFlags = await RunAsync(["access", "whoami", "--dms-server-endpoint", endpoint, "--server", "http://127.0.0.1:1"]);
        Assert.AreNotEqual(0, mixedFlags.Code);
        StringAssert.Contains(mixedFlags.Error, "--server");

        var canonical = await RunAsync(["access", "whoami", "--dms-server-endpoint", endpoint]);
        Assert.AreEqual(0, canonical.Code, canonical.Error);
    }

    [TestMethod]
    public async Task CorruptAuthenticationCanBeBypassedOrReplacedByLogin()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AuthPath)!);
        await File.WriteAllTextAsync(AuthPath, "{invalid-test-secret}");
        var rejected = await RunAsync(["access", "whoami"]);
        Assert.AreEqual(1, rejected.Code);
        Assert.IsFalse(rejected.Error.Contains("invalid-test-secret", StringComparison.Ordinal));
        var key = await CreateKeyAsync();
        var explicitCredentials = await RunAsync(["access", "whoami", "--dms-server-endpoint", Http.BaseAddress!.ToString(), "--api-key", key]);
        Assert.AreEqual(0, explicitCredentials.Code, explicitCredentials.Error);
        await LoginAsync(key);
        Assert.AreEqual(0, (await RunAsync(["access", "whoami"])).Code);
    }

    [TestMethod]
    public async Task DefaultSshAuthenticationTakesPrecedenceOverLegacyApiKeyAndNeverFallsBack()
    {
        var apiKey = await CreateKeyAsync();
        await LoginAsync(apiKey);
        var previous = await File.ReadAllTextAsync(AuthPath);
        var identity = Path.Combine(_home, "identity");
        var start = new ProcessStartInfo("ssh-keygen") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var value in new[] { "-q", "-t", "ed25519", "-N", "", "-f", identity }) start.ArgumentList.Add(value);
        using (var keygen = Process.Start(start)!)
        {
            await keygen.WaitForExitAsync();
            Assert.AreEqual(0, keygen.ExitCode, await keygen.StandardError.ReadToEndAsync());
        }
        Guid keyId;
        var audience = new UriBuilder(Http.BaseAddress!) { Scheme = "https", Port = Http.BaseAddress!.Port }.Uri.AbsoluteUri;
        using (var scope = Server!.Services.CreateScope())
        {
            // 测试启动时的随机端口已确定，通过监视选项更新该实例的固定 audience。
            var monitor = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<Configuration.SshAuthenticationOptions>>();
            monitor.CurrentValue.Audience = audience;
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var ownerId = db.PersonalApiKeys.Single(key => key.KeyHash == DmsKeyAuthenticationHandler.Hash(apiKey)).UserId;
            var publicKey = await File.ReadAllTextAsync(identity + ".pub");
            var key = new PersonalSshKey { UserId = ownerId, Name = "CLI SSH", Slot = 1, VerifiedAt = DateTime.UtcNow,
                PublicKey = Contracts.SshPublicKey.Parse(publicKey).Key, Fingerprint = Contracts.SshPublicKey.Parse(publicKey).Fingerprint };
            db.PersonalSshKeys.Add(key);
            await db.SaveChangesAsync();
            keyId = key.Id;
        }
        var endpoint = Http.BaseAddress!.ToString();

        // Default `dms login` uses SSH authentication without requiring --zero-trust.
        var login = await RunAsync(["login", "--dms-server-endpoint", endpoint, "--identity", identity]);
        Assert.AreEqual(0, login.Code, login.Error);
        Assert.AreEqual(previous, await File.ReadAllTextAsync(AuthPath));
        File.Delete(identity + ".pub");
        var derived = await RunAsync(["login", "--identity", identity]);
        Assert.AreEqual(0, derived.Code, derived.Error);
        // Legacy --zero-trust flag remains supported for compatibility.
        var renew = await RunAsync(["login", "--zero-trust", "--dms-server-endpoint", endpoint, "--ssh-key-id", keyId.ToString(), "--identity", identity]);
        Assert.AreEqual(0, renew.Code, renew.Error);

        var sessionPath = Path.Combine(_home, ".DMS", "ssh-session.json");
        Assert.IsTrue(File.Exists(sessionPath));
        if (!OperatingSystem.IsWindows())
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(sessionPath));

        // Subsequent commands default to the saved SSH session without --zero-trust, even though auth.json still exists.
        var defaultSsh = await RunAsync(["access", "whoami"]);
        Assert.AreEqual(0, defaultSsh.Code, defaultSsh.Error);
        StringAssert.Contains(defaultSsh.Output, "login-");

        // Explicit --zero-trust ignores DMS_API_KEY; without --zero-trust or DMS_SSH_IDENTITY, DMS_API_KEY overrides saved sessions.
        var environment = new Dictionary<string, string> { ["DMS_API_KEY"] = "invalid-api-key" };
        var forcedSsh = await RunAsync(["access", "whoami", "--zero-trust"], environment: environment);
        Assert.AreEqual(0, forcedSsh.Code, forcedSsh.Error);
        var envApiKeyOverride = await RunAsync(["access", "whoami"], environment: environment);
        Assert.AreEqual(1, envApiKeyOverride.Code);

        // Explicit --identity implies SSH authentication without --zero-trust, and cannot be combined with --api-key or --legacy-api-key.
        var impliedSsh = await RunAsync(["access", "whoami", "--identity", identity], environment: environment);
        Assert.AreEqual(0, impliedSsh.Code, impliedSsh.Error);
        var mixedZeroTrust = await RunAsync(["access", "whoami", "--zero-trust", "--api-key", apiKey]);
        Assert.AreEqual(1, mixedZeroTrust.Code);
        var mixedIdentity = await RunAsync(["access", "whoami", "--identity", identity, "--api-key", apiKey]);
        Assert.AreEqual(1, mixedIdentity.Code);
        var mixedLegacyLogin = await RunAsync(["login", "--legacy-api-key", "--identity", identity]);
        Assert.AreEqual(1, mixedLegacyLogin.Code);

        using (var scope = Server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var key = await db.PersonalSshKeys.FindAsync(keyId);
            key!.RevokedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        // Revoking the SSH key fails default commands cleanly with an SSH error and must NOT fall back to auth.json.
        var revokedDefault = await RunAsync(["access", "whoami"]);
        Assert.AreEqual(1, revokedDefault.Code);
        StringAssert.Contains(revokedDefault.Error, "SSH session authentication failed");
        var revokedExplicit = await RunAsync(["access", "whoami", "--zero-trust"]);
        Assert.AreEqual(1, revokedExplicit.Code);
        var priorSession = await File.ReadAllTextAsync(sessionPath);
        var failedLogin = await RunAsync(["login"]);
        Assert.AreEqual(1, failedLogin.Code);
        Assert.AreEqual(priorSession, await File.ReadAllTextAsync(sessionPath));
        var otherController = await RunAsync(["access", "whoami", "--dms-server-endpoint", "http://127.0.0.1:1", "--identity", identity]);
        Assert.AreEqual(1, otherController.Code);
        Assert.AreEqual(priorSession, await File.ReadAllTextAsync(sessionPath));
        Assert.AreEqual(previous, await File.ReadAllTextAsync(AuthPath));
    }

    [TestMethod]
    public async Task DmsSshIdentityEnvironmentVariableAuthenticatesColdStartAndRespectsPrecedence()
    {
        var firstApiKey = await CreateKeyAsync();
        var secondApiKey = await CreateKeyAsync();
        var firstIdentity = Path.Combine(_home, "env-first-identity");
        var secondIdentity = Path.Combine(_home, "env-second-identity");
        foreach (var path in new[] { firstIdentity, secondIdentity })
        {
            var start = new ProcessStartInfo("ssh-keygen") { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var value in new[] { "-q", "-t", "ed25519", "-N", "", "-f", path }) start.ArgumentList.Add(value);
            using var keygen = Process.Start(start)!;
            await keygen.WaitForExitAsync();
            Assert.AreEqual(0, keygen.ExitCode, await keygen.StandardError.ReadToEndAsync());
        }

        string firstUserName;
        string secondUserName;
        var audience = new UriBuilder(Http.BaseAddress!) { Scheme = "https", Port = Http.BaseAddress!.Port }.Uri.AbsoluteUri;
        using (var scope = Server!.Services.CreateScope())
        {
            var monitor = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<Configuration.SshAuthenticationOptions>>();
            monitor.CurrentValue.Audience = audience;
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();

            var firstOwnerId = db.PersonalApiKeys.Single(key => key.KeyHash == DmsKeyAuthenticationHandler.Hash(firstApiKey)).UserId;
            var secondOwnerId = db.PersonalApiKeys.Single(key => key.KeyHash == DmsKeyAuthenticationHandler.Hash(secondApiKey)).UserId;
            firstUserName = db.Users.Single(u => u.Id == firstOwnerId).UserName!;
            secondUserName = db.Users.Single(u => u.Id == secondOwnerId).UserName!;

            var firstParsed = Contracts.SshPublicKey.Parse(await File.ReadAllTextAsync(firstIdentity + ".pub"));
            var secondParsed = Contracts.SshPublicKey.Parse(await File.ReadAllTextAsync(secondIdentity + ".pub"));
            db.PersonalSshKeys.AddRange(
                new PersonalSshKey
                {
                    UserId = firstOwnerId, Name = "Env First", Slot = 1, VerifiedAt = DateTime.UtcNow,
                    PublicKey = firstParsed.Key, Fingerprint = firstParsed.Fingerprint
                },
                new PersonalSshKey
                {
                    UserId = secondOwnerId, Name = "Env Second", Slot = 1, VerifiedAt = DateTime.UtcNow,
                    PublicKey = secondParsed.Key, Fingerprint = secondParsed.Fingerprint
                });
            await db.SaveChangesAsync();
        }

        var endpoint = Http.BaseAddress!.ToString();

        // 1. Cold start with DMS_SSH_IDENTITY and DMS_SERVER works without `dms login` or `--zero-trust`,
        //    and takes precedence over DMS_API_KEY.
        var env = new Dictionary<string, string>
        {
            ["DMS_SERVER"] = endpoint,
            ["DMS_SSH_IDENTITY"] = firstIdentity,
            ["DMS_API_KEY"] = "invalid-api-key"
        };
        var whoamiFirst = await RunAsync(["access", "whoami"], environment: env);
        Assert.AreEqual(0, whoamiFirst.Code, whoamiFirst.Error);
        StringAssert.Contains(whoamiFirst.Output, firstUserName);

        // 2. Explicit --identity overrides DMS_SSH_IDENTITY and authenticates as the second key's owner.
        var whoamiSecond = await RunAsync(["access", "whoami", "--identity", secondIdentity], environment: env);
        Assert.AreEqual(0, whoamiSecond.Code, whoamiSecond.Error);
        StringAssert.Contains(whoamiSecond.Output, secondUserName);

        // 3. Explicit --api-key overrides DMS_SSH_IDENTITY when no SSH flag is passed.
        var explicitApiKey = await RunAsync(["access", "whoami", "--api-key", firstApiKey], environment: env);
        Assert.AreEqual(0, explicitApiKey.Code, explicitApiKey.Error);
        StringAssert.Contains(explicitApiKey.Output, firstUserName);

        // 4. Empty home with no saved credentials and no default ~/.ssh/id_ed25519 defaults to SSH and guides the user.
        File.Delete(Path.Combine(_home, ".DMS", "ssh-session.json"));
        var fresh = await RunAsync(["access", "whoami", "--dms-server-endpoint", endpoint]);
        Assert.AreEqual(1, fresh.Code);
        StringAssert.Contains(fresh.Error, "dms login");
        StringAssert.Contains(fresh.Error, "DMS_SSH_IDENTITY");
    }

    [TestMethod]
    public async Task ZeroTrustArtifactCommandsWorkAndReportAccurateHttpErrors()
    {
        var apiKey = await CreateKeyAsync();
        var identity = Path.Combine(_home, "artifact-identity");
        var start = new ProcessStartInfo("ssh-keygen") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var value in new[] { "-q", "-t", "ed25519", "-N", "", "-f", identity }) start.ArgumentList.Add(value);
        using (var keygen = Process.Start(start)!)
        {
            await keygen.WaitForExitAsync();
            Assert.AreEqual(0, keygen.ExitCode, await keygen.StandardError.ReadToEndAsync());
        }

        Guid keyId;
        var audience = new UriBuilder(Http.BaseAddress!) { Scheme = "https", Port = Http.BaseAddress!.Port }.Uri.AbsoluteUri;
        using (var scope = Server!.Services.CreateScope())
        {
            var monitor = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<Configuration.SshAuthenticationOptions>>();
            monitor.CurrentValue.Audience = audience;
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var ownerId = db.PersonalApiKeys.Single(key => key.KeyHash == DmsKeyAuthenticationHandler.Hash(apiKey)).UserId;
            db.UserClaims.Add(new IdentityUserClaim<string>
            {
                UserId = ownerId,
                ClaimType = Authorization.AppPermissions.Type,
                ClaimValue = Authorization.AppPermissionNames.CanReadDmsOperations
            });
            var parsed = Contracts.SshPublicKey.Parse(await File.ReadAllTextAsync(identity + ".pub"));
            var key = new PersonalSshKey
            {
                UserId = ownerId,
                Name = "Artifact SSH",
                Slot = 1,
                VerifiedAt = DateTime.UtcNow,
                PublicKey = parsed.Key,
                Fingerprint = parsed.Fingerprint
            };
            db.PersonalSshKeys.Add(key);
            await db.SaveChangesAsync();
            keyId = key.Id;
        }

        var endpoint = Http.BaseAddress!.ToString();
        var login = await RunAsync(["login", "--zero-trust", "--dms-server-endpoint", endpoint, "--identity", identity]);
        Assert.AreEqual(0, login.Code, login.Error);

        var sourceFile = Path.Combine(_home, "bcache-info.json");
        const string payload = "{\"bcache\":[{\"name\":\"bcache0\"}]}\n";
        await File.WriteAllTextAsync(sourceFile, payload);

        var upload = await RunAsync(["artifact", "upload", "--file", sourceFile, "--output-format", "json", "--zero-trust"]);
        Assert.AreEqual(0, upload.Code, upload.Error);
        using var uploadDoc = JsonDocument.Parse(upload.Output);
        var artifactId = uploadDoc.RootElement.GetProperty("Data").GetProperty("Id").GetString()!;

        var get = await RunAsync(["artifact", "get", "--id", artifactId, "--zero-trust"]);
        Assert.AreEqual(0, get.Code, get.Error);
        StringAssert.Contains(get.Output, "bcache-info.json");

        var downloadFile = Path.Combine(_home, "downloaded-bcache-info.json");
        var download = await RunAsync(["artifact", "download", "--id", artifactId, "--file", downloadFile, "--zero-trust"]);
        Assert.AreEqual(0, download.Code, download.Error);
        Assert.AreEqual(payload, await File.ReadAllTextAsync(downloadFile));

        // HTTP 404 from DmsArtifactClient must report HTTP 404 instead of "Cannot reach the Controller".
        var missing = await RunAsync(["artifact", "get", "--id", Guid.NewGuid().ToString("D"), "--zero-trust"]);
        Assert.AreEqual(1, missing.Code);
        StringAssert.Contains(missing.Error, "Controller returned HTTP 404 (NotFound).");
        Assert.DoesNotContain("Cannot reach the Controller", missing.Error);

        // Invalid API key on artifact endpoint must report authentication failure, not network failure.
        var badKey = await RunAsync(["artifact", "get", "--id", artifactId, "--dms-server-endpoint", endpoint, "--api-key", "dmsu_invalid"]);
        Assert.AreEqual(1, badKey.Code);
        StringAssert.Contains(badKey.Error, "Authentication failed. Check your personal API Key and its expiry.");
        Assert.DoesNotContain("Cannot reach the Controller", badKey.Error);

        // Revoked SSH session on artifact endpoint must report SSH session auth failure, not network failure.
        using (var scope = Server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var key = await db.PersonalSshKeys.FindAsync(keyId);
            key!.RevokedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        var revoked = await RunAsync(["artifact", "get", "--id", artifactId, "--zero-trust"]);
        Assert.AreEqual(1, revoked.Code);
        StringAssert.Contains(revoked.Error, "SSH session authentication failed. Run 'dms login --zero-trust' again.");
        Assert.DoesNotContain("Cannot reach the Controller", revoked.Error);

        // Actual connection failure must still report unreachable Controller.
        var unreachable = await RunAsync(["artifact", "get", "--id", artifactId, "--dms-server-endpoint", "http://127.0.0.1:1", "--api-key", apiKey]);
        Assert.AreEqual(1, unreachable.Code);
        StringAssert.Contains(unreachable.Error, "Cannot reach the Controller. Check the endpoint and network connection.");
    }

    [TestMethod]
    public async Task ConcurrentZeroTrustRenewalsCoalesceThroughLocalFileLock()
    {
        var apiKey = await CreateKeyAsync();
        var identity = Path.Combine(_home, "concurrent-identity");
        var start = new ProcessStartInfo("ssh-keygen") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var value in new[] { "-q", "-t", "ed25519", "-N", "", "-f", identity }) start.ArgumentList.Add(value);
        using (var keygen = Process.Start(start)!)
        {
            await keygen.WaitForExitAsync();
            Assert.AreEqual(0, keygen.ExitCode, await keygen.StandardError.ReadToEndAsync());
        }

        Guid keyId;
        var audience = new UriBuilder(Http.BaseAddress!) { Scheme = "https", Port = Http.BaseAddress!.Port }.Uri.AbsoluteUri;
        using (var scope = Server!.Services.CreateScope())
        {
            var monitor = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<Configuration.SshAuthenticationOptions>>();
            monitor.CurrentValue.Audience = audience;
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var ownerId = db.PersonalApiKeys.Single(key => key.KeyHash == DmsKeyAuthenticationHandler.Hash(apiKey)).UserId;
            var parsed = Contracts.SshPublicKey.Parse(await File.ReadAllTextAsync(identity + ".pub"));
            var key = new PersonalSshKey
            {
                UserId = ownerId,
                Name = "Concurrent SSH",
                Slot = 1,
                VerifiedAt = DateTime.UtcNow,
                PublicKey = parsed.Key,
                Fingerprint = parsed.Fingerprint
            };
            db.PersonalSshKeys.Add(key);
            await db.SaveChangesAsync();
            keyId = key.Id;
        }

        var endpoint = Http.BaseAddress!.ToString();

        // 1. Seed an expired cached session and launch 6 concurrent CLI processes (exceeding both
        //    the server's 4-concurrent ssh-auth limit and 5-unexpired-challenge limit).
        var dmsDir = Path.Combine(_home, ".DMS");
        Directory.CreateDirectory(dmsDir);
        var sessionPath = Path.Combine(dmsDir, "ssh-session.json");
        var expiredToken = "dmss_" + new string('0', 64);
        await File.WriteAllTextAsync(sessionPath, JsonSerializer.Serialize(new
        {
            Endpoint = endpoint.TrimEnd('/'),
            KeyId = keyId,
            Identity = identity,
            AccessToken = expiredToken,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        }));

        var expiredRenewalResults = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(_ => RunAsync(["access", "whoami", "--zero-trust"])));

        foreach (var result in expiredRenewalResults)
        {
            Assert.AreEqual(0, result.Code, result.Error);
            StringAssert.Contains(result.Output, "login-");
        }

        var lockPath = Path.Combine(dmsDir, "ssh-session.lock");
        Assert.IsTrue(File.Exists(lockPath));
        if (!OperatingSystem.IsWindows())
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(lockPath));

        using (var scope = Server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            Assert.AreEqual(1, db.SshAuthenticationChallenges.Count(c => c.KeyId == keyId));
            Assert.AreEqual(1, db.SshAuthenticationSessions.Count(s => s.KeyId == keyId));
        }

        // 2. Remove the cached session and launch 6 concurrent cold-start processes without --ssh-key-id.
        File.Delete(sessionPath);
        var coldStartResults = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(_ => RunAsync(["access", "whoami", "--zero-trust", "--dms-server-endpoint", endpoint, "--identity", identity])));

        foreach (var result in coldStartResults)
        {
            Assert.AreEqual(0, result.Code, result.Error);
            StringAssert.Contains(result.Output, "login-");
        }

        using (var scope = Server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            Assert.AreEqual(2, db.SshAuthenticationChallenges.Count(c => c.KeyId == keyId));
            Assert.AreEqual(2, db.SshAuthenticationSessions.Count(s => s.KeyId == keyId));
        }
    }

    [TestMethod]
    public async Task RenewalLockTimesOutCleanlyWhenHeldAndSucceedsAfterRelease()
    {
        var lockPath = Path.Combine(_home, ".DMS", "timeout-test.lock");
        await using (var held = await Client.ZeroTrustAuthentication.AcquireLockAsync(lockPath, TimeSpan.FromSeconds(5)))
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() =>
                Client.ZeroTrustAuthentication.AcquireLockAsync(lockPath, TimeSpan.FromMilliseconds(150)));
            StringAssert.Contains(error.Message, "Timed out waiting for another DMS SSH login");
            Assert.IsNotNull(held);
        }

        await using var reacquired = await Client.ZeroTrustAuthentication.AcquireLockAsync(lockPath, TimeSpan.FromSeconds(5));
        Assert.IsNotNull(reacquired);
    }

    [TestCleanup]
    public override async Task CleanServer()
    {
        try { await base.CleanServer(); }
        finally { Directory.Delete(_home, recursive: true); }
    }
}
