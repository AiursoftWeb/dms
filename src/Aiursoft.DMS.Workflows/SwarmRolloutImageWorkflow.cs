using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows.Operations;

namespace Aiursoft.DMS.Workflows;

public sealed class SwarmRolloutImageWorkflow(SwarmRolloutImageInput input, AgentEnvironment agent)
    : MachineWorkflow<SwarmRolloutImageInput, SwarmRolloutImageResult>(MachineWorkflows.SwarmRolloutImage, input)
{
    public override async Task<SwarmRolloutImageResult> ExecuteAsync(
        MachineWorkflowContext context,
        SwarmRolloutImageInput input,
        CancellationToken token)
    {
        input.Validate();
        var normalizedImage = EmergencyImageRolloutPolicy.NormalizeImage(input.Image);
        using var http = OperationOutput.Host(agent).CreateDockerClient();

        using var listResponse = await http.GetAsync("services", token);
        listResponse.EnsureSuccessStatusCode();
        using var listDoc = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync(token));

        var matchingServices = listDoc.RootElement.EnumerateArray()
            .Where(svc =>
            {
                var svcImage = svc.GetProperty("Spec").GetProperty("TaskTemplate").GetProperty("ContainerSpec").GetProperty("Image").GetString();
                return svcImage != null && ServiceImageMatches(svcImage, normalizedImage);
            })
            .Select(svc => svc.Clone())
            .OrderBy(svc => svc.GetProperty("Spec").GetProperty("Name").GetString(), StringComparer.Ordinal)
            .ToList();

        if (matchingServices.Count == 0)
        {
            await context.TraceAsync($"No local Swarm services matched image {normalizedImage}.");
            return new SwarmRolloutImageResult(normalizedImage, []);
        }

        var outcomes = new List<SwarmRolloutServiceOutcome>(matchingServices.Count);
        foreach (var service in matchingServices)
        {
            outcomes.Add(await RolloutServiceAsync(context, http, service, input, token));
        }

        return new SwarmRolloutImageResult(normalizedImage, outcomes);
    }

    private async Task<SwarmRolloutServiceOutcome> RolloutServiceAsync(
        MachineWorkflowContext context,
        HttpClient http,
        JsonElement service,
        SwarmRolloutImageInput input,
        CancellationToken token)
    {
        var id = service.GetProperty("ID").GetString()!;
        var name = service.GetProperty("Spec").GetProperty("Name").GetString()!;
        var previousVersion = service.GetProperty("Version").GetProperty("Index").GetInt64();
        var spec = service.GetProperty("Spec");

        var mode = spec.GetProperty("Mode");
        var isGlobal = mode.TryGetProperty("Global", out _);
        var desiredReplicas = !isGlobal && mode.TryGetProperty("Replicated", out var rep)
            ? rep.GetProperty("Replicas").GetInt32()
            : 0;
        if (!isGlobal && desiredReplicas < 1)
        {
            await context.TraceAsync($"Skipping scaled-to-zero service {name} ({id}).");
            return new SwarmRolloutServiceOutcome(name, id, null, 0, 0, true, "Skipped", "Service is scaled to 0 replicas.");
        }

        var taskTemplate = spec.GetProperty("TaskTemplate");
        var currentForceUpdate = taskTemplate.TryGetProperty("ForceUpdate", out var fu) && fu.ValueKind == JsonValueKind.Number
            ? fu.GetInt64()
            : 0L;
        var targetForceUpdate = checked(currentForceUpdate + 1);

        var initialTasks = await ReadTasksAsync(http, id, token);
        var preRestartRunningTaskIds = initialTasks
            .Where(t => t.GetProperty("DesiredState").GetString() == "running")
            .Select(t => t.GetProperty("ID").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        var specNode = JsonNode.Parse(spec.GetRawText())!.AsObject();
        var taskTemplateNode = specNode["TaskTemplate"]!.AsObject();
        var containerSpecNode = taskTemplateNode["ContainerSpec"]!.AsObject();
        var currentImage = containerSpecNode["Image"]!.GetValue<string>();
        var targetSpecImage = BuildTargetSpecImage(currentImage, input.ExpectedDigest);
        containerSpecNode["Image"] = targetSpecImage;
        taskTemplateNode["ForceUpdate"] = targetForceUpdate;

        await context.TraceAsync($"Triggering Swarm image rollout for {name} ({id}, version {previousVersion}, image '{currentImage}' -> '{targetSpecImage}', ForceUpdate {currentForceUpdate} -> {targetForceUpdate}).");
        token.ThrowIfCancellationRequested();
        using var updateResponse = await http.PostAsJsonAsync(BuildUpdateServiceUri(id, previousVersion), specNode, token);
        updateResponse.EnsureSuccessStatusCode();

        var deadline = DateTimeOffset.UtcNow.AddSeconds(input.TimeoutSeconds);
        JsonElement currentService;
        JsonElement[] currentTasks;
        do
        {
            currentService = await InspectServiceAsync(http, id, token);
            currentTasks = await ReadTasksAsync(http, id, token);

            if (currentService.TryGetProperty("UpdateStatus", out var updateStatus)
                && updateStatus.ValueKind == JsonValueKind.Object
                && updateStatus.TryGetProperty("State", out var stateEl)
                && stateEl.GetString() is "paused" or "rollback_started" or "rollback_paused" or "rollback_completed")
            {
                var runningTasks = CountRunningTasks(currentTasks);
                var digest = ReadRunningDigest(currentTasks, currentService);
                return new SwarmRolloutServiceOutcome(
                    name, id, digest, runningTasks, isGlobal ? runningTasks : desiredReplicas, false,
                    "Failed", $"Swarm update halted with UpdateStatus.State='{stateEl.GetString()}'.");
            }

            if (SwarmOperations.RollingRestartConverged(currentService, currentTasks, previousVersion, targetForceUpdate, preRestartRunningTaskIds))
            {
                var runningTasks = CountRunningTasks(currentTasks);
                var digest = ReadRunningDigest(currentTasks, currentService);
                if (!string.IsNullOrWhiteSpace(input.ExpectedDigest) &&
                    !string.Equals(digest, input.ExpectedDigest, StringComparison.OrdinalIgnoreCase))
                {
                    var mismatchMessage = $"Service converged with digest '{digest ?? "(none)"}' instead of expected '{input.ExpectedDigest}'.";
                    await context.TraceAsync($"Service {name} digest mismatch: {mismatchMessage}", "error");
                    return new SwarmRolloutServiceOutcome(
                        name, id, digest, runningTasks, isGlobal ? runningTasks : desiredReplicas, false,
                        "NeedsVerification", mismatchMessage);
                }

                await context.TraceAsync($"Service {name} converged ({runningTasks}/{(isGlobal ? runningTasks : desiredReplicas)} running, digest={digest ?? "unpinned"}).");
                return new SwarmRolloutServiceOutcome(
                    name, id, digest, runningTasks, isGlobal ? runningTasks : desiredReplicas, true,
                    "Succeeded", "Converged with replacement tasks running.");
            }

            await Task.Delay(1000, token);
        } while (DateTimeOffset.UtcNow < deadline);

        var finalRunning = CountRunningTasks(currentTasks);
        var finalDigest = ReadRunningDigest(currentTasks, currentService);
        return new SwarmRolloutServiceOutcome(
            name, id, finalDigest, finalRunning, isGlobal ? finalRunning : desiredReplicas, false,
            "NeedsVerification", $"Swarm update did not converge within {input.TimeoutSeconds}s.");
    }

    private static async Task<JsonElement> InspectServiceAsync(HttpClient http, string serviceId, CancellationToken token)
    {
        using var response = await http.GetAsync($"services/{Uri.EscapeDataString(serviceId)}", token);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        return doc.RootElement.Clone();
    }

    private static async Task<JsonElement[]> ReadTasksAsync(HttpClient http, string serviceId, CancellationToken token)
    {
        var filter = Uri.EscapeDataString(JsonSerializer.Serialize(new { service = new[] { serviceId } }));
        using var response = await http.GetAsync("tasks?filters=" + filter, token);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        return doc.RootElement.EnumerateArray().Select(t => t.Clone()).ToArray();
    }

    private static int CountRunningTasks(JsonElement[] tasks) =>
        tasks.Count(t =>
            t.GetProperty("DesiredState").GetString() == "running" &&
            t.GetProperty("Status").GetProperty("State").GetString() == "running");

    private static string? ReadRunningDigest(JsonElement[] tasks, JsonElement service)
    {
        var taskImage = tasks
            .Where(t => t.GetProperty("DesiredState").GetString() == "running" &&
                        t.GetProperty("Status").GetProperty("State").GetString() == "running")
            .Select(t => t.GetProperty("Spec").GetProperty("ContainerSpec").GetProperty("Image").GetString())
            .FirstOrDefault(img => ExtractDigest(img) != null);
        if (taskImage != null)
            return ExtractDigest(taskImage);
        var specImage = service.GetProperty("Spec").GetProperty("TaskTemplate").GetProperty("ContainerSpec").GetProperty("Image").GetString();
        return ExtractDigest(specImage);
    }

    internal static string BuildUpdateServiceUri(string serviceId, long previousVersion) =>
        $"services/{Uri.EscapeDataString(serviceId)}/update?version={previousVersion}&registryAuthFrom=previous-spec";

    internal static string BuildTargetSpecImage(string currentServiceImage, string? expectedDigest)
    {
        var at = currentServiceImage.IndexOf('@');
        var stripped = at >= 0 ? currentServiceImage[..at] : currentServiceImage;
        return string.IsNullOrWhiteSpace(expectedDigest) ? stripped : $"{stripped}@{expectedDigest}";
    }

    internal static string? ExtractDigest(string? image)
    {
        if (string.IsNullOrWhiteSpace(image)) return null;
        var at = image.IndexOf('@');
        return at >= 0 ? image[(at + 1)..] : null;
    }

    internal static bool ServiceImageMatches(string serviceImage, string normalizedTargetImage)
    {
        var withoutDigest = serviceImage.Contains('@') ? serviceImage[..serviceImage.IndexOf('@')] : serviceImage;
        var firstSlash = withoutDigest.IndexOf('/');
        string repoAndTag;
        if (firstSlash > 0)
        {
            var firstSegment = withoutDigest[..firstSlash];
            var isRegistry = firstSegment.Contains('.') || firstSegment.Contains(':') ||
                             string.Equals(firstSegment, "localhost", StringComparison.OrdinalIgnoreCase);
            repoAndTag = isRegistry ? withoutDigest[(firstSlash + 1)..] : withoutDigest;
        }
        else
        {
            repoAndTag = withoutDigest;
        }

        var normalizedService = EmergencyImageRolloutPolicy.NormalizeImage(repoAndTag);
        return string.Equals(normalizedService, normalizedTargetImage, StringComparison.OrdinalIgnoreCase);
    }
}
