using Aiursoft.DMS.Workflows.Operations;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Workflows;

public interface IDatabaseSecretTransport
{
    Task<Dictionary<string, string>> TakeUpsertSecretsAsync(Guid workflowId, CancellationToken token);
}

// ReSharper disable NotAccessedPositionalProperty.Global
public sealed record AgentEnvironment(Guid InstallationId, string Version, int ActiveTasks, int PendingEvents,
    Func<MachineWorkflowContext, AgentUpgradeInput, CancellationToken, Task<AgentUpgradeResult>>? Upgrade = null,
    IAgentArtifactTransport? Artifacts = null,
    Func<MachineWorkflowContext, RebootInput, CancellationToken, Task<OperationResult>>? Reboot = null,
    Func<MachineWorkflowContext, PoweroffInput, CancellationToken, Task<OperationResult>>? Poweroff = null,
    OperationHost? Operations = null,
    Func<Guid, CancellationToken, Task<SshLeaseAuthorization>>? AuthorizeSshLease = null,
    Func<CancellationToken, Task<SecurityBaselinePolicy?>>? GetSecurityBaselinePolicy = null,
    Func<MachineWorkflowContext, CancellationToken, Task<string>>? ScheduledUpgrade = null,
    AptTransactionHook? AptTransactionHook = null,
    Func<Guid, CancellationToken, Task<string>>? GetFrpsDeployToken = null,
    IBoxSecretTransport? BoxSecrets = null,
    IDatabaseSecretTransport? DatabaseSecrets = null);

public sealed partial class MachineWorkflowRegistry
{
    private readonly Dictionary<string, (WorkflowDefinition Definition, Func<string, AgentEnvironment, MachineWorkflow> Factory)> _definitions = new(StringComparer.Ordinal);

    public MachineWorkflowRegistry() : this(SoapAgentRuntime.Default) { }

    internal MachineWorkflowRegistry(SoapAgentRuntime soap)
    {
        RegisterOperations();
        Register(SoapWorkflows.FetchWsdl, (input, agent) => new SoapFetchWorkflow(input, agent, soap));
        Register(SoapWorkflows.Query, (input, agent) => new SoapInvokeWorkflow(SoapWorkflows.Query, input, agent, soap, testOnly: false));
        Register(SoapWorkflows.CallTest, (input, agent) => new SoapInvokeWorkflow(SoapWorkflows.CallTest, input, agent, soap, testOnly: true));
        Register(MachineWorkflows.FrpsStatus, (input, agent) => new FrpsStatusWorkflow(input, agent));
        Register(MachineWorkflows.FrpsDeploy, (input, agent) => new FrpsDeployWorkflow(input, agent));
        Register(MachineWorkflows.DockerPs, (input, _) => new DockerPsWorkflow(input));
        Register(MachineWorkflows.DockerLogs, (input, _) => new DockerLogsWorkflow(input));
        Register(MachineWorkflows.DockerExec, (input, _) => new DockerExecWorkflow(input));
        Register(MachineWorkflows.DockerKill, (input, _) => new DockerKillWorkflow(input));
        Register(MachineWorkflows.DiskUsage, (input, _) => new MachineDiskUsageWorkflow(input));
        Register(MachineWorkflows.PullerForceUpdate, (input, _) => new BoxPullerForceUpdateWorkflow(input));
        Register(MachineWorkflows.BoxPullerInspectDigest, (input, _) => new BoxPullerInspectDigestWorkflow(input));
        Register(MachineWorkflows.SwarmRolloutImage, (input, agent) => new SwarmRolloutImageWorkflow(input, agent));
        Register(MachineWorkflows.BoxInspect, (_, _) => new BoxInspectWorkflow());
        Register(MachineWorkflows.BoxUpdateOnly, (_, _) => new BoxUpdateWorkflow());
        Register(MachineWorkflows.BoxConfigureGit, (input, _) => new BoxConfigureGitWorkflow(input));
        Register(MachineWorkflows.DirectoryUsage, (input, _) => new DirectoryUsageWorkflow(input));
        Register(MachineWorkflows.RemovePath, (input, _) => new RemovePathWorkflow(input));
        Register(MachineWorkflows.DockerDiskUsage, (_, _) => new DockerDiskUsageWorkflow());
        Register(MachineWorkflows.BoxListSecret, (input, agent) => new BoxSecretWorkflow<EmptyInput, BoxSecretsResult>(
            MachineWorkflows.BoxListSecret, input, agent.BoxSecrets, (file, _, _) => Task.FromResult(file.List())));
        Register(MachineWorkflows.BoxGetSecretSummary, (input, agent) => new BoxSecretWorkflow<BoxSecretInput, BoxSecretSummary>(
            MachineWorkflows.BoxGetSecretSummary, input, agent.BoxSecrets, (file, _, _) => Task.FromResult(file.Summary(input.Name))));
        Register(MachineWorkflows.BoxSetSecret, (input, agent) => new BoxSecretWorkflow<BoxSetSecretInput, BoxSecretResult>(
            MachineWorkflows.BoxSetSecret, input, agent.BoxSecrets, (file, id, token) => file.SetAsync(input, id, token),
            auditAfterWrite: true));
        Register(MachineWorkflows.BoxSetSecretMetadata, (input, agent) => new BoxSecretWorkflow<BoxSetSecretMetadataInput, BoxSetSecretMetadataResult>(
            MachineWorkflows.BoxSetSecretMetadata, input, agent.BoxSecrets, (file, _, token) => file.SetMetadataAsync(input, token),
            auditAfterWrite: true));
        Register(MachineWorkflows.BoxAuditSecretExpiry, (_, _) => new BoxAuditSecretExpiryWorkflow());
        Register(MachineWorkflows.AuthentikAuditSecurityDrift, (_, agent) => new AuthentikAuditSecurityDriftWorkflow(agent));
        Register(MachineWorkflows.BoxGetSecretRaw, (input, agent) => new BoxSecretWorkflow<BoxSecretInput, BoxSecretResult>(
            MachineWorkflows.BoxGetSecretRaw, input, agent.BoxSecrets, (file, id, token) => file.PublishAsync(input.Name, id, token)));
        Register(MachineWorkflows.BoxDeploy, (input, _) => new BoxDeployWorkflow(input));
        Register(MachineWorkflows.BoxDeployStack, (input, agent) => new BoxDeployStackWorkflow(input, agent));
        Register(MachineWorkflows.Performance, (_, _) => new PerformanceInfoWorkflow());
        Register(MachineWorkflows.Restart, (input, _) => new RestartServiceWorkflow(input.Service));
        Register(MachineWorkflows.ServiceStatus, (input, _) => new ServiceStatusWorkflow(input.Service));
        Register(MachineWorkflows.ListBlockDevices, (_, _) => new ListBlockDevicesWorkflow());
        Register(MachineWorkflows.DiskFree, (input, _) => new DiskFreeWorkflow(input));
        Register(MachineWorkflows.AgentUpgrade, (input, agent) => new AgentUpgradeWorkflow(input, agent));
        Register(MachineWorkflows.AgentStatus, (_, agent) => new AgentStatusWorkflow(agent.InstallationId, agent.Version, agent.ActiveTasks, agent.PendingEvents));
        RegisterAttributed(typeof(MachineWorkflow).Assembly.GetTypes().Where(t =>
            t.IsDefined(typeof(RunCronAttribute), false) || t.IsDefined(typeof(WorkflowRiskAttribute), false)).ToArray());
    }

    public void Register<TInput, TResult>(MachineWorkflowDefinition<TInput, TResult> definition,
        Func<TInput, AgentEnvironment, MachineWorkflow> factory)
    {
        if (!Enum.IsDefined(definition.Risk)) throw new ArgumentOutOfRangeException(nameof(definition));
        _definitions.Add(definition.Name, (definition, (input, environment) => new ValidatedWorkflow(definition,
            factory(definition.ReadInput(input), environment), result => { definition.ReadResult(result); })));
    }

    private sealed class ValidatedWorkflow(WorkflowDefinition definition, MachineWorkflow workflow, Action<string> validate) : MachineWorkflow
    {
        public override string Name => definition.Name;
        public override string Version => definition.Version;
        public override string Input => workflow.Input;
        public override async Task<string> ExecuteAsync(MachineWorkflowContext context, CancellationToken token)
        {
            var result = await workflow.ExecuteAsync(context, token);
            validate(result);
            return result;
        }
    }

    public bool Contains(string name) => _definitions.ContainsKey(name);
    public MachineWorkflow Create(string name, string input, AgentEnvironment environment) =>
        _definitions.TryGetValue(name, out var factory) ? factory.Factory(input, environment)
            : throw new InvalidDataException("Unsupported machine workflow definition.");

    public void Validate(string name, string input) => Create(name, input, new AgentEnvironment(Guid.Empty, "", 0, 0));

    public WorkflowDefinition? FindDefinition(string name) => _definitions.TryGetValue(name, out var entry) ? entry.Definition : null;

    public IEnumerable<WorkflowDefinition> Definitions => _definitions.Values.Select(entry => entry.Definition);

}

public sealed class ChildWorkflowException(Guid workflowId, string definition, Guid? machineId, RunState state, string result)
    : Exception($"Child workflow {workflowId} ({definition}) ended as {state}: {result}")
{
    public Guid WorkflowId { get; } = workflowId;
    public string Definition { get; } = definition;
    public Guid? MachineId { get; } = machineId;
    public RunState State { get; } = state;
    public string Result { get; } = result;
}

public sealed class WorkflowNeedsVerificationException(Guid workflowId)
    : Exception($"Workflow {workflowId} needs verification; its execution outcome is unknown.")
{
    public Guid WorkflowId { get; } = workflowId;
    internal string Result { get; init; } = "";
}
