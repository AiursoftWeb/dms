using System.Net.Http.Json;
using System.Text.Json;

namespace Aiursoft.DMS.SDK;

public sealed record SshLoginChallenge(Guid ChallengeId, string Message, string Namespace, DateTimeOffset ExpiresAt);
public sealed record SshLoginSession(string AccessToken, DateTimeOffset ExpiresAt, string TokenType);

public sealed class SshAuthenticationClient(HttpClient http, string endpoint)
{
    public Task<SshLoginChallenge> ChallengeAsync(Guid keyId, CancellationToken token = default) =>
        PostAsync<SshLoginChallenge>("challenge", new { KeyId = keyId }, token);

    public Task<SshLoginChallenge> ChallengeByPublicKeyAsync(string publicKey, Guid? keyId = null, CancellationToken token = default) =>
        PostAsync<SshLoginChallenge>("challenge", new { KeyId = keyId, PublicKey = publicKey }, token);

    public Task<SshLoginSession> ExchangeAsync(Guid challengeId, string signature, CancellationToken token = default) =>
        PostAsync<SshLoginSession>("session", new { ChallengeId = challengeId, Signature = signature }, token);

    private async Task<T> PostAsync<T>(string route, object body, CancellationToken token)
    {
        using var response = await http.PostAsJsonAsync(endpoint.TrimEnd('/') + "/api/v1/dms/auth/ssh/" + route, body, token);
        if (!response.IsSuccessStatusCode)
            throw new ArgumentException(response.StatusCode == System.Net.HttpStatusCode.Conflict
                ? "SSH public-key selection is ambiguous. Specify --ssh-key-id from your SSH public keys page."
                : $"SSH authentication returned HTTP {(int)response.StatusCode}. Check the Controller feature setting, key registration and expiry.");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        return json.RootElement.GetProperty("Data").Deserialize<T>() ?? throw new JsonException("Invalid SSH authentication response.");
    }
}
