using System.Text.Json;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.DMS.Services.Dms;

public sealed class WorkflowScheduler(IServiceScopeFactory scopes, ControllerGate gate, AgentSessions sessions, ClusterWorkflowRuntime runtime, ClusterWorkflowRegistry workflows, WorkflowCatalog catalog, ILogger<WorkflowScheduler> logger) : BackgroundService
{
    internal static readonly TimeSpan ReofferCooldown = TimeSpan.FromSeconds(15);

    internal sealed record PendingDelivery(Guid WorkflowId, AgentSession Session, AgentMessage Message, bool IsCancel);

    private static readonly RunState[] ActiveStates =
    [
        RunState.WaitingApproval,
        RunState.Queued,
        RunState.Offered,
        RunState.Accepted,
        RunState.Running,
        RunState.CancelRequested,
        RunState.NeedsVerification
    ];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        var recovered = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await runtime.ObserveAsync();
                var deliveries = await gate.RunAsync(async () =>
                {
                    using var scope = scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                    if (!recovered)
                    {
                        await runtime.RecoverAsync(db, stoppingToken);
                        recovered = true;
                    }
                    return await TickCoreAsync(db, stoppingToken);
                });
                if (deliveries.Count > 0)
                    await DeliverAsync(deliveries, stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested) { logger.LogError(exception, "Workflow scheduling failed; persisted work will be revisited."); }
            await Task.Delay(1000, stoppingToken);
        }
    }

    public async Task TickAsync(TemplateDbContext db, CancellationToken token)
    {
        var deliveries = await TickCoreAsync(db, token);
        if (deliveries.Count > 0)
            await DeliverAsync(deliveries, token);
    }

    internal async Task<List<PendingDelivery>> TickCoreAsync(TemplateDbContext db, CancellationToken token)
    {
        var deliveries = new List<PendingDelivery>();
        var queued = await db.WorkflowRuns.Where(r => r.MachineId == null && r.State == RunState.Queued).ToListAsync(token);
        if (queued.Count > 0)
        {
            var queuedRootIds = queued.Select(r => r.RootId).Distinct().ToArray();
            var queuedLaunches = await db.WorkflowLaunches.Where(l => queuedRootIds.Contains(l.RootId)).ToDictionaryAsync(l => l.RootId, token);
            var queuedRequesterIds = queuedLaunches.Values.Select(l => l.RequesterId).Where(id => !string.IsNullOrEmpty(id)).Distinct().ToArray();
            var queuedRequesters = queuedRequesterIds.Length == 0
                ? new Dictionary<string, string>()
                : await db.Users.AsNoTracking().Where(u => queuedRequesterIds.Contains(u.Id))
                    .Select(u => new { u.Id, u.DisplayName, u.UserName })
                    .ToDictionaryAsync(u => u.Id, u => AccessService.PersonName(u.DisplayName, u.UserName), token);

            foreach (var run in queued)
            {
                if (!queuedLaunches.TryGetValue(run.RootId, out var launch))
                {
                    Fail(run, "Workflow launch snapshot is missing.");
                    continue;
                }
                if (workflows.HasContinuation(run.Definition))
                {
                    run.State = RunState.Running; run.StartedAt = DateTime.UtcNow;
                    await db.SaveChangesAsync(token);
                    runtime.Start(run.Id);
                    continue;
                }
                run.StartedAt = DateTime.UtcNow;
                try
                {
                    var workflow = run.Definition == WorkflowNames.Batch ? new MachineBatchWorkflow()
                        : workflows.CreateTransactional(run.Definition, launch.Version)
                            ?? throw new InvalidOperationException("The approved cluster workflow version is no longer available.");
                    var lockbox = BuildLockboxContext(run, launch, queuedRequesters);
                    await workflow.ExecuteAsync(new ClusterWorkflowContext(db, run, launch, catalog.Find(launch.Definition), lockbox, sessions));
                }
                catch (Exception exception) when (exception is InvalidOperationException or JsonException or InvalidDataException or ArgumentException)
                { Fail(run, exception.Message); }
                if (run.State.Terminal()) run.FinishedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(token);
            }
        }

        var upgradeCutoff = DateTime.UtcNow.AddMinutes(-20);
        foreach (var upgrade in await db.WorkflowRuns.Where(r => (r.Definition == WorkflowNames.AgentUpgrade || r.Definition == OperationsWorkflows.SystemReboot.Name)
            && (r.State == RunState.Running || r.State == RunState.CancelRequested) && r.StartedAt < upgradeCutoff).ToListAsync(token))
        {
            upgrade.State = RunState.NeedsVerification;
            upgrade.Result = JsonSerializer.Serialize(new { Error = "Agent lifecycle confirmation timed out. Do not repeat automatically." });
        }

        var pending = await db.WorkflowRuns
            .Where(r => (r.State == RunState.Queued || r.State == RunState.Offered || r.State == RunState.CancelRequested) &&
                ((r.IsMachineTask && r.State != RunState.CancelRequested) || (r.MachineId != null && r.State == RunState.CancelRequested)))
            .ToListAsync(token);
        if (pending.Count > 0)
        {
            var now = DateTime.UtcNow;
            var readyTasks = new List<(WorkflowRun Task, AgentSession Session)>(pending.Count);
            foreach (var task in pending)
            {
                if (task.MachineId is not { } machineId) continue;
                var session = sessions.Get(machineId);
                if (session?.Ready != true) continue;
                readyTasks.Add((task, session));
            }

            if (readyTasks.Count > 0)
            {
                var machineIds = readyTasks.Select(item => item.Task.MachineId!.Value).Distinct().ToArray();
                var machines = await db.Machines.AsNoTracking().Where(m => machineIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, token);

                var dispatchCandidates = new List<(WorkflowRun Task, AgentSession Session, Machine Machine, bool Cancel)>(readyTasks.Count);
                foreach (var (task, session) in readyTasks)
                {
                    if (!machines.TryGetValue(task.MachineId!.Value, out var machine)) continue;
                    if (machine.Disabled || session.KeyHash != machine.KeyHash) { session.Abort(); continue; }
                    var cancel = task.State == RunState.CancelRequested;
                    if (!cancel && task.Origin == WorkflowOrigin.Automatic) continue; // Agent-local schedules are never offered by the Controller.
                    if (cancel
                        ? !session.ShouldSendCancel(task.Id, now, ReofferCooldown)
                        : !session.ShouldSendOffer(task.Id, now, ReofferCooldown))
                        continue;
                    dispatchCandidates.Add((task, session, machine, cancel));
                }

                if (dispatchCandidates.Count > 0)
                {
                    var launchRootIds = dispatchCandidates
                        .Where(item => !item.Cancel)
                        .Select(item => item.Task.RootId)
                        .Distinct()
                        .ToArray();
                    var launches = launchRootIds.Length == 0
                        ? new Dictionary<Guid, WorkflowLaunch>()
                        : await db.WorkflowLaunches.AsNoTracking().Where(l => launchRootIds.Contains(l.RootId))
                            .ToDictionaryAsync(l => l.RootId, token);
                    var requesterIds = launches.Values
                        .Select(l => l.RequesterId)
                        .Where(id => !string.IsNullOrEmpty(id))
                        .Distinct()
                        .ToArray();
                    var requesters = requesterIds.Length == 0
                        ? new Dictionary<string, string>()
                        : await db.Users.AsNoTracking().Where(u => requesterIds.Contains(u.Id))
                            .Select(u => new { u.Id, u.DisplayName, u.UserName })
                            .ToDictionaryAsync(u => u.Id, u => AccessService.PersonName(u.DisplayName, u.UserName), token);
                    var targetCache = new Dictionary<Guid, HashSet<Guid>>(launches.Count);

                    foreach (var (task, session, machine, cancel) in dispatchCandidates)
                    {
                        WorkflowLaunch? launch = null;
                        if (!cancel)
                        {
                            if (!launches.TryGetValue(task.RootId, out launch))
                            {
                                Fail(task, "Machine is outside the workflow launch snapshot.");
                                continue;
                            }
                            if (!targetCache.TryGetValue(launch.RootId, out var targets))
                            {
                                targets = launch.ReadTargets().ToHashSet();
                                targetCache[launch.RootId] = targets;
                            }
                            if (!targets.Contains(machine.Id))
                            {
                                Fail(task, "Machine is outside the workflow launch snapshot.");
                                continue;
                            }
                            if (task.State != RunState.Offered)
                                task.State = RunState.Offered;
                        }

                        var owner = task;
                        while (cancel && !owner.IsMachineTask && owner.ParentId != null)
                            owner = await db.WorkflowRuns.SingleAsync(r => r.Id == owner.ParentId, token);
                        var lockboxContext = cancel ? null : BuildLockboxContext(task, launch, requesters);
                        deliveries.Add(new PendingDelivery(
                            task.Id,
                            session,
                            new AgentMessage
                            {
                                Kind = cancel ? "cancel" : "offer",
                                TaskId = owner.Id,
                                TargetWorkflowId = cancel ? task.Id : null,
                                Definition = task.Definition,
                                Input = task.Input,
                                Version = task.Version,
                                Lockbox = lockboxContext
                            },
                            cancel));
                    }
                }
            }
        }

        var active = await db.WorkflowRuns
            .Where(r => !r.IsMachineTask && r.MachineId == null && ActiveStates.Contains(r.State))
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync(token);
        var childrenByParent = new Dictionary<Guid, List<WorkflowRun>>();
        foreach (var batch in active.Select(r => r.Id).Chunk(500))
        {
            var batchChildren = await db.WorkflowRuns
                .Where(r => r.ParentId.HasValue && batch.Contains(r.ParentId.Value))
                .ToListAsync(token);
            foreach (var child in batchChildren)
            {
                var parentId = child.ParentId!.Value;
                if (!childrenByParent.TryGetValue(parentId, out var list))
                {
                    list = [];
                    childrenByParent[parentId] = list;
                }
                list.Add(child);
            }
        }
        foreach (var run in active)
        {
            if (workflows.HasContinuation(run.Definition))
            {
                if (run.State == RunState.CancelRequested)
                {
                    runtime.Cancel(run.Id);
                    var hasCancellingChildren = childrenByParent.TryGetValue(run.Id, out var cancellingChildren);
                    if (!runtime.IsRunning(run.Id) && (!hasCancellingChildren || cancellingChildren!.All(c => c.State.Terminal())))
                    {
                        run.State = RunState.Cancelled;
                        run.FinishedAt ??= DateTime.UtcNow;
                    }
                }
                if (run.State == RunState.Running && !runtime.IsRunning(run.Id)) run.State = RunState.NeedsVerification;
                continue;
            }
            if (run.Definition == WorkflowNames.Kill && run.State == RunState.Running)
            {
                var launch = await db.WorkflowLaunches.FindAsync([run.RootId], token);
                if (launch == null)
                {
                    Fail(run, "Workflow launch snapshot is missing.");
                    continue;
                }
                var request = launch.ReadParameters();
                LegacyClusterWorkflowInput.Normalize(request, WorkflowNames.Kill);
                var targetId = ClusterWorkflows.Cancel.ReadInput(request.Input).TargetWorkflowId;
                var target = await db.WorkflowRuns.SingleAsync(r => r.Id == targetId, token);
                if (target.State.Terminal())
                {
                    run.State = RunState.Succeeded;
                    run.FinishedAt ??= DateTime.UtcNow;
                }
            }
            if (!childrenByParent.TryGetValue(run.Id, out var children) || children.Count == 0) continue;
            var nextState = Aggregate(children);
            var stateChanged = nextState != run.State;
            run.State = nextState;
            if (run.Definition == WorkflowNames.Batch && (run.State is RunState.Succeeded or RunState.NeedsVerification) &&
                children is [var child] && child.Definition == OperationsWorkflows.SshDisable.Name)
                run.Result = child.Result;
            run.StartedAt ??= DateTime.UtcNow;
            if (run.State.Terminal() && (stateChanged || run.FinishedAt == null))
                run.FinishedAt = DateTime.UtcNow;
        }
        // Persist all state transitions (including Offered) in one batch before sending any WebSocket frames.
        if (db.ChangeTracker.HasChanges())
            await db.SaveChangesAsync(token);

        var dispatchedAt = DateTime.UtcNow;
        foreach (var delivery in deliveries)
        {
            if (delivery.IsCancel) delivery.Session.MarkCancelSent(delivery.WorkflowId, dispatchedAt);
            else delivery.Session.MarkOfferSent(delivery.WorkflowId, dispatchedAt);
        }
        return deliveries;
    }

    internal async Task DeliverAsync(IReadOnlyList<PendingDelivery> deliveries, CancellationToken token)
    {
        var groups = deliveries.GroupBy(item => item.Session).ToArray();
        if (groups.Length == 1)
        {
            await DeliverToSessionAsync(groups[0].Key, groups[0], token);
            return;
        }
        await Task.WhenAll(groups.Select(group => DeliverToSessionAsync(group.Key, group, token)));
    }

    private async Task DeliverToSessionAsync(AgentSession session, IEnumerable<PendingDelivery> items, CancellationToken token)
    {
        foreach (var delivery in items)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await session.SendAsync(delivery.Message, timeout.Token);
            }
            catch (Exception exception) when (!token.IsCancellationRequested)
            {
                session.Abort();
                logger.LogWarning(exception, "Agent delivery interrupted for workflow {WorkflowId}.", delivery.WorkflowId);
                return;
            }
        }
    }

    private static LockboxContext? BuildLockboxContext(
        WorkflowRun run, WorkflowLaunch? launch, IReadOnlyDictionary<string, string> requesters)
    {
        if (run.LockboxId == null || launch == null) return null;
        var requesterName = string.IsNullOrEmpty(launch.RequesterId)
            ? null
            : requesters.GetValueOrDefault(launch.RequesterId);
        var reason = string.IsNullOrWhiteSpace(launch.Parameters) ? null : launch.ReadParameters().Reason;
        return new LockboxContext(
            run.LockboxId.Value,
            launch.RequesterId,
            requesterName,
            reason,
            launch.Risk,
            DateTime.SpecifyKind(launch.DecidedAt ?? run.CreatedAt, DateTimeKind.Utc));
    }

    internal static async Task<LockboxContext?> ResolveLockboxContextAsync(
        TemplateDbContext db, WorkflowRun run, WorkflowLaunch? launch, CancellationToken token)
    {
        if (run.LockboxId == null) return null;
        launch ??= await db.WorkflowLaunches.FindAsync([run.RootId], token);
        if (launch == null) return null;
        var requester = string.IsNullOrEmpty(launch.RequesterId) ? null : await db.Users.FindAsync([launch.RequesterId], token);
        var requesterName = requester == null ? null : AccessService.PersonName(requester.DisplayName, requester.UserName);
        var reason = string.IsNullOrWhiteSpace(launch.Parameters) ? null : launch.ReadParameters().Reason;
        return new LockboxContext(
            run.LockboxId.Value,
            launch.RequesterId,
            requesterName,
            reason,
            launch.Risk,
            DateTime.SpecifyKind(launch.DecidedAt ?? run.CreatedAt, DateTimeKind.Utc));
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await runtime.StopAsync(cancellationToken);
    }

    private static void Fail(WorkflowRun run, string reason)
    {
        run.State = RunState.Failed;
        run.Result = JsonSerializer.Serialize(new { Error = reason });
        run.FinishedAt = DateTime.UtcNow;
    }

    private static RunState Aggregate(List<WorkflowRun> children)
    {
        if (children.Any(c => c.State == RunState.CancelRequested)) return RunState.CancelRequested;
        if (children.Any(c => c.State == RunState.NeedsVerification)) return RunState.NeedsVerification;
        if (children.Any(c => !c.State.Terminal())) return RunState.Running;
        if (children.Any(c => c.State == RunState.Failed)) return RunState.Failed;
        if (children.Any(c => c.State == RunState.Cancelled)) return RunState.Cancelled;
        if (children.Any(c => c.State == RunState.Warning)) return RunState.Warning;
        return RunState.Succeeded;
    }
}
