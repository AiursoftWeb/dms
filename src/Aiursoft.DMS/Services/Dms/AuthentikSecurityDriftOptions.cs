namespace Aiursoft.DMS.Services.Dms;

public sealed class AuthentikSecurityDriftOptions
{
    public const string DefaultAuthentikOrigin = "https://auth.aiursoft.com";
    public const string DefaultRunbookUrl = "https://worknote.aiursoft.com/AlertRunbooks/AuthentikSecurityAudit.html";
    public const string DefaultInvestigateUrl = "https://auth.aiursoft.com/if/admin/#/events/log";
    public const string DefaultWebhookUrl = "https://alertcenter.aiursoft.com/api/v1/incidents";

    public const string PrivilegedRosterRunbookAnchor = "drift-privileged-roster";
    public const string AlertPipelineRunbookAnchor = "drift-alert-pipeline";
    public const string AppAccessGuardRunbookAnchor = "drift-app-access-guard";

    public bool Enabled { get; set; }
    public string Endpoint { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string PublicOrigin { get; set; } = "";
    public string AuthentikOrigin { get; set; } = DefaultAuthentikOrigin;
    public string RunbookUrl { get; set; } = DefaultRunbookUrl;
    public string InvestigateUrl { get; set; } = DefaultInvestigateUrl;
    public int MaxSnapshotAgeMinutes { get; set; } = 45;

    /// <summary>
    /// Optional allowlist of DMS machine names (trimmed, case-insensitive) to evaluate against this baseline.
    /// When both <see cref="TargetMachineNames"/> and <see cref="TargetMachineIds"/> are empty, all enabled machines are evaluated.
    /// When either list is configured, a machine is evaluated only if its ID is in <see cref="TargetMachineIds"/>
    /// or its name matches an entry in <see cref="TargetMachineNames"/>.
    /// </summary>
    public List<string> TargetMachineNames { get; set; } = [];

    /// <summary>
    /// Optional allowlist of DMS machine IDs to evaluate against this baseline (unioned with <see cref="TargetMachineNames"/>).
    /// </summary>
    public List<Guid> TargetMachineIds { get; set; } = [];

    internal bool HasTargetMachineAllowlist => TargetMachineIds.Count > 0 || TargetMachineNames.Count > 0;

    public bool MatchesTargetMachine(Guid machineId, string? machineName)
    {
        if (!HasTargetMachineAllowlist)
            return true;

        if (TargetMachineIds.Contains(machineId))
            return true;

        if (string.IsNullOrWhiteSpace(machineName))
            return false;

        var trimmedMachineName = machineName.Trim();
        return TargetMachineNames.Any(name =>
            !string.IsNullOrWhiteSpace(name) &&
            string.Equals(name.Trim(), trimmedMachineName, StringComparison.OrdinalIgnoreCase));
    }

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
        ["aiursoft-security-identity-sev3"] = "aiursoft-match-security-high-sev3"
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

    internal string AuthentikHostLabel() =>
        Uri.TryCreate(AuthentikOrigin, UriKind.Absolute, out var uri) && uri.Host.Length > 0
            ? uri.Host
            : "auth.aiursoft.com";

    internal string BuildAdminPageUrl(string hashPath) =>
        $"{AuthentikOrigin.TrimEnd('/')}/if/admin/#/{hashPath.TrimStart('/')}";

    internal string BuildRunbookAnchorUrl(string anchor)
    {
        var baseUrl = RunbookUrl.Split('#', 2)[0];
        return string.IsNullOrWhiteSpace(anchor) ? baseUrl : $"{baseUrl}#{anchor.TrimStart('#')}";
    }

    internal bool IsValid()
    {
        if (MaxSnapshotAgeMinutes is < 15 or > 1440)
            return false;
        if (!IsValidHttpUrl(AuthentikOrigin) || !IsValidHttpUrl(RunbookUrl) || !IsValidHttpUrl(InvestigateUrl) || !IsValidHttpUrl(ExpectedWebhookUrl))
            return false;
        if (TargetMachineIds.Contains(Guid.Empty))
            return false;
        if (TargetMachineNames.Any(string.IsNullOrWhiteSpace))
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
