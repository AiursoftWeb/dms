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
    IReadOnlyList<string> Violations);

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

        // --- Invariant #1: Privileged identity roster (sev2 · Auto-Mitigate) ---
        var rosterViolations = new List<string>();
        var allowedSuperGroups = policy.AllowedSuperuserGroups.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var group in snapshot.SuperuserGroups.OrderBy(g => g, StringComparer.OrdinalIgnoreCase))
        {
            if (!allowedSuperGroups.Contains(group))
                rosterViolations.Add($"Unexpected superuser group '{group}' (is_superuser=true)");
        }

        if (policy.RequireAkadminInactive && snapshot.AkadminActive == true)
            rosterViolations.Add("Built-in 'akadmin' account is active (expected is_active=false)");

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
                rosterViolations.Add($"Unexpected active member '{member.Username}' in privileged group '{member.GroupName}'");
            }
        }

        var allowedDirectRoleUsers = policy.AllowedDirectRoleUsers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var direct in snapshot.DirectRoleUsers
                     .Where(d => d.IsActive)
                     .OrderBy(d => d.RoleName, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(d => d.Username, StringComparer.OrdinalIgnoreCase))
        {
            if (!allowedDirectRoleUsers.Contains(direct.Username))
                rosterViolations.Add($"Unexpected direct RBAC role '{direct.RoleName}' on active user '{direct.Username}'");
        }

        if (policy.RequireReadOnlyWebhookPermRevoked && snapshot.ReadOnlyWebhookPermCount > 0)
            rosterViolations.Add($"Role 'authentik Read-only' holds view_notificationwebhookmapping ({snapshot.ReadOnlyWebhookPermCount} permission row(s))");

        if (rosterViolations.Count > 0)
        {
            var dedupKey = BuildDedupKey(PrivilegedRosterKeyPrefix, machineId);
            var title = Truncate($"[Authentik Drift] Privileged identity baseline violation on {machineName}: {rosterViolations[0]}", 200);
            findings.Add(new AuthentikDriftFinding(
                dedupKey,
                "sev2",
                title,
                BuildFindingContent(machineName, dedupKey, "sev2", rosterViolations, snapshot.ObservedAtUtc, policy),
                rosterViolations));
        }

        // --- Invariant #2: Security alert pipeline integrity (sev2 · Auto-Mitigate) ---
        var pipelineViolations = new List<string>();
        var rulesByName = snapshot.AlertRules.ToDictionary(r => r.RuleName, StringComparer.Ordinal);
        foreach (var (expectedRule, expectedPolicy) in policy.ExpectedAlertRulePolicies.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!rulesByName.TryGetValue(expectedRule, out var rule))
            {
                pipelineViolations.Add($"Security alert rule '{expectedRule}' is missing");
                continue;
            }

            var hasExpectedTransport = rule.TransportUrls.Any(u =>
                string.Equals(u.TrimEnd('/'), policy.ExpectedWebhookUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
            if (!hasExpectedTransport)
                pipelineViolations.Add($"Rule '{expectedRule}' is missing expected AlertCenter webhook transport ({policy.ExpectedWebhookUrl})");

            if (!string.Equals(rule.PolicyEngineMode, "any", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(rule.PolicyEngineMode, "all", StringComparison.OrdinalIgnoreCase))
            {
                pipelineViolations.Add($"Rule '{expectedRule}' has unexpected policy_engine_mode '{rule.PolicyEngineMode}'");
            }

            if (!string.Equals(rule.Severity, "alert", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(rule.Severity, "warning", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(rule.Severity, "notice", StringComparison.OrdinalIgnoreCase))
            {
                pipelineViolations.Add($"Rule '{expectedRule}' has unexpected severity '{rule.Severity}'");
            }

            var matchingBindings = rule.PolicyBindings
                .Where(b => string.Equals(b.PolicyName, expectedPolicy, StringComparison.Ordinal))
                .ToArray();
            if (matchingBindings.Length == 0)
            {
                pipelineViolations.Add($"Rule '{expectedRule}' is missing policy binding to '{expectedPolicy}'");
            }
            else if (!matchingBindings.Any(b => b.Enabled && !b.Negate))
            {
                pipelineViolations.Add($"Rule '{expectedRule}' binding to '{expectedPolicy}' is disabled or negated");
            }

            var unexpectedBindings = rule.PolicyBindings
                .Where(b => !string.Equals(b.PolicyName, expectedPolicy, StringComparison.Ordinal))
                .Select(b => b.PolicyName)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (unexpectedBindings.Length > 0)
            {
                pipelineViolations.Add($"Rule '{expectedRule}' has unexpected extra policy binding(s): {string.Join(", ", unexpectedBindings)}");
            }
        }

        if (pipelineViolations.Count > 0)
        {
            var dedupKey = BuildDedupKey(AlertPipelineKeyPrefix, machineId);
            var title = Truncate($"[Authentik Drift] Security alert pipeline disabled or tampered on {machineName}: {pipelineViolations[0]}", 200);
            findings.Add(new AuthentikDriftFinding(
                dedupKey,
                "sev2",
                title,
                BuildFindingContent(machineName, dedupKey, "sev2", pipelineViolations, snapshot.ObservedAtUtc, policy),
                pipelineViolations));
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
                appViolations.Add($"Core internal application '{app.Slug}' ({app.Name}) has 0 enabled access policy bindings");
            }
        }

        if (appViolations.Count > 0)
        {
            var dedupKey = BuildDedupKey(AppAccessGuardKeyPrefix, machineId);
            var title = Truncate($"[Authentik Drift] Core internal application missing access policy on {machineName}: {string.Join(", ", exposedSlugs)}", 200);
            findings.Add(new AuthentikDriftFinding(
                dedupKey,
                "sev3",
                title,
                BuildFindingContent(machineName, dedupKey, "sev3", appViolations, snapshot.ObservedAtUtc, policy),
                appViolations));
        }

        return findings;
    }

    public static string BuildDedupKey(string prefix, Guid machineId) => $"{prefix}:{machineId:D}";

    private static string BuildFindingContent(
        string machineName,
        string dedupKey,
        string severity,
        IReadOnlyList<string> violations,
        DateTimeOffset observedAtUtc,
        AuthentikSecurityDriftOptions policy)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"**Continuous-state Authentik security drift detected on `{machineName}`** (`{severity}`).");
        sb.AppendLine($"- **Drift Key**: `{dedupKey}`");
        sb.AppendLine($"- **Observed UTC**: `{observedAtUtc:O}`");
        sb.AppendLine("- **Type**: Continuous-state baseline invariant (automatically mitigates once remediated and positively confirmed clear by DMS)");
        sb.AppendLine($"- **OCE Runbook**: [Authentik Security Audit Runbook]({policy.RunbookUrl})");
        sb.AppendLine();
        sb.AppendLine("**Violations detected:**");
        foreach (var violation in violations)
            sb.AppendLine($"- {violation}");
        return Truncate(sb.ToString().TrimEnd(), 4000);
    }

    private static string Truncate(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength];
}
