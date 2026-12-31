using Aiursoft.DMS.Authorization;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.Models.DmsViewModels;
using EFCoreSecondLevelCacheInterceptor;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.DMS.Services.Dms;

public sealed class LockboxPages(TemplateDbContext db, AccessService access, WorkflowService workflows,
    WorkflowCatalog catalog, DmsArtifactAccess artifacts, AgentReleaseStore releases, MachineSshOverview sshOverview)
{
    public async Task<LockboxQueueViewModel> ListAsync(string actor, bool ownRequests, string? scope, string? query,
        int page, string? notice = null, string? requesterId = null, bool todayOnly = false)
    {
        const int pageSize = 50;
        var principal = await access.PrincipalAsync(actor);
        var risks = Enum.GetValues<RiskLevel>().Where(risk => DmsPermissions.CanDecide(principal, risk, ownRequest: false)).ToArray();
        var canReview = !ownRequests && risks.Length != 0;
        var selfApproval = DmsPermissions.CanApproveOwn(principal);
        scope ??= ownRequests || !string.IsNullOrWhiteSpace(requesterId) || todayOnly ? "all" : "review";
        page = Math.Clamp(page, 0, 100_000);
        var search = query?.Trim() ?? "";
        if (search.Length > 200) throw new DmsException(400, "Search is limited to 200 characters.");

        var requests = db.Lockboxes.AsNoTracking();
        if (ownRequests) requests = requests.Where(box => box.RequesterId == actor);
        if (!string.IsNullOrWhiteSpace(requesterId)) requests = requests.Where(box => box.RequesterId == requesterId);
        if (todayOnly)
        {
            var today = DateTime.UtcNow.Date;
            requests = requests.Where(box => box.CreatedAt >= today);
        }
        var now = DateTime.UtcNow;
        requests = scope switch
        {
            "all" => requests.Where(box => box.Decision != DecisionState.Expired &&
                (box.Decision != DecisionState.Pending || box.ExpiresAt >= now)),
            "review" when !ownRequests => canReview
                ? requests.Where(box => box.Decision == DecisionState.Pending && box.ExpiresAt >= now &&
                    risks.Contains(box.Risk) && (selfApproval || box.RequesterId != actor))
                : requests.Where(_ => false),
            "pending" => requests.Where(box => box.Decision == DecisionState.Pending && box.ExpiresAt >= now),
            "approved" => requests.Where(box => box.Decision == DecisionState.Approved),
            "denied" => requests.Where(box => box.Decision == DecisionState.Denied),
            "withdrawn" => requests.Where(box => box.Decision == DecisionState.Withdrawn),
            "expired" => requests.Where(box => box.ExpiresAt < now && box.ExpiresAt >= now - LockboxExpiry.Retention &&
                (box.Decision == DecisionState.Expired || box.Decision == DecisionState.Pending)),
            _ => throw new DmsException(400, "Invalid Lockbox filter.")
        };
        if (search.Length != 0)
        {
            if (LockboxId.TryParse(search, out var id)) requests = requests.Where(box => box.Id == id.Value);
            else
            {
                var term = search.ToUpperInvariant();
                var matchingPeople = db.Users.Where(user => user.DisplayName.ToUpper().Contains(term) ||
                    (user.UserName != null && user.UserName.ToUpper().Contains(term))).Select(user => user.Id);
                requests = requests.Where(box => box.Definition.ToUpper().Contains(term) || box.Reason.ToUpper().Contains(term) ||
                    matchingPeople.Contains(box.RequesterId));
            }
        }
        var current = releases.ReadAvailable();
        if (current != null && scope is "pending" or "review")
        {
            var upgrades = await requests.Where(box => box.Definition == WorkflowNames.AgentUpgrade &&
                    box.Version == MachineWorkflows.AgentUpgrade.Version)
                .NotCacheable().ToListAsync();
            var superseded = upgrades.Where(box => RequiresResubmission(box, current)).Select(box => box.Id).ToArray();
            if (superseded.Length > 0) requests = requests.Where(box => !superseded.Contains(box.Id));
        }
        var rows = await requests.OrderByDescending(box => box.CreatedAt).ThenByDescending(box => box.Id)
            .Skip(page * pageSize).Take(pageSize + 1).NotCacheable().ToListAsync();
        // Show the effective decision so a pending request past its expiry renders as Expired before the sweep persists it.
        foreach (var box in rows) box.Decision = LockboxExpiry.EffectiveDecision(box);
        var visible = rows.Take(pageSize).Select(box => (Item: box, Targets: LockboxSnapshot.ReadTargets(box),
            RequiresResubmission: RequiresResubmission(box, current))).ToList();
        var people = visible.Select(row => row.Item.RequesterId).Distinct().ToList();
        var names = await db.Users.AsNoTracking().Where(user => people.Contains(user.Id))
            .ToDictionaryAsync(user => user.Id, user => AccessService.PersonName(user.DisplayName, user.UserName));
        var machines = await MachineNamesAsync(visible.SelectMany(row => row.Targets.Take(3)).Distinct().ToArray());
        var executions = await ExecutionStatesAsync(visible.Select(row => row.Item));
        var upgradeRoots = visible.Where(row => IsAgentUpgrade(row.Item) && executions.ContainsKey(row.Item.Id))
            .Select(row => row.Item.WorkflowId!.Value).ToArray();
        var completedUpgrades = upgradeRoots.Length == 0
            ? new Dictionary<Guid, int>()
            : await db.WorkflowRuns.AsNoTracking().NotCacheable()
                .Where(run => run.ParentId.HasValue && upgradeRoots.Contains(run.ParentId.Value) && run.Definition == WorkflowNames.AgentUpgrade)
                .GroupBy(run => run.ParentId!.Value)
                .Select(group => new { Root = group.Key, Completed = group.Count(run => run.State == RunState.Succeeded) })
                .ToDictionaryAsync(count => count.Root, count => count.Completed);
        var allRequesters = ownRequests
            ? new Dictionary<string, string>()
            : await db.Users.AsNoTracking()
                .OrderBy(u => u.DisplayName)
                .ToDictionaryAsync(u => u.Id, u => AccessService.PersonName(u.DisplayName, u.UserName));

        return new LockboxQueueViewModel
        {
            PageTitle = ownRequests ? LockboxText.MyRequests : LockboxText.Name,
            Entries = visible.Select(row => new LockboxQueueEntry(row.Item,
                names.GetValueOrDefault(row.Item.RequesterId, "Unknown user"),
                row.Targets.Take(3).Select(id => machines.GetValueOrDefault(id, id.ToString())).ToList(),
                row.Targets.Length, canReview && !row.RequiresResubmission && row.Item.Decision == DecisionState.Pending &&
                    DmsPermissions.CanDecide(principal, row.Item.Risk, row.Item.RequesterId == actor) &&
                        !(row.Item.RequesterId == actor && catalog.FindPolicy(row.Item.Definition)?.RequireIndependentApproval == true),
                executions.GetValueOrDefault(row.Item.Id), row.RequiresResubmission,
                row.Item.WorkflowId is { } root && completedUpgrades.TryGetValue(root, out var completed) ? completed : null)).ToList(),
            OwnRequests = ownRequests, Scope = scope, Search = search,
            RequesterId = requesterId, TodayOnly = todayOnly, AllRequesters = allRequesters,
            Page = page, HasNextPage = rows.Count > pageSize, Notice = notice
        };
    }

    public async Task<LockboxViewModel> DetailAsync(string actor, LockboxId id, bool ownRequestView, string? notice,
        CancellationToken token)
    {
        var item = ownRequestView
            ? await workflows.GetOwnedLockboxAsync(actor, id.Value)
            : await workflows.GetLockboxAsync(actor, id.Value);
        // Show the effective decision so a pending request past its expiry renders as Expired before the sweep persists it.
        item.Decision = LockboxExpiry.EffectiveDecision(item);
        var principal = await access.PrincipalAsync(actor);
        var canViewOperations = principal.HasClaim(AppPermissions.Type, AppPermissionNames.CanReadDmsOperations);
        var ownRequest = item.RequesterId == actor;
        var snapshot = LockboxSnapshot.Read(item);
        var upgrade = IsAgentUpgrade(item)
            ? new AgentUpgradeReview(WorkflowService.ReadRequestedAgentUpgrade(item).Releases,
                item.Decision == DecisionState.Pending ? releases.ReadAvailable() : null)
            : null;
        var aptPlans = AptPlans.IsApply(item.Definition)
            ? await AptPlans.ReadAsync(db,
                AptPlans.ApplyDefinition(item.Definition).ReadInput(snapshot.Input.GetRawText()).PlanId, snapshot.Targets)
            : null;
        var needsResubmission = upgrade?.RequiresResubmission == true;
        var aptPlanUnavailable = aptPlans != null && aptPlans.Count != snapshot.Targets.Count;
        var policy = catalog.FindPolicy(item.Definition);
        var canDecide = canViewOperations && item.Decision == DecisionState.Pending && !needsResubmission && !aptPlanUnavailable &&
            DmsPermissions.CanDecide(principal, item.Risk, ownRequest) &&
            !(ownRequest && policy?.RequireIndependentApproval == true);
        var names = await MachineNamesAsync(snapshot.Targets);
        SshLeaseReadiness? sshReadiness = null;
        string? sshBaselineFailure = null;
        if (item.Definition == OperationsWorkflows.SshOpen.Name && snapshot.Targets.Count == 1)
        {
            var machineId = snapshot.Targets[0];
            if (item.Decision == DecisionState.Pending)
                sshReadiness = await sshOverview.ReadReadinessAsync(machineId, token);
            else if (item.Decision == DecisionState.Approved && item.WorkflowId is { } rootId)
            {
                var failures = await db.WorkflowRuns.AsNoTracking().NotCacheable()
                    .Where(run => run.ParentId == rootId && run.MachineId == machineId &&
                        run.Definition == OperationsWorkflows.SshOpen.Name && run.State == RunState.Failed)
                    .ToListAsync(token);
                if (failures.Any(OperationViewModel.IsSshBaselineFailure))
                    sshBaselineFailure = names.GetValueOrDefault(machineId, machineId.ToString());
            }
        }

        return new LockboxViewModel
        {
            PageTitle = LockboxText.Name,
            Item = item,
            Status = await workflows.DescribeLockboxAsync(item),
            Snapshot = snapshot,
            MachineNames = names,
            PendingSshLeaseReadiness = sshReadiness, SshBaselineFailureMachine = sshBaselineFailure,
            Notice = needsResubmission && notice == AgentReleaseStore.ChangedMessage ? null : notice,
            InputArtifacts = canViewOperations ? artifacts.Inputs(item) : [],
            ShowArtifactPreview = policy?.ShowLockboxArtifactPreview == true,
            CanWithdraw = item.Decision == DecisionState.Pending && ownRequest,
            CanDecide = canDecide,
            AgentUpgrade = upgrade,
            AptPlans = aptPlans,
            CanResubmit = needsResubmission && ownRequest && DmsPermissions.ForRisk(principal, MachineWorkflows.AgentUpgrade.Risk).CanRequest,
            OwnRequestView = ownRequestView,
            CanViewOperations = canViewOperations,
            ExecutionState = (await ExecutionStatesAsync([item])).GetValueOrDefault(item.Id)
        };
    }

    private static bool IsAgentUpgrade(LockboxRequest item) =>
        item.Definition == WorkflowNames.AgentUpgrade && item.Version == MachineWorkflows.AgentUpgrade.Version;

    private static bool RequiresResubmission(LockboxRequest box, IReadOnlyList<AgentRelease>? current) =>
        WorkflowService.RequiresAgentUpgradeResubmission(box, current);

    private Task<Dictionary<Guid, string>> MachineNamesAsync(IReadOnlyList<Guid> ids) => db.Machines.AsNoTracking()
        .Where(machine => ids.Contains(machine.Id)).ToDictionaryAsync(machine => machine.Id, machine => machine.Name);

    private async Task<Dictionary<Guid, RunState?>> ExecutionStatesAsync(IEnumerable<LockboxRequest> requests)
    {
        var approved = requests.Where(box => box.Decision == DecisionState.Approved && box.WorkflowId.HasValue)
            .ToDictionary(box => box.Id, box => box.WorkflowId!.Value);
        if (approved.Count == 0) return [];
        var ids = approved.Values.ToArray();
        var states = await db.WorkflowRuns.AsNoTracking().NotCacheable()
            .Where(run => ids.Contains(run.Id) && run.LockboxId != null && run.ParentId == null)
            .Select(run => new { run.Id, run.LockboxId, run.State }).ToListAsync();
        return states.Where(run => approved.GetValueOrDefault(run.LockboxId!.Value) == run.Id)
            .ToDictionary(run => run.LockboxId!.Value, run => (RunState?)run.State);
    }
}
