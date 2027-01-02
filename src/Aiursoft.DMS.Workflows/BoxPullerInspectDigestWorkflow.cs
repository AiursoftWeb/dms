using System.Text.Json;
using System.Text.RegularExpressions;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Workflows;

public sealed partial class BoxPullerInspectDigestWorkflow(
    BoxPullerInspectDigestInput input,
    string dockerExecutable = "/usr/bin/docker")
    : MachineWorkflow<BoxPullerInspectDigestInput, BoxPullerInspectDigestResult>(MachineWorkflows.BoxPullerInspectDigest, input)
{
    internal const string InspectScript = """
        set -eu
        regctl_bin="${REGCTL_BIN:-/usr/local/bin/regctl}"
        if [ ! -x "$regctl_bin" ]; then
            echo 'regctl is not available inside the selected Puller container.' >&2
            exit 78
        fi
        from_registry="${FROM_REGISTRY:-hub.aiursoft.com}"
        if [ -n "${DOCKER_USERNAME:-}" ] && [ -n "${DOCKER_PASSWORD:-}" ]; then
            printf '%s\n' "$DOCKER_PASSWORD" | "$regctl_bin" registry login "${from_registry%/}" -u "$DOCKER_USERNAME" --pass-stdin >/dev/null 2>&1
        fi
        exec "$regctl_bin" image digest "${from_registry%/}/$1"
        """;

    public override async Task<BoxPullerInspectDigestResult> ExecuteAsync(
        MachineWorkflowContext context,
        BoxPullerInspectDigestInput input,
        CancellationToken token)
    {
        input.Validate();
        var normalizedImage = EmergencyImageRolloutPolicy.NormalizeImage(input.Image);
        var service = input.Puller == "cn" ? "puller_downloader_cn" : "puller_downloader_dockerhub";

        var discovery = JsonSerializer.Deserialize<ProcessResult>(await context.CallAsync(new ProcessWorkflow(
            dockerExecutable,
            ["--host", "unix:///var/run/docker.sock", "ps", "--no-trunc", "--filter", $"label=com.docker.swarm.service.name={service}", "--format", "{{.ID}}"],
            captureOutput: true), token))!;
        var containers = discovery.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (containers.Length != 1 || !ContainerId().IsMatch(containers[0]))
            throw new InvalidOperationException($"Expected exactly one running local {service} container for digest inspection.");

        var container = containers[0];
        await context.TraceAsync($"Inspecting pinned manifest digest for {normalizedImage} via {service} ({container}).");
        var inspect = JsonSerializer.Deserialize<ProcessResult>(await context.CallAsync(new ProcessWorkflow(
            dockerExecutable,
            ["--host", "unix:///var/run/docker.sock", "exec", container, "/bin/sh", "-c", InspectScript, "dms-digest", normalizedImage],
            captureOutput: true), token))!;

        var digest = inspect.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (string.IsNullOrWhiteSpace(digest) || !Sha256Digest().IsMatch(digest))
            throw new InvalidDataException($"Registry returned an invalid manifest digest for '{normalizedImage}': '{digest ?? "(empty)"}'.");

        await context.TraceAsync($"Pinned {normalizedImage} to {digest}.");
        return new BoxPullerInspectDigestResult(normalizedImage, digest, container, input.Puller);
    }

    [GeneratedRegex(@"\A[0-9a-f]{64}\z")]
    private static partial Regex ContainerId();

    [GeneratedRegex(@"\Asha256:[0-9a-f]{64}\z")]
    private static partial Regex Sha256Digest();
}
