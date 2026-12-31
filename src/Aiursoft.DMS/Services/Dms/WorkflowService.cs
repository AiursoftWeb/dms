using System.Diagnostics;
using System.Linq.Expressions;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiursoft.DMS.Authorization;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using EFCoreSecondLevelCacheInterceptor;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;

namespace Aiursoft.DMS.Services.Dms;

public sealed class WorkflowService(TemplateDbContext db, AccessService access, ControllerGate gate, WorkflowCatalog catalog, AgentReleaseStore releases, DmsArtifactStore artifacts, PersonalSshKeys sshKeys, IDataProtectionProvider protection, BoxSecretTransfers boxSecrets, DatabaseSecretTransfers databaseSecrets, LockboxReviewSignal reviewSignal)
{
    public async Task<WorkflowCatalogResult> ListDefinitionsAsync(string user)
    {
        var principal = await access.RequireViewAsync(user);
        var definitions = new List<WorkflowDefinitionSummary>();
        foreach (var definition in catalog.PublicDefinitions())
        {
            var risk = definition.Risk;
            var grant = DmsPermissions.ForRisk(principal, risk);
            definitions.Add(new WorkflowDefinitionSummary(definition.Name, definition.Version, definition.Location,
                risk, definition.RequiresTargets, grant.CanRequest,
                CanAutoApprove(definition, grant.AutoApprove), grant.CanApprove));
        }
        var selfApproval = DmsPermissions.CanApproveOwn(principal);
        await access.AuditReadAsync(user, "workflow.definitions");
        return new WorkflowCatalogResult(selfApproval, definitions);
    }

    public Task<LockboxRequest> SubmitAsync(string user, OperationRequest request) => gate.RunAsync(() => SubmitCoreAsync(user, request));

    public Task<LockboxRequest> SubmitBoxSecretAsync(string user, BoxSecretSubmission submission)
    {
        if (submission.MachineId == Guid.Empty || submission.Key == null)
            throw new DmsException(400, "Select one machine and one Box secret.");
        try
        {
            submission.Key.Validate();
            new BoxSecretValue(submission.Value).Validate();
        }
        catch (ArgumentException exception) { throw new DmsException(400, exception.Message); }
        return gate.RunAsync(() => SubmitCoreAsync(user, MachineWorkflows.BoxSetSecret.Request(
            submission.Key, submission.Reason, [submission.MachineId]), boxSecret: submission.Value));
    }

    public Task<LockboxRequest> SubmitDatabaseUpsertAsync(string user, DatabaseUpsertSubmission submission)
    {
        if (submission.MachineId == Guid.Empty || string.IsNullOrWhiteSpace(submission.UpsertInputJson))
            throw new DmsException(400, "Select one machine and provide a valid database upsert specification.");
        DatabaseUpsertInput upsert;
        Dictionary<string, string> canonicalSecrets;
        try
        {
            upsert = OperationsWorkflows.DatabaseUpsert.ReadInput(submission.UpsertInputJson);
            upsert.Validate();
            if (upsert.SecretColumns is not { Length: > 0 })
                throw new ArgumentException("Declare at least one --secret-column when using the secret upsert endpoint.");
            canonicalSecrets = new DatabaseUpsertSecretsPayload(submission.Secrets).CanonicalizeAndValidate(upsert.SecretColumns);
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException or InvalidDataException)
        { throw new DmsException(400, exception.Message); }
        return gate.RunAsync(() => SubmitCoreAsync(user, OperationsWorkflows.DatabaseUpsert.Request(
            upsert, submission.Reason, [submission.MachineId]), databaseSecretsPayload: canonicalSecrets));
    }

    private static bool CanAutoApprove(WorkflowDefinition definition, bool autoApprove) =>
        autoApprove && definition.Policy.AllowAutoApprove;

    internal static AgentUpgradeInput ReadRequestedAgentUpgrade(LockboxRequest item) =>
        MachineWorkflows.AgentUpgrade.ReadInput(JsonSerializer.Deserialize<OperationRequest>(item.Parameters)!.Input);

    internal Task<LockboxRequest> ResubmitAgentUpgradeAsync(string user, Guid id, Guid requestId, string releaseIdentity) =>
        gate.RunAsync(async () =>
        {
            var original = await db.Lockboxes.AsNoTracking().NotCacheable()
                .SingleOrDefaultAsync(box => box.Id == id && box.RequesterId == user)
                ?? throw new DmsException(404, "Lockbox not found.");
            if (original.Decision != DecisionState.Pending || original.Definition != WorkflowNames.AgentUpgrade ||
                original.Version != MachineWorkflows.AgentUpgrade.Version)
                throw new DmsException(409, "This Agent upgrade cannot be resubmitted.");

            var current = releases.Read();
            if (!string.Equals(AgentReleaseStore.Identity(current), releaseIdentity, StringComparison.Ordinal))
                throw new DmsException(409, AgentReleaseStore.PreviewChangedMessage);
            if (AgentReleaseStore.Matches(ReadRequestedAgentUpgrade(original).Releases, current))
                throw new DmsException(409, AgentReleaseStore.OriginalAvailableMessage);
            var targets = JsonSerializer.Deserialize<List<Guid>>(original.TargetMachines);
            if (targets is not { Count: > 0 })
                throw new DmsException(409, "The original Agent upgrade has no target machines.");

            return await SubmitCoreAsync(user, MachineWorkflows.AgentUpgrade.Request(
                new AgentUpgradeInput(current), original.Reason, targets, requestId: requestId));
        });

    // Enrollment uses the same approval path while holding ControllerGate and a database transaction.
    internal async Task<LockboxRequest> SubmitCoreAsync(string user, OperationRequest request, Guid? enrollmentId = null, string? boxSecret = null, Dictionary<string, string>? databaseSecretsPayload = null)
    {
        if (request.Reason == null || request.MachineName == null || request.MachineIds == null || request.Workflow == null || request.Input == null)
            throw new DmsException(400, "Request fields cannot be null.");
        if (request.Input.Length > 24000) throw new DmsException(400, "Workflow input exceeds the size limit.");
        if (request.Workflow == ClickHouseWorkflows.SqlSubmission ||
            request.Workflow == ClickHouseWorkflows.Query.Name || request.Workflow == ClickHouseWorkflows.Execute.Name)
            await SelectClickHouseWorkflowAsync(user, request);
        var definition = catalog.Find(request.Workflow);
        try
        {
            LegacyClusterWorkflowInput.Normalize(request, request.Workflow);
            request.Input = definition?.Normalize(request.Input) ?? request.Input;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidDataException)
        { throw new DmsException(400, "Invalid workflow input: " + exception.Message); }
        if (request.Input.Length > 24000) throw new DmsException(400, "Workflow input exceeds the size limit.");
        if (request.Workflow == MachineWorkflows.BoxSetSecret.Name && boxSecret == null)
            throw new DmsException(400, "Use the dedicated Box secret submission endpoint.");
        if (request.Workflow == OperationsWorkflows.DatabaseUpsert.Name)
        {
            var upsert = OperationsWorkflows.DatabaseUpsert.ReadInput(request.Input);
            if (upsert.SecretColumns is { Length: > 0 } && databaseSecretsPayload == null)
                throw new DmsException(400, "Use the dedicated database secret upsert endpoint when SecretColumns are declared.");
        }
        FrpsDeployInput? frpsInput = null;
        if (request.Workflow == MachineWorkflows.FrpsDeploy.Name)
        {
            frpsInput = MachineWorkflows.FrpsDeploy.ReadInput(request.Input);
            if (frpsInput.ProtectedToken != null)
                throw new DmsException(400, "Submit the FRPS token through the workflow token option.");
            frpsInput = frpsInput with { FrpsToken = string.IsNullOrEmpty(frpsInput.FrpsToken) ? null : frpsInput.FrpsToken };
            request.Input = MachineWorkflows.FrpsDeploy.Serialize(frpsInput);
        }
        var prior = await db.Lockboxes.SingleOrDefaultAsync(l => l.RequesterId == user && l.ClientRequestId == request.RequestId);
        if (prior != null)
        {
            if (LockboxExpiry.EffectiveDecision(prior) == DecisionState.Expired)
                throw new DmsException(409, "This request expired before approval. Submit it again with a new request ID.");
            if (enrollmentId.HasValue) throw new DmsException(409, "Enrollment ID already belongs to another request.");
            var principal = await access.PrincipalAsync(user);
            if (prior.Risk == RiskLevel.Open && !DmsPermissions.ForRisk(principal, RiskLevel.Open).CanRequest)
                throw new DmsException(403, "Run open workflows permission is required.");
            // Returning the caller's own submission receipt does not require global log-reading permission.
            // A retry keeps the original inferred scope, even if inventory changes.
            var frozen = JsonSerializer.Deserialize<OperationRequest>(prior.Parameters)!;
            LegacyClusterWorkflowInput.Normalize(frozen, prior.Definition);
            if (!request.AllMachines && request.MachineIds.Count == 0) request.MachineIds = frozen.MachineIds.ToList();
            if (request.Workflow == OperationsWorkflows.SshOpen.Name && frozen.Workflow == request.Workflow)
            {
                var open = OperationsWorkflows.SshOpen.ReadInput(request.Input);
                var approved = OperationsWorkflows.SshOpen.ReadInput(frozen.Input);
                if (open.Keys != null || open.KeyId != approved.KeyId)
                    throw new DmsException(409, "Request ID already belongs to different parameters.");
                request.Input = OperationsWorkflows.SshOpen.Serialize(open with
                {
                    Fingerprint = open.Fingerprint ?? approved.Fingerprint, Keys = approved.Keys
                });
                frozen.Input = OperationsWorkflows.SshOpen.Serialize(approved);
            }
            if (frpsInput != null && frozen.Workflow == request.Workflow)
            {
                var approved = MachineWorkflows.FrpsDeploy.ReadInput(frozen.Input);
                var approvedToken = approved.ProtectedToken == null ? null :
                    protection.CreateProtector(FrpsDeployInput.ProtectionPurpose).Unprotect(approved.ProtectedToken);
                if (approvedToken != frpsInput.FrpsToken)
                    throw new DmsException(409, "Request ID already belongs to different parameters.");
                request.Input = frozen.Input;
            }
            if (!JsonNode.DeepEquals(JsonSerializer.SerializeToNode(frozen), JsonSerializer.SerializeToNode(request))) throw new DmsException(409, "Request ID already belongs to different parameters.");
            return prior;
        }
        if (definition is not { PublicEntry: true })
            throw new DmsException(400, "This workflow is not available as an external operation.");
        var risk = definition.Risk;
        if (request.RequestId == Guid.Empty || request.Reason.Length > 2000 ||
            (risk != RiskLevel.Open && request.Reason.Length == 0))
            throw new DmsException(400, risk == RiskLevel.Open
                ? "A request ID is required. The optional reason must be at most 2000 characters."
                : "A request ID and a reason of at most 2000 characters are required.");
        var grant = DmsPermissions.ForRisk(await access.PrincipalAsync(user), risk);
        if (!grant.CanRequest) throw new DmsException(403, risk == RiskLevel.Open
            ? "Run open workflows permission is required." : "You cannot request this risk level.");
        AptApplyInput? apt = null;
        IReadOnlyList<Guid>? previewTargets = null;
        if (AptPlans.IsApply(request.Workflow))
        {
            apt = AptPlans.ApplyDefinition(request.Workflow).ReadInput(request.Input);
            if (apt.Changes != null) throw new DmsException(400, "APT package plans must come from a completed preview.");
            previewTargets = await AptPlans.SelectPreviewTargetsAsync(db, user, request.Workflow, apt);
            if (!request.AllMachines && request.MachineIds.Count == 0)
                request.MachineIds = previewTargets.ToList();
        }
        var targets = new List<Guid>();
        if (definition.RequiresTargets)
        {
            if (definition.SingleMachineOnly && (request.AllMachines || request.MachineIds.Count > 1))
                throw new DmsException(400, "This workflow requires a single machine.");
            if (request.AllMachines && request.MachineIds.Count != 0) throw new DmsException(400, "Choose explicit machines or all machines, not both.");
            if (!request.AllMachines && request.MachineIds.Count == 0)
            {
                var candidates = await db.Machines.Where(m => !m.Disabled).Select(m => m.Id).Take(2).ToListAsync();
                if (candidates.Count != 1) throw new DmsException(400, definition.SingleMachineOnly
                    ? "Specify --machine-id to choose one active machine."
                    : "Specify --machine-id or --all-machines: exactly one active machine is required to omit the target.");
                request.MachineIds = candidates;
            }
            targets = request.AllMachines
                ? await db.Machines.Where(m => !m.Disabled).Select(m => m.Id).ToListAsync()
                : request.MachineIds.Distinct().ToList();
            if (targets.Count is < 1 or > 1000 || await db.Machines.CountAsync(m => targets.Contains(m.Id) && !m.Disabled) != targets.Count)
                throw new DmsException(400, "Select between 1 and 1000 active machines.");
        }
        else if (request.AllMachines || request.MachineIds.Count != 0)
            throw new DmsException(400, "This workflow does not accept machine targets.");
        if (apt != null) await AptPlans.RequireCompletedTargetsAsync(db, apt.PlanId, previewTargets!, targets);
        if (request.Workflow == WorkflowNames.Kill)
        {
            var target = ClusterWorkflows.Cancel.ReadInput(request.Input).TargetWorkflowId;
            if (!await db.WorkflowRuns.AnyAsync(r => r.Id == target)) throw new DmsException(404, "Target workflow not found.");
        }
        if (request.Workflow == WorkflowNames.DisableMachine)
        {
            var machineId = ClusterWorkflows.DisableMachine.ReadInput(request.Input).MachineId;
            var machine = await db.Machines.AsNoTracking().SingleOrDefaultAsync(m => m.Id == machineId)
                ?? throw new DmsException(404, "Target machine not found.");
            if (machine.Disabled)
                throw new DmsException(409, "Target machine is already disabled.");
        }
        if (request.Workflow == WorkflowNames.EnableMachine)
        {
            var machineId = ClusterWorkflows.EnableMachine.ReadInput(request.Input).MachineId;
            var machine = await db.Machines.AsNoTracking().SingleOrDefaultAsync(m => m.Id == machineId)
                ?? throw new DmsException(404, "Target machine not found.");
            if (!machine.Disabled)
                throw new DmsException(409, "Target machine is already enabled.");
        }
        if (request.Workflow == WorkflowNames.AgentUpgrade) releases.RequireCurrent(MachineWorkflows.AgentUpgrade.ReadInput(request.Input));
        if (request.Workflow == OperationsWorkflows.SshOpen.Name)
        {
            var input = OperationsWorkflows.SshOpen.ReadInput(request.Input);
            if (input.Keys != null)
                throw new DmsException(400, "The Controller selects the approved SSH keys for this request.");
            if (input.KeyId == Guid.Empty)
            {
                var keys = await sshKeys.ListAsync(user);
                if (keys.Count == 0)
                    throw new DmsException(409, "Verify at least one personal SSH key before requesting a lease.");
                input = input with { Keys = keys.Select(key => new SshApprovedKey(key.Id, key.Fingerprint)).ToArray() };
            }
            else
            {
                var key = await sshKeys.RequireVerifiedAsync(user, input.KeyId, input.Fingerprint, CancellationToken.None);
                input = input with { Fingerprint = key.Fingerprint };
            }
            request.Input = OperationsWorkflows.SshOpen.Serialize(input);
        }
        if (frpsInput?.FrpsToken is { } frpsToken)
        {
            request.Input = MachineWorkflows.FrpsDeploy.Serialize(new FrpsDeployInput(ProtectedToken:
                protection.CreateProtector(FrpsDeployInput.ProtectionPurpose).Protect(frpsToken)));
        }
        await RequireArtifactsAsync(definition, request.Input, user);
        var lockbox = new LockboxRequest
        {
            ClientRequestId = request.RequestId, RequesterId = user,
            Definition = request.Workflow, Risk = risk, Version = definition.Version, Parameters = JsonSerializer.Serialize(request),
            TargetMachines = JsonSerializer.Serialize(targets.Order()), Reason = request.Reason,
            ExpiresAt = DateTime.UtcNow.Add(LockboxExpiry.RequestLifetime)
        };
        if (boxSecret != null && !boxSecrets.Stage(user, request.RequestId, reveal: false, boxSecret))
            throw new DmsException(503, "Box secret transfer storage is busy. Try again later.");
        if (databaseSecretsPayload != null && !databaseSecrets.Stage(user, request.RequestId, databaseSecretsPayload))
            throw new DmsException(503, "Database secret transfer storage is busy. Try again later.");
        db.Lockboxes.Add(lockbox);
        access.Audit(user, "lockbox.submit", lockbox.Id, $"Risk={risk}; Targets={targets.Count}");
        if (CanAutoApprove(definition, grant.AutoApprove))
            await ApproveAsync(lockbox, null, risk == RiskLevel.Open
                ? "Automatic approval by the Open workflow policy."
                : "Automatic approval by the requester's role permissions.", enrollmentId);
        await SaveDecisionAsync();
        if (lockbox.Decision == DecisionState.Pending) reviewSignal.Pulse();
        return lockbox;
    }

    public Task<LockboxRequest> DecideAsync(string user, Guid id, bool approve, string reason) => gate.RunAsync(async () =>
    {
        if (reason == null || reason.Length > 2000) throw new DmsException(400, "Decision reason is too long.");
        var item = await db.Lockboxes.SingleOrDefaultAsync(l => l.Id == id) ?? throw new DmsException(404, "Lockbox not found.");
        var principal = await access.PrincipalAsync(user);
        if (approve && catalog.FindPolicy(item.Definition)?.RequireIndependentApproval == true && item.RequesterId == user)
            throw new DmsException(403, "Privileged as-root requests and raw Box secret requests require approval from another user.");
        if (!DmsPermissions.CanDecide(principal, item.Risk, item.RequesterId == user))
            throw new DmsException(403, "Approval permission for this risk level is required; your own Lockbox requests also require self-approval permission.");
        if (item.Decision != DecisionState.Pending) throw new DmsException(409, "This Lockbox request has already been decided.");
        if (LockboxExpiry.IsDue(item))
        {
            MarkExpired(item);
            await SaveDecisionAsync();
            throw new DmsException(409, "This Lockbox request expired after 4 hours without a decision. Ask for a new request.");
        }
        if (approve) await ApproveAsync(item, user, reason);
        else
        {
            item.Decision = DecisionState.Denied; item.ApproverId = user; item.DecidedAt = DateTime.UtcNow; item.DecisionReason = reason;
            access.Audit(user, "lockbox.deny", item.Id, reason);
        }
        await SaveDecisionAsync();
        return item;
    });

    public Task<LockboxRequest> WithdrawAsync(string user, Guid id) => gate.RunAsync(async () =>
    {
        await access.PrincipalAsync(user);
        async Task<LockboxRequest> OwnedAsync() => await db.Lockboxes.SingleOrDefaultAsync(l => l.Id == id && l.RequesterId == user)
            ?? throw new DmsException(404, "Lockbox not found.");

        var item = await OwnedAsync();
        if (item.Decision == DecisionState.Pending)
        {
            if (LockboxExpiry.IsDue(item))
            {
                MarkExpired(item);
                // A concurrent sweep may have persisted the same expiry first; either way it is expired.
                try { await SaveDecisionAsync(); }
                catch (DmsException) { }
                throw new DmsException(409, "This Lockbox request expired after 4 hours without a decision.");
            }
            item.Decision = DecisionState.Withdrawn;
            item.DecidedAt = DateTime.UtcNow;
            item.DecisionReason = "Withdrawn by the requester.";
            access.Audit(user, "lockbox.withdraw", id);
            try { await SaveDecisionAsync(); }
            catch (DmsException exception) when (exception.StatusCode == 409) { item = await OwnedAsync(); }
        }
        if (item.Decision == DecisionState.Withdrawn) return item;
        throw new DmsException(409, item.WorkflowId is { } workflow
            ? $"Already approved. To stop the workflow, request dms operation kill-workflow --id {workflow}."
            : $"Cannot withdraw a {item.Decision} Lockbox.");
    });

    private async Task ApproveAsync(LockboxRequest item, string? user, string reason, Guid? enrollmentId = null)
    {
        var definition = catalog.FindApprovable(item.Definition, item.Risk, item.Version)
            ?? throw new DmsException(409, "The requested workflow definition has changed; submit a new Lockbox request.");
        var request = JsonSerializer.Deserialize<OperationRequest>(item.Parameters)!;
        LegacyClusterWorkflowInput.Normalize(request, item.Definition);
        var input = request.Input;
        if (item.Definition == WorkflowNames.AgentUpgrade)
            releases.RequireCurrent(MachineWorkflows.AgentUpgrade.ReadInput(input));
        if (AptPlans.IsApply(item.Definition))
        {
            var plan = AptPlans.ApplyDefinition(item.Definition).ReadInput(input);
            var scope = await AptPlans.SelectPreviewTargetsAsync(db, item.RequesterId, item.Definition, plan);
            var targets = JsonSerializer.Deserialize<Guid[]>(item.TargetMachines)!;
            await AptPlans.RequireCompletedTargetsAsync(db, plan.PlanId, scope, targets);
        }
        await RequireArtifactsAsync(definition, input, item.RequesterId);
        item.Decision = DecisionState.Approved; item.ApproverId = user; item.Automatic = user == null;
        item.DecidedAt = DateTime.UtcNow; item.DecisionReason = reason;
        var root = new WorkflowRun
        {
            LockboxId = item.Id, RequesterId = item.RequesterId, State = RunState.Queued,
            Definition = definition.Location == WorkflowLocation.Machine ? WorkflowNames.Batch : item.Definition,
            Input = input, Version = item.Version
        };
        root.RootId = root.Id;
        db.WorkflowRuns.Add(root);
        if (item.Definition == WorkflowNames.AddMachine && enrollmentId == null)
            enrollmentId = await db.AgentEnrollments.Where(e => e.LockboxId == item.Id).Select(e => (Guid?)e.Id).SingleOrDefaultAsync();
        db.WorkflowLaunches.Add(WorkflowLaunch.FromApproval(item, root.Id, enrollmentId));
        item.WorkflowId = root.Id;
        access.Audit(user ?? "system", "lockbox.approve", item.Id, reason);
    }

    // SaveChanges atomically commits the decision, execution root and audit outbox.
    // The decision concurrency token also protects against a stale second approver.
    private async Task SaveDecisionAsync()
    {
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            throw new DmsException(409, "This Lockbox request has already been decided.");
        }
        catch { db.ChangeTracker.Clear(); throw; }
    }

    private void MarkExpired(LockboxRequest item)
    {
        item.Decision = DecisionState.Expired;
        item.DecidedAt = DateTime.UtcNow;
        item.DecisionReason = "Expired automatically after 4 hours without a decision.";
        access.Audit("system", "lockbox.expire", item.Id, $"ExpiresAt={item.ExpiresAt:O}");
    }

    public async Task<LockboxPage> ListLockboxesAsync(string user, int page = 0, DecisionState? decision = null)
    {
        await access.RequireViewAsync(user);
        if (page is < 0 or > 10000 || (decision != null && !Enum.IsDefined(decision.Value)))
            throw new DmsException(400, "Invalid Lockbox page or decision filter.");
        var now = DateTime.UtcNow;
        var query = db.Lockboxes.AsNoTracking();
        if (decision == DecisionState.Expired)
            query = query.Where(b => b.ExpiresAt < now && b.ExpiresAt >= now - LockboxExpiry.Retention &&
                (b.Decision == DecisionState.Expired || b.Decision == DecisionState.Pending));
        else if (decision == DecisionState.Pending)
            query = query.Where(b => b.Decision == decision && b.ExpiresAt >= now);
        else if (decision != null) query = query.Where(b => b.Decision == decision);
        else query = query.Where(b => b.Decision != DecisionState.Expired &&
            (b.Decision != DecisionState.Pending || b.ExpiresAt >= now));
        var items = await query.OrderByDescending(b => b.CreatedAt).ThenByDescending(b => b.Id).Skip(page * 50).Take(51).NotCacheable().ToListAsync();
        await access.AuditReadAsync(user, "lockbox.list");
        return new LockboxPage(items.Take(50).Select(b => b.Details()).ToList(), page, items.Count > 50);
    }

    public async Task<LockboxReviewPage> ListReviewQueueAsync(string user, int page = 0)
    {
        if (page is < 0 or > 10000) throw new DmsException(400, "Invalid Lockbox page.");
        var query = await ReviewQueueAsync(user);
        const int pageSize = 50;
        // Paginate Lockboxes before resolving requester names so MySQL can satisfy ORDER BY + LIMIT via reverse index scan.
        var rows = await query
            .OrderByDescending(box => box.CreatedAt).ThenByDescending(box => box.Id)
            .Select(box => new { box.Id, box.Definition, box.Risk, box.CreatedAt, box.RequesterId })
            .Skip(page * pageSize).Take(pageSize + 1).NotCacheable().ToListAsync();
        var visible = rows.Take(pageSize).ToList();
        var requesterIds = visible.Select(row => row.RequesterId).Distinct().ToArray();
        var names = requesterIds.Length == 0
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : await db.Users.AsNoTracking()
                .Where(person => requesterIds.Contains(person.Id))
                .ToDictionaryAsync(person => person.Id, person => AccessService.PersonName(person.DisplayName, person.UserName));
        await access.AuditReadAsync(user, "lockbox.list", detail: "Scope=review");
        return new LockboxReviewPage(visible.Select(row => new LockboxReviewEntry(row.Id,
            names.GetValueOrDefault(row.RequesterId, "Unknown user"), row.Definition, row.Risk,
            DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc))).ToList(), page, rows.Count > pageSize);
    }

    public async Task<LockboxHistoryPage> ListReviewHistoryAsync(string user, int page = 0)
    {
        await access.RequireViewAsync(user);
        if (page is < 0 or > 10000) throw new DmsException(400, "Invalid Lockbox page.");
        const int pageSize = 50;
        // Paginate Lockboxes before resolving requester names so MySQL uses IX_Lockboxes_ApproverId_Automatic_DecidedAt without a hash-join filesort.
        var rows = await db.Lockboxes.AsNoTracking()
            .Where(box => box.ApproverId == user && !box.Automatic && box.DecidedAt != null &&
                (box.Decision == DecisionState.Approved || box.Decision == DecisionState.Denied))
            .OrderByDescending(box => box.DecidedAt).ThenByDescending(box => box.Id)
            .Select(box => new { box.Id, box.Definition, box.Risk, box.Decision, box.DecidedAt, box.RequesterId })
            .Skip(page * pageSize).Take(pageSize + 1).NotCacheable().ToListAsync();
        var visible = rows.Take(pageSize).ToList();
        var requesterIds = visible.Select(row => row.RequesterId).Distinct().ToArray();
        var names = requesterIds.Length == 0
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : await db.Users.AsNoTracking()
                .Where(person => requesterIds.Contains(person.Id))
                .ToDictionaryAsync(person => person.Id, person => AccessService.PersonName(person.DisplayName, person.UserName));
        await access.AuditReadAsync(user, "lockbox.list", detail: "Scope=review-history");
        return new LockboxHistoryPage(visible.Select(row => new LockboxHistoryEntry(row.Id,
            names.GetValueOrDefault(row.RequesterId, "Unknown user"), row.Definition, row.Risk, row.Decision,
            DateTime.SpecifyKind(row.DecidedAt!.Value, DateTimeKind.Utc))).ToList(), page, rows.Count > pageSize);
    }

    public async Task<LockboxReviewUpdate> WaitForReviewUpdateAsync(string user, Guid? keyId, DateTimeOffset? tokenExpiresAt, DateTime? after, CancellationToken token,
        Func<CancellationToken, Task>? validateSession = null)
    {
        var elapsed = Stopwatch.StartNew();
        var waitLimit = TimeSpan.FromSeconds(20);
        while (true)
        {
            // Observe the signal before the query so a submission racing the query cannot be missed.
            var changed = reviewSignal.Snapshot();
            var found = await ReadReviewUpdateAsync(user, keyId, tokenExpiresAt, after, validateSession, token);
            if (found is { } latest) return new LockboxReviewUpdate(DateTime.SpecifyKind(latest, DateTimeKind.Utc));
            var remaining = waitLimit - elapsed.Elapsed;
            if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
            try { await changed.WaitAsync(remaining, token); }
            catch (TimeoutException)
            {
                if (validateSession != null) await validateSession(token);
                return new LockboxReviewUpdate(null);
            }
        }
    }

    private async Task<DateTime?> ReadReviewUpdateAsync(string user, Guid? keyId, DateTimeOffset? tokenExpiresAt,
        DateTime? after, Func<CancellationToken, Task>? validateSession, CancellationToken token)
    {
        // 等待超时不取消最终认证重验；数据库查询使用请求取消令牌。
        if (validateSession != null) await validateSession(token);
        var now = DateTime.UtcNow;
        if (keyId is { } personalKeyId)
        {
            if (!await db.PersonalApiKeys.AsNoTracking().NotCacheable()
                .AnyAsync(key => key.Id == personalKeyId && key.UserId == user && key.ExpiresAt > now, token))
                throw new DmsException(401, "The personal API Key has expired or been revoked.");
        }
        else if (tokenExpiresAt is { } expiresAt && expiresAt <= DateTimeOffset.UtcNow)
        {
            throw new DmsException(401, "The session token has expired.");
        }
        var query = await ReviewQueueAsync(user);
        if (after is { } since) query = query.Where(box => box.CreatedAt > since);
        return await query.OrderByDescending(box => box.CreatedAt).Select(box => (DateTime?)box.CreatedAt)
            .NotCacheable().FirstOrDefaultAsync(token);
    }

    private async Task<IQueryable<LockboxRequest>> ReviewQueueAsync(string user)
    {
        var principal = await access.RequireViewAsync(user);
        var risks = Enum.GetValues<RiskLevel>().Where(risk => DmsPermissions.CanDecide(principal, risk, ownRequest: false)).ToArray();
        var selfApproval = DmsPermissions.CanApproveOwn(principal);
        var independentApproval = catalog.IndependentApprovalDefinitions();
        var now = DateTime.UtcNow;
        var query = db.Lockboxes.AsNoTracking().Where(box => box.Decision == DecisionState.Pending && box.ExpiresAt >= now &&
            risks.Contains(box.Risk) &&
            (box.RequesterId != user || (selfApproval && !independentApproval.Contains(box.Definition))));
        query = query.Where(CurrentApprovalDefinitions(risks));
        if (releases.ReadAvailable() is { } current)
        {
            var upgradeName = MachineWorkflows.AgentUpgrade.Name;
            var upgradeVersion = MachineWorkflows.AgentUpgrade.Version;
            var upgrades = await query.Where(box => box.Definition == upgradeName && box.Version == upgradeVersion)
                .NotCacheable().ToListAsync();
            var stale = upgrades.Where(box => RequiresAgentUpgradeResubmission(box, current)).Select(box => box.Id).ToArray();
            if (stale.Length > 0) query = query.Where(box => !stale.Contains(box.Id));
        }
        return query;
    }

    private Expression<Func<LockboxRequest, bool>> CurrentApprovalDefinitions(RiskLevel[] risks)
    {
        var box = Expression.Parameter(typeof(LockboxRequest), "box");
        Expression matches = Expression.Constant(false);
        var groups = catalog.PublicDefinitions().Where(definition => risks.Contains(definition.Risk))
            .GroupBy(definition => (definition.Risk, definition.Version));
        foreach (var group in groups)
        {
            var (risk, version) = group.Key;
            var names = group.Select(definition => definition.Name).ToArray();
            // Group the exact catalog tuples into SQL predicates before paging or selecting a notification cursor.
            Expression<Func<LockboxRequest, bool>> current = db.Database.ProviderName == "Pomelo.EntityFrameworkCore.MySql"
                ? request => request.Risk == risk && EF.Functions.Collate(request.Version, "utf8mb4_bin") == version &&
                    request.Version.Length == version.Length && names.Contains(EF.Functions.Collate(request.Definition, "utf8mb4_bin")) &&
                    request.Definition.Length == request.Definition.TrimEnd().Length
                : request => request.Risk == risk && request.Version == version && names.Contains(request.Definition);
            matches = Expression.OrElse(matches, Expression.Invoke(current, box));
        }
        return Expression.Lambda<Func<LockboxRequest, bool>>(matches, box);
    }

    internal bool IsCurrentForReview(LockboxRequest box) =>
        catalog.FindApprovable(box.Definition, box.Risk, box.Version) != null && !HasSupersededAgentRelease(box);

    private bool HasSupersededAgentRelease(LockboxRequest box) =>
        box.Definition == WorkflowNames.AgentUpgrade && RequiresAgentUpgradeResubmission(box, releases.ReadAvailable());

    internal bool HasReviewPermission(LockboxRequest box, string user, ClaimsPrincipal principal)
    {
        var own = box.RequesterId == user;
        return principal.HasClaim(AppPermissions.Type, AppPermissionNames.CanReadDmsOperations) &&
            DmsPermissions.CanDecide(principal, box.Risk, own) &&
            !(own && catalog.FindPolicy(box.Definition)?.RequireIndependentApproval == true);
    }

    internal static bool RequiresAgentUpgradeResubmission(LockboxRequest box, IReadOnlyList<AgentRelease>? current) =>
        current != null && box.Decision == DecisionState.Pending && box.Definition == MachineWorkflows.AgentUpgrade.Name &&
        box.Version == MachineWorkflows.AgentUpgrade.Version &&
        !AgentReleaseStore.Matches(ReadRequestedAgentUpgrade(box).Releases, current);

    private async Task SelectClickHouseWorkflowAsync(string user, OperationRequest request)
    {
        try
        {
            var input = ClickHouseWorkflows.Query.ReadInput(request.Input);
            var artifact = input.Artifact;
            var stored = artifacts.Get(artifact.Id);
            if (stored.OwnerId != user) throw new DmsException(403, "Workflow input artifacts must belong to the requester.");
            if (!DmsArtifactAccess.Matches(stored.Reference, artifact))
                throw new DmsException(409, "Input artifact differs from its immutable uploaded metadata.");
            await using var stream = artifacts.Open(artifact.Id);
            if (stream.Length != artifact.Length)
                throw new DmsException(409, "The uploaded ClickHouse SQL size changed.");
            var bytes = new byte[(int)artifact.Length];
            await stream.ReadExactlyAsync(bytes);
            if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), artifact.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new DmsException(409, "The uploaded ClickHouse SQL checksum changed.");
            var risk = ClickHouseSql.Classify(ClickHouseSql.Decode(bytes));
            var selected = risk == RiskLevel.Low ? ClickHouseWorkflows.Query : ClickHouseWorkflows.Execute;
            if (request.Workflow != ClickHouseWorkflows.SqlSubmission && request.Workflow != selected.Name)
                throw new DmsException(400, "The SQL does not match the requested ClickHouse workflow.");
            if ((risk == RiskLevel.High) != (input.ContainerId != null))
                throw new DmsException(400, "ClickHouse writes require the resolved full container ID. Read queries resolve it during execution.");
            request.Workflow = selected.Name;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidDataException)
        {
            throw new DmsException(400, "Invalid ClickHouse SQL input: " + exception.Message);
        }
    }

    private async Task RequireArtifactsAsync(WorkflowDefinition? definition, string input, string owner)
    {
        foreach (var reference in definition?.Artifacts(input) ?? [])
        {
            var stored = artifacts.Get(reference.Id);
            if (stored.OwnerId != owner) throw new DmsException(403, "Workflow input artifacts must belong to the requester.");
            if (!DmsArtifactAccess.Matches(stored.Reference, reference))
                throw new DmsException(409, "Input artifact differs from its immutable uploaded metadata.");
            if (definition?.RetainInputArtifactsForAudit == true) await artifacts.RetainAuditInputAsync(reference.Id, owner);
        }
    }

    public Task<LockboxRequest> GetLockboxAsync(string user, Guid id) => ReadLockboxAsync(user, id, ownRequestOnly: false);

    internal Task<LockboxRequest> GetOwnedLockboxAsync(string user, Guid id) => ReadLockboxAsync(user, id, ownRequestOnly: true);

    private async Task<LockboxRequest> ReadLockboxAsync(string user, Guid id, bool ownRequestOnly)
    {
        if (ownRequestOnly) await access.PrincipalAsync(user);
        else await access.RequireViewAsync(user);
        var item = await db.Lockboxes.AsNoTracking().NotCacheable()
            .SingleOrDefaultAsync(box => box.Id == id && (!ownRequestOnly || box.RequesterId == user))
            ?? throw new DmsException(404, "Lockbox not found.");
        await access.AuditReadAsync(user, "lockbox.get", id);
        return item;
    }

    public async Task<LockboxStatus> GetLockboxStatusAsync(string user, Guid id, bool includeDefinition = false)
    {
        var item = await db.Lockboxes.AsNoTracking().NotCacheable().SingleOrDefaultAsync(box => box.Id == id)
            ?? throw new DmsException(404, "Lockbox not found.");
        var decision = LockboxExpiry.EffectiveDecision(item);
        var ownRequest = item.RequesterId == user;
        var principal = ownRequest ? await access.PrincipalAsync(user) : await access.RequireViewAsync(user);
        var definitionChanged = decision == DecisionState.Pending &&
            catalog.FindApprovable(item.Definition, item.Risk, item.Version) == null;
        var canApprove = decision == DecisionState.Pending && !definitionChanged &&
            HasReviewPermission(item, user, principal) && !HasSupersededAgentRelease(item);

        var status = await DescribeLockboxAsync(item);
        var targets = LockboxSnapshot.ReadTargets(item);
        var names = targets.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.Machines.AsNoTracking().Where(machine => targets.Contains(machine.Id))
                .ToDictionaryAsync(machine => machine.Id, machine => machine.Name);
        await access.AuditReadAsync(user, "lockbox.get", id);
        return status with
        {
            Definition = includeDefinition ? item.Definition : null,
            Details = item.Details(),
            CanApprove = canApprove,
            DefinitionChanged = definitionChanged,
            MachineNames = names,
            EquivalentCommand = LockboxSnapshot.ReadStatusCommand(item)
        };
    }

    internal async Task<LockboxStatus> DescribeLockboxAsync(LockboxRequest item)
    {
        var people = await db.Users.AsNoTracking()
            .Where(person => person.Id == item.RequesterId || person.Id == item.ApproverId)
            .Select(person => new { person.Id, person.DisplayName, person.UserName })
            .ToDictionaryAsync(person => person.Id, person => AccessService.PersonName(person.DisplayName, person.UserName));
        var requester = people.GetValueOrDefault(item.RequesterId, "Unknown user");
        var decision = LockboxExpiry.EffectiveDecision(item);
        var decidedBy = decision == DecisionState.Withdrawn ? requester :
            item.ApproverId == null ? null : people.GetValueOrDefault(item.ApproverId, "Unknown user");
        IReadOnlyList<string> approvers = decision == DecisionState.Pending
            ? await access.EligibleApproversAsync(item.Risk, item.RequesterId)
            : [];
        return new LockboxStatus(item.Id, requester, DateTime.SpecifyKind(item.CreatedAt, DateTimeKind.Utc), decision,
            item.DecidedAt is { } decidedAt ? DateTime.SpecifyKind(decidedAt, DateTimeKind.Utc) : null,
            decidedBy, item.Automatic, approvers, item.WorkflowId,
            DateTime.SpecifyKind(item.ExpiresAt, DateTimeKind.Utc));
    }

    public Task<OpenWorkflowResult> WaitForOpenResultAsync(string user, Guid id, CancellationToken token) =>
        WaitForLockboxResultAsync(user, id, clickHouse: false, token);

    public Task<OpenWorkflowResult> WaitForClickHouseResultAsync(string user, Guid id, CancellationToken token) =>
        WaitForLockboxResultAsync(user, id, clickHouse: true, token);

    public Task<OpenWorkflowResult> WaitForBoxSecretMetadataAsync(string user, Guid id, CancellationToken token) =>
        WaitForLockboxResultAsync(user, id, clickHouse: false, token, boxMetadata: true);

    private async Task<OpenWorkflowResult> WaitForLockboxResultAsync(
        string user, Guid id, bool clickHouse, CancellationToken token, bool boxMetadata = false)
    {
        var principal = await access.PrincipalAsync(user);
        if (!clickHouse && !boxMetadata && !DmsPermissions.ForRisk(principal, RiskLevel.Open).CanRequest)
            throw new DmsException(403, "Run open workflows permission is required.");
        var box = await db.Lockboxes.AsNoTracking().NotCacheable()
            .SingleOrDefaultAsync(item => item.Id == id && item.RequesterId == user &&
                (clickHouse || boxMetadata || item.Risk == RiskLevel.Open), token)
            ?? throw new DmsException(404, "Lockbox result not found.");
        var channel = catalog.FindPolicy(box.Definition)?.DedicatedResultChannel ?? DedicatedResultChannel.None;
        if (boxMetadata && channel != DedicatedResultChannel.BoxSecretMetadata)
            throw new DmsException(404, "Box secret metadata result not found.");
        if (clickHouse && channel != DedicatedResultChannel.ClickHouse)
            throw new DmsException(404, "ClickHouse Lockbox result not found.");
        if (!DmsPermissions.ForRisk(principal, box.Risk).CanRequest)
            throw new DmsException(403, "Request permission for this workflow risk level is required.");
        if (box.Decision != DecisionState.Approved || box.WorkflowId is not { } workflowId)
            throw new DmsException(409, "The Lockbox has no approved execution.");

        // The scheduler can finish while this request waits. Use fresh snapshots outside ControllerGate.
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            var run = await db.WorkflowRuns.AsNoTracking().NotCacheable()
                .Where(item => item.Id == workflowId && item.LockboxId == id && item.ParentId == null)
                .Select(item => new { item.State, item.Result }).SingleOrDefaultAsync(token)
                ?? throw new DmsException(404, "Workflow not found.");
            if (run.State.Terminal() || run.State == RunState.NeedsVerification ||
                elapsed.Elapsed >= TimeSpan.FromSeconds(10))
            {
                var succeeded = run.State is RunState.Succeeded or RunState.Warning;
                var result = succeeded ? run.Result : null;
                if (clickHouse || boxMetadata)
                {
                    var child = await db.WorkflowRuns.AsNoTracking().NotCacheable()
                        .Where(item => item.ParentId == workflowId && item.LockboxId == id && item.Definition == box.Definition)
                        .Select(item => new { item.State, item.Result }).SingleOrDefaultAsync(token);
                    if (child != null && (child.State.Terminal() || child.State == RunState.NeedsVerification))
                    {
                        await access.AuditReadAsync(user, "lockbox.result", id, token: token);
                        return new OpenWorkflowResult(workflowId, child.State, child.Result);
                    }
                    result = !succeeded ? run.Result : null;
                }
                await access.AuditReadAsync(user, "lockbox.result", id, token: token);
                return new OpenWorkflowResult(workflowId, run.State, result);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(200), token);
        }
    }

    public async Task<WorkflowDetails> GetWorkflowAsync(string user, Guid id)
    {
        var run = await db.WorkflowRuns.AsNoTracking().NotCacheable().SingleOrDefaultAsync(r => r.Id == id)
            ?? throw new DmsException(404, "Workflow not found.");
        var principal = await access.RequireViewAsync(user);
        var outputAccess = await ResolveExecutionAccessAsync(user, principal, run.RootId, run);
        await access.AuditReadAsync(user, "operation.get", id);
        return new WorkflowDetails(run.Id, run.RootId, run.ParentId, run.LockboxId,
            run.MachineId, run.Definition, run.State, run.CreatedAt, run.StartedAt, run.FinishedAt, InvestigationResult(run, outputAccess),
            run.Origin, run.ParentId == null ? run.Trigger : WorkflowTrigger.Subworkflow,
            run.ScheduleId, run.ScheduleExpression, run.ScheduledAt);
    }

    public async Task<List<WorkflowRun>> CallstackAsync(string user, Guid id, bool includeMachineNames = false)
    {
        var run = await db.WorkflowRuns.AsNoTracking().NotCacheable().SingleOrDefaultAsync(r => r.Id == id) ?? throw new DmsException(404, "Workflow not found.");
        var principal = await access.RequireViewAsync(user);
        var all = await db.WorkflowRuns.AsNoTracking().NotCacheable().Where(r => r.RootId == run.RootId).OrderBy(r => r.CreatedAt).ToListAsync();
        var outputAccess = await ResolveExecutionAccessAsync(user, principal, run.RootId, run, all);
        var selected = SubtreeIds(id, all.Select(r => (r.Id, r.ParentId)));
        await access.AuditReadAsync(user, "operation.callstack", id);
        var tree = all.Where(r => selected.Contains(r.Id)).ToList();
        if (includeMachineNames)
        {
            var machines = tree.Where(r => r.MachineId.HasValue).Select(r => r.MachineId!.Value).Distinct().ToArray();
            var names = machines.Length == 0
                ? new Dictionary<Guid, string>()
                : await db.Machines.AsNoTracking().Where(m => machines.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.Name);
            foreach (var item in tree)
                if (item.MachineId is { } machineId) item.MachineName = names.GetValueOrDefault(machineId);
        }
        foreach (var item in tree) item.Result = InvestigationResult(item, outputAccess);
        return tree;
    }

    private readonly record struct ExecutionOutputAccess(bool CanReadSensitive, bool SanitizeProcessResults);

    private static int RiskSeverityOrder(RiskLevel risk) => risk switch
    {
        RiskLevel.Open => 0,
        RiskLevel.Safe => 1,
        RiskLevel.Low => 2,
        RiskLevel.Medium => 3,
        RiskLevel.High => 4,
        RiskLevel.VeryHigh => 5,
        _ => 6
    };

    private async Task<ExecutionOutputAccess> ResolveExecutionAccessAsync(
        string user,
        ClaimsPrincipal principal,
        Guid rootId,
        WorkflowRun targetRun,
        IReadOnlyList<WorkflowRun>? treeRuns = null)
    {
        var nodes = treeRuns != null
            ? treeRuns.Select(r => (r.Id, r.ParentId, r.LockboxId, r.RequesterId, r.Definition)).ToList()
            : (await db.WorkflowRuns.AsNoTracking().NotCacheable()
                .Where(r => r.RootId == rootId)
                .Select(r => new { r.Id, r.ParentId, r.LockboxId, r.RequesterId, r.Definition })
                .ToListAsync())
                .Select(r => (r.Id, r.ParentId, r.LockboxId, r.RequesterId, r.Definition)).ToList();

        var rootNode = nodes.FirstOrDefault(n => n.Id == rootId);
        if (rootNode.Id == Guid.Empty)
            rootNode = nodes.FirstOrDefault(n => n.ParentId == null);

        var launch = await db.WorkflowLaunches.AsNoTracking().NotCacheable()
            .Where(l => l.RootId == rootId)
            .Select(l => new { l.Definition, l.RequesterId })
            .SingleOrDefaultAsync();

        var lockboxId = targetRun.LockboxId ?? rootNode.LockboxId;
        var lockbox = lockboxId is { } lbId
            ? await db.Lockboxes.AsNoTracking().NotCacheable()
                .Where(b => b.Id == lbId)
                .Select(b => new { b.Definition, b.RequesterId })
                .SingleOrDefaultAsync()
            : null;

        RiskLevel? restrictedRisk = null;
        var sanitizeProcessResults = false;

        void ConsiderDefinition(string? definition)
        {
            if (string.IsNullOrEmpty(definition)) return;
            var policy = catalog.FindPolicy(definition);
            if (policy == null) return;
            if (policy.SanitizeProcessResult)
                sanitizeProcessResults = true;
            if (policy.OutputAccessScope == OutputAccessScope.RequesterAndApprovers &&
                (restrictedRisk == null || RiskSeverityOrder(policy.Risk) > RiskSeverityOrder(restrictedRisk.Value)))
            {
                restrictedRisk = policy.Risk;
            }
        }

        ConsiderDefinition(targetRun.Definition);
        foreach (var node in nodes)
            ConsiderDefinition(node.Definition);
        ConsiderDefinition(launch?.Definition);
        ConsiderDefinition(lockbox?.Definition);

        if (restrictedRisk is not { } requiredRisk)
            return new ExecutionOutputAccess(CanReadSensitive: true, sanitizeProcessResults);

        var effectiveRequesterId =
            !string.IsNullOrEmpty(targetRun.RequesterId) ? targetRun.RequesterId :
            !string.IsNullOrEmpty(rootNode.RequesterId) ? rootNode.RequesterId :
            !string.IsNullOrEmpty(launch?.RequesterId) ? launch.RequesterId :
            !string.IsNullOrEmpty(lockbox?.RequesterId) ? lockbox.RequesterId :
            null;

        var isOwner = effectiveRequesterId != null && string.Equals(effectiveRequesterId, user, StringComparison.Ordinal);
        var canReadSensitive = isOwner || DmsPermissions.ForRisk(principal, requiredRisk).CanApprove;
        return new ExecutionOutputAccess(canReadSensitive, sanitizeProcessResults);
    }

    // Dedicated result endpoints enforce ownership for workflows declaring investigation-result redaction.
    private string InvestigationResult(WorkflowRun run, ExecutionOutputAccess outputAccess)
    {
        var policy = catalog.FindPolicy(run.Definition);
        var redaction = policy?.RedactInvestigationResult ?? InvestigationResultRedaction.None;
        if (redaction == InvestigationResultRedaction.Always ||
            (redaction == InvestigationResultRedaction.OnSuccessOrWarning && run.State is RunState.Succeeded or RunState.Warning))
            return string.Empty;

        if (outputAccess.SanitizeProcessResults && !outputAccess.CanReadSensitive &&
            (run.Definition == WorkflowNames.Process || policy?.SanitizeProcessResult == true))
            return SanitizeProcessResult(run.Result);

        return run.Result;
    }

    private static string SanitizeProcessResult(string result)
    {
        if (string.IsNullOrWhiteSpace(result)) return string.Empty;
        try
        {
            using var document = JsonDocument.Parse(result);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return string.Empty;

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name.Equals(nameof(ProcessResult.ExitCode), StringComparison.OrdinalIgnoreCase) &&
                    property.Value.ValueKind == JsonValueKind.Number &&
                    property.Value.TryGetInt32(out var exitCode))
                {
                    return JsonSerializer.Serialize(new ProcessResult(exitCode));
                }
            }

            return string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    public async Task<IReadOnlyDictionary<string, string>> TraceScopeAsync(string user, Guid id, bool recursive)
    {
        var run = await db.WorkflowRuns.AsNoTracking().NotCacheable().SingleOrDefaultAsync(r => r.Id == id)
            ?? throw new DmsException(404, "Workflow not found.");
        var principal = await access.RequireViewAsync(user);
        var outputAccess = await ResolveExecutionAccessAsync(user, principal, run.RootId, run);
        if (!outputAccess.CanReadSensitive)
        {
            await access.AuditReadAsync(user, "operation.trace.denied", id);
            throw new DmsException(403, "Privileged workflow output is restricted to the requester and authorized approvers.");
        }

        var scope = new Dictionary<string, string> { [id.ToString()] = run.Definition };
        if (recursive)
        {
            var all = await db.WorkflowRuns.AsNoTracking().NotCacheable().Where(r => r.RootId == run.RootId)
                .Select(r => new { r.Id, r.ParentId, r.Definition }).ToListAsync();
            var selected = SubtreeIds(id, all.Select(r => (r.Id, r.ParentId)));
            foreach (var descendant in all.Where(r => selected.Contains(r.Id)))
                scope[descendant.Id.ToString()] = descendant.Definition;
        }

        await access.AuditReadAsync(user, "operation.trace", id);
        return scope;
    }

    private static HashSet<Guid> SubtreeIds(Guid id, IEnumerable<(Guid Id, Guid? ParentId)> runs)
    {
        var childrenByParent = runs.ToLookup(r => r.ParentId, r => r.Id);
        var selected = new HashSet<Guid> { id };
        var pending = new Queue<Guid>();
        pending.Enqueue(id);
        while (pending.TryDequeue(out var parent))
        {
            foreach (var child in childrenByParent[parent])
            {
                if (selected.Add(child)) pending.Enqueue(child);
            }
        }
        return selected;
    }
}
