using System.CommandLine;
using System.Diagnostics;
using System.Text.Json;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.SDK;
using Aiursoft.AiurProtocol.Services;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DMS.Client;

internal sealed class ZeroTrustOptions
{
    private readonly Option<bool> _enabled = new("--zero-trust")
        { Description = "Force SSH-signature short-session authentication (default when SSH session or DMS_SSH_IDENTITY is configured). Never falls back to an API key." };
    private readonly Option<string?> _identity = new("--identity")
        { Description = "SSH identity file, or public key file for ssh-agent. Overrides DMS_SSH_IDENTITY and implies SSH authentication." };
    private readonly Option<Guid?> _keyId = new("--ssh-key-id")
        { Description = "Optional SSH registration ID to disambiguate a public key registered to multiple accounts. Implies SSH authentication." };

    internal IEnumerable<Option> Options => [_enabled, _identity, _keyId];
    internal bool Enabled(ParseResult context) => context.GetValue(_enabled);
    internal string? Identity(ParseResult context) => context.GetValue(_identity);
    internal Guid? KeyId(ParseResult context) => context.GetValue(_keyId);
    internal bool HasExplicitSshOption(ParseResult context) =>
        Enabled(context) || Identity(context) != null || KeyId(context) != null;

    internal void Validate(ParseResult context, string? apiKey = null)
    {
        if (HasExplicitSshOption(context) && apiKey != null)
            throw new ArgumentException("SSH authentication options (--zero-trust, --identity, --ssh-key-id) cannot be combined with --api-key.");
    }
}

internal sealed record ZeroTrustSession(string Endpoint, Guid KeyId, string Identity, string AccessToken, DateTimeOffset ExpiresAt);

internal static class ZeroTrustAuthentication
{
    internal const string IdentityEnvironmentVariable = "DMS_SSH_IDENTITY";
    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(120);
    private static string SessionDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".DMS");
    private static string FilePath => Path.Combine(SessionDirectory, "ssh-session.json");
    private static string LockPath => Path.Combine(SessionDirectory, "ssh-session.lock");

    internal static string? ReadEnvironmentIdentity()
    {
        var value = Environment.GetEnvironmentVariable(IdentityEnvironmentVariable);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    internal static bool ShouldUseSsh(ZeroTrustOptions options, ParseResult context, string? explicitApiKey)
    {
        options.Validate(context, explicitApiKey);
        if (options.HasExplicitSshOption(context)) return true;
        if (explicitApiKey != null) return false;
        if (ReadEnvironmentIdentity() != null) return true;
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DMS_API_KEY"))) return false;
        if (File.Exists(FilePath)) return true;
        return !File.Exists(DmsCredentials.FilePath);
    }

    internal static Task<DmsCredentials> ResolveAsync(string? endpoint, Guid? keyId, string? identity,
        TextWriter error, bool forceLogin = false) =>
        ResolveAsync(endpoint, keyId, identity, error, forceLogin, DefaultLockTimeout);

    internal static async Task<DmsCredentials> ResolveAsync(string? endpoint, Guid? keyId, string? identity,
        TextWriter error, bool forceLogin, TimeSpan lockTimeout)
    {
        var initial = ResolveTarget(endpoint, keyId, identity, Load(), forceLogin);
        if (initial.Reusable != null)
            return new DmsCredentials(initial.Endpoint, initial.Reusable.AccessToken);

        await using var renewalLock = await AcquireLockAsync(LockPath, lockTimeout);

        // 持锁后重读缓存：若并发进程已完成续签，直接复用新会话，避免重复请求挑战触发服务端限流。
        var target = ResolveTarget(endpoint, keyId, identity, Load(), forceLogin);
        if (target.Reusable != null)
            return new DmsCredentials(target.Endpoint, target.Reusable.AccessToken);

        return await AuthenticateAndSaveAsync(target.Endpoint, target.Uri, target.KeyId, target.Identity, error);
    }

    private static (string Endpoint, Uri Uri, string Identity, Guid? KeyId, ZeroTrustSession? Reusable)
        ResolveTarget(string? requestedEndpoint, Guid? requestedKeyId, string? requestedIdentity, ZeroTrustSession? saved, bool forceLogin)
    {
        var endpoint = DmsCredentials.NormalizeEndpoint(
            requestedEndpoint ?? Environment.GetEnvironmentVariable("DMS_SERVER") ?? saved?.Endpoint ?? "https://dms.aiursoft.com/");
        var uri = new Uri(endpoint);
        if (uri.Scheme != "https" && !uri.IsLoopback)
            throw new ArgumentException("SSH authentication requires HTTPS, except for local loopback development.");
        var matched = saved is { } existing && existing.Endpoint == endpoint ? existing : null;
        var identity = ExpandIdentity(requestedIdentity ?? ReadEnvironmentIdentity() ?? matched?.Identity ?? "~/.ssh/id_ed25519");
        // 显式切换 identity 时不得沿用上一把密钥的登记 ID。
        var keyId = requestedKeyId ?? (matched?.Identity == identity ? matched.KeyId : null);
        if (keyId == Guid.Empty) throw new ArgumentException("--ssh-key-id must be a non-empty registration ID.");
        var reusable = !forceLogin && matched != null && matched.KeyId == keyId && matched.Identity == identity &&
                       matched.ExpiresAt > DateTimeOffset.UtcNow.AddSeconds(15)
            ? matched
            : null;
        return (endpoint, uri, identity, keyId, reusable);
    }

    private static async Task<DmsCredentials> AuthenticateAndSaveAsync(
        string endpoint, Uri uri, Guid? keyId, string identity, TextWriter error)
    {
        using var handler = new HttpClientHandler();
        handler.AllowAutoRedirect = false;
        handler.UseCookies = false;
        using var http = new HttpClient(handler);
        http.Timeout = TimeSpan.FromSeconds(30);
        var client = new SshAuthenticationClient(http, endpoint);
        var publicKey = await ReadPublicKeyAsync(identity);
        var challenge = await client.ChallengeByPublicKeyAsync(publicKey, keyId);
        var keyLine = challenge.Message.Split('\n').SingleOrDefault(line => line.StartsWith("key:", StringComparison.Ordinal));
        if (keyLine == null || !Guid.TryParse(keyLine[4..], out var resolvedKeyId) || resolvedKeyId == Guid.Empty ||
            (keyId != null && keyId != resolvedKeyId))
            throw new ArgumentException("The Controller returned a mismatched SSH registration.");
        keyId = resolvedKeyId;
        if (challenge.ChallengeId == Guid.Empty || challenge.Namespace != "aiursoft-dms-auth-v1" ||
            challenge.ExpiresAt <= DateTimeOffset.UtcNow || challenge.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(3) ||
            challenge.Message.Length > 8192 || !challenge.Message.StartsWith("dms-auth-v1\n", StringComparison.Ordinal) ||
            !challenge.Message.Contains($"\nkey:{keyId:D}\n", StringComparison.Ordinal) ||
            !challenge.Message.Contains($"\nchallenge:{challenge.ChallengeId:D}\n", StringComparison.Ordinal))
            throw new ArgumentException("The Controller returned an invalid SSH login challenge.");
        var audience = challenge.Message.Split('\n').SingleOrDefault(line => line.StartsWith("audience:", StringComparison.Ordinal));
        var expectedAudience = uri.Scheme == "http" && uri.IsLoopback
            ? new UriBuilder(uri) { Scheme = "https", Port = uri.Port }.Uri.AbsoluteUri.TrimEnd('/') : endpoint;
        if (audience == null || DmsCredentials.NormalizeEndpoint(audience[9..]) != expectedAudience)
            throw new ArgumentException("The SSH challenge audience does not match this Controller endpoint.");
        error.WriteLine($"SSH login to {endpoint}; key {keyId:D}. Confirm your YubiKey touch/PIN if requested. This signs a login challenge, not the command contents.");
        var signature = await SignAsync(identity, challenge);
        var session = await client.ExchangeAsync(challenge.ChallengeId, signature);
        if (session.TokenType != "Bearer" || session.AccessToken.Length != 69 || !session.AccessToken.StartsWith("dmss_", StringComparison.Ordinal) ||
            !session.AccessToken[5..].All(char.IsAsciiHexDigit) || session.ExpiresAt <= DateTimeOffset.UtcNow ||
            session.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(31))
            throw new ArgumentException("The Controller returned an invalid SSH session.");
        // 先验证身份，再原子替换独立缓存；不覆盖原 API Key 配置。
        using var provider = DmsCommandHandler.CreateProvider();
        var api = new DmsApiClient(provider.GetRequiredService<AiurProtocolClient>(), endpoint, session.AccessToken);
        await api.CurrentUserAsync();
        await SaveAsync(new ZeroTrustSession(endpoint, keyId.Value, identity, session.AccessToken, session.ExpiresAt));
        return new DmsCredentials(endpoint, session.AccessToken);
    }

    internal static async Task<FileStream> AcquireLockAsync(string lockPath, TimeSpan timeout)
    {
        EnsureDirectory(Path.GetDirectoryName(lockPath)!);
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.None
                };
                if (!OperatingSystem.IsWindows())
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                return new FileStream(lockPath, options);
            }
            catch (IOException exception) when (IsLockContention(exception))
            {
                if (deadline.Elapsed >= timeout)
                    throw new ArgumentException("Timed out waiting for another DMS SSH login to complete. Retry the command.");
                await Task.Delay(50);
            }
        }
    }

    private static bool IsLockContention(IOException exception) => OperatingSystem.IsWindows()
        ? exception.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021)
        : exception.HResult is 11 or 35;

    private static void EnsureDirectory(string directory)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static string ExpandIdentity(string path)
    {
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath)) throw new ArgumentException($"The SSH identity file does not exist. Run 'dms login --identity <file>', specify --identity <file>, or set {IdentityEnvironmentVariable}.");
        return fullPath;
    }

    private static async Task<string> ReadPublicKeyAsync(string identity)
    {
        // OpenSSH 导出公钥而非在 CLI 中解析私钥；优先使用标准配套公钥文件。
        var publicPath = identity.EndsWith(".pub", StringComparison.OrdinalIgnoreCase) ? identity : identity + ".pub";
        string publicKey;
        if (File.Exists(publicPath))
        {
            if (new FileInfo(publicPath).Length > 8192) throw new ArgumentException("The SSH public key file is too large.");
            publicKey = await File.ReadAllTextAsync(publicPath);
        }
        else
        {
            var start = new ProcessStartInfo("ssh-keygen") { UseShellExecute = false, RedirectStandardOutput = true };
            foreach (var value in new[] { "-y", "-f", identity }) start.ArgumentList.Add(value);
            try
            {
                using var process = Process.Start(start) ?? throw new IOException("Cannot start ssh-keygen.");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(110));
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                try
                {
                    await process.WaitForExitAsync(timeout.Token);
                    publicKey = await output;
                }
                finally
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        await process.WaitForExitAsync(CancellationToken.None);
                    }
                }
                if (process.ExitCode != 0) throw new ArgumentException("Cannot derive the SSH public key. Supply its matching .pub file or check the identity passphrase.");
            }
            catch (System.ComponentModel.Win32Exception) { throw new ArgumentException("Cannot start ssh-keygen. Install OpenSSH to use --zero-trust."); }
        }
        return SshPublicKey.Parse(publicKey.Trim()).Key;
    }

    private static ZeroTrustSession? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var saved = JsonSerializer.Deserialize<ZeroTrustSession>(File.ReadAllText(FilePath));
            if (saved == null || string.IsNullOrWhiteSpace(saved.Endpoint) || string.IsNullOrWhiteSpace(saved.Identity) ||
                saved.KeyId == Guid.Empty || string.IsNullOrWhiteSpace(saved.AccessToken) || saved.AccessToken.Length != 69 ||
                !saved.AccessToken.StartsWith("dmss_", StringComparison.Ordinal) || !saved.AccessToken[5..].All(char.IsAsciiHexDigit))
                throw new JsonException();
            return saved with { Endpoint = DmsCredentials.NormalizeEndpoint(saved.Endpoint) };
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        { throw new ArgumentException("Cannot read ~/.DMS/ssh-session.json. Remove the invalid cache before using --zero-trust."); }
    }

    private static async Task SaveAsync(ZeroTrustSession session)
    {
        var directory = SessionDirectory;
        EnsureDirectory(directory);
        var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(temporary, options)) await JsonSerializer.SerializeAsync(stream, session);
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static async Task<(Guid ChallengeId, string Signature)> SignStepUpApprovalAsync(
        DmsApiClient client,
        string endpoint,
        LockboxId lockboxId,
        Guid? requestedKeyId,
        string? requestedIdentity,
        TextWriter error)
    {
        var normalizedEndpoint = DmsCredentials.NormalizeEndpoint(endpoint);
        var uri = new Uri(normalizedEndpoint);
        if (uri.Scheme != "https" && !uri.IsLoopback)
            throw new ArgumentException("SSH step-up confirmation requires HTTPS, except for local loopback development.");

        var saved = Load();
        var matched = saved is { } existing && existing.Endpoint == normalizedEndpoint ? existing : null;
        var identity = ExpandIdentity(requestedIdentity ?? ReadEnvironmentIdentity() ?? matched?.Identity ?? "~/.ssh/id_ed25519");
        var keyId = requestedKeyId ?? (matched?.Identity == identity ? matched.KeyId : null);
        if (keyId == Guid.Empty) throw new ArgumentException("--ssh-key-id must be a non-empty registration ID.");

        var publicKey = await ReadPublicKeyAsync(identity);
        var challengeResponse = await client.CreateSshStepUpChallengeAsync(lockboxId, keyId, publicKey);
        if (challengeResponse.Data is not JObject data)
            throw new ArgumentException("The Controller returned an invalid step-up challenge response.");

        var challengeId = data["ChallengeId"]?.ToObject<Guid>() ?? Guid.Empty;
        var message = data["Message"]?.Value<string>() ?? string.Empty;
        var signatureNamespace = data["Namespace"]?.Value<string>() ?? string.Empty;
        var payloadHash = data["PayloadHash"]?.Value<string>() ?? string.Empty;
        var expiresAt = data["ExpiresAt"]?.ToObject<DateTimeOffset>() ?? default;

        var expectedAudience = uri.Scheme == "http" && uri.IsLoopback
            ? new UriBuilder(uri) { Scheme = "https", Port = uri.Port }.Uri.AbsoluteUri.TrimEnd('/')
            : normalizedEndpoint;
        var lines = message.Split('\n');
        var audienceLine = lines.SingleOrDefault(line => line.StartsWith("audience:", StringComparison.Ordinal));
        var keyLine = lines.SingleOrDefault(line => line.StartsWith("key:", StringComparison.Ordinal));
        if (challengeId == Guid.Empty ||
            signatureNamespace != "aiursoft-dms-stepup-v1" ||
            expiresAt <= DateTimeOffset.UtcNow ||
            expiresAt > DateTimeOffset.UtcNow.AddMinutes(4) ||
            message.Length > 8192 ||
            payloadHash.Length != 64 ||
            !message.StartsWith("dms-stepup-v1\n", StringComparison.Ordinal) ||
            !message.Contains($"\nchallenge:{challengeId:D}\n", StringComparison.Ordinal) ||
            !message.Contains($"\nlockbox:{lockboxId.Value:D}\n", StringComparison.Ordinal) ||
            !message.Contains($"\npayload:{payloadHash}\n", StringComparison.Ordinal) ||
            keyLine == null || !Guid.TryParse(keyLine[4..], out var resolvedKeyId) || resolvedKeyId == Guid.Empty ||
            (keyId != null && keyId != resolvedKeyId) ||
            audienceLine == null || DmsCredentials.NormalizeEndpoint(audienceLine[9..]) != expectedAudience)
        {
            throw new ArgumentException("The Controller returned an invalid or mismatched step-up confirmation challenge.");
        }

        error.WriteLine($"Hardware step-up confirmation required for Lockbox {lockboxId} (payload {payloadHash[..16]}...); key {resolvedKeyId:D}. Touch your YubiKey / confirm PIN if prompted.");
        var signature = await SignMessageAsync(identity, message, signatureNamespace);
        return (challengeId, signature);
    }

    private static async Task<string> SignAsync(string identity, SshLoginChallenge challenge) =>
        await SignMessageAsync(identity, challenge.Message, challenge.Namespace);

    internal static async Task<string> SignMessageAsync(string identity, string messageContent, string signatureNamespace)
    {
        var directory = Directory.CreateTempSubdirectory("dms-sign-");
        try
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory.FullName,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var message = Path.Combine(directory.FullName, "message");
            await File.WriteAllTextAsync(message, messageContent, new System.Text.UTF8Encoding(false));
            var start = new ProcessStartInfo("ssh-keygen") { UseShellExecute = false };
            foreach (var value in new[] { "-Y", "sign", "-n", signatureNamespace, "-f", identity, message }) start.ArgumentList.Add(value);
            using var process = Process.Start(start) ?? throw new IOException("Cannot start ssh-keygen.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(110));
            try { await process.WaitForExitAsync(timeout.Token); }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None);
                }
            }
            if (process.ExitCode != 0) throw new ArgumentException("SSH signing failed or was cancelled. Check your identity, ssh-agent and YubiKey.");
            return await File.ReadAllTextAsync(message + ".sig");
        }
        catch (System.ComponentModel.Win32Exception)
        { throw new ArgumentException("Cannot start ssh-keygen. Install a recent OpenSSH client supporting '-Y sign'."); }
        finally { directory.Delete(recursive: true); }
    }
}
