using System.Security.Claims;

namespace Aiursoft.DMS.Configuration;

public sealed class PersonalApiKeyOptions
{
    /// <summary>
    /// When true, rejects all human personal API keys (dmsu_) for authentication and prevents creating or editing them.
    /// Machine keys (dmsa_), join keys (dmsj_), and enrollment receipts (dmsr_) are unaffected.
    /// </summary>
    public bool Disabled { get; set; }

    /// <summary>
    /// Optional role names (case-insensitive) for which human personal API keys (dmsu_) are disabled during gradual retirement.
    /// </summary>
    public string[] DisabledRoles { get; set; } = [];

    public bool IsDisabledForRoles(IEnumerable<string> roles)
    {
        if (Disabled) return true;
        if (DisabledRoles is not { Length: > 0 }) return false;
        var disabled = DisabledRoles
            .Where(role => !string.IsNullOrWhiteSpace(role))
            .Select(role => role.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return disabled.Count > 0 && roles.Any(disabled.Contains);
    }

    public bool IsDisabledForPrincipal(ClaimsPrincipal principal) =>
        IsDisabledForRoles(principal.FindAll(ClaimTypes.Role).Select(claim => claim.Value));
}
