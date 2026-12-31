namespace Aiursoft.DMS.Services.Dms;

public sealed class AuthentikSecurityDriftOptions
{
    public const string DefaultRunbookUrl = "https://worknote.aiursoft.com/AlertRunbooks/AuthentikSecurityAudit.html";
    public const string DefaultInvestigateUrl = "https://auth.aiursoft.com/if/admin/#/events/log";
    public const string DefaultWebhookUrl = "https://alertcenter.aiursoft.com/api/v1/incidents";

    public bool Enabled { get; set; }
    public string Endpoint { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string PublicOrigin { get; set; } = "";
    public string RunbookUrl { get; set; } = DefaultRunbookUrl;
    public string InvestigateUrl { get; set; } = DefaultInvestigateUrl;
    public int MaxSnapshotAgeMinutes { get; set; } = 45;

    // Drift #1: Privileged identity roster baseline (sev2 · Auto-Mitigate)
    public List<string> AllowedSuperuserGroups { get; set; } = ["root", "authentik Admins"];
    public Dictionary<string, List<string>> AllowedPrivilegedGroupMembers { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["root"] = ["anduin"],
        ["authentik Admins"] = [],
        ["leadership"] = ["anduin", "dvorak", "jasmine"]
    };
    public bool RequireAkadminInactive { get; set; } = true;
    public string[] AllowedDirectRoleUsers { get; set; } = [];
    public bool RequireReadOnlyWebhookPermRevoked { get; set; } = true;

    // Drift #2: Security alert pipeline integrity baseline (sev2 · Auto-Mitigate)
    public string ExpectedWebhookUrl { get; set; } = DefaultWebhookUrl;
    public Dictionary<string, string> ExpectedAlertRulePolicies { get; set; } = new(StringComparer.Ordinal)
    {
        ["aiursoft-security-identity-sev3"] = "aiursoft-match-security-high-sev3",
        ["aiursoft-security-config-sev4"] = "aiursoft-match-security-config-sev4"
    };

    // Drift #3: Core internal application access guard baseline (sev3 · Auto-Mitigate)
    public List<string> ProtectedCoreApplications { get; set; } =
    [
        "dms",
        "alertcenter",
        "gitlab",
        "employeecenter",
        "kanban",
        "worknote",
        "stathub",
        "grafana",
        "vaultwarden",
        "fmc",
        "ollama-gateway"
    ];

    internal bool IsValid()
    {
        if (MaxSnapshotAgeMinutes is < 15 or > 1440)
            return false;
        if (!IsValidHttpUrl(RunbookUrl) || !IsValidHttpUrl(InvestigateUrl) || !IsValidHttpUrl(ExpectedWebhookUrl))
            return false;
        if (!Enabled)
            return true;
        if (!IsValidHttpUrl(Endpoint))
            return false;
        if (string.IsNullOrWhiteSpace(ApiKey))
            return false;
        if (!string.IsNullOrWhiteSpace(PublicOrigin) && !IsValidHttpUrl(PublicOrigin))
            return false;
        return true;
    }

    private static bool IsValidHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
        uri.Host.Length > 0 &&
        uri.UserInfo.Length == 0;
}
