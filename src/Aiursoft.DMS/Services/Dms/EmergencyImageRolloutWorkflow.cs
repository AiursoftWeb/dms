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
        var targets = input.ResolveTargets();
        var targetSet = targets.ToHashSet(StringComparer.Ordinal);

        var approvedIds = await context.GetApprovedMachinesAsync(token);
        var machines = await context.WithInventoryAsync(
            db => db.Machines.AsNoTracking()
                .Where(m => approvedIds.Contains(m.Id) && !m.Disabled)
                .Select(m => new MachineIdentity(m.Id, m.Name))
                .ToListAsync(token),
            token);

        var proart = FindMachineByRole(machines, "proart");
        var ningbo = FindMachineByRole(machines, "ningbo");
        var global = FindMachineByRole(machines, EmergencyImageRolloutTargets.Global);
        var hl = FindMachineByRole(machines, EmergencyImageRolloutTargets.Hl);
        var moog = FindMachineByRole(machines, EmergencyImageRolloutTargets.Moog);

        var wantsDockerHub = targetSet.Contains(EmergencyImageRolloutTargets.DockerHub);
        var wantsCn = targetSet.Contains(EmergencyImageRolloutTargets.Cn);
        var wantsGlobal = targetSet.Contains(EmergencyImageRolloutTargets.Global);
        var wantsHl = targetSet.Contains(EmergencyImageRolloutTargets.Hl);
        var wantsMoog = targetSet.Contains(EmergencyImageRolloutTargets.Moog);
        var needsProartCnPuller = wantsCn || wantsMoog;

        if ((wantsDockerHub || needsProartCnPuller) && proart == null)
            throw new InvalidOperationException("Target 'dockerhub', 'cn', or 'moog' requires an approved active Proart machine in the target snapshot.");
        if (wantsGlobal && global == null)
            throw new InvalidOperationException("Target 'global' requires an approved active Global machine in the target snapshot.");
        if (wantsHl && hl == null)
            throw new InvalidOperationException("Target 'hl' requires an approved active Hl (hlart) machine in the target snapshot.");
        if (wantsMoog && moog == null)
            throw new InvalidOperationException("Target 'moog' requires an approved active Moog (moog-aiursoft) machine in the target snapshot.");

        await context.TraceAsync(
            $"Starting emergency image rollout for {normalizedImage} (targets: {string.Join(", ", targets)}, triggerSwarmUpdate: {input.TriggerSwarmUpdate}).",
            token);

        // Step 1: Pin manifest digest on Proart from hub.aiursoft.com (when Proart is in scope).
        string? pinnedDigest = null;
        if (proart != null && (wantsDockerHub || needsProartCnPuller))
        {
            var inspectPuller = wantsDockerHub ? EmergencyImageRolloutTargets.DockerHub : EmergencyImageRolloutTargets.Cn;
            var inspect = await context.CallMachineAsync(
                MachineWorkflows.BoxPullerInspectDigest,
                proart.Id,
                new BoxPullerInspectDigestInput(normalizedImage, inspectPuller),
                token);
            pinnedDigest = inspect.PinnedDigest;
            await context.TraceAsync($"Step 1 complete: pinned {normalizedImage} on {proart.Name} to {pinnedDigest}.", token);
        }

        var outcomes = new Dictionary<string, EmergencyImageRolloutNodeOutcome>(StringComparer.Ordinal);
        var needsVerification = false;

        // Step 2: Parallel Proart puller_dockerhub and puller_cn (shared once when both 'cn' and 'moog' are requested).
        var step2Tasks = new List<Task<(string Target, EmergencyImageRolloutNodeOutcome Outcome, bool NeedsVerify)>>();
        if (wantsDockerHub)
            step2Tasks.Add(RunPullerTargetAsync(context, EmergencyImageRolloutTargets.DockerHub, proart!, normalizedImage, "dockerhub", token));
        if (needsProartCnPuller)
            step2Tasks.Add(RunPullerTargetAsync(context, EmergencyImageRolloutTargets.Cn, proart!, normalizedImage, "cn", token));

        EmergencyImageRolloutNodeOutcome? proartCnOutcome = null;
        if (step2Tasks.Count > 0)
        {
            foreach (var (target, outcome, targetNeedsVerify) in await Task.WhenAll(step2Tasks))
            {
                if (target == EmergencyImageRolloutTargets.Cn)
                {
                    proartCnOutcome = outcome;
                    if (wantsCn)
                        outcomes[EmergencyImageRolloutTargets.Cn] = outcome;
                }
                else
                {
                    outcomes[target] = outcome;
                }

                needsVerification |= targetNeedsVerify;
            }
        }

        if (wantsMoog && proartCnOutcome != null)
        {
            outcomes[EmergencyImageRolloutTargets.Moog] = new EmergencyImageRolloutNodeOutcome(
                EmergencyImageRolloutTargets.Moog,
                moog!.Id,
                moog.Name,
                proartCnOutcome.PullerStatus,
                proartCnOutcome.Busy,
                Message: proartCnOutcome.Message);
        }

        // Step 3: Downstream parallel Global & Hl pullers (each pulls independently from public Docker Hub).
        var dockerHubReadyForDownstream = !wantsDockerHub ||
            (outcomes.TryGetValue(EmergencyImageRolloutTargets.DockerHub, out var dhOutcome) && dhOutcome.PullerStatus == "Succeeded");

        var step3Tasks = new List<Task<(string Target, EmergencyImageRolloutNodeOutcome Outcome, bool NeedsVerify)>>();
        if (wantsGlobal)
        {
            if (dockerHubReadyForDownstream)
                step3Tasks.Add(RunPullerTargetAsync(context, EmergencyImageRolloutTargets.Global, global!, normalizedImage, "main", token));
            else
                outcomes[EmergencyImageRolloutTargets.Global] = new EmergencyImageRolloutNodeOutcome(
                    EmergencyImageRolloutTargets.Global, global!.Id, global.Name, "Skipped", Busy: false,
                    Message: "Skipped because Proart Docker Hub sync did not succeed.");
        }

        if (wantsHl)
        {
            if (dockerHubReadyForDownstream)
                step3Tasks.Add(RunPullerTargetAsync(context, EmergencyImageRolloutTargets.Hl, hl!, normalizedImage, "main", token));
            else
                outcomes[EmergencyImageRolloutTargets.Hl] = new EmergencyImageRolloutNodeOutcome(
                    EmergencyImageRolloutTargets.Hl, hl!.Id, hl.Name, "Skipped", Busy: false,
                    Message: "Skipped because Proart Docker Hub sync did not succeed.");
        }

        if (step3Tasks.Count > 0)
        {
            foreach (var (target, outcome, targetNeedsVerify) in await Task.WhenAll(step3Tasks))
            {
                outcomes[target] = outcome;
                needsVerification |= targetNeedsVerify;
            }
        }

        // Step 4: Optional Swarm rolling update + digest/replica verification on succeeded nodes.
        if (input.TriggerSwarmUpdate)
        {
            var swarmNodes = new List<(string Key, MachineIdentity Machine)>();
            if (proart != null && outcomes.TryGetValue(EmergencyImageRolloutTargets.DockerHub, out var pDh) && pDh.PullerStatus == "Succeeded")
                swarmNodes.Add((EmergencyImageRolloutTargets.DockerHub, proart));

            if (outcomes.TryGetValue(EmergencyImageRolloutTargets.Cn, out var pCn) && pCn.PullerStatus == "Succeeded")
            {
                if (ningbo != null)
                {
                    swarmNodes.Add((EmergencyImageRolloutTargets.Cn, ningbo));
                }
                else
                {
                    outcomes[EmergencyImageRolloutTargets.Cn] = pCn with
                    {
                        SwarmStatus = "Skipped",
                        Message = $"{pCn.Message} | Skipped CN Swarm rollout because 'aiursoftcn-ningbo' was not included in the approved machine snapshot."
                    };
                }
            }

            if (global != null && outcomes.TryGetValue(EmergencyImageRolloutTargets.Global, out var gOut) && gOut.PullerStatus == "Succeeded")
                swarmNodes.Add((EmergencyImageRolloutTargets.Global, global));
            if (hl != null && outcomes.TryGetValue(EmergencyImageRolloutTargets.Hl, out var hOut) && hOut.PullerStatus == "Succeeded")
                swarmNodes.Add((EmergencyImageRolloutTargets.Hl, hl));
            if (moog != null && outcomes.TryGetValue(EmergencyImageRolloutTargets.Moog, out var mOut) && mOut.PullerStatus == "Succeeded")
                swarmNodes.Add((EmergencyImageRolloutTargets.Moog, moog));

            if (swarmNodes.Count > 0)
            {
                var swarmResults = await Task.WhenAll(swarmNodes.Select(node =>
                    RunSwarmRolloutAsync(context, node.Key, node.Machine, normalizedImage, pinnedDigest, token)));
                foreach (var (key, swarmStatus, services, swarmMessage, swarmNeedsVerify) in swarmResults)
                {
                    needsVerification |= swarmNeedsVerify;
                    var existing = outcomes[key];
                    var combinedMessage = string.IsNullOrWhiteSpace(swarmMessage)
                        ? existing.Message
                        : string.IsNullOrWhiteSpace(existing.Message) ? swarmMessage : $"{existing.Message} | {swarmMessage}";
                    outcomes[key] = existing with
                    {
                        SwarmStatus = swarmStatus,
                        Services = services,
                        Message = combinedMessage
                    };
                }
            }
        }

        var orderedOutcomes = targets.Select(t => outcomes[t]).ToList();
        var anyFailed = orderedOutcomes.Any(o => o.PullerStatus == "Failed" || o.SwarmStatus == "Failed");

        if (needsVerification)
        {
            await context.TraceAsync(
                "One or more targets reported NeedsVerification (e.g. Puller busy exit 75 or unconfirmed rollout). Inspect per-node outcomes and re-run idempotently.",
                token);
            await context.NeedsVerificationAsync(token);
        }
        else if (anyFailed)
        {
            await context.TraceAsync("One or more rollout targets failed. Inspect per-node outcomes.", token);
            await context.WarningAsync(token);
        }

        return new EmergencyImageRolloutResult(
            normalizedImage,
            pinnedDigest,
            input.TriggerSwarmUpdate,
            needsVerification,
            orderedOutcomes);
    }

    private static async Task<(string Target, EmergencyImageRolloutNodeOutcome Outcome, bool NeedsVerify)> RunPullerTargetAsync(
        WorkflowExecutionContext context,
        string target,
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
            await context.TraceAsync($"Target '{target}' on {machine.Name} ({puller} puller, container {result.ContainerId[..12]}) succeeded.", token);
            return (target, new EmergencyImageRolloutNodeOutcome(
                target, machine.Id, machine.Name, "Succeeded", Busy: false,
                Message: $"Puller '{puller}' sync succeeded."), false);
        }
        catch (ChildWorkflowException ex) when (ex.Result == "Process exited with code 75.")
        {
            const string msg = "Puller is already running (exit 75). Verify the in-flight sync and re-run idempotently.";
            await context.TraceAsync($"Target '{target}' on {machine.Name} reported busy (exit 75) -> NeedsVerification.", token);
            return (target, new EmergencyImageRolloutNodeOutcome(
                target, machine.Id, machine.Name, "NeedsVerification", Busy: true, Message: msg), true);
        }
        catch (WorkflowNeedsVerificationException ex)
        {
            await context.TraceAsync($"Target '{target}' on {machine.Name} outcome is uncertain -> NeedsVerification: {ex.Message}", token);
            return (target, new EmergencyImageRolloutNodeOutcome(
                target, machine.Id, machine.Name, "NeedsVerification", Busy: false, Message: ex.Message), true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var msg = ex is ChildWorkflowException cwe && !string.IsNullOrWhiteSpace(cwe.Result) ? cwe.Result : ex.Message;
            await context.TraceAsync($"Target '{target}' on {machine.Name} failed: {msg}", token);
            return (target, new EmergencyImageRolloutNodeOutcome(
                target, machine.Id, machine.Name, "Failed", Busy: false, Message: msg), false);
        }
    }

    private static async Task<(string Key, string SwarmStatus, List<SwarmRolloutServiceOutcome>? Services, string? Message, bool NeedsVerify)> RunSwarmRolloutAsync(
        WorkflowExecutionContext context,
        string key,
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
                return (key, "NoMatchingServices", result.Services, "No local Swarm services matched image.", false);

            var anyNeedsVerify = result.Services.Any(s => s.Status == "NeedsVerification");
            var anyFailed = result.Services.Any(s => s.Status == "Failed");
            var status = anyNeedsVerify ? "NeedsVerification" : anyFailed ? "Failed" : "Succeeded";
            var summary = string.Join("; ", result.Services.Select(s =>
                $"{s.ServiceName}={s.Status}({s.RunningReplicas}/{s.DesiredReplicas},digest={s.RunningDigest ?? "unpinned"})"));
            return (key, status, result.Services, summary, anyNeedsVerify);
        }
        catch (WorkflowNeedsVerificationException ex)
        {
            return (key, "NeedsVerification", null, $"Swarm rollout needs verification: {ex.Message}", true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var msg = ex is ChildWorkflowException cwe && !string.IsNullOrWhiteSpace(cwe.Result) ? cwe.Result : ex.Message;
            return (key, "Failed", null, $"Swarm rollout failed: {msg}", false);
        }
    }

    private static MachineIdentity? FindMachineByRole(List<MachineIdentity> machines, string role)
    {
        var matches = role switch
        {
            "proart" => machines.Where(m => m.Name.Equals("Proart", StringComparison.OrdinalIgnoreCase)).ToList(),
            "ningbo" => machines.Where(m => m.Name.Equals("aiursoftcn-ningbo", StringComparison.OrdinalIgnoreCase)).ToList(),
            EmergencyImageRolloutTargets.Global => machines.Where(m => m.Name.Equals("Global", StringComparison.OrdinalIgnoreCase)).ToList(),
            EmergencyImageRolloutTargets.Hl => machines.Where(m =>
                m.Name.Equals("hlart", StringComparison.OrdinalIgnoreCase) ||
                m.Name.Equals("hl", StringComparison.OrdinalIgnoreCase)).ToList(),
            EmergencyImageRolloutTargets.Moog => machines.Where(m => m.Name.Equals("moog-aiursoft", StringComparison.OrdinalIgnoreCase)).ToList(),
            _ => []
        };

        if (matches.Count > 1)
            throw new InvalidOperationException($"Ambiguous target machine match for role '{role}': {string.Join(", ", matches.Select(m => $"{m.Name} ({m.Id})"))}.");

        return matches.Count == 1 ? matches[0] : null;
    }
}
