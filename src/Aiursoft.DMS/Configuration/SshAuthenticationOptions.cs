namespace Aiursoft.DMS.Configuration;

public sealed class SshAuthenticationOptions
{
    public bool Enabled { get; set; }
    public string Audience { get; set; } = string.Empty;
    public int ChallengeSeconds { get; set; } = 60;
    public int SessionMinutes { get; set; } = 10;

    public bool IsValid() => !Enabled ||
        (ChallengeSeconds is >= 30 and <= 120 && SessionMinutes is >= 1 and <= 30 &&
         Audience.Length <= 2048 && Uri.TryCreate(Audience, UriKind.Absolute, out var uri) &&
         uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo) &&
         string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment));
}
