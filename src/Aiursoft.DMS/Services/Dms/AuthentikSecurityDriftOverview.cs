using System.Text;
using System.Text.Json;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using EFCoreSecondLevelCacheInterceptor;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Aiursoft.DMS.Services.Dms;

public sealed record AuthentikDriftFinding(
    string DedupKey,
    string Severity,
    string Title,
    string Summary,
    IReadOnlyList<string> Violations,
    string InvestigateUrl,
    string ReferenceUrl);

public sealed record AuthentikDriftMachineEvaluation(
    Guid MachineId,
    string MachineName,
    bool HasAuthentikDatabase,
    bool AuditHealthy,
    DateTimeOffset? ObservedAtUtc,
    IReadOnlyList<AuthentikDriftFinding> Findings);

public sealed record AuthentikDriftAuditOverviewSnapshot(
    IReadOnlySet<Guid> ActiveMachineIds,
    IReadOnlySet<Guid> TargetedMachineIds,
    IReadOnlyList<AuthentikDriftMachineEvaluation> Machines);

public sealed class AuthentikSecurityDriftOverview(
    TemplateDbContext db,
    IOptions<AuthentikSecurityDriftOptions> options)
{
    public const string PrivilegedRosterKeyPrefix = "authentik-drift:privileged-roster";
    public const string AlertPipelineKeyPrefix = "authentik-drift:alert-pipeline";
    public const string AppAccessGuardKeyPrefix = "authentik-drift:app-access-guard";

    public Task<AuthentikDriftAuditOverviewSnapshot> ReadAsync(DateTime utcNow, CancellationToken token) =>
        ReadAsync(utcNow, options.Value, token);

    public async Task<AuthentikDriftAuditOverviewSnapshot> ReadAsync(
        DateTime utcNow,
        AuthentikSecurityDriftOptions policy,
        CancellationToken token)
    {
        var machines = await db.Machines.AsNoTracking().NotCacheable()
            .Where(m => !m.Disabled)
            .Select(m => new { m.Id, m.Name })
            .ToListAsync(token);

        var activeIds = machines.Select(m => m.Id).ToHashSet();
        if (activeIds.Count == 0)
            return new AuthentikDriftAuditOverviewSnapshot(activeIds, new HashSet<Guid>(), []);

        var targetedMachines = machines
            .Where(m => policy.MatchesTargetMachine(m.Id, m.Name))
            .ToList();
        var targetedIds = targetedMachines.Select(m => m.Id).ToHashSet();
        if (targetedIds.Count == 0)
            return new AuthentikDriftAuditOverviewSnapshot(activeIds, targetedIds, []);

        var machineNames = targetedMachines.ToDictionary(m => m.Id, m => m.Name);

        // Fetch latest terminal audit run per targeted machine (including Failed/NeedsVerification for Fail-Closed).
        var terminalStates = new[]
        {
            RunState.Succeeded,
            RunState.Failed,
            RunState.Warning,
            RunState.NeedsVerification
        };

        var runHeaders = await db.WorkflowRuns.AsNoTracking().NotCacheable()
            .Where(run => run.Definition == WorkflowNames.AuthentikAuditSecurityDrift
                && terminalStates.Contains(run.State)
                && run.MachineId.HasValue
                && targetedIds.Contains(run.MachineId.Value))
            .Select(run => new
            {
                MachineId = run.MachineId!.Value,
                run.Id,
                run.State,
                Timestamp = run.FinishedAt ?? run.CreatedAt
            })
            .ToListAsync(token);

        if (runHeaders.Count == 0)
            return new AuthentikDriftAuditOverviewSnapshot(activeIds, targetedIds, []);

        var latestRunIds = runHeaders
            .GroupBy(r => r.MachineId)
            .Select(g => g.OrderByDescending(x => x.Timestamp).ThenByDescending(x => x.Id).First().Id)
            .ToArray();

        var latestRuns = await db.WorkflowRuns.AsNoTracking().NotCacheable()
            .Where(run => latestRunIds.Contains(run.Id))
            .Select(run => new
            {
                run.Id,
                MachineId = run.MachineId!.Value,
                run.State,
                run.Result,
                Timestamp = run.FinishedAt ?? run.CreatedAt
            })
            .ToListAsync(token);

        var maxAge = TimeSpan.FromMinutes(policy.MaxSnapshotAgeMinutes);
        var utcNowOffset = new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc));
        var evaluations = new List<AuthentikDriftMachineEvaluation>(latestRuns.Count);

        foreach (var run in latestRuns)
        {
            var machineName = machineNames.GetValueOrDefault(run.MachineId, run.MachineId.ToString("D"));
            if (run.State != RunState.Succeeded || string.IsNullOrWhiteSpace(run.Result))
            {
                // Fail-Closed: latest audit run failed or returned empty; never auto-mitigate.
                evaluations.Add(new AuthentikDriftMachineEvaluation(
                    run.MachineId,
                    machineName,
                    HasAuthentikDatabase: false,
                    AuditHealthy: false,
                    ObservedAtUtc: null,
                    Findings: []));
                continue;
            }

            AuthentikSecurityDriftSnapshot snapshot;
            try
            {
                snapshot = MachineWorkflows.AuthentikAuditSecurityDrift.ReadResult(run.Result);
            }
            catch (Exception error) when (error is JsonException or InvalidDataException)
            {
                evaluations.Add(new AuthentikDriftMachineEvaluation(
                    run.MachineId,
                    machineName,
                    HasAuthentikDatabase: false,
                    AuditHealthy: false,
                    ObservedAtUtc: null,
                    Findings: []));
                continue;
            }

            if (!snapshot.HasAuthentikDatabase)
            {
                evaluations.Add(new AuthentikDriftMachineEvaluation(
                    run.MachineId,
                    machineName,
                    HasAuthentikDatabase: false,
                    AuditHealthy: false,
                    ObservedAtUtc: snapshot.ObservedAtUtc,
                    Findings: []));
                continue;
            }

            var isFresh = utcNowOffset - snapshot.ObservedAtUtc <= maxAge;
            var findings = EvaluateSnapshot(run.MachineId, machineName, snapshot, policy);
            evaluations.Add(new AuthentikDriftMachineEvaluation(
                run.MachineId,
                machineName,
                HasAuthentikDatabase: true,
                AuditHealthy: isFresh,
                ObservedAtUtc: snapshot.ObservedAtUtc,
                Findings: findings));
        }

        return new AuthentikDriftAuditOverviewSnapshot(activeIds, targetedIds, evaluations);
    }

    public static IReadOnlyList<AuthentikDriftFinding> EvaluateSnapshot(
        Guid machineId,
        string machineName,
        AuthentikSecurityDriftSnapshot snapshot,
        AuthentikSecurityDriftOptions policy)
    {
        if (!snapshot.HasAuthentikDatabase)
            return [];

        var findings = new List<AuthentikDriftFinding>();
        var authentikHost = policy.AuthentikHostLabel();
        var titlePrefix = $"[Authentik | {authentikHost} | {machineName}]";

        // --- Invariant #1: Privileged identity roster (sev2 · Auto-Mitigate) ---
        var rosterViolations = new List<string>();
        var rosterShortSubjects = new List<string>();
        var allowedSuperGroups = policy.AllowedSuperuserGroups.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var expectedSuperGroupsText = policy.AllowedSuperuserGroups.Count > 0
            ? string.Join(", ", policy.AllowedSuperuserGroups)
            : "none";
        foreach (var group in snapshot.SuperuserGroups.OrderBy(g => g, StringComparer.OrdinalIgnoreCase))
        {
            if (!allowedSuperGroups.Contains(group))
            {
                rosterViolations.Add($"Group '{group}' has superuser rights enabled (expected superuser groups: {expectedSuperGroupsText}).");
                rosterShortSubjects.Add($"group '{group}' has superuser rights");
            }
        }

        if (policy.RequireAkadminInactive && snapshot.AkadminActive == true)
        {
            rosterViolations.Add("Built-in emergency admin 'akadmin' is enabled (expected: disabled).");
            rosterShortSubjects.Add("built-in 'akadmin' is enabled");
        }

        var allowedByGroup = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (groupName, members) in policy.AllowedPrivilegedGroupMembers)
            allowedByGroup[groupName] = members.ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var member in snapshot.PrivilegedGroupMembers
                     .Where(m => m.IsActive)
                     .OrderBy(m => m.GroupName, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(m => m.Username, StringComparer.OrdinalIgnoreCase))
        {
            if (!allowedByGroup.TryGetValue(member.GroupName, out var allowedUsers) ||
                !allowedUsers.Contains(member.Username))
            {
                var expectedMembersText = allowedUsers is { Count: > 0 }
                    ? string.Join(", ", allowedUsers.OrderBy(u => u, StringComparer.OrdinalIgnoreCase))
                    : "none";
                rosterViolations.Add($"User '{member.Username}' is an active member of privileged group '{member.GroupName}' (expected members: {expectedMembersText}).");
                rosterShortSubjects.Add($"user '{member.Username}' in group '{member.GroupName}'");
            }
        }

        var allowedDirectRoleUsers = policy.AllowedDirectRoleUsers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var direct in snapshot.DirectRoleUsers
                     .Where(d => d.IsActive)
                     .OrderBy(d => d.RoleName, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(d => d.Username, StringComparer.OrdinalIgnoreCase))
        {
            if (!allowedDirectRoleUsers.Contains(direct.Username))
            {
                rosterViolations.Add($"User '{direct.Username}' holds direct RBAC role '{direct.RoleName}' (expected: role grants via approved groups only).");
                rosterShortSubjects.Add($"user '{direct.Username}' holds direct role '{direct.RoleName}'");
            }
        }

        if (policy.RequireReadOnlyWebhookPermRevoked && snapshot.ReadOnlyWebhookPermCount > 0)
        {
            rosterViolations.Add($"Role 'authentik Read-only' can read alert webhook mappings ({snapshot.ReadOnlyWebhookPermCount} permission(s) found; expected: 0).");
            rosterShortSubjects.Add("role 'authentik Read-only' can read alert webhook mappings");
        }

        if (rosterViolations.Count > 0)
        {
            var dedupKey = BuildDedupKey(PrivilegedRosterKeyPrefix, machineId);
            var title = rosterViolations.Count == 1
                ? Truncate($"{titlePrefix} Unauthorized admin access: {rosterShortSubjects[0]}", 200)
                : Truncate($"{titlePrefix} Unauthorized admin/privileged access detected ({rosterViolations.Count} items)", 200);
            var investigateUrl = policy.BuildAdminPageUrl("identity/groups");
            var referenceUrl = policy.BuildRunbookAnchorUrl(AuthentikSecurityDriftOptions.PrivilegedRosterRunbookAnchor);
            findings.Add(new AuthentikDriftFinding(
                dedupKey,
                "sev2",
                title,
                BuildPrivilegedRosterContent(machineName, authentikHost, rosterViolations, snapshot.ObservedAtUtc, policy, referenceUrl),
                rosterViolations,
                investigateUrl,
                referenceUrl));
        }

        // --- Invariant #2: Security alert pipeline integrity (sev2 · Auto-Mitigate) ---
        var pipelineViolations = new List<string>();
        var pipelineShortSubjects = new List<string>();
        var rulesByName = snapshot.AlertRules.ToDictionary(r => r.RuleName, StringComparer.Ordinal);
        foreach (var (expectedRule, expectedPolicy) in policy.ExpectedAlertRulePolicies.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!rulesByName.TryGetValue(expectedRule, out var rule))
            {
                pipelineViolations.Add($"Alert rule '{expectedRule}' is missing (expected: active rule delivering to {policy.ExpectedWebhookUrl} with policy '{expectedPolicy}').");
                pipelineShortSubjects.Add($"rule '{expectedRule}' missing");
                continue;
            }

            var hasExpectedTransport = rule.TransportUrls.Any(u =>
                string.Equals(u.TrimEnd('/'), policy.ExpectedWebhookUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
            if (!hasExpectedTransport)
            {
                var currentTransports = rule.TransportUrls.Count > 0 ? string.Join(", ", rule.TransportUrls) : "none";
                pipelineViolations.Add($"Alert rule '{expectedRule}' is not delivering to AlertCenter webhook {policy.ExpectedWebhookUrl} (current transports: {currentTransports}).");
                pipelineShortSubjects.Add($"rule '{expectedRule}' detached from AlertCenter webhook");
            }

            if (!string.Equals(rule.PolicyEngineMode, "any", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(rule.PolicyEngineMode, "all", StringComparison.OrdinalIgnoreCase))
            {
                pipelineViolations.Add($"Alert rule '{expectedRule}' has unexpected policy engine mode '{rule.PolicyEngineMode}' (expected: 'any' or 'all').");
                pipelineShortSubjects.Add($"rule '{expectedRule}' invalid policy mode");
            }

            if (!string.Equals(rule.Severity, "alert", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(rule.Severity, "warning", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(rule.Severity, "notice", StringComparison.OrdinalIgnoreCase))
            {
                pipelineViolations.Add($"Alert rule '{expectedRule}' has unexpected notification severity '{rule.Severity}' (expected: 'alert', 'warning', or 'notice').");
                pipelineShortSubjects.Add($"rule '{expectedRule}' invalid severity");
            }

            var matchingBindings = rule.PolicyBindings
                .Where(b => string.Equals(b.PolicyName, expectedPolicy, StringComparison.Ordinal))
                .ToArray();
            if (matchingBindings.Length == 0)
            {
                pipelineViolations.Add($"Alert rule '{expectedRule}' is missing its matcher policy '{expectedPolicy}' (expected: enabled, not negated).");
                pipelineShortSubjects.Add($"rule '{expectedRule}' missing policy '{expectedPolicy}'");
            }
            else if (!matchingBindings.Any(b => b.Enabled && !b.Negate))
            {
                pipelineViolations.Add($"Alert rule '{expectedRule}' matcher policy '{expectedPolicy}' is disabled or negated (expected: enabled and not negated).");
                pipelineShortSubjects.Add($"rule '{expectedRule}' policy '{expectedPolicy}' disabled or negated");
            }

            var unexpectedBindings = rule.PolicyBindings
                .Where(b => !string.Equals(b.PolicyName, expectedPolicy, StringComparison.Ordinal))
                .Select(b => b.PolicyName)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (unexpectedBindings.Length > 0)
            {
                pipelineViolations.Add($"Alert rule '{expectedRule}' has unexpected extra policy binding(s): {string.Join(", ", unexpectedBindings)} (expected only '{expectedPolicy}').");
                pipelineShortSubjects.Add($"rule '{expectedRule}' has unexpected policy binding");
            }
        }

        if (pipelineViolations.Count > 0)
        {
            var dedupKey = BuildDedupKey(AlertPipelineKeyPrefix, machineId);
            var title = pipelineViolations.Count == 1
                ? Truncate($"{titlePrefix} Security alert pipeline broken: {pipelineShortSubjects[0]}", 200)
                : Truncate($"{titlePrefix} Security alert pipeline broken ({pipelineViolations.Count} issues)", 200);
            var investigateUrl = policy.BuildAdminPageUrl("events/rules");
            var referenceUrl = policy.BuildRunbookAnchorUrl(AuthentikSecurityDriftOptions.AlertPipelineRunbookAnchor);
            findings.Add(new AuthentikDriftFinding(
                dedupKey,
                "sev2",
                title,
                BuildAlertPipelineContent(machineName, authentikHost, pipelineViolations, snapshot.ObservedAtUtc, policy, referenceUrl),
                pipelineViolations,
                investigateUrl,
                referenceUrl));
        }

        // --- Invariant #3: Core internal application access guard (sev3 · Auto-Mitigate) ---
        var appViolations = new List<string>();
        var protectedSlugs = policy.ProtectedCoreApplications.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var exposedSlugs = new List<string>();
        foreach (var app in snapshot.Applications.OrderBy(a => a.Slug, StringComparer.OrdinalIgnoreCase))
        {
            if (protectedSlugs.Contains(app.Slug) && app.EnabledPolicyBindings <= 0)
            {
                exposedSlugs.Add(app.Slug);
                appViolations.Add($"`{app.Slug}` (`{app.Name}`): `0` enabled access bindings (expected: `>= 1`, e.g., `Employees` group binding).");
            }
        }

        if (appViolations.Count > 0)
        {
            var dedupKey = BuildDedupKey(AppAccessGuardKeyPrefix, machineId);
            var title = Truncate($"{titlePrefix} Internal app open to all logged-in users (no access policy): {string.Join(", ", exposedSlugs)}", 200);
            var investigateUrl = policy.BuildAdminPageUrl("core/applications");
            var referenceUrl = policy.BuildRunbookAnchorUrl(AuthentikSecurityDriftOptions.AppAccessGuardRunbookAnchor);
            findings.Add(new AuthentikDriftFinding(
                dedupKey,
                "sev3",
                title,
                BuildAppAccessGuardContent(machineName, authentikHost, exposedSlugs, appViolations, snapshot.ObservedAtUtc, policy, referenceUrl),
                appViolations,
                investigateUrl,
                referenceUrl));
        }

        return findings;
    }

    public static string BuildDedupKey(string prefix, Guid machineId) => $"{prefix}:{machineId:D}";

    private static string BuildPrivilegedRosterContent(
        string machineName,
        string authentikHost,
        IReadOnlyList<string> violations,
        DateTimeOffset observedAtUtc,
        AuthentikSecurityDriftOptions policy,
        string referenceUrl)
    {
        var usersUrl = policy.BuildAdminPageUrl("identity/users");
        var groupsUrl = policy.BuildAdminPageUrl("identity/groups");
        var rolesUrl = policy.BuildAdminPageUrl("identity/roles");

        var sb = new StringBuilder();
        sb.AppendLine($"**What happened**: The privileged identity baseline on **{authentikHost}** (host: `{machineName}`) has drifted from approved settings.");
        sb.AppendLine($"- **Environment**: Production Authentik (`{authentikHost}`) on DMS host `{machineName}`");
        sb.AppendLine($"- **Observed UTC**: `{observedAtUtc:O}`");
        sb.AppendLine("- **Auto-Mitigate**: Yes — clears automatically within 15 minutes once fixed and verified by DMS (final Resolve is manual).");
        sb.AppendLine();
        sb.AppendLine("**Changes detected (Current vs. Expected Baseline):**");
        foreach (var violation in violations)
            sb.AppendLine($"- {violation}");
        sb.AppendLine();
        sb.AppendLine("**Security & Business Impact:**");
        sb.AppendLine("- **User login impact**: None — normal SSO sign-in is unaffected.");
        sb.AppendLine("- **Security risk**: High (`sev2`). Unauthorized superuser or privileged group/role membership grants full control over company-wide SSO (DMS, GitLab, AlertCenter, EmployeeCenter); leaked webhook-mapping read rights expose alert delivery logic.");
        sb.AppendLine();
        sb.AppendLine("**3-Step Response:**");
        sb.AppendLine("1. **Verify authorization (10 s)**: Check `dms lockbox list --decision Approved` and `dms operation query-audit` to confirm whether this change was approved by Anduin.");
        sb.AppendLine("2. **Inspect & remediate in Authentik Admin**:");
        sb.AppendLine($"   - Disabled/unexpected users: `Authentik Admin -> Directory -> Users` ({usersUrl})");
        sb.AppendLine($"   - Privileged groups (`root` / `authentik Admins` / `leadership`): `Directory -> Groups` ({groupsUrl})");
        sb.AppendLine($"   - Direct RBAC / Read-only permissions: `Directory -> Roles` ({rolesUrl})");
        sb.AppendLine("   - If unauthorized: deactivate the account or revoke the membership via an approved DMS Lockbox (never paste secrets in comments).");
        sb.AppendLine("3. **Close the loop**: If unauthorized, wait up to 15 min after remediation for DMS to auto-mitigate, then mark `Resolved`. If this is an approved permanent roster change, update `AuthentikSecurityDriftAlerts` baseline in DMS config (`BoxForGlobal`) so alerts stop recurring.");
        sb.AppendLine();
        sb.AppendLine($"- **Runbook (exact section)**: [Privileged Roster Drift SOP]({referenceUrl})");
        return Truncate(sb.ToString().TrimEnd(), 4000);
    }

    private static string BuildAlertPipelineContent(
        string machineName,
        string authentikHost,
        IReadOnlyList<string> violations,
        DateTimeOffset observedAtUtc,
        AuthentikSecurityDriftOptions policy,
        string referenceUrl)
    {
        var rulesUrl = policy.BuildAdminPageUrl("events/rules");
        var logsUrl = policy.BuildAdminPageUrl("events/log");

        var sb = new StringBuilder();
        sb.AppendLine($"**What happened**: Authentik's real-time security alert rule on **{authentikHost}** (host: `{machineName}`) is missing, disabled, or no longer delivering to AlertCenter.");
        sb.AppendLine($"- **Environment**: Production Authentik (`{authentikHost}`) on DMS host `{machineName}`");
        sb.AppendLine($"- **Observed UTC**: `{observedAtUtc:O}`");
        sb.AppendLine("- **Auto-Mitigate**: Yes — clears automatically within 15 minutes once the rule, transport, and policy match baseline.");
        sb.AppendLine();
        sb.AppendLine("**Issues detected (Current vs. Expected Baseline):**");
        foreach (var violation in violations)
            sb.AppendLine($"- {violation}");
        sb.AppendLine();
        sb.AppendLine("**Security & Business Impact:**");
        sb.AppendLine("- **User login impact**: None — normal SSO sign-in continues normally.");
        sb.AppendLine("- **Security risk**: High (`sev2`). Real-time security auditing is blind: impersonation, secret viewing, and privilege changes in Authentik will not trigger AlertCenter incidents until restored.");
        sb.AppendLine();
        sb.AppendLine("**3-Step Response:**");
        sb.AppendLine("1. **Check planned maintenance (10 s)**: Check `dms lockbox list --decision Approved` and recent `BoxForGlobal` / `DMS` deployments to confirm whether an Authentik alert upgrade is in progress.");
        sb.AppendLine("2. **Inspect & restore in Authentik Admin**:");
        sb.AppendLine($"   - Open `Authentik Admin -> Events -> Notification Rules` ({rulesUrl}) and inspect the expected rule(s).");
        sb.AppendLine($"   - Confirm transport `aiursoft-alertcenter-webhook` (`{policy.ExpectedWebhookUrl}`) is attached and the expected matcher policy is enabled (`negate=false`) with no unexpected extra bindings.");
        sb.AppendLine("   - If tampered or deleted unexpectedly, escalate to Anduin and restore via an approved DMS Lockbox.");
        sb.AppendLine($"3. **Close the loop**: Once restored, DMS re-audits within 15 minutes and auto-mitigates this incident; verify recent audit events in `Authentik Admin -> Events -> Logs` ({logsUrl}) and mark `Resolved`.");
        sb.AppendLine();
        sb.AppendLine($"- **Runbook (exact section)**: [Security Alert Pipeline Drift SOP]({referenceUrl})");
        return Truncate(sb.ToString().TrimEnd(), 4000);
    }

    private static string BuildAppAccessGuardContent(
        string machineName,
        string authentikHost,
        IReadOnlyList<string> exposedSlugs,
        IReadOnlyList<string> violations,
        DateTimeOffset observedAtUtc,
        AuthentikSecurityDriftOptions policy,
        string referenceUrl)
    {
        var appsUrl = policy.BuildAdminPageUrl("core/applications");
        var logsUrl = policy.BuildAdminPageUrl("events/log");
        var sampleSlug = exposedSlugs[0];

        var sb = new StringBuilder();
        sb.AppendLine($"**What happened**: One or more protected internal applications on **{authentikHost}** (host: `{machineName}`) currently have **zero** enabled access policies or group bindings.");
        sb.AppendLine($"- **Environment**: Production Authentik (`{authentikHost}`) on DMS host `{machineName}`");
        sb.AppendLine($"- **Observed UTC**: `{observedAtUtc:O}`");
        sb.AppendLine("- **Auto-Mitigate**: Yes — clears automatically within 15 minutes once an enabled policy or group binding is restored.");
        sb.AppendLine();
        sb.AppendLine("**Exposed internal application(s):**");
        foreach (var violation in violations)
            sb.AppendLine($"- {violation}");
        sb.AppendLine();
        sb.AppendLine("**Security & Business Impact:**");
        sb.AppendLine("- **User login impact**: Existing employees can still sign in; no outage.");
        sb.AppendLine("- **Security risk**: Medium-High (`sev3`). In Authentik, an application with zero policy bindings defaults to **Allow All** — any authenticated user (including external or non-employee accounts) can pass SSO into this internal app.");
        sb.AppendLine();
        sb.AppendLine("**3-Step Response:**");
        sb.AppendLine($"1. **Check recent changes (10 s)**: Open `Authentik Admin -> Events -> Logs` ({logsUrl}) to see who removed or disabled the binding on `{sampleSlug}`.");
        sb.AppendLine("2. **Restore access binding**:");
        sb.AppendLine($"   - Open `Authentik Admin -> Applications -> Applications` ({appsUrl}) -> click `{sampleSlug}` -> tab **Policy / Group / User Bindings**.");
        sb.AppendLine("   - Bind the intended authorized group (typically `Employees`) and confirm **Enabled** is checked.");
        sb.AppendLine("3. **Close the loop**: Wait up to 15 min for DMS to verify and auto-mitigate this incident, then mark `Resolved`. If an app was intentionally made public or retired, update `ProtectedCoreApplications` in DMS config.");
        sb.AppendLine();
        sb.AppendLine($"- **Runbook (exact section)**: [Core App Access Guard Drift SOP]({referenceUrl})");
        return Truncate(sb.ToString().TrimEnd(), 4000);
    }

    private static string Truncate(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength];
}
