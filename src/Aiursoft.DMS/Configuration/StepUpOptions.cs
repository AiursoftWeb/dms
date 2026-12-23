using Aiursoft.DMS.Contracts;
using Microsoft.Extensions.Options;

namespace Aiursoft.DMS.Configuration;

public sealed class StepUpOptions
{
    /// <summary>
    /// When true, high-risk Lockbox approvals require a fresh per-request hardware step-up confirmation
    /// and matching requests no longer auto-approve on submission.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Workflow risk levels that require step-up confirmation when Enabled is true.
    /// </summary>
    public RiskLevel[] RequiredRisks { get; set; } = [RiskLevel.High, RiskLevel.VeryHigh];

    /// <summary>
    /// When true, SSH step-up requires a FIDO2/U2F hardware key (sk-*) with user presence (UP=1)
    /// and rejects plain software SSH keys.
    /// </summary>
    public bool RequireHardwareTouch { get; set; } = true;

    /// <summary>
    /// When true, requires authenticator user verification (UV=1, e.g. PIN or biometrics) in addition to touch.
    /// </summary>
    public bool RequireUserVerification { get; set; }

    /// <summary>
    /// Lifetime of one-time step-up challenges in seconds, from 30 to 180.
    /// </summary>
    public int ChallengeSeconds { get; set; } = 90;

    /// <summary>
    /// Optional explicit HTTPS audience for step-up challenges. Falls back to Dms:SshAuthentication:Audience when empty.
    /// </summary>
    public string Audience { get; set; } = string.Empty;

    /// <summary>
    /// When true, enforces strictly monotonic signature counters for hardware keys that report non-zero counters.
    /// </summary>
    public bool EnforceCounter { get; set; } = true;

    /// <summary>
    /// Optional WebAuthn Relying Party ID (hostname). Defaults to the host of the effective audience when empty.
    /// </summary>
    public string WebAuthnRpId { get; set; } = string.Empty;

    /// <summary>
    /// Optional WebAuthn Origin (scheme + host + optional port). Defaults to the origin of the effective audience when empty.
    /// </summary>
    public string WebAuthnOrigin { get; set; } = string.Empty;

    public bool RequiresStepUp(RiskLevel risk) =>
        Enabled && RequiredRisks is { Length: > 0 } && RequiredRisks.Contains(risk);

    public string ResolveAudience(SshAuthenticationOptions sshOptions) =>
        !string.IsNullOrWhiteSpace(Audience) ? Audience.Trim() : sshOptions.Audience.Trim();

    public bool IsValid(SshAuthenticationOptions sshOptions)
    {
        if (!Enabled) return true;
        if (ChallengeSeconds is < 30 or > 180) return false;
        var audience = ResolveAudience(sshOptions);
        return IsValidHttpsAudience(audience);
    }

    public static bool IsValidHttpsAudience(string audience) =>
        audience.Length is > 0 and <= 2048 &&
        Uri.TryCreate(audience, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        string.IsNullOrEmpty(uri.UserInfo) &&
        string.IsNullOrEmpty(uri.Query) &&
        string.IsNullOrEmpty(uri.Fragment);
}

public sealed class ValidateStepUpOptions(IOptionsMonitor<SshAuthenticationOptions> sshOptions) : IValidateOptions<StepUpOptions>
{
    public ValidateOptionsResult Validate(string? name, StepUpOptions options) =>
        options.IsValid(sshOptions.CurrentValue)
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail("Step-up authentication requires a valid HTTPS audience (Dms:StepUp:Audience or Dms:SshAuthentication:Audience) and ChallengeSeconds between 30 and 180.");
}
