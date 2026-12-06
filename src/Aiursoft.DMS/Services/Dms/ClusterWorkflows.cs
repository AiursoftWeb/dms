using System.Text.Json;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.Services.Authentication;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.DMS.Services.Dms;

public sealed class ClusterWorkflowContext(TemplateDbContext db, WorkflowRun run, WorkflowLaunch launch,
    WorkflowDefinition? definition = null, LockboxContext? lockbox = null, AgentSessions? sessions = null)
{
    public WorkflowDefinition? Definition => definition;
    public TemplateDbContext Inventory => db;
    public WorkflowRun Run => run;
    public WorkflowLaunch Launch => launch;
    public OperationRequest Parameters => launch.ReadParameters();
    public AgentSessions? Sessions => sessions;
    public LockboxContext? Lockbox => lockbox ?? (run.LockboxId == null ? null : new LockboxContext(
        run.LockboxId.Value,
        launch.RequesterId,
        null,
        string.IsNullOrWhiteSpace(launch.Parameters) ? null : Parameters.Reason,
        launch.Risk,
        DateTime.SpecifyKind(launch.DecidedAt ?? run.CreatedAt, DateTimeKind.Utc)));

    public void CallMachine(string name, Guid machine, string? input = null) => db.WorkflowRuns.Add(new WorkflowRun
    {
        RootId = run.RootId, ParentId = run.Id, LockboxId = run.LockboxId,
        RequesterId = run.RequesterId ?? launch.RequesterId,
        Origin = run.Origin, Trigger = WorkflowTrigger.Subworkflow,
        MachineId = machine, Definition = name, Input = input ?? Parameters.Input,
        Version = launch.Version, IsMachineTask = true, State = RunState.Queued
    });
}

public abstract class ClusterWorkflow
{
    public abstract Task ExecuteAsync(ClusterWorkflowContext context);
}

// The scheduler persists these inventory changes together with the workflow state and result.
public abstract class TransactionalClusterWorkflow<TInput, TResult>(ClusterWorkflowDefinition<TInput, TResult> definition) : ClusterWorkflow
{
    public sealed override async Task ExecuteAsync(ClusterWorkflowContext context)
    {
        var request = context.Parameters;
        LegacyClusterWorkflowInput.Normalize(request, definition.Name);
        context.Run.Result = JsonSerializer.Serialize(await ExecuteAsync(context, definition.ReadInput(request.Input)));
        if (context.Run.State is RunState.Queued or RunState.WaitingApproval) context.Run.State = RunState.Succeeded;
    }

    protected abstract Task<TResult> ExecuteAsync(ClusterWorkflowContext context, TInput input);
}

internal static class LegacyClusterWorkflowInput
{
    // Earlier clients and saved approvals used top-level fields as the source of truth.
    // Normalize a copy for execution and idempotency checks without rewriting frozen history.
    public static void Normalize(OperationRequest request, string workflow)
    {
        if (workflow == WorkflowNames.AddMachine && !string.IsNullOrEmpty(request.MachineName))
        {
            request.Input = JsonSerializer.Serialize(new AddMachineInput(request.MachineName));
            request.MachineName = string.Empty;
        }
        else if (workflow == WorkflowNames.Kill && request.TargetWorkflowId is { } target)
        {
            request.Input = JsonSerializer.Serialize(new CancelWorkflowInput(target));
            request.TargetWorkflowId = null;
        }
    }
}

public sealed class MachineBatchWorkflow : ClusterWorkflow
{
    public override async Task ExecuteAsync(ClusterWorkflowContext context)
    {
        if (context.Definition?.Location != WorkflowLocation.Machine || context.Definition.Version != context.Launch.Version)
            throw new InvalidOperationException("The approved machine workflow version is no longer available.");
        var targets = context.Launch.ReadTargets();
        foreach (var id in targets)
        {
            if (!await context.Inventory.Machines.AnyAsync(m => m.Id == id && !m.Disabled))
                throw new InvalidOperationException("An approved machine is no longer available.");
        }
        if (AptPlans.IsApply(context.Launch.Definition))
        {
            var definition = AptPlans.ApplyDefinition(context.Launch.Definition);
            var input = definition.ReadInput(context.Parameters.Input);
            var plans = await AptPlans.ReadAsync(context.Inventory, input.PlanId, targets);
            if (plans.Count != targets.Count)
                throw new InvalidOperationException("The approved per-machine APT plans are no longer available.");
            foreach (var id in targets)
                context.CallMachine(definition.Name, id, definition.Serialize(input with { Changes = plans[id].Changes }));
        }
        else
        {
            foreach (var id in targets) context.CallMachine(context.Launch.Definition, id);
        }
        context.Run.State = RunState.Running;
    }
}

public sealed class GetMachinesWorkflow : ClusterWorkflow<EmptyInput, List<MachineSummary>>
{
    public override Task<List<MachineSummary>> ExecuteAsync(WorkflowExecutionContext context, EmptyInput input, CancellationToken token) =>
        context.WithInventoryAsync(db => MachineInventory.ReadAsync(db, token), token);
}

public sealed class ListArtifactsWorkflow(DmsArtifactStore artifacts) : ClusterWorkflow<ArtifactListInput, List<ArtifactListItem>>
{
    public override async Task<List<ArtifactListItem>> ExecuteAsync(WorkflowExecutionContext context, ArtifactListInput input,
        CancellationToken token) => await artifacts.ListOwnedAsync(await context.GetRequesterAsync(token), input, token);
}

public sealed class AddMachineWorkflow() : TransactionalClusterWorkflow<AddMachineInput, AddMachineResult>(ClusterWorkflows.AddMachine)
{
    protected override async Task<AddMachineResult> ExecuteAsync(ClusterWorkflowContext context, AddMachineInput input)
    {
        var enrollment = context.Launch.EnrollmentId is { } id
            ? await context.Inventory.AgentEnrollments.Include(e => e.JoinKey).SingleOrDefaultAsync(e => e.Id == id)
                ?? throw new InvalidOperationException("Enrollment no longer exists.")
            : null;
        if (enrollment != null && (enrollment.JoinKey.Revoked || enrollment.JoinKey.ExpiresAt <= DateTime.UtcNow
            || await context.Inventory.Machines.AnyAsync(m => m.InstallationId == enrollment.InstallationId)))
            throw new InvalidOperationException("Enrollment is unavailable or this installation has already joined.");
        var machine = new Machine { Name = input.Name,
            KeyHash = enrollment?.AgentKeyHash ?? DmsKeyAuthenticationHandler.Hash(DmsKeyAuthenticationHandler.CreateKey(true)), InstallationId = enrollment?.InstallationId };
        context.Inventory.Machines.Add(machine);
        if (enrollment != null) enrollment.MachineId = machine.Id;
        return new AddMachineResult(machine.Id, machine.Name);
    }
}

public sealed class DisableMachineWorkflow() : TransactionalClusterWorkflow<DisableMachineInput, DisableMachineResult>(ClusterWorkflows.DisableMachine)
{
    private static readonly RunState[] ActiveMachineRunStates =
    [
        RunState.WaitingApproval,
        RunState.Queued,
        RunState.Offered,
        RunState.Accepted,
        RunState.Running,
        RunState.CancelRequested
    ];

    protected override async Task<DisableMachineResult> ExecuteAsync(ClusterWorkflowContext context, DisableMachineInput input)
    {
        var machine = await context.Inventory.Machines.SingleOrDefaultAsync(m => m.Id == input.MachineId)
            ?? throw new InvalidOperationException("Target machine no longer exists.");
        machine.Disabled = true;

        var sessionAborted = false;
        if (context.Sessions?.Get(machine.Id) is { } session)
        {
            session.Abort();
            sessionAborted = true;
        }

        var now = DateTime.UtcNow;
        var activeRuns = await context.Inventory.WorkflowRuns
            .Where(r => r.MachineId == machine.Id && ActiveMachineRunStates.Contains(r.State))
            .ToListAsync();
        var cancelledPendingTasks = 0;
        var tasksMarkedNeedsVerification = 0;
        foreach (var run in activeRuns)
        {
            if (run.State is RunState.Queued or RunState.WaitingApproval
                || (run.IsMachineTask && run.StartedAt == null && run.State is RunState.Offered or RunState.CancelRequested))
            {
                run.State = RunState.Cancelled;
                run.FinishedAt = now;
                cancelledPendingTasks++;
            }
            else
            {
                run.State = RunState.NeedsVerification;
                if (string.IsNullOrEmpty(run.Result))
                    run.Result = JsonSerializer.Serialize(new { Error = "Machine was disabled while the task was in progress." });
                tasksMarkedNeedsVerification++;
            }
        }

        return new DisableMachineResult(
            machine.Id,
            machine.Name,
            machine.Disabled,
            sessionAborted,
            cancelledPendingTasks,
            tasksMarkedNeedsVerification);
    }
}

public sealed class EnableMachineWorkflow() : TransactionalClusterWorkflow<EnableMachineInput, EnableMachineResult>(ClusterWorkflows.EnableMachine)
{
    protected override async Task<EnableMachineResult> ExecuteAsync(ClusterWorkflowContext context, EnableMachineInput input)
    {
        var machine = await context.Inventory.Machines.SingleOrDefaultAsync(m => m.Id == input.MachineId)
            ?? throw new InvalidOperationException("Target machine no longer exists.");
        machine.Disabled = false;
        return new EnableMachineResult(machine.Id, machine.Name, machine.Disabled);
    }
}

public sealed class CancelWorkflow() : TransactionalClusterWorkflow<CancelWorkflowInput, CancelWorkflowResult>(ClusterWorkflows.Cancel)
{
    protected override async Task<CancelWorkflowResult> ExecuteAsync(ClusterWorkflowContext context, CancelWorkflowInput input)
    {
        var target = await context.Inventory.WorkflowRuns.SingleAsync(r => r.Id == input.TargetWorkflowId);
        var tree = await context.Inventory.WorkflowRuns.Where(r => r.RootId == target.RootId).ToListAsync();
        var selected = new HashSet<Guid> { target.Id };
        while (true)
        {
            var count = selected.Count;
            foreach (var child in tree.Where(r => r.ParentId != null && selected.Contains(r.ParentId.Value))) selected.Add(child.Id);
            if (count == selected.Count) break;
        }
        foreach (var run in tree.Where(r => selected.Contains(r.Id) && !r.State.Terminal()))
        {
            // Start permission is persisted before sending it. An unstarted offer can be
            // cancelled here even if the Agent never recognized or journaled that offer.
            if (run.State is RunState.Queued or RunState.WaitingApproval
                || (run.IsMachineTask && run.StartedAt == null && run.State is RunState.Offered or RunState.CancelRequested))
            {
                run.State = RunState.Cancelled; run.FinishedAt = DateTime.UtcNow;

            }
            else run.State = RunState.CancelRequested;
        }
        context.Run.State = tree.Where(r => selected.Contains(r.Id)).All(r => r.State.Terminal()) ? RunState.Succeeded : RunState.Running;
        return new CancelWorkflowResult(target.Id, CancellationRequested: true, SideEffectsRolledBack: false);
    }
}
