using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.DMS.Services.Dms;

public sealed class EmergencyImageRolloutWorkflow : ClusterWorkflow<EmergencyImageRolloutInput, EmergencyImageRolloutResult>
{
    private sealed record MachineIdentity(Guid Id, string Name);

    public override async Task<EmergencyImageRolloutResult> ExecuteAsync(
        WorkflowExecutionContext context,
        EmergencyImageRolloutInput input,
        CancellationToken token)
    {
        input.Validate();
        var normalizedImage = input.NormalizedImage();
        var syncStages = input.SyncStages ?? [];
        var rolloutMachineIds = (input.RolloutMachineIds ?? []).Distinct().ToList();
        var referencedIds = input.GetReferencedMachineIds();

        // Hard Lockbox security boundary: every machine referenced in SyncStages or RolloutMachineIds
        // must belong to the frozen Lockbox ApprovedMachines snapshot and be active.
        var approvedIds = (await context.GetApprovedMachinesAsync(token)).ToHashSet();
        var unapproved = referencedIds.Where(id => !approvedIds.Contains(id)).ToList();
        if (unapproved.Count > 0)
            throw new InvalidOperationException(
                $"Refusing to dispatch to unapproved machine(s) outside the Lockbox target snapshot: {string.Join(", ", unapproved)}.");

        var activeMachines = await context.WithInventoryAsync(
            db => db.Machines.AsNoTracking()
                .Where(m => referencedIds.Contains(m.Id) && !m.Disabled)
                .Select(m => new MachineIdentity(m.Id, m.Name))
                .ToDictionaryAsync(m => m.Id, token),
            token);

        var missingOrDisabled = referencedIds.Where(id => !activeMachines.ContainsKey(id)).ToList();
        if (missingOrDisabled.Count > 0)
            throw new InvalidOperationException(
                $"One or more approved machines are missing or disabled: {string.Join(", ", missingOrDisabled)}.");

        await context.TraceAsync(
            $"Starting generic emergency image rollout for {normalizedImage} (syncStages: {syncStages.Count}, rolloutMachines: {rolloutMachineIds.Count}, pinDigest: {input.PinDigest}).",
            token);

        // Step 1: Optional manifest digest pinning via the first inspectable puller in SyncStages[0].
        string? pinnedDigest = null;
        if (input.PinDigest && syncStages.Count > 0)
        {
            var pinStep = syncStages[0].FirstOrDefault(s => s.Puller is "dockerhub" or "cn");
            if (pinStep != null)
            {
                var pinMachine = activeMachines[pinStep.MachineId];
                var inspect = await context.CallMachineAsync(
                    MachineWorkflows.BoxPullerInspectDigest,
                    pinMachine.Id,
                    new BoxPullerInspectDigestInput(normalizedImage, pinStep.Puller),
                    token);
                pinnedDigest = inspect.PinnedDigest;
                await context.TraceAsync(
                    $"Pinned {normalizedImage} on {pinMachine.Name} ({pinStep.Puller}) to {pinnedDigest}.",
                    token);
            }
        }

        // Step 2: Execute SyncStages serially; steps within each stage execute in parallel.
        var syncOutcomes = new List<EmergencyImageSyncStepOutcome>();
        var stagesHealthy = true;
        var needsVerification = false;

        for (var stageIndex = 0; stageIndex < syncStages.Count; stageIndex++)
        {
            var stage = syncStages[stageIndex];
            if (!stagesHealthy)
            {
                foreach (var step in stage)
                {
                    var machine = activeMachines[step.MachineId];
                    syncOutcomes.Add(new EmergencyImageSyncStepOutcome(
                        stageIndex, machine.Id, machine.Name, step.Puller, "Skipped", Busy: false,
                        Message: "Skipped because an earlier sync stage did not succeed."));
                }

                continue;
            }

            var currentStageIndex = stageIndex;
            var stageResults = await Task.WhenAll(stage.Select(step =>
                RunSyncStepAsync(context, currentStageIndex, activeMachines[step.MachineId], normalizedImage, step.Puller, token)));

            foreach (var (outcome, stepNeedsVerify) in stageResults)
            {
                syncOutcomes.Add(outcome);
                needsVerification |= stepNeedsVerify;
                if (outcome.Status != "Succeeded")
                    stagesHealthy = false;
            }
        }

        // Step 3: Execute Swarm rolling updates in parallel across RolloutMachineIds only if all sync stages succeeded.
        var rolloutOutcomes = new List<EmergencyImageRolloutMachineOutcome>();
        if (rolloutMachineIds.Count > 0)
        {
            if (!stagesHealthy)
            {
                foreach (var machineId in rolloutMachineIds)
                {
                    var machine = activeMachines[machineId];
                    rolloutOutcomes.Add(new EmergencyImageRolloutMachineOutcome(
                        machine.Id, machine.Name, "Skipped",
                        Message: "Skipped because one or more sync stages did not succeed."));
                }
            }
            else
            {
                var swarmResults = await Task.WhenAll(rolloutMachineIds.Select(machineId =>
                    RunSwarmRolloutAsync(context, activeMachines[machineId], normalizedImage, pinnedDigest, token)));
                foreach (var (outcome, swarmNeedsVerify) in swarmResults)
                {
                    rolloutOutcomes.Add(outcome);
                    needsVerification |= swarmNeedsVerify;
                }
            }
        }

        var anyFailed = syncOutcomes.Any(o => o.Status == "Failed") ||
                        rolloutOutcomes.Any(o => o.Status == "Failed");

        if (needsVerification)
        {
            await context.TraceAsync(
                "One or more steps reported NeedsVerification (e.g. Puller busy exit 75 or unconfirmed rollout). Inspect outcomes and re-run idempotently.",
                token);
            await context.NeedsVerificationAsync(token);
        }
        else if (anyFailed)
        {
            await context.TraceAsync("One or more rollout steps failed. Inspect sync and rollout outcomes.", token);
            await context.WarningAsync(token);
        }

        return new EmergencyImageRolloutResult(
            normalizedImage,
            pinnedDigest,
            needsVerification,
            syncOutcomes,
            rolloutOutcomes);
    }

    private static async Task<(EmergencyImageSyncStepOutcome Outcome, bool NeedsVerify)> RunSyncStepAsync(
        WorkflowExecutionContext context,
        int stageIndex,
        MachineIdentity machine,
        string normalizedImage,
        string puller,
        CancellationToken token)
    {
        try
        {
            var result = await context.CallMachineAsync(
                MachineWorkflows.PullerForceUpdate,
                machine.Id,
                new PullerForceUpdateInput(normalizedImage, puller),
                token);
            await context.TraceAsync(
                $"Stage {stageIndex} sync on {machine.Name} (puller '{puller}', container {result.ContainerId[..12]}) succeeded.",
                token);
            return (new EmergencyImageSyncStepOutcome(
                stageIndex, machine.Id, machine.Name, puller, "Succeeded", Busy: false,
                Message: $"Puller '{puller}' sync succeeded."), false);
        }
        catch (ChildWorkflowException ex) when (ex.Result == "Process exited with code 75.")
        {
            const string msg = "Puller is already running (exit 75). Verify the in-flight sync and re-run idempotently.";
            await context.TraceAsync(
                $"Stage {stageIndex} sync on {machine.Name} (puller '{puller}') reported busy (exit 75) -> NeedsVerification.",
                token);
            return (new EmergencyImageSyncStepOutcome(
                stageIndex, machine.Id, machine.Name, puller, "NeedsVerification", Busy: true, Message: msg), true);
        }
        catch (WorkflowNeedsVerificationException ex)
        {
            await context.TraceAsync(
                $"Stage {stageIndex} sync on {machine.Name} (puller '{puller}') outcome is uncertain -> NeedsVerification: {ex.Message}",
                token);
            return (new EmergencyImageSyncStepOutcome(
                stageIndex, machine.Id, machine.Name, puller, "NeedsVerification", Busy: false, Message: ex.Message), true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var msg = ex is ChildWorkflowException cwe && !string.IsNullOrWhiteSpace(cwe.Result) ? cwe.Result : ex.Message;
            await context.TraceAsync(
                $"Stage {stageIndex} sync on {machine.Name} (puller '{puller}') failed: {msg}",
                token);
            return (new EmergencyImageSyncStepOutcome(
                stageIndex, machine.Id, machine.Name, puller, "Failed", Busy: false, Message: msg), false);
        }
    }

    private static async Task<(EmergencyImageRolloutMachineOutcome Outcome, bool NeedsVerify)> RunSwarmRolloutAsync(
        WorkflowExecutionContext context,
        MachineIdentity machine,
        string normalizedImage,
        string? pinnedDigest,
        CancellationToken token)
    {
        try
        {
            var result = await context.CallMachineAsync(
                MachineWorkflows.SwarmRolloutImage,
                machine.Id,
                new SwarmRolloutImageInput(normalizedImage, ExpectedDigest: pinnedDigest),
                token);
            if (result.Services.Count == 0)
            {
                return (new EmergencyImageRolloutMachineOutcome(
                    machine.Id, machine.Name, "NoMatchingServices", result.Services,
                    "No local Swarm services matched image."), false);
            }

            var anyNeedsVerify = result.Services.Any(s => s.Status == "NeedsVerification");
            var anyFailed = result.Services.Any(s => s.Status == "Failed");
            var status = anyNeedsVerify ? "NeedsVerification" : anyFailed ? "Failed" : "Succeeded";
            var summary = string.Join("; ", result.Services.Select(s =>
                $"{s.ServiceName}={s.Status}({s.RunningReplicas}/{s.DesiredReplicas},digest={s.RunningDigest ?? "unpinned"})"));
            return (new EmergencyImageRolloutMachineOutcome(
                machine.Id, machine.Name, status, result.Services, summary), anyNeedsVerify);
        }
        catch (WorkflowNeedsVerificationException ex)
        {
            return (new EmergencyImageRolloutMachineOutcome(
                machine.Id, machine.Name, "NeedsVerification", null,
                $"Swarm rollout needs verification: {ex.Message}"), true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var msg = ex is ChildWorkflowException cwe && !string.IsNullOrWhiteSpace(cwe.Result) ? cwe.Result : ex.Message;
            return (new EmergencyImageRolloutMachineOutcome(
                machine.Id, machine.Name, "Failed", null, $"Swarm rollout failed: {msg}"), false);
        }
    }
}
