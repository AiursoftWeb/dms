using System.Collections.Frozen;

namespace Aiursoft.DMS.Contracts;

public static class SensitiveWorkflowOutputPolicy
{
    private static readonly FrozenDictionary<string, RiskLevel> RequiredApprovalRisks =
        new Dictionary<string, RiskLevel>(StringComparer.Ordinal)
        {
            // Tier 1: privileged root file readers
            [OperationsWorkflows.FilesystemCatAsRoot.Name] = RiskLevel.VeryHigh,
            [OperationsWorkflows.FilesystemTailAsRoot.Name] = RiskLevel.VeryHigh,

            // Tier 2: database and arbitrary command/script execution outputs
            [OperationsWorkflows.DatabaseQueryTable.Name] = RiskLevel.Low,
            [OperationsWorkflows.DatabaseQuerySql.Name] = RiskLevel.Low,
            [OperationsWorkflows.DatabaseExecuteSql.Name] = RiskLevel.High,
            [OperationsWorkflows.SystemExecuteScript.Name] = RiskLevel.High,
            [MachineWorkflows.DockerExec.Name] = RiskLevel.High
        }.ToFrozenDictionary(StringComparer.Ordinal);

    public static bool TryGetRequiredApprovalRisk(string? definition, out RiskLevel risk)
    {
        if (string.IsNullOrEmpty(definition))
        {
            risk = default;
            return false;
        }

        return RequiredApprovalRisks.TryGetValue(definition, out risk);
    }
}
