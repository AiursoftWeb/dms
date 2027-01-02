using System.Reflection;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Services.Dms;
using Aiursoft.DMS.Workflows;

namespace Aiursoft.DMS.Tests;

[TestClass]
public sealed class WorkflowAttributeContractTests
{
    private static (WorkflowCatalog Catalog, List<WorkflowDefinition> All) BuildCatalog()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Dms:StatePath"] = Path.Combine(Path.GetTempPath(), "dms-attr-test-" + Guid.NewGuid().ToString("N")) })
            .Build();
        var artifacts = new DmsArtifactStore(config);
        var machines = new MachineWorkflowRegistry();
        var clusters = new ClusterWorkflowRegistry(artifacts);
        var catalog = new WorkflowCatalog(machines, clusters);
        var all = machines.Definitions.Concat(clusters.Definitions).ToList();
        return (catalog, all);
    }

    [TestMethod]
    public void EveryDeclaredWorkflowFieldAndRegisteredWorkflowHasConsistentAttributePolicy()
    {
        var (catalog, all) = BuildCatalog();
        Assert.IsTrue(all.Count > 50, "Expected registered workflows in catalog.");

        foreach (var definition in all)
        {
            Assert.AreEqual(definition.Risk, definition.Policy.Risk, $"Risk mismatch on {definition.Name}");
            Assert.AreSame(definition, catalog.Find(definition.Name));
            Assert.AreEqual(definition.Policy, catalog.FindPolicy(definition.Name), $"Catalog policy mismatch on {definition.Name}");

            if (definition.Name.EndsWith("-as-root", StringComparison.Ordinal))
            {
                Assert.IsTrue(definition.Policy.RequireIndependentApproval, $"{definition.Name} must declare RequireIndependentApproval.");
                Assert.IsFalse(definition.Policy.AllowAutoApprove, $"{definition.Name} must not allow auto-approval.");
            }
        }

        // Every public static WorkflowDefinition field in Contracts must have [WorkflowRisk] and match WorkflowMetadata.FindDeclaredPolicy.
        foreach (var type in typeof(WorkflowMetadata).Assembly.GetTypes().Where(t => t.IsClass))
        {
            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (!typeof(WorkflowDefinition).IsAssignableFrom(field.FieldType)) continue;
                var definition = (WorkflowDefinition)field.GetValue(null)!;
                var expected = WorkflowMetadata.Policy(field);
                Assert.AreEqual(expected, WorkflowMetadata.FindDeclaredPolicy(definition.Name),
                    $"Declared policy mismatch for {type.Name}.{field.Name} ({definition.Name}).");
            }
        }
    }

    [TestMethod]
    public void Stage1AttributePoliciesMatchPreRefactorBehaviorOneHundredPercent()
    {
        var (catalog, all) = BuildCatalog();

        static HashSet<string> Names(IEnumerable<WorkflowDefinition> items) =>
            items.Select(d => d.Name).ToHashSet(StringComparer.Ordinal);

        // 1. RequireIndependentApproval (replaces BoxSecretTransfers.RequiresIndependentApproval)
        CollectionAssert.AreEquivalent(
            new[]
            {
                MachineWorkflows.BoxGetSecretRaw.Name,
                OperationsWorkflows.FilesystemCatAsRoot.Name,
                OperationsWorkflows.FilesystemTailAsRoot.Name,
                OperationsWorkflows.FilesystemDownloadAsRoot.Name,
                OperationsWorkflows.DockerFilesystemExportAsRoot.Name
            },
            Names(all.Where(d => d.Policy.RequireIndependentApproval)).ToArray());

        // 2. AllowAutoApprove == false (replaces WorkflowService.CanAutoApprove hardcoded exclusions)
        CollectionAssert.AreEquivalent(
            new[]
            {
                MachineWorkflows.BoxGetSecretRaw.Name,
                OperationsWorkflows.FilesystemCatAsRoot.Name,
                OperationsWorkflows.FilesystemTailAsRoot.Name,
                OperationsWorkflows.FilesystemDownloadAsRoot.Name,
                OperationsWorkflows.DockerFilesystemExportAsRoot.Name,
                ClickHouseWorkflows.Execute.Name,
                SoapWorkflows.CallTest.Name
            },
            Names(all.Where(d => !d.Policy.AllowAutoApprove)).ToArray());

        // 3. ExcludeFromDefaultHistory (replaces DmsController duplicate heartbeat exclusions)
        CollectionAssert.AreEquivalent(
            new[]
            {
                WorkflowNames.AgentStatus,
                OperationsWorkflows.SshCheckLease.Name,
                WorkflowNames.AuthentikAuditSecurityDrift,
                WorkflowNames.ScheduledAuthentikSecurityDriftAudit
            },
            catalog.ExcludedFromDefaultHistory());

        // 4. ConfidentialOutput / InvestigationResultRedaction (replaces ListArtifacts + ClickHouseWorkflows.HasPrivateResult)
        CollectionAssert.AreEquivalent(
            new[] { WorkflowNames.ListArtifacts },
            Names(all.Where(d => d.Policy.RedactInvestigationResult == InvestigationResultRedaction.Always)).ToArray());

        CollectionAssert.AreEquivalent(
            new[]
            {
                ClickHouseWorkflows.ListDatabases.Name,
                ClickHouseWorkflows.ListTables.Name,
                ClickHouseWorkflows.DescribeTable.Name,
                ClickHouseWorkflows.Query.Name
            },
            Names(all.Where(d => d.Policy.RedactInvestigationResult == InvestigationResultRedaction.OnSuccessOrWarning)).ToArray());

        CollectionAssert.AreEquivalent(
            new[]
            {
                WorkflowNames.ListArtifacts,
                ClickHouseWorkflows.ListDatabases.Name,
                ClickHouseWorkflows.ListTables.Name,
                ClickHouseWorkflows.DescribeTable.Name,
                ClickHouseWorkflows.Query.Name
            },
            Names(all.Where(d => d.Policy.OutputAccessScope == OutputAccessScope.RequesterOnly)).ToArray());

        CollectionAssert.AreEquivalent(
            new[]
            {
                OperationsWorkflows.FilesystemCatAsRoot.Name,
                OperationsWorkflows.FilesystemTailAsRoot.Name,
                OperationsWorkflows.DatabaseQueryTable.Name,
                OperationsWorkflows.DatabaseQuerySql.Name,
                OperationsWorkflows.DatabaseExecuteSql.Name,
                OperationsWorkflows.SystemExecuteScript.Name,
                MachineWorkflows.DockerExec.Name
            },
            Names(all.Where(d => d.Policy.OutputAccessScope == OutputAccessScope.RequesterAndApprovers)).ToArray());

        CollectionAssert.AreEquivalent(
            new[] { MachineWorkflows.DockerExec.Name },
            Names(all.Where(d => d.Policy.SanitizeProcessResult)).ToArray());

        // 5. DedicatedResultChannel (replaces ClickHouseWorkflows.IsClickHouse + BoxSecretMetadata checks)
        CollectionAssert.AreEquivalent(
            new[]
            {
                ClickHouseWorkflows.FindContainer.Name,
                ClickHouseWorkflows.ListDatabases.Name,
                ClickHouseWorkflows.ListTables.Name,
                ClickHouseWorkflows.DescribeTable.Name,
                ClickHouseWorkflows.Query.Name,
                ClickHouseWorkflows.Execute.Name
            },
            Names(all.Where(d => d.Policy.DedicatedResultChannel == DedicatedResultChannel.ClickHouse)).ToArray());

        CollectionAssert.AreEquivalent(
            new[]
            {
                MachineWorkflows.BoxListSecret.Name,
                MachineWorkflows.BoxGetSecretSummary.Name
            },
            Names(all.Where(d => d.Policy.DedicatedResultChannel == DedicatedResultChannel.BoxSecretMetadata)).ToArray());

        // 6. ShowLockboxArtifactPreview (replaces Lockbox.cshtml hardcoded command artifact list)
        CollectionAssert.AreEquivalent(
            new[]
            {
                OperationsWorkflows.SystemExecuteScript.Name,
                OperationsWorkflows.DatabaseQuerySql.Name,
                OperationsWorkflows.DatabaseExecuteSql.Name
            },
            Names(all.Where(d => d.Policy.ShowLockboxArtifactPreview)).ToArray());

        // 7. DisplayName (replaces 45-case _DmsWorkflowName.cshtml switch)
        var expectedDisplayNames = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [WorkflowNames.DisableMachine] = "Disable machine",
            [WorkflowNames.EnableMachine] = "Enable machine",
            [WorkflowNames.EmergencyImageRollout] = "Emergency image rollout",
            [WorkflowNames.PullerForceUpdate] = "Refresh images with Box Puller",
            [WorkflowNames.ApplySecurityBaseline] = "Apply security baseline",
            [WorkflowNames.AgentUpgrade] = "Upgrade DMS Agent",
            [WorkflowNames.BoxAuditSecretExpiry] = "Audit Box secret expiration",
            [WorkflowNames.ScheduledBoxSecretExpiryAudit] = "Scheduled Box secret expiration audit",
            [WorkflowNames.AuthentikAuditSecurityDrift] = "Audit Authentik security drift",
            [WorkflowNames.ScheduledAuthentikSecurityDriftAudit] = "Scheduled Authentik security drift audit",
            [MachineWorkflows.BoxSetSecret.Name] = "Set Box secret",
            [MachineWorkflows.BoxSetSecretMetadata.Name] = "Update Box secret metadata",
            [MachineWorkflows.DockerExec.Name] = "Run a command in Docker",
            [OperationsWorkflows.SshCheckLease.Name] = "Check SSH lease",
            [OperationsWorkflows.SshOpen.Name] = "Open an SSH lease",
            [OperationsWorkflows.SshDisable.Name] = "Disable SSH access",
            [OperationsWorkflows.SystemExecuteScript.Name] = "Run an uploaded script",
            [OperationsWorkflows.AptUpdate.Name] = "Refresh APT package indexes",
            [OperationsWorkflows.AptPlan.Name] = "Preview APT package changes",
            [OperationsWorkflows.AptUpgradeAll.Name] = "Upgrade available APT packages",
            [OperationsWorkflows.AptAutoremove.Name] = "Remove unused APT packages",
            [OperationsWorkflows.DockerSystemDf.Name] = "Inspect Docker storage usage",
            [OperationsWorkflows.DockerImagePrune.Name] = "Prune unused Docker images",
            [OperationsWorkflows.DockerBuilderPrune.Name] = "Prune unused Docker build cache",
            [OperationsWorkflows.DockerContainerPrune.Name] = "Prune stopped Docker containers",
            [OperationsWorkflows.SystemJournalVacuum.Name] = "Vacuum systemd journal logs",
            [OperationsWorkflows.SystemctlCat.Name] = "Inspect systemd unit configuration",
            [OperationsWorkflows.FilesystemDuTop.Name] = "Measure top directory disk usage",
            [OperationsWorkflows.LayoutBcacheInfo.Name] = "Inspect bcache topology and parameters",
            [OperationsWorkflows.LayoutBcacheTune.Name] = "Tune bcache runtime parameters",
            [OperationsWorkflows.LayoutBcacheFlush.Name] = "Flush bcache dirty writeback data",
            [OperationsWorkflows.MailcowSieveGet.Name] = "Inspect Mailcow Sieve rules",
            [OperationsWorkflows.MailcowInspectSender.Name] = "Inspect Mailcow sender messages",
            [OperationsWorkflows.MailcowMarkAsJunk.Name] = "Mark Mailcow sender as junk",
            [OperationsWorkflows.MailcowUnmarkJunk.Name] = "Unmark Mailcow junk sender",
            [OperationsWorkflows.MailcowFolderRule.Name] = "Upsert Mailcow folder routing rule",
            [OperationsWorkflows.CleanTrafficStatus.Name] = "Inspect Clean Traffic status",
            [OperationsWorkflows.CleanTrafficList.Name] = "List Clean Traffic blocklist entries",
            [OperationsWorkflows.CleanTrafficTest.Name] = "Test IP against Clean Traffic blocklist",
            [OperationsWorkflows.CleanTrafficBan.Name] = "Ban IP/CIDR in Clean Traffic",
            [OperationsWorkflows.CleanTrafficUnban.Name] = "Unban IP/CIDR in Clean Traffic",
            [OperationsWorkflows.CleanTrafficRefresh.Name] = "Refresh Clean Traffic blocklists",
            [OperationsWorkflows.CleanTrafficFlush.Name] = "Flush Clean Traffic blocklists",
            [OperationsWorkflows.CleanTrafficInstall.Name] = "Install or upgrade Clean Traffic",
            [OperationsWorkflows.CleanTrafficUninstall.Name] = "Uninstall Clean Traffic",
            [OperationsWorkflows.StatHubStatus.Name] = "Inspect StatHub Client status",
            [OperationsWorkflows.StatHubInstall.Name] = "Install or upgrade StatHub Client",
            [OperationsWorkflows.StatHubUninstall.Name] = "Uninstall StatHub Client"
        };

        var actualDisplayNames = all
            .Where(d => d.Policy.DisplayName != null)
            .ToDictionary(d => d.Name, d => d.Policy.DisplayName!, StringComparer.Ordinal);

        Assert.AreEqual(expectedDisplayNames.Count, actualDisplayNames.Count, "DisplayName count mismatch.");
        foreach (var (name, expectedTitle) in expectedDisplayNames)
        {
            Assert.IsTrue(actualDisplayNames.TryGetValue(name, out var actualTitle), $"Missing DisplayName for {name}");
            Assert.AreEqual(expectedTitle, actualTitle, $"DisplayName mismatch for {name}");
        }
    }

    [TestMethod]
    public void SourceTreeContainsNoCentralizedSpecialWorkflowLists()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src")))
            dir = dir.Parent;
        Assert.IsNotNull(dir, "Could not locate repository root.");

        var srcRoot = Path.Combine(dir.FullName, "src");
        var forbiddenTokens = new[]
        {
            "RequiresIndependentApproval",
            "HasPrivateResult",
            "IsClickHouse",
            "SensitiveWorkflowOutputPolicy"
        };

        foreach (var file in Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
                     .Concat(Directory.EnumerateFiles(srcRoot, "*.cshtml", SearchOption.AllDirectories)))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
                file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                continue;
            var content = File.ReadAllText(file);
            foreach (var token in forbiddenTokens)
            {
                Assert.IsFalse(content.Contains(token, StringComparison.Ordinal),
                    $"Forbidden centralized workflow-list symbol '{token}' found in {Path.GetRelativePath(dir.FullName, file)}.");
            }
        }
    }
}
