using System.Text.RegularExpressions;

namespace Aiursoft.DMS.Contracts;

public static partial class EmergencyImageRolloutPolicy
{
    public static bool IsValidSingleImage(string? image) =>
        !string.IsNullOrWhiteSpace(image) && ImageNameRegex().IsMatch(image);

    public static string NormalizeImage(string image)
    {
        var lastSlash = image.LastIndexOf('/');
        var hasTag = image.IndexOf(':', lastSlash + 1) >= 0;
        return hasTag ? image : $"{image}:latest";
    }

    public static bool IsValidSha256Digest(string? digest) =>
        !string.IsNullOrWhiteSpace(digest) && Sha256DigestRegex().IsMatch(digest);

    public static bool IsSupportedPuller(string? puller) =>
        puller is "main" or "cn" or "dockerhub";

    [GeneratedRegex(@"\A(?=.{1,255}\z)[a-z0-9]+(?:[._-][a-z0-9]+)*(?:/[a-z0-9]+(?:[._-][a-z0-9]+)*)*(?::[A-Za-z0-9_][A-Za-z0-9_.-]{0,127})?\z")]
    private static partial Regex ImageNameRegex();

    [GeneratedRegex(@"\Asha256:[0-9a-f]{64}\z")]
    private static partial Regex Sha256DigestRegex();
}

public sealed record EmergencyImageSyncStep(Guid MachineId, string Puller)
{
    public void Validate()
    {
        if (MachineId == Guid.Empty)
            throw new ArgumentException("Each sync step requires a non-empty MachineId.");
        if (!EmergencyImageRolloutPolicy.IsSupportedPuller(Puller))
            throw new ArgumentException($"Unsupported puller '{Puller}'. Allowed pullers: main, cn, dockerhub.");
    }
}

public sealed record EmergencyImageRolloutInput(
    string Image,
    List<List<EmergencyImageSyncStep>>? SyncStages = null,
    List<Guid>? RolloutMachineIds = null,
    bool PinDigest = true)
{
    public string NormalizedImage() => EmergencyImageRolloutPolicy.NormalizeImage(Image);

    public Guid[] GetReferencedMachineIds()
    {
        var seen = new HashSet<Guid>();
        var ordered = new List<Guid>();
        if (SyncStages != null)
        {
            foreach (var stage in SyncStages)
            {
                foreach (var step in stage)
                {
                    if (step.MachineId != Guid.Empty && seen.Add(step.MachineId))
                        ordered.Add(step.MachineId);
                }
            }
        }

        if (RolloutMachineIds != null)
        {
            foreach (var machineId in RolloutMachineIds)
            {
                if (machineId != Guid.Empty && seen.Add(machineId))
                    ordered.Add(machineId);
            }
        }

        return ordered.ToArray();
    }

    public void Validate()
    {
        if (!EmergencyImageRolloutPolicy.IsValidSingleImage(Image))
            throw new ArgumentException("Supply one concrete image name with an optional tag, such as aiursoft/nupkg:latest. Wildcards are prohibited.");

        var stageCount = SyncStages?.Count ?? 0;
        var rolloutCount = RolloutMachineIds?.Count ?? 0;
        if (stageCount == 0 && rolloutCount == 0)
            throw new ArgumentException("Specify at least one sync stage or one rollout machine.");
        if (stageCount > 16)
            throw new ArgumentException("At most 16 sync stages may be specified.");

        if (SyncStages != null)
        {
            for (var i = 0; i < SyncStages.Count; i++)
            {
                var stage = SyncStages[i];
                if (stage.Count == 0)
                    throw new ArgumentException($"Sync stage {i} must contain at least one step.");
                if (stage.Count > 32)
                    throw new ArgumentException($"Sync stage {i} may contain at most 32 steps.");

                var stageSeen = new HashSet<(Guid, string)>();
                foreach (var step in stage)
                {
                    step.Validate();
                    if (!stageSeen.Add((step.MachineId, step.Puller)))
                        throw new ArgumentException($"Duplicate sync step ({step.MachineId}, '{step.Puller}') in sync stage {i}.");
                }
            }
        }

        if (RolloutMachineIds != null)
        {
            if (RolloutMachineIds.Count > 64)
                throw new ArgumentException("At most 64 rollout machines may be specified.");
            foreach (var machineId in RolloutMachineIds)
            {
                if (machineId == Guid.Empty)
                    throw new ArgumentException("Each rollout machine ID must be a non-empty GUID.");
            }
        }
    }
}

public sealed record BoxPullerInspectDigestInput(string Image, string Puller = "dockerhub")
{
    public void Validate()
    {
        if (!EmergencyImageRolloutPolicy.IsValidSingleImage(Image))
            throw new ArgumentException("Supply one concrete image name with an optional tag, such as aiursoft/nupkg:latest.");
        if (Puller is not ("dockerhub" or "cn"))
            throw new ArgumentException("Select a Puller for digest inspection: dockerhub or cn.");
    }
}

// ReSharper disable NotAccessedPositionalProperty.Global
public sealed record BoxPullerInspectDigestResult(
    string Image,
    string PinnedDigest,
    string ContainerId,
    string Puller);

public sealed record SwarmRolloutImageInput(
    string Image,
    string? ExpectedDigest = null,
    int TimeoutSeconds = 180)
{
    public void Validate()
    {
        if (!EmergencyImageRolloutPolicy.IsValidSingleImage(Image))
            throw new ArgumentException("Supply one concrete image name with an optional tag, such as aiursoft/nupkg:latest.");
        if (ExpectedDigest != null && !EmergencyImageRolloutPolicy.IsValidSha256Digest(ExpectedDigest))
            throw new ArgumentException("ExpectedDigest must be a valid sha256:<64-hex> digest.");
        if (TimeoutSeconds is < 10 or > 600)
            throw new ArgumentException("Swarm rollout timeout must be between 10 and 600 seconds.");
    }
}

public sealed record SwarmRolloutServiceOutcome(
    string ServiceName,
    string ServiceId,
    string? RunningDigest,
    int RunningReplicas,
    int DesiredReplicas,
    bool Converged,
    string Status,
    string? Message = null);

public sealed record SwarmRolloutImageResult(
    string Image,
    List<SwarmRolloutServiceOutcome> Services);

public sealed record EmergencyImageSyncStepOutcome(
    int StageIndex,
    Guid MachineId,
    string? MachineName,
    string Puller,
    string Status,
    bool Busy,
    string? Message = null);

public sealed record EmergencyImageRolloutMachineOutcome(
    Guid MachineId,
    string? MachineName,
    string Status,
    List<SwarmRolloutServiceOutcome>? Services = null,
    string? Message = null);

public sealed record EmergencyImageRolloutResult(
    string Image,
    string? PinnedDigest,
    bool RequiresVerification,
    List<EmergencyImageSyncStepOutcome> SyncOutcomes,
    List<EmergencyImageRolloutMachineOutcome> RolloutOutcomes);
// ReSharper restore NotAccessedPositionalProperty.Global
