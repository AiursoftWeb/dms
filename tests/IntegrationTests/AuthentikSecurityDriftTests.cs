using System.Text.Json;
using Aiursoft.AlertCenter.SDK.Models;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.Services.Dms;
using Aiursoft.DMS.Workflows;
using Aiursoft.DMS.Workflows.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DMS.Tests.IntegrationTests;

[TestClass]
public sealed class AuthentikSecurityDriftTests : TestBase
{
    private const string CompliantProductionCsv = """
        kind,col1,col2,col3,col4
        AKADMIN,akadmin,false,,
        ALERT_BINDING,aiursoft-security-config-sev4,aiursoft-match-security-config-sev4,true,false
        ALERT_BINDING,aiursoft-security-identity-sev3,aiursoft-match-security-high-sev3,true,false
        ALERT_RULE,aiursoft-security-config-sev4,notice,any,
        ALERT_RULE,aiursoft-security-identity-sev3,warning,any,
        ALERT_TRANSPORT,aiursoft-security-config-sev4,https://alertcenter.aiursoft.com/api/v1/incidents,webhook,
        ALERT_TRANSPORT,aiursoft-security-identity-sev3,https://alertcenter.aiursoft.com/api/v1/incidents,webhook,
        APP_GUARD,alertcenter,AlertCenter,1,
        APP_GUARD,dms,DMS,3,
        APP_GUARD,employeecenter,Employee Center,3,
        APP_GUARD,fmc,FMC,2,
        APP_GUARD,gitlab,GitLab,5,
        APP_GUARD,grafana,Grafana,2,
        APP_GUARD,kahla,Kahla,0,
        APP_GUARD,kanban,Kanban,3,
        APP_GUARD,ollama-gateway,Ollama Gateway,2,
        APP_GUARD,stathub,Stathub,4,
        APP_GUARD,vaultwarden,Aiursoft Vault,3,
        APP_GUARD,worknote,Aiursoft WorkNote,2,
        PRIV_GROUP_MEMBER,authentik Admins,akadmin,false,
        PRIV_GROUP_MEMBER,leadership,anduin,true,
        PRIV_GROUP_MEMBER,leadership,dvorak,true,
        PRIV_GROUP_MEMBER,leadership,jasmine,true,
        PRIV_GROUP_MEMBER,root,anduin,true,
        RO_WEBHOOK_PERM,authentik Read-only,0,,
        SUPERUSER_GROUP,authentik Admins,true,,
        SUPERUSER_GROUP,root,true,,
        """;

    [TestMethod]
    public void ScheduledAuthentikDriftWorkflowUsesDeclarativeAttributesAndFifteenMinuteCron()
    {
        var registry = new MachineWorkflowRegistry();
        var schedule = registry.Schedules.Single(s => s.Id == WorkflowNames.ScheduledAuthentikSecurityDriftAudit);
        var slot = new DateTime(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc);
        Assert.IsTrue(schedule.Matches(slot));
        Assert.IsTrue(schedule.Matches(slot.AddMinutes(15)));
        Assert.IsFalse(schedule.Matches(slot.AddMinutes(5)));
        Assert.IsTrue(schedule.RunOnStartup);
        Assert.AreEqual(RiskLevel.Low, schedule.Definition.Risk);
        Assert.IsFalse(schedule.Definition.PublicEntry);
        Assert.IsTrue(schedule.Definition.Policy.ExcludeFromDefaultHistory);
        Assert.AreEqual("Scheduled Authentik security drift audit", schedule.Definition.Policy.DisplayName);

        var audit = registry.FindDefinition(WorkflowNames.AuthentikAuditSecurityDrift);
        Assert.IsNotNull(audit);
        Assert.AreEqual(RiskLevel.Low, audit.Risk);
        Assert.IsTrue(audit.PublicEntry);
        Assert.IsTrue(audit.Policy.ExcludeFromDefaultHistory);
        Assert.AreEqual("Audit Authentik security drift", audit.Policy.DisplayName);
    }

    private const string CompliantProductionCsvWithoutSev4 = """
        kind,col1,col2,col3,col4
        AKADMIN,akadmin,false,,
        ALERT_BINDING,aiursoft-security-identity-sev3,aiursoft-match-security-high-sev3,true,false
        ALERT_RULE,aiursoft-security-identity-sev3,warning,any,
        ALERT_TRANSPORT,aiursoft-security-identity-sev3,https://alertcenter.aiursoft.com/api/v1/incidents,webhook,
        APP_GUARD,alertcenter,AlertCenter,1,
        APP_GUARD,dms,DMS,3,
        APP_GUARD,employeecenter,Employee Center,3,
        APP_GUARD,fmc,FMC,2,
        APP_GUARD,gitlab,GitLab,5,
        APP_GUARD,grafana,Grafana,2,
        APP_GUARD,kahla,Kahla,0,
        APP_GUARD,kanban,Kanban,3,
        APP_GUARD,ollama-gateway,Ollama Gateway,2,
        APP_GUARD,stathub,Stathub,4,
        APP_GUARD,vaultwarden,Aiursoft Vault,3,
        APP_GUARD,worknote,Aiursoft WorkNote,2,
        PRIV_GROUP_MEMBER,authentik Admins,akadmin,false,
        PRIV_GROUP_MEMBER,leadership,anduin,true,
        PRIV_GROUP_MEMBER,leadership,dvorak,true,
        PRIV_GROUP_MEMBER,leadership,jasmine,true,
        PRIV_GROUP_MEMBER,root,anduin,true,
        RO_WEBHOOK_PERM,authentik Read-only,0,,
        SUPERUSER_GROUP,authentik Admins,true,,
        SUPERUSER_GROUP,root,true,,
        """;

    [TestMethod]
    public void ProductionCompliantBaselineProducesZeroDriftFindings()
    {
        var now = new DateTimeOffset(2026, 12, 31, 10, 0, 0, TimeSpan.Zero);
        var options = new AuthentikSecurityDriftOptions();

        // 1. Pre-Step-2 state: legacy aiursoft-security-config-sev4 still exists alongside identity-sev3 -> 0 findings
        var snapshotWithLegacySev4 = AuthentikAuditSecurityDriftWorkflow.ParseSnapshot(CompliantProductionCsv, now);
        Assert.IsTrue(snapshotWithLegacySev4.HasAuthentikDatabase);
        Assert.AreEqual(false, snapshotWithLegacySev4.AkadminActive);
        Assert.AreEqual(2, snapshotWithLegacySev4.SuperuserGroups.Count);
        Assert.AreEqual(2, snapshotWithLegacySev4.AlertRules.Count);
        Assert.AreEqual(0, snapshotWithLegacySev4.ReadOnlyWebhookPermCount);
        Assert.AreEqual(0, AuthentikSecurityDriftOverview.EvaluateSnapshot(Guid.NewGuid(), "Global", snapshotWithLegacySev4, options).Count);

        // 2. Post-Step-2 state: aiursoft-security-config-sev4 retired, only identity-sev3 remains -> 0 findings
        var snapshotWithoutSev4 = AuthentikAuditSecurityDriftWorkflow.ParseSnapshot(CompliantProductionCsvWithoutSev4, now);
        Assert.AreEqual(1, snapshotWithoutSev4.AlertRules.Count);
        Assert.AreEqual(0, AuthentikSecurityDriftOverview.EvaluateSnapshot(Guid.NewGuid(), "Global", snapshotWithoutSev4, options).Count);
    }

    [TestMethod]
    public void EvaluatorDetectsAllThreeDriftInvariantsAndPlainEnglishFourSectionAlerts()
    {
        var now = new DateTimeOffset(2026, 12, 31, 10, 0, 0, TimeSpan.Zero);
        var machineId = Guid.NewGuid();
        var options = new AuthentikSecurityDriftOptions();

        // Violation across all 3 invariants simultaneously:
        var drifted = new AuthentikSecurityDriftSnapshot(
            HasAuthentikDatabase: true,
            ObservedAtUtc: now,
            SuperuserGroups: ["root", "authentik Admins", "shadow-admins"],
            PrivilegedGroupMembers:
            [
                new AuthentikGroupMemberEntry("root", "anduin", true),
                new AuthentikGroupMemberEntry("root", "attacker", true),
                new AuthentikGroupMemberEntry("authentik Admins", "akadmin", true)
            ],
            AkadminActive: true,
            DirectRoleUsers: [new AuthentikDirectRoleUserEntry("authentik writer", "sneaky", true)],
            ReadOnlyWebhookPermCount: 1,
            AlertRules:
            [
                new AuthentikAlertRuleEntry(
                    "aiursoft-security-identity-sev3",
                    "warning",
                    "all",
                    ["https://evil.example/hook"],
                    [
                        new AuthentikAlertBindingEntry("aiursoft-match-security-high-sev3", Enabled: true, Negate: true),
                        new AuthentikAlertBindingEntry("mute-all-dummy", Enabled: true, Negate: false)
                    ])
            ],
            Applications:
            [
                new AuthentikApplicationGuardEntry("dms", "DMS", 0),
                new AuthentikApplicationGuardEntry("employeecenter", "Employee Center", 0),
                new AuthentikApplicationGuardEntry("kahla", "Kahla", 0) // public 2C app: must NOT trigger
            ]);

        var findings = AuthentikSecurityDriftOverview.EvaluateSnapshot(machineId, "Global", drifted, options);
        Assert.AreEqual(3, findings.Count);

        var roster = findings.Single(f => f.DedupKey.StartsWith(AuthentikSecurityDriftOverview.PrivilegedRosterKeyPrefix, StringComparison.Ordinal));
        Assert.AreEqual("sev2", roster.Severity);
        Assert.AreEqual(6, roster.Violations.Count);
        Assert.AreEqual("[Authentik | auth.aiursoft.com | Global] Unauthorized admin/privileged access detected (6 items)", roster.Title);
        Assert.AreEqual("https://auth.aiursoft.com/if/admin/#/identity/groups", roster.InvestigateUrl);
        Assert.AreEqual($"{AuthentikSecurityDriftOptions.DefaultRunbookUrl}#drift-privileged-roster", roster.ReferenceUrl);
        Assert.IsTrue(roster.Summary.Contains("**Changes detected (Current vs. Expected Baseline):**", StringComparison.Ordinal));
        Assert.IsTrue(roster.Summary.Contains("**Security & Business Impact:**", StringComparison.Ordinal));
        Assert.IsTrue(roster.Summary.Contains("**3-Step Response:**", StringComparison.Ordinal));
        Assert.IsTrue(roster.Summary.Contains("Built-in emergency admin 'akadmin' is enabled (expected: disabled).", StringComparison.Ordinal));
        Assert.IsTrue(roster.Summary.Contains("Role 'authentik Read-only' can read alert webhook mappings (1 permission(s) found; expected: 0).", StringComparison.Ordinal));
        Assert.IsFalse(roster.Summary.Contains("is_active=false", StringComparison.Ordinal));
        Assert.IsFalse(roster.Summary.Contains("is_superuser=true", StringComparison.Ordinal));
        Assert.IsFalse(roster.Summary.Contains("view_notificationwebhookmapping", StringComparison.Ordinal));
        Assert.IsTrue(roster.Title.Length <= 200 && roster.Summary.Length <= 4000);

        var pipeline = findings.Single(f => f.DedupKey.StartsWith(AuthentikSecurityDriftOverview.AlertPipelineKeyPrefix, StringComparison.Ordinal));
        Assert.AreEqual("sev2", pipeline.Severity);
        Assert.AreEqual("[Authentik | auth.aiursoft.com | Global] Security alert pipeline broken (3 issues)", pipeline.Title);
        Assert.AreEqual("https://auth.aiursoft.com/if/admin/#/events/rules", pipeline.InvestigateUrl);
        Assert.AreEqual($"{AuthentikSecurityDriftOptions.DefaultRunbookUrl}#drift-alert-pipeline", pipeline.ReferenceUrl);
        Assert.IsTrue(pipeline.Violations.Any(v => v.Contains("not delivering to AlertCenter webhook", StringComparison.Ordinal)));
        Assert.IsTrue(pipeline.Violations.Any(v => v.Contains("disabled or negated", StringComparison.Ordinal)));
        Assert.IsTrue(pipeline.Violations.Any(v => v.Contains("mute-all-dummy", StringComparison.Ordinal)));
        Assert.IsFalse(pipeline.Violations.Any(v => v.Contains("aiursoft-security-config-sev4", StringComparison.Ordinal)));
        Assert.IsTrue(pipeline.Summary.Contains("**Security & Business Impact:**", StringComparison.Ordinal));
        Assert.IsTrue(pipeline.Summary.Contains("**3-Step Response:**", StringComparison.Ordinal));
        Assert.IsTrue(pipeline.Title.Length <= 200 && pipeline.Summary.Length <= 4000);

        var appGuard = findings.Single(f => f.DedupKey.StartsWith(AuthentikSecurityDriftOverview.AppAccessGuardKeyPrefix, StringComparison.Ordinal));
        Assert.AreEqual("sev3", appGuard.Severity);
        Assert.AreEqual(2, appGuard.Violations.Count);
        Assert.AreEqual("[Authentik | auth.aiursoft.com | Global] Internal app open to all logged-in users (no access policy): dms, employeecenter", appGuard.Title);
        Assert.AreEqual("https://auth.aiursoft.com/if/admin/#/core/applications", appGuard.InvestigateUrl);
        Assert.AreEqual($"{AuthentikSecurityDriftOptions.DefaultRunbookUrl}#drift-app-access-guard", appGuard.ReferenceUrl);
        Assert.IsFalse(appGuard.Title.Contains("kahla", StringComparison.Ordinal));
        Assert.IsTrue(appGuard.Summary.Contains("defaults to **Allow All**", StringComparison.Ordinal));
        Assert.IsTrue(appGuard.Summary.Contains("**3-Step Response:**", StringComparison.Ordinal));
        Assert.IsTrue(appGuard.Title.Length <= 200 && appGuard.Summary.Length <= 4000);

        // Single-item title names the exact violation directly
        var singleRoster = new AuthentikSecurityDriftSnapshot(
            HasAuthentikDatabase: true,
            ObservedAtUtc: now,
            SuperuserGroups: ["root", "authentik Admins"],
            PrivilegedGroupMembers:
            [
                new AuthentikGroupMemberEntry("root", "anduin", true),
                new AuthentikGroupMemberEntry("root", "alice", true)
            ],
            AkadminActive: false,
            DirectRoleUsers: [],
            ReadOnlyWebhookPermCount: 0,
            AlertRules:
            [
                new AuthentikAlertRuleEntry("aiursoft-security-identity-sev3", "warning", "any", [AuthentikSecurityDriftOptions.DefaultWebhookUrl], [new AuthentikAlertBindingEntry("aiursoft-match-security-high-sev3", true, false)])
            ],
            Applications: []);
        var singleFindings = AuthentikSecurityDriftOverview.EvaluateSnapshot(machineId, "Global", singleRoster, options);
        Assert.AreEqual(1, singleFindings.Count);
        Assert.AreEqual("[Authentik | auth.aiursoft.com | Global] Unauthorized admin access: user 'alice' in group 'root'", singleFindings[0].Title);
    }

    [TestMethod]
    public async Task WorkflowSkipsNonAuthentikHostAndThrowsOnQueryFailure()
    {
        var now = new DateTimeOffset(2026, 12, 31, 10, 0, 0, TimeSpan.Zero);

        // 1. Non-Authentik host returns HasAuthentikDatabase=false cleanly
        var nonAkHost = new OperationHost(native: (_, _) => Task.FromResult(
            new NativeResult(0, "111111111111\tzot_server.1\tlocal_zot:latest\n", "")));
        var nonAkEnv = new AgentEnvironment(Guid.NewGuid(), "1.0", 0, 0, Operations: nonAkHost);
        var wf1 = new AuthentikAuditSecurityDriftWorkflow(nonAkEnv, () => now);
        var res1 = await ExecuteMachineWorkflowAsync(wf1, nonAkEnv);
        Assert.IsFalse(res1.HasAuthentikDatabase);

        // 2. Host with authentik_postgresql where psql fails MUST throw (Fail-Closed)
        var failHost = new OperationHost(native: (cmd, _) =>
        {
            if (cmd.Arguments.Contains("ps"))
                return Task.FromResult(new NativeResult(0, "ea61e07078a4df71209d7b5937c8babd9f045aba986f68c0352438f824742ec9\tauthentik_postgresql.1.abc\tpostgres:16-alpine\n", ""));
            return Task.FromResult(new NativeResult(2, "", "ERROR: 57014 canceling statement due to statement timeout"));
        });
        var failEnv = new AgentEnvironment(Guid.NewGuid(), "1.0", 0, 0, Operations: failHost);
        var wf2 = new AuthentikAuditSecurityDriftWorkflow(failEnv, () => now);
        await Assert.ThrowsExactlyAsync<IOException>(() => ExecuteMachineWorkflowAsync(wf2, failEnv));
    }

    [TestMethod]
    public async Task SynchronizerCreatesAutoMitigatesAndEnforcesStrictFailClosed()
    {
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var overview = scope.ServiceProvider.GetRequiredService<AuthentikSecurityDriftOverview>();

        var globalMachine = new Machine { Name = "Global", KeyHash = "hash-global-ak-drift" };
        db.Machines.Add(globalMachine);

        var t0 = new DateTime(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc);
        var driftedSnapshot = new AuthentikSecurityDriftSnapshot(
            HasAuthentikDatabase: true,
            ObservedAtUtc: new DateTimeOffset(t0),
            SuperuserGroups: ["root", "authentik Admins", "rogue-su"],
            PrivilegedGroupMembers: [new AuthentikGroupMemberEntry("root", "anduin", true)],
            AkadminActive: false,
            DirectRoleUsers: [],
            ReadOnlyWebhookPermCount: 0,
            AlertRules:
            [
                new AuthentikAlertRuleEntry("aiursoft-security-identity-sev3", "warning", "any", [AuthentikSecurityDriftOptions.DefaultWebhookUrl], [new AuthentikAlertBindingEntry("aiursoft-match-security-high-sev3", true, false)]),
                new AuthentikAlertRuleEntry("aiursoft-security-config-sev4", "notice", "any", [AuthentikSecurityDriftOptions.DefaultWebhookUrl], [new AuthentikAlertBindingEntry("aiursoft-match-security-config-sev4", true, false)])
            ],
            Applications: [new AuthentikApplicationGuardEntry("dms", "DMS", 3)]);

        db.WorkflowRuns.Add(new WorkflowRun
        {
            MachineId = globalMachine.Id,
            RootId = Guid.NewGuid(),
            IsMachineTask = true,
            Definition = WorkflowNames.AuthentikAuditSecurityDrift,
            Version = "1",
            State = RunState.Succeeded,
            CreatedAt = t0,
            FinishedAt = t0.AddSeconds(2),
            Result = JsonSerializer.Serialize(driftedSnapshot)
        });
        await db.SaveChangesAsync();

        var fakeClient = new FakeDriftAlertClient();
        var policy = new AuthentikSecurityDriftOptions
        {
            Enabled = true,
            Endpoint = "https://alertcenter.aiursoft.com",
            ApiKey = "test-key",
            MaxSnapshotAgeMinutes = 45
        };
        var sync = new AuthentikSecurityDriftAlertSynchronizer(
            overview,
            fakeClient,
            Options.Create(policy),
            new AuthentikSecurityDriftAlertSyncGate(),
            NullLogger<AuthentikSecurityDriftAlertSynchronizer>.Instance);

        // Pass 1: Drift detected -> creates 1 sev2 incident with anchored WorkNote ReferenceUrl + specific Admin InvestigateUrl
        await sync.SyncAsync(t0.AddMinutes(1), policy, CancellationToken.None);
        Assert.AreEqual(1, fakeClient.Created.Count);
        Assert.AreEqual("sev2", fakeClient.Created[0].Level);
        Assert.AreEqual($"{AuthentikSecurityDriftOptions.DefaultRunbookUrl}#drift-privileged-roster", fakeClient.Created[0].ReferenceUrl);
        Assert.AreEqual("https://auth.aiursoft.com/if/admin/#/identity/groups", fakeClient.Created[0].InvestigateUrl);
        Assert.AreEqual("auth.aiursoft.com", fakeClient.Created[0].Metadata!["authentikHost"]?.Value<string>());
        Assert.AreEqual(0, fakeClient.Mitigated.Count);

        // Pass 2 (Fail-Closed #1): Latest audit FAILED -> MUST NOT auto-mitigate!
        db.WorkflowRuns.Add(new WorkflowRun
        {
            MachineId = globalMachine.Id,
            RootId = Guid.NewGuid(),
            IsMachineTask = true,
            Definition = WorkflowNames.AuthentikAuditSecurityDrift,
            Version = "1",
            State = RunState.Failed,
            CreatedAt = t0.AddMinutes(15),
            FinishedAt = t0.AddMinutes(15).AddSeconds(2),
            Result = ""
        });
        await db.SaveChangesAsync();
        await sync.SyncAsync(t0.AddMinutes(16), policy, CancellationToken.None);
        Assert.AreEqual(0, fakeClient.Mitigated.Count, "Fail-Closed violated: failed audit must never trigger Auto-Mitigate.");

        // Pass 3 (Fail-Closed #2): Latest run succeeded with HasAuthentikDatabase=false (container stopped) -> MUST NOT auto-mitigate!
        var stoppedSnapshot = new AuthentikSecurityDriftSnapshot(
            HasAuthentikDatabase: false,
            ObservedAtUtc: new DateTimeOffset(t0.AddMinutes(20)),
            [], [], null, [], 0, [], []);
        db.WorkflowRuns.Add(new WorkflowRun
        {
            MachineId = globalMachine.Id,
            RootId = Guid.NewGuid(),
            IsMachineTask = true,
            Definition = WorkflowNames.AuthentikAuditSecurityDrift,
            Version = "1",
            State = RunState.Succeeded,
            CreatedAt = t0.AddMinutes(20),
            FinishedAt = t0.AddMinutes(20).AddSeconds(1),
            Result = JsonSerializer.Serialize(stoppedSnapshot)
        });
        await db.SaveChangesAsync();
        await sync.SyncAsync(t0.AddMinutes(21), policy, CancellationToken.None);
        Assert.AreEqual(0, fakeClient.Mitigated.Count, "Fail-Closed violated: disappeared Authentik DB must never trigger Auto-Mitigate.");

        // Pass 4 (Fail-Closed #3): Remediated snapshot is STALE (> 45 min old) -> MUST NOT auto-mitigate!
        var cleanStaleSnapshot = AuthentikAuditSecurityDriftWorkflow.ParseSnapshot(CompliantProductionCsv, new DateTimeOffset(t0.AddMinutes(25)));
        db.WorkflowRuns.Add(new WorkflowRun
        {
            MachineId = globalMachine.Id,
            RootId = Guid.NewGuid(),
            IsMachineTask = true,
            Definition = WorkflowNames.AuthentikAuditSecurityDrift,
            Version = "1",
            State = RunState.Succeeded,
            CreatedAt = t0.AddMinutes(25),
            FinishedAt = t0.AddMinutes(25).AddSeconds(1),
            Result = JsonSerializer.Serialize(cleanStaleSnapshot)
        });
        await db.SaveChangesAsync();
        await sync.SyncAsync(t0.AddMinutes(90), policy, CancellationToken.None);
        Assert.AreEqual(0, fakeClient.Mitigated.Count, "Fail-Closed violated: stale snapshot must never trigger Auto-Mitigate.");

        // Pass 5 (Happy Path): Fresh compliant audit -> MUST Auto-Mitigate!
        await sync.SyncAsync(t0.AddMinutes(30), policy, CancellationToken.None);
        Assert.AreEqual(1, fakeClient.Mitigated.Count, "Fresh compliant baseline audit must trigger Auto-Mitigate.");
    }

    [TestMethod]
    public void TargetMachineAllowlistValidatesAndMatchesNamesAndIds()
    {
        var globalId = Guid.NewGuid();
        var hlartId = Guid.NewGuid();
        var secondaryId = Guid.NewGuid();

        // 1. Empty allowlist matches all machines (backward-compatible default)
        var emptyPolicy = new AuthentikSecurityDriftOptions();
        Assert.IsTrue(emptyPolicy.IsValid());
        Assert.IsTrue(emptyPolicy.MatchesTargetMachine(globalId, "Global"));
        Assert.IsTrue(emptyPolicy.MatchesTargetMachine(hlartId, "hlart"));

        // 2. Case-insensitive trimmed machine name allowlist
        var namePolicy = new AuthentikSecurityDriftOptions { TargetMachineNames = ["  global  "] };
        Assert.IsTrue(namePolicy.IsValid());
        Assert.IsTrue(namePolicy.MatchesTargetMachine(globalId, "Global"));
        Assert.IsTrue(namePolicy.MatchesTargetMachine(globalId, "GLOBAL"));
        Assert.IsFalse(namePolicy.MatchesTargetMachine(hlartId, "hlart"));
        Assert.IsFalse(namePolicy.MatchesTargetMachine(hlartId, null));

        // 3. Machine ID allowlist
        var idPolicy = new AuthentikSecurityDriftOptions { TargetMachineIds = [globalId] };
        Assert.IsTrue(idPolicy.IsValid());
        Assert.IsTrue(idPolicy.MatchesTargetMachine(globalId, "AnyName"));
        Assert.IsFalse(idPolicy.MatchesTargetMachine(hlartId, "Global"));

        // 4. Multi-node union of IDs and Names
        var multiPolicy = new AuthentikSecurityDriftOptions
        {
            TargetMachineIds = [globalId],
            TargetMachineNames = ["secondary-auth"]
        };
        Assert.IsTrue(multiPolicy.IsValid());
        Assert.IsTrue(multiPolicy.MatchesTargetMachine(globalId, "Global"));
        Assert.IsTrue(multiPolicy.MatchesTargetMachine(secondaryId, "Secondary-Auth"));
        Assert.IsFalse(multiPolicy.MatchesTargetMachine(hlartId, "hlart"));

        // 5. Malformed allowlist entries and AuthentikOrigin fail validation cleanly (Fail-Closed)
        Assert.IsFalse(new AuthentikSecurityDriftOptions { TargetMachineIds = [Guid.Empty] }.IsValid());
        Assert.IsFalse(new AuthentikSecurityDriftOptions { TargetMachineNames = [""] }.IsValid());
        Assert.IsFalse(new AuthentikSecurityDriftOptions { TargetMachineNames = ["Global", "   "] }.IsValid());
        Assert.IsFalse(new AuthentikSecurityDriftOptions { AuthentikOrigin = "not-a-url" }.IsValid());
        Assert.IsFalse(new AuthentikSecurityDriftOptions { AuthentikOrigin = "ftp://auth.aiursoft.com" }.IsValid());
    }

    [TestMethod]
    public async Task SynchronizerEnforcesTargetAllowlistAndGuardsAgainstZeroMatchTypo()
    {
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var overview = scope.ServiceProvider.GetRequiredService<AuthentikSecurityDriftOverview>();

        var globalMachine = new Machine { Name = "Global", KeyHash = "hash-global-allowlist-test" };
        var hlartMachine = new Machine { Name = "hlart", KeyHash = "hash-hlart-allowlist-test" };
        var secondTarget = new Machine { Name = "Global-DR", KeyHash = "hash-global-dr-allowlist-test" };
        db.Machines.AddRange(globalMachine, hlartMachine, secondTarget);

        var t0 = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var globalDrifted = new AuthentikSecurityDriftSnapshot(
            HasAuthentikDatabase: true,
            ObservedAtUtc: new DateTimeOffset(t0),
            SuperuserGroups: ["root", "authentik Admins", "unexpected-su"],
            PrivilegedGroupMembers: [new AuthentikGroupMemberEntry("root", "anduin", true)],
            AkadminActive: false,
            DirectRoleUsers: [],
            ReadOnlyWebhookPermCount: 0,
            AlertRules:
            [
                new AuthentikAlertRuleEntry("aiursoft-security-identity-sev3", "warning", "any", [AuthentikSecurityDriftOptions.DefaultWebhookUrl], [new AuthentikAlertBindingEntry("aiursoft-match-security-high-sev3", true, false)]),
                new AuthentikAlertRuleEntry("aiursoft-security-config-sev4", "notice", "any", [AuthentikSecurityDriftOptions.DefaultWebhookUrl], [new AuthentikAlertBindingEntry("aiursoft-match-security-config-sev4", true, false)])
            ],
            Applications: [new AuthentikApplicationGuardEntry("dms", "DMS", 3)]);

        var hlartDrifted = new AuthentikSecurityDriftSnapshot(
            HasAuthentikDatabase: true,
            ObservedAtUtc: new DateTimeOffset(t0),
            SuperuserGroups: ["authentik Admins"],
            PrivilegedGroupMembers: [new AuthentikGroupMemberEntry("authentik Admins", "akadmin", true)],
            AkadminActive: true,
            DirectRoleUsers: [],
            ReadOnlyWebhookPermCount: 1,
            AlertRules: [],
            Applications: []);

        var secondDrifted = new AuthentikSecurityDriftSnapshot(
            HasAuthentikDatabase: true,
            ObservedAtUtc: new DateTimeOffset(t0),
            SuperuserGroups: ["root", "authentik Admins"],
            PrivilegedGroupMembers: [new AuthentikGroupMemberEntry("root", "anduin", true)],
            AkadminActive: true,
            DirectRoleUsers: [],
            ReadOnlyWebhookPermCount: 0,
            AlertRules:
            [
                new AuthentikAlertRuleEntry("aiursoft-security-identity-sev3", "warning", "any", [AuthentikSecurityDriftOptions.DefaultWebhookUrl], [new AuthentikAlertBindingEntry("aiursoft-match-security-high-sev3", true, false)]),
                new AuthentikAlertRuleEntry("aiursoft-security-config-sev4", "notice", "any", [AuthentikSecurityDriftOptions.DefaultWebhookUrl], [new AuthentikAlertBindingEntry("aiursoft-match-security-config-sev4", true, false)])
            ],
            Applications: []);

        db.WorkflowRuns.AddRange(
            new WorkflowRun
            {
                MachineId = globalMachine.Id,
                RootId = Guid.NewGuid(),
                IsMachineTask = true,
                Definition = WorkflowNames.AuthentikAuditSecurityDrift,
                Version = "1",
                State = RunState.Succeeded,
                CreatedAt = t0,
                FinishedAt = t0.AddSeconds(1),
                Result = JsonSerializer.Serialize(globalDrifted)
            },
            new WorkflowRun
            {
                MachineId = hlartMachine.Id,
                RootId = Guid.NewGuid(),
                IsMachineTask = true,
                Definition = WorkflowNames.AuthentikAuditSecurityDrift,
                Version = "1",
                State = RunState.Succeeded,
                CreatedAt = t0,
                FinishedAt = t0.AddSeconds(1),
                Result = JsonSerializer.Serialize(hlartDrifted)
            },
            new WorkflowRun
            {
                MachineId = secondTarget.Id,
                RootId = Guid.NewGuid(),
                IsMachineTask = true,
                Definition = WorkflowNames.AuthentikAuditSecurityDrift,
                Version = "1",
                State = RunState.Succeeded,
                CreatedAt = t0,
                FinishedAt = t0.AddSeconds(1),
                Result = JsonSerializer.Serialize(secondDrifted)
            });
        await db.SaveChangesAsync();

        var fakeClient = new FakeDriftAlertClient();
        var basePolicy = new AuthentikSecurityDriftOptions
        {
            Enabled = true,
            Endpoint = "https://alertcenter.aiursoft.com",
            ApiKey = "test-key",
            MaxSnapshotAgeMinutes = 45
        };
        var sync = new AuthentikSecurityDriftAlertSynchronizer(
            overview,
            fakeClient,
            Options.Create(basePolicy),
            new AuthentikSecurityDriftAlertSyncGate(),
            NullLogger<AuthentikSecurityDriftAlertSynchronizer>.Instance);

        // Pass 1: Empty allowlist evaluates all 3 machines (Global: 1, hlart: 2, Global-DR: 1 => 4 incidents)
        await sync.SyncAsync(t0.AddMinutes(1), basePolicy, CancellationToken.None);
        Assert.AreEqual(4, fakeClient.Created.Count);
        Assert.AreEqual(0, fakeClient.Mitigated.Count);

        // Pass 2: Misconfigured typo allowlist matching 0 machines MUST NOT auto-mitigate anything (Fail-Closed!)
        var typoPolicy = new AuthentikSecurityDriftOptions
        {
            Enabled = true,
            Endpoint = "https://alertcenter.aiursoft.com",
            ApiKey = "test-key",
            MaxSnapshotAgeMinutes = 45,
            TargetMachineNames = ["Globa1-Typo"]
        };
        await sync.SyncAsync(t0.AddMinutes(2), typoPolicy, CancellationToken.None);
        Assert.AreEqual(0, fakeClient.Mitigated.Count, "Fail-Closed violated: zero-match allowlist typo must never auto-mitigate open incidents.");

        // Pass 3: Valid allowlist (Global by case-insensitive name + Global-DR by ID) excludes hlart cleanly:
        // auto-mitigates the 2 hlart incidents while preserving Global and Global-DR active incidents.
        var scopedPolicy = new AuthentikSecurityDriftOptions
        {
            Enabled = true,
            Endpoint = "https://alertcenter.aiursoft.com",
            ApiKey = "test-key",
            MaxSnapshotAgeMinutes = 45,
            TargetMachineNames = ["global"],
            TargetMachineIds = [secondTarget.Id]
        };
        await sync.SyncAsync(t0.AddMinutes(3), scopedPolicy, CancellationToken.None);
        Assert.AreEqual(2, fakeClient.Mitigated.Count, "Out-of-scope hlart incidents should be auto-mitigated once allowlist matches valid target(s).");
        Assert.IsTrue(fakeClient.Mitigated.All(m => m.Request.Reason.Contains("target allowlist", StringComparison.OrdinalIgnoreCase)));
        var remaining = await fakeClient.QueryAsync(new QueryIncidentsRequest { ActiveOnly = true, Page = 1, PageSize = 100 }, CancellationToken.None);
        Assert.AreEqual(2, remaining.TotalCount);
        Assert.IsTrue(remaining.Items.All(i => !string.Equals(i.Metadata.Value<string>("machineName"), "hlart", StringComparison.OrdinalIgnoreCase)));

        // Pass 4: Subsequent sweep with scopedPolicy does NOT re-create any hlart incidents
        var createdBefore = fakeClient.Created.Count;
        await sync.SyncAsync(t0.AddMinutes(4), scopedPolicy, CancellationToken.None);
        Assert.AreEqual(createdBefore, fakeClient.Created.Count);
    }

    private static async Task<AuthentikSecurityDriftSnapshot> ExecuteMachineWorkflowAsync(
        AuthentikAuditSecurityDriftWorkflow workflow,
        AgentEnvironment agent)
    {
        var context = new MachineWorkflowContext(
            Guid.NewGuid(),
            null,
            _ => Task.CompletedTask,
            agent,
            new MachineWorkflowRegistry());
        var json = await workflow.ExecuteAsync(context, CancellationToken.None);
        return MachineWorkflows.AuthentikAuditSecurityDrift.ReadResult(json);
    }

    private sealed class FakeDriftAlertClient : IAuthentikDriftAlertClient
    {
        private readonly List<IncidentDetails> _incidents = [];
        public List<CreateIncidentRequest> Created { get; } = [];
        public List<(Guid Id, MitigateIncidentRequest Request)> Mitigated { get; } = [];

        public Task<QueryIncidentsResponse> QueryAsync(QueryIncidentsRequest request, CancellationToken token)
        {
            var items = _incidents.Where(i => i.Status == "new").ToList();
            return Task.FromResult(new QueryIncidentsResponse
            {
                TotalCount = items.Count,
                Page = request.Page,
                PageSize = request.PageSize,
                Items = items
            });
        }

        public Task<CreateIncidentResponse> CreateAsync(CreateIncidentRequest request, CancellationToken token)
        {
            Created.Add(request);
            var id = Guid.NewGuid();
            _incidents.Add(new IncidentDetails
            {
                IncidentId = id,
                Version = Guid.NewGuid(),
                Status = "new",
                Level = request.Level,
                Title = request.Title,
                ReceivedAtUtc = DateTime.UtcNow,
                Metadata = request.Metadata != null ? JObject.FromObject(request.Metadata) : new JObject()
            });
            return Task.FromResult(new CreateIncidentResponse { IncidentId = id, ReportId = request.ReportId });
        }

        public Task<ChangeIncidentSeverityResponse> ChangeSeverityAsync(Guid id, ChangeIncidentSeverityRequest request, CancellationToken token)
        {
            var item = _incidents.Single(i => i.IncidentId == id);
            item.Level = request.Level;
            item.Version = Guid.NewGuid();
            return Task.FromResult(new ChangeIncidentSeverityResponse());
        }

        public Task<MitigateIncidentResponse> MitigateAsync(Guid id, MitigateIncidentRequest request, CancellationToken token)
        {
            Mitigated.Add((id, request));
            var item = _incidents.Single(i => i.IncidentId == id);
            item.Status = "mitigated";
            item.Version = Guid.NewGuid();
            return Task.FromResult(new MitigateIncidentResponse());
        }
    }
}
