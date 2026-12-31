using System.Collections.Frozen;
using System.Reflection;

namespace Aiursoft.DMS.Contracts;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Field, Inherited = false)]
public sealed class WorkflowRiskAttribute(RiskLevel risk) : Attribute
{
    public RiskLevel Risk { get; } = Enum.IsDefined(risk) ? risk : throw new ArgumentOutOfRangeException(nameof(risk));
}

public enum OutputAccessScope
{
    PublicToViewers = 0,
    RequesterAndApprovers = 1,
    RequesterOnly = 2
}

public enum InvestigationResultRedaction
{
    None = 0,
    OnSuccessOrWarning = 1,
    Always = 2
}

public enum DedicatedResultChannel
{
    None = 0,
    ClickHouse = 1,
    BoxSecretMetadata = 2
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Field, Inherited = false)]
public sealed class WorkflowApprovalPolicyAttribute : Attribute
{
    public bool AllowAutoApprove { get; set; } = true;
    public bool RequireIndependentApproval { get; set; }
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Field, Inherited = false)]
public sealed class ConfidentialOutputAttribute(OutputAccessScope scope = OutputAccessScope.RequesterAndApprovers) : Attribute
{
    public OutputAccessScope Scope { get; } = Enum.IsDefined(scope) ? scope : throw new ArgumentOutOfRangeException(nameof(scope));
    public InvestigationResultRedaction RedactResult { get; set; } = InvestigationResultRedaction.None;
    public bool SanitizeProcessResult { get; set; }
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Field, Inherited = false)]
public sealed class ExcludeFromDefaultHistoryAttribute : Attribute;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Field, Inherited = false)]
public sealed class WorkflowDisplayAttribute(string title) : Attribute
{
    public string Title { get; } = string.IsNullOrWhiteSpace(title)
        ? throw new ArgumentException("Workflow display title cannot be empty.", nameof(title))
        : title;
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Field, Inherited = false)]
public sealed class LockboxArtifactPreviewAttribute : Attribute;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Field, Inherited = false)]
public sealed class DedicatedResultChannelAttribute(DedicatedResultChannel channel) : Attribute
{
    public DedicatedResultChannel Channel { get; } = Enum.IsDefined(channel)
        ? channel
        : throw new ArgumentOutOfRangeException(nameof(channel));
}

public sealed record WorkflowPolicy(
    RiskLevel Risk,
    bool AllowAutoApprove = true,
    bool RequireIndependentApproval = false,
    OutputAccessScope OutputAccessScope = OutputAccessScope.PublicToViewers,
    InvestigationResultRedaction RedactInvestigationResult = InvestigationResultRedaction.None,
    bool SanitizeProcessResult = false,
    bool ExcludeFromDefaultHistory = false,
    string? DisplayName = null,
    bool ShowLockboxArtifactPreview = false,
    DedicatedResultChannel DedicatedResultChannel = DedicatedResultChannel.None);

[AttributeUsage(AttributeTargets.Field)]
public sealed class WorkflowCommandAttribute(string description) : Attribute
{
    public string Description { get; } = description;
}

[AttributeUsage(AttributeTargets.Parameter)]
public sealed class WorkflowOptionAttribute(string name, string description) : Attribute
{
    public string Name { get; } = name;
    public string Description { get; } = description;
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class RunCronAttribute(string expression) : Attribute
{
    public string Expression { get; } = expression;
    public bool RunOnStartup { get; set; }
    public bool ReconcileAfterInterruption { get; set; }
}

public static class WorkflowMetadata
{
    private static readonly Lazy<FrozenDictionary<string, WorkflowPolicy>> DeclaredFieldPolicies = new(BuildDeclaredFieldPolicies);

    public static RiskLevel Risk(MemberInfo declaration) => declaration.GetCustomAttribute<WorkflowRiskAttribute>()?.Risk
        ?? throw new InvalidOperationException($"{declaration.Name} must declare a WorkflowRisk attribute.");

    public static RiskLevel Risk(Type owner, string field) => Risk(owner.GetField(field, BindingFlags.Public | BindingFlags.Static)
        ?? throw new InvalidOperationException($"Unknown workflow declaration {owner.Name}.{field}."));

    public static WorkflowPolicy Policy(MemberInfo declaration)
    {
        var risk = Risk(declaration);
        var approval = declaration.GetCustomAttribute<WorkflowApprovalPolicyAttribute>();
        var confidential = declaration.GetCustomAttribute<ConfidentialOutputAttribute>();
        var excludeHistory = declaration.IsDefined(typeof(ExcludeFromDefaultHistoryAttribute), inherit: false);
        var display = declaration.GetCustomAttribute<WorkflowDisplayAttribute>()?.Title;
        var artifactPreview = declaration.IsDefined(typeof(LockboxArtifactPreviewAttribute), inherit: false);
        var channel = declaration.GetCustomAttribute<DedicatedResultChannelAttribute>()?.Channel ?? DedicatedResultChannel.None;

        var requireIndependent = approval?.RequireIndependentApproval ?? false;
        var allowAutoApprove = !requireIndependent && (approval?.AllowAutoApprove ?? true);

        return new WorkflowPolicy(
            Risk: risk,
            AllowAutoApprove: allowAutoApprove,
            RequireIndependentApproval: requireIndependent,
            OutputAccessScope: confidential?.Scope ?? OutputAccessScope.PublicToViewers,
            RedactInvestigationResult: confidential?.RedactResult ?? InvestigationResultRedaction.None,
            SanitizeProcessResult: confidential?.SanitizeProcessResult ?? false,
            ExcludeFromDefaultHistory: excludeHistory,
            DisplayName: display,
            ShowLockboxArtifactPreview: artifactPreview,
            DedicatedResultChannel: channel);
    }

    public static WorkflowPolicy Policy(Type owner, string field) => Policy(owner.GetField(field, BindingFlags.Public | BindingFlags.Static)
        ?? throw new InvalidOperationException($"Unknown workflow declaration {owner.Name}.{field}."));

    public static WorkflowPolicy? FindDeclaredPolicy(string name) =>
        DeclaredFieldPolicies.Value.TryGetValue(name, out var policy) ? policy : null;

    private static FrozenDictionary<string, WorkflowPolicy> BuildDeclaredFieldPolicies()
    {
        var map = new Dictionary<string, WorkflowPolicy>(StringComparer.Ordinal);
        foreach (var type in typeof(WorkflowMetadata).Assembly.GetTypes())
        {
            if (!type.IsClass) continue;
            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (!typeof(WorkflowDefinition).IsAssignableFrom(field.FieldType)) continue;
                if (field.GetValue(null) is not WorkflowDefinition definition) continue;
                map[definition.Name] = Policy(field);
            }
        }
        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }
}

public enum WorkflowOrigin { Manual, Automatic }
public enum WorkflowTrigger { ManualRequest, Subworkflow, Cron, AgentStartup }

public sealed record ScheduledInvocation(string ScheduleId, string Expression, DateTime ScheduledAt, WorkflowTrigger Trigger);
