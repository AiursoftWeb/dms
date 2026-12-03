using System.CommandLine;
using System.Diagnostics;
using System.Text.Json;
using Aiursoft.DMS.SDK;
using Aiursoft.AiurProtocol.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Aiursoft.DMS.Client;

internal sealed class ZeroTrustOptions
{
    private readonly Option<bool> _enabled = new("--zero-trust")
        { Description = "Use an SSH-signature short session instead of a personal API key. No API-key fallback." };
    private readonly Option<string?> _identity = new("--identity")
        { Description = "SSH identity file, or public key file for ssh-agent. Requires --zero-trust." };
    private readonly Option<Guid?> _keyId = new("--ssh-key-id")
        { Description = "Optional SSH registration ID to disambiguate a public key registered to multiple accounts." };

    internal IEnumerable<Option> Options => [_enabled, _identity, _keyId];
    internal bool Enabled(ParseResult context) => context.GetValue(_enabled);
    internal string? Identity(ParseResult context) => context.GetValue(_identity);
    internal Guid? KeyId(ParseResult context) => context.GetValue(_keyId);
    internal void Validate(ParseResult context, string? apiKey = null)
    {
        if (!Enabled(context) && (Identity(context) != null || KeyId(context) != null))
            throw new ArgumentException("--identity and --ssh-key-id require --zero-trust.");
        if (Enabled(context) && apiKey != null)
            throw new ArgumentException("--zero-trust cannot be combined with --api-key.");
    }
}

internal sealed record ZeroTrustSession(string Endpoint, Guid KeyId, string Identity, string AccessToken, DateTimeOffset ExpiresAt);

internal static class ZeroTrustAuthentication
{
    private static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".DMS", "ssh-session.json");

    internal static async Task<DmsCredentials> ResolveAsync(string? endpoint, Guid? keyId, string? identity,
        TextWriter error, bool forceLogin = false)
    {
        var saved = Load();
        endpoint = DmsCredentials.NormalizeEndpoint(endpoint ?? Environment.GetEnvironmentVariable("DMS_SERVER") ?? saved?.Endpoint ?? "https://dms.aiursoft.com/");
        var uri = new Uri(endpoint);
        if (uri.Scheme != "https" && !uri.IsLoopback)
            throw new ArgumentException("SSH authentication requires HTTPS, except for local loopback development.");
        var sameEndpoint = saved?.Endpoint == endpoint;
        identity = ExpandIdentity(identity ?? (sameEndpoint ? saved?.Identity : null) ?? "~/.ssh/id_ed25519");
        // 显式切换 identity 时不得沿用上一把密钥的登记 ID。
        keyId ??= sameEndpoint && saved!.Identity == identity ? saved.KeyId : null;
        if (keyId == Guid.Empty) throw new ArgumentException("--ssh-key-id must be a non-empty registration ID.");
        if (!forceLogin && sameEndpoint && saved!.KeyId == keyId && saved.Identity == identity && saved.ExpiresAt > DateTimeOffset.UtcNow.AddSeconds(15))
            return new DmsCredentials(endpoint, saved.AccessToken);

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

    private static string ExpandIdentity(string path)
    {
        if (path.StartsWith("~/", StringComparison.Ordinal)) path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath)) throw new ArgumentException("The SSH identity file does not exist. Specify --identity <file>.");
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
        return Contracts.SshPublicKey.Parse(publicKey.Trim()).Key;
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
        var directory = Path.GetDirectoryName(FilePath)!;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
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

    private static async Task<string> SignAsync(string identity, SshLoginChallenge challenge)
    {
        var directory = Directory.CreateTempSubdirectory("dms-login-");
        try
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory.FullName,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var message = Path.Combine(directory.FullName, "message");
            await File.WriteAllTextAsync(message, challenge.Message, new System.Text.UTF8Encoding(false));
            var start = new ProcessStartInfo("ssh-keygen") { UseShellExecute = false };
            foreach (var value in new[] { "-Y", "sign", "-n", challenge.Namespace, "-f", identity, message }) start.ArgumentList.Add(value);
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
