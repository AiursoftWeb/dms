namespace Aiursoft.DMS.Contracts;

public sealed record AuthentikGroupMemberEntry(
    string GroupName,
    string Username,
    bool IsActive);

public sealed record AuthentikDirectRoleUserEntry(
    string RoleName,
    string Username,
    bool IsActive);

public sealed record AuthentikAlertBindingEntry(
    string PolicyName,
    bool Enabled,
    bool Negate);

public sealed record AuthentikAlertRuleEntry(
    string RuleName,
    string Severity,
    string PolicyEngineMode,
    IReadOnlyList<string> TransportUrls,
    IReadOnlyList<AuthentikAlertBindingEntry> PolicyBindings);

public sealed record AuthentikApplicationGuardEntry(
    string Slug,
    string Name,
    int EnabledPolicyBindings);

public sealed record AuthentikSecurityDriftSnapshot(
    bool HasAuthentikDatabase,
    DateTimeOffset ObservedAtUtc,
    IReadOnlyList<string> SuperuserGroups,
    IReadOnlyList<AuthentikGroupMemberEntry> PrivilegedGroupMembers,
    bool? AkadminActive,
    IReadOnlyList<AuthentikDirectRoleUserEntry> DirectRoleUsers,
    int ReadOnlyWebhookPermCount,
    IReadOnlyList<AuthentikAlertRuleEntry> AlertRules,
    IReadOnlyList<AuthentikApplicationGuardEntry> Applications);
