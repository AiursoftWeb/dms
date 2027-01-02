using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace Aiursoft.DMS.Contracts;

public static class EmergencyImageRolloutTargets
{
    public const string DockerHub = "dockerhub";
    public const string Cn = "cn";
    public const string Global = "global";
    public const string Hl = "hl";
    public const string Moog = "moog";

    public static readonly string[] All = [DockerHub, Cn, Global, Hl];
    public static readonly string[] Supported = [DockerHub, Cn, Global, Hl, Moog];
}

public static partial class EmergencyImageRolloutPolicy
{
    // Mirrors the explicit 53-item public whitelist in BoxForProart/stage3/images/puller_dockerhub/entry.sh.
    // Private/internal images (such as aiursoft/internalimages/*, charter, rms, rms-scanner, esrpsign, fmc, musicexam, wechatexam) MUST NEVER be added here.
    public static readonly FrozenSet<string> PublicDockerHubWhitelist = new[]
    {
        "aiursoft/agentbot:latest",
        "aiursoft/aimer-blog:latest",
        "aiursoft/aiurdrive:latest",
        "aiursoft/alertcenter:latest",
        "aiursoft/anduinoshome:latest",
        "aiursoft/anduinosofflinebundles:latest",
        "aiursoft/apkg:latest",
        "aiursoft/asr-api:latest",
        "aiursoft/badgeproxy:latest",
        "aiursoft/chessserver:latest",
        "aiursoft/cloudflare_analytics_collector:latest",
        "aiursoft/corphome:latest",
        "aiursoft/cpprunner:latest",
        "aiursoft/dms:latest",
        "aiursoft/docsviewer:latest",
        "aiursoft/dotnetwatchdog:latest",
        "aiursoft/edgeneko-blog:latest",
        "aiursoft/employeecenter:latest",
        "aiursoft/eventsrecorder:latest",
        "aiursoft/fissssssh-blog:latest",
        "aiursoft/folderagent:latest",
        "aiursoft/gateway:latest",
        "aiursoft/gitmirrorserver:latest",
        "aiursoft/howtocookviewer:latest",
        "aiursoft/kahla:latest",
        "aiursoft/kanban:latest",
        "aiursoft/licenseserver:latest",
        "aiursoft/lighthappier:latest",
        "aiursoft/logwatchdog:latest",
        "aiursoft/manhours:latest",
        "aiursoft/markitdown:latest",
        "aiursoft/marktohtml:latest",
        "aiursoft/moongladepure:latest",
        "aiursoft/moongladev2:latest",
        "aiursoft/musictools:latest",
        "aiursoft/nopkg:latest",
        "aiursoft/nugetninja:latest",
        "aiursoft/nupkg:latest",
        "aiursoft/ollamagateway:latest",
        "aiursoft/pipelinewatchdog:latest",
        "aiursoft/polls:latest",
        "aiursoft/pysyncer:latest",
        "aiursoft/s360:latest",
        "aiursoft/shepherd-140fixed:latest",
        "aiursoft/stathub:latest",
        "aiursoft/static:latest",
        "aiursoft/swarm-watchdog:latest",
        "aiursoft/template:latest",
        "aiursoft/tracer:latest",
        "aiursoft/translate:latest",
        "aiursoft/uistack:latest",
        "aiursoft/warp:latest",
        "aiursoft/whisperx:latest"
    }.ToFrozenSet(StringComparer.Ordinal);

    public static bool IsValidSingleImage(string? image) =>
        !string.IsNullOrWhiteSpace(image) && ImageNameRegex().IsMatch(image);

    public static string NormalizeImage(string image)
    {
        var lastSlash = image.LastIndexOf('/');
        var hasTag = image.IndexOf(':', lastSlash + 1) >= 0;
        return hasTag ? image : $"{image}:latest";
    }

    public static bool IsInternalImagesRepository(string image) =>
        image.StartsWith("aiursoft/internalimages/", StringComparison.OrdinalIgnoreCase);

    public static bool IsPublicDockerHubWhitelisted(string image) =>
        IsValidSingleImage(image) &&
        !IsInternalImagesRepository(image) &&
        PublicDockerHubWhitelist.Contains(NormalizeImage(image));

    public static bool IsValidSha256Digest(string? digest) =>
        !string.IsNullOrWhiteSpace(digest) && Sha256DigestRegex().IsMatch(digest);

    [GeneratedRegex(@"\A(?=.{1,255}\z)[a-z0-9]+(?:[._-][a-z0-9]+)*(?:/[a-z0-9]+(?:[._-][a-z0-9]+)*)*(?::[A-Za-z0-9_][A-Za-z0-9_.-]{0,127})?\z")]
    private static partial Regex ImageNameRegex();

    [GeneratedRegex(@"\Asha256:[0-9a-f]{64}\z")]
    private static partial Regex Sha256DigestRegex();
}

public sealed record EmergencyImageRolloutInput(
    string Image,
    string[]? Targets = null,
    bool TriggerSwarmUpdate = true)
{
    public string NormalizedImage() => EmergencyImageRolloutPolicy.NormalizeImage(Image);

    public string[] ResolveTargets()
    {
        if (Targets == null || Targets.Length == 0)
            return [.. EmergencyImageRolloutTargets.All];

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var resolved = new List<string>(Targets.Length);
        foreach (var raw in Targets)
        {
            if (string.IsNullOrWhiteSpace(raw))
                throw new ArgumentException("Target name must not be empty. Allowed targets: dockerhub, cn, global, hl, moog.");
            var normalized = raw.Trim().ToLowerInvariant();
            if (!EmergencyImageRolloutTargets.Supported.Contains(normalized, StringComparer.Ordinal))
                throw new ArgumentException($"Unknown rollout target '{raw}'. Allowed targets: dockerhub, cn, global, hl, moog.");
            if (seen.Add(normalized))
                resolved.Add(normalized);
        }

        return resolved.ToArray();
    }

    public void Validate()
    {
        if (!EmergencyImageRolloutPolicy.IsValidSingleImage(Image))
            throw new ArgumentException("Supply one concrete image name with an optional tag, such as aiursoft/nupkg:latest. Wildcards are prohibited.");

        var targets = ResolveTargets();
        var touchesPublicDockerHubChain = targets.Any(t =>
            t is EmergencyImageRolloutTargets.DockerHub or EmergencyImageRolloutTargets.Global or EmergencyImageRolloutTargets.Hl);

        if (touchesPublicDockerHubChain)
        {
            if (EmergencyImageRolloutPolicy.IsInternalImagesRepository(Image))
                throw new ArgumentException($"Refusing to roll out internal image '{Image}' to public Docker Hub or public downstream targets.");

            if (!EmergencyImageRolloutPolicy.IsPublicDockerHubWhitelisted(Image))
                throw new ArgumentException($"Image '{NormalizedImage()}' is not in the public Docker Hub rollout whitelist.");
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
            throw new ArgumentException("Select a Proart Puller for digest inspection: dockerhub or cn.");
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

public sealed record EmergencyImageRolloutNodeOutcome(
    string Target,
    Guid? MachineId,
    string? MachineName,
    string PullerStatus,
    bool Busy,
    string? SwarmStatus = null,
    List<SwarmRolloutServiceOutcome>? Services = null,
    string? Message = null);

public sealed record EmergencyImageRolloutResult(
    string Image,
    string? PinnedDigest,
    bool TriggerSwarmUpdate,
    bool RequiresVerification,
    List<EmergencyImageRolloutNodeOutcome> Outcomes);
// ReSharper restore NotAccessedPositionalProperty.Global
