using System.CommandLine;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.SDK;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DMS.Client;

internal sealed class EmergencyImageRolloutCommand : DmsCommandHandler
{
    private readonly Option<string> _image = new("--image")
    {
        Description = "One concrete OCI image name with optional tag (e.g. org/app:latest). Wildcards are prohibited.",
        Required = true
    };

    private readonly Option<string[]?> _syncStages = new("--sync-stage")
    {
        Description = "Ordered Puller sync stage(s): <Machine>:<Puller>[,<Machine>:<Puller>...] (Puller: main, cn, or dockerhub). Comma-separated entries run in parallel; repeat --sync-stage for sequential stages (e.g. --sync-stage PrimaryHub:cn or --sync-stage PrimaryHub:dockerhub,PrimaryHub:cn --sync-stage EdgeNodeA:main,EdgeNodeB:main).",
        AllowMultipleArgumentsPerToken = true
    };

    private readonly Option<string[]?> _rolloutMachines = new("--rollout-machine")
    {
        Description = "Machine name or ID to trigger Swarm rolling updates in parallel after all sync stages succeed (e.g. --rollout-machine EdgeNode). Repeatable or comma-separated.",
        AllowMultipleArgumentsPerToken = true
    };

    private readonly Option<bool> _pinDigest = new("--pin-digest")
    {
        Description = "Pin the remote manifest sha256 digest on the first inspectable puller in stage 0 and verify Swarm convergence against it (default: true; recommended so Swarm never boots a stale local :latest tag).",
        DefaultValueFactory = _ => true
    };

    private readonly Option<string?> _reason = new("--reason")
    {
        Description = "Reason for the Lockbox approval request."
    };

    private readonly Option<Guid> _requestId = new("--request-id")
    {
        Description = "Client idempotency request ID."
    };

    protected override string Name => "emergency-image-rollout";

    protected override string Description =>
        "Orchestrate ordered Puller image sync stages followed by parallel Swarm rolling updates across approved machines (High risk). " +
        "Repeat --sync-stage for sequential stages (comma-separated entries inside one stage run in parallel); Swarm rollouts run only if all sync stages succeed. " +
        "Keep --pin-digest true (default) to pin and verify the exact remote sha256 digest. " +
        "Example: dms cluster emergency-image-rollout --image org/app:latest --sync-stage PrimaryHub:cn --rollout-machine EdgeNode --reason 'Emergency rollout'.";

    protected override IEnumerable<Option> GetActionOptions()
    {
        yield return _image;
        yield return _syncStages;
        yield return _rolloutMachines;
        yield return _pinDigest;
        yield return _reason;
        yield return _requestId;
    }

    protected override async Task<DmsResponse> RequestAsync(DmsApiClient client, ParseResult context)
    {
        var rawImage = context.GetValue(_image)!;
        var rawStages = context.GetValue(_syncStages);
        var rawRolloutMachines = context.GetValue(_rolloutMachines);
        var pinDigest = context.GetValue(_pinDigest);

        var parsedStages = ParseSyncStages(rawStages);
        var parsedRollout = ParseMachineTokens(rawRolloutMachines);
        var needsInventory = parsedStages.SelectMany(s => s).Any(step => !Guid.TryParse(step.MachineToken, out _)) ||
                             parsedRollout.Any(token => !Guid.TryParse(token, out _));

        IReadOnlyList<MachineSummary> inventory = needsInventory
            ? await FetchMachineInventoryAsync(client)
            : [];

        var input = BuildRolloutInput(rawImage, rawStages, rawRolloutMachines, pinDigest, inventory);
        var requestId = context.GetValue(_requestId);
        if (requestId == Guid.Empty) requestId = Guid.NewGuid();

        return await client.SubmitAsync(new OperationRequest
        {
            RequestId = requestId,
            Workflow = ClusterWorkflows.EmergencyImageRollout.Name,
            MachineIds = input.GetReferencedMachineIds().ToList(),
            AllMachines = false,
            Reason = context.GetValue(_reason) ?? string.Empty,
            Input = ClusterWorkflows.EmergencyImageRollout.Serialize(input)
        });
    }

    internal static EmergencyImageRolloutInput BuildRolloutInput(
        string image,
        string[]? rawSyncStages,
        string[]? rawRolloutMachines,
        bool pinDigest,
        IReadOnlyList<MachineSummary> inventory)
    {
        var parsedStages = ParseSyncStages(rawSyncStages);
        var parsedRollout = ParseMachineTokens(rawRolloutMachines);

        var syncStages = parsedStages.Count == 0
            ? null
            : parsedStages.Select(stage => stage.Select(step =>
                new EmergencyImageSyncStep(ResolveMachineId(step.MachineToken, inventory), step.Puller)).ToList()).ToList();

        var rolloutIds = parsedRollout.Count == 0
            ? null
            : parsedRollout.Select(token => ResolveMachineId(token, inventory)).Distinct().ToList();

        var input = new EmergencyImageRolloutInput(image, syncStages, rolloutIds, pinDigest);
        input.Validate();
        return input;
    }

    internal static List<List<(string MachineToken, string Puller)>> ParseSyncStages(string[]? rawSyncStages)
    {
        var stages = new List<List<(string MachineToken, string Puller)>>();
        if (rawSyncStages == null) return stages;

        foreach (var rawStage in rawSyncStages)
        {
            if (string.IsNullOrWhiteSpace(rawStage))
                throw new ArgumentException("Each --sync-stage value must be non-empty (format: host:puller[,host:puller...]).");

            var entries = rawStage.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (entries.Length == 0)
                throw new ArgumentException("Each --sync-stage value must contain at least one host:puller step.");

            var stageSteps = new List<(string MachineToken, string Puller)>(entries.Length);
            foreach (var entry in entries)
            {
                var sep = entry.LastIndexOf(':');
                if (sep <= 0 || sep == entry.Length - 1)
                    throw new ArgumentException($"Invalid --sync-stage entry '{entry}'. Expected format: host:puller (e.g. my-host:cn).");

                var machineToken = entry[..sep].Trim();
                var puller = entry[(sep + 1)..].Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(machineToken))
                    throw new ArgumentException($"Missing machine name or ID in --sync-stage entry '{entry}'.");
                if (!EmergencyImageRolloutPolicy.IsSupportedPuller(puller))
                    throw new ArgumentException($"Unsupported puller '{puller}' in --sync-stage entry '{entry}'. Allowed pullers: main, cn, dockerhub.");

                stageSteps.Add((machineToken, puller));
            }

            stages.Add(stageSteps);
        }

        return stages;
    }

    internal static List<string> ParseMachineTokens(string[]? rawMachines)
    {
        var result = new List<string>();
        if (rawMachines == null) return result;

        foreach (var raw in rawMachines)
        {
            if (string.IsNullOrWhiteSpace(raw))
                throw new ArgumentException("--rollout-machine value must not be empty.");
            var entries = raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            result.AddRange(entries);
        }

        return result;
    }

    internal static Guid ResolveMachineId(string token, IReadOnlyList<MachineSummary> inventory)
    {
        if (Guid.TryParse(token, out var parsed))
        {
            if (parsed == Guid.Empty)
                throw new ArgumentException("Machine ID must not be an empty GUID.");
            return parsed;
        }

        var matches = inventory
            .Where(m => !m.Disabled && m.Name.Equals(token, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
            throw new ArgumentException($"No active machine named '{token}' was found in DMS inventory.");
        if (matches.Count > 1)
            throw new ArgumentException($"Ambiguous machine name '{token}': matched multiple active machines ({string.Join(", ", matches.Select(m => m.Id))}). Supply the machine GUID instead.");

        return matches[0].Id;
    }

    private static async Task<IReadOnlyList<MachineSummary>> FetchMachineInventoryAsync(DmsApiClient client)
    {
        var submit = await client.SubmitAsync(new OperationRequest
        {
            RequestId = Guid.NewGuid(),
            Workflow = ClusterWorkflows.GetMachines.Name,
            Input = "{}"
        });
        var receipt = (submit.Data as JObject)?.ToObject<LockboxReceipt>()
            ?? throw new ArgumentException("Controller returned no receipt when listing machines.");
        if (receipt.WorkflowId == null)
            throw new ArgumentException("Listing machines required manual approval; supply machine GUIDs directly instead.");

        var reply = await client.WaitForOpenResultAsync(receipt.LockboxId);
        var run = (reply.Data as JObject)?.ToObject<OpenWorkflowResult>();
        if (run?.State is not (RunState.Succeeded or RunState.Warning) || string.IsNullOrWhiteSpace(run.Result))
            throw new ArgumentException($"Failed to read machine inventory from Controller (state: {run?.State}).");

        return ClusterWorkflows.GetMachines.ReadResult(run.Result);
    }
}
