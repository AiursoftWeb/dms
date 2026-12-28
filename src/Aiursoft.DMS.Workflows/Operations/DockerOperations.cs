using System.Globalization;
using System.Text.Json;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Workflows.Operations;

public static partial class DockerOperations
{
    public static string[] Arguments(params string[] arguments) => ["--host", "unix:///var/run/docker.sock", .. arguments];
    public static async Task<JsonElement> ReadContainerAsync(MachineWorkflowContext context, string container, AgentEnvironment agent, CancellationToken token)
    {
        new DockerContainerInput(container).Validate();
        var result = await OperationOutput.CommandAsync(context, agent, "docker", Arguments("container", "inspect", container), token, traceOutput: false);
        using var document = JsonDocument.Parse(result.Output);
        if (document.RootElement.GetArrayLength() != 1 || document.RootElement[0].GetProperty("Id").GetString() != container) throw new InvalidDataException("The container identity changed.");
        return document.RootElement[0].Clone();
    }
    public static object ContainerProjection(JsonElement value)
    {
        var state = value.GetProperty("State");
        return new
        {
            Id = value.GetProperty("Id").GetString(), Name = value.GetProperty("Name").GetString(),
            ImageId = value.GetProperty("Image").GetString(), RequestedImage = value.GetProperty("Config").GetProperty("Image").GetString(),
            Status = state.GetProperty("Status").GetString(), Running = state.GetProperty("Running").GetBoolean(),
            ExitCode = state.GetProperty("ExitCode").GetInt32(), OomKilled = state.GetProperty("OOMKilled").GetBoolean(),
            Error = state.GetProperty("Error").GetString(), StartedAt = state.GetProperty("StartedAt").GetString(), FinishedAt = state.GetProperty("FinishedAt").GetString(),
            RestartCount = value.GetProperty("RestartCount").GetInt32(),
            Health = state.TryGetProperty("Health", out var health) ? health.GetProperty("Status").GetString() : "not-configured",
            Mounts = value.GetProperty("Mounts").EnumerateArray().Select(m => new
            {
                Type = m.GetProperty("Type").GetString(), Source = m.GetProperty("Source").GetString(),
                Destination = m.GetProperty("Destination").GetString(), ReadWrite = m.GetProperty("RW").GetBoolean()
            }).ToArray(), SwarmService = SwarmService(value)
        };
    }
    public static string? SwarmService(JsonElement value) =>
        value.GetProperty("Config").TryGetProperty("Labels", out var labels) && labels.ValueKind == JsonValueKind.Object
        && labels.TryGetProperty("com.docker.swarm.service.id", out var service) ? service.GetString() : null;

    public static string? SwarmServiceName(JsonElement value) =>
        value.GetProperty("Config").TryGetProperty("Labels", out var labels) && labels.ValueKind == JsonValueKind.Object
        && labels.TryGetProperty("com.docker.swarm.service.name", out var service) ? service.GetString() : null;

    public static async Task<OperationResult> InspectAsync(MachineWorkflowContext context, DockerContainerInput input, AgentEnvironment agent, CancellationToken token)
    {
        input.Validate(); var value = await ReadContainerAsync(context, input.Container, agent, token);
        return await OperationOutput.ReportAsync(context, "Container identity and runtime state collected; environment values are excluded.", ContainerProjection(value));
    }
    public static async Task<OperationResult> StatsSampleAsync(MachineWorkflowContext context, SampleInput input, AgentEnvironment agent, CancellationToken token)
    {
        input.Validate();
        return await PerformanceOperations.SampleAsync(context, input, async sampling =>
        {
            var result = await OperationOutput.CommandAsync(context, agent, "docker", Arguments("stats", "--no-stream", "--no-trunc", "--format", "{{json .}}"), sampling, traceOutput: false);
            var rows = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (rows.Length > input.Limit) await context.WarningAsync($"Container sample contains {rows.Length} rows; only {input.Limit} are included.");
            return new { Containers = rows.Take(input.Limit).Select(l => JsonSerializer.Deserialize<JsonElement>(l)).ToArray(), TotalObserved = rows.Length };
        }, token);
    }
    public static async Task<OperationResult> EventsAsync(MachineWorkflowContext context, ContainerEventsInput input, AgentEnvironment agent, CancellationToken token)
    {
        input.Validate(); var end = input.Until ?? DateTimeOffset.UtcNow; var start = input.Since ?? end.AddHours(-24); OperationValidation.Window(start, end);
        var result = await OperationOutput.CommandAsync(context, agent, "docker", Arguments("events", "--since", start.ToString("O", CultureInfo.InvariantCulture),
            "--until", end.ToString("O", CultureInfo.InvariantCulture), "--filter", "container=" + input.Container,
            "--format", "{{.TimeNano}}\t{{.Type}}\t{{.Action}}\t{{.Actor.ID}}\t{{index .Actor.Attributes \"exitCode\"}}"), token, traceOutput: false);
        var rows = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return await OperationOutput.ReportAsync(context, "Available Docker event history collected; daemon history is bounded and may not cover the entire requested window.", new { input.Container, Since = start, Until = end, Events = rows.Take(input.Limit).ToArray(), TotalAvailable = rows.Length }, rows.Length <= input.Limit);
    }
    public static async Task<OperationResult> DiagnoseStartupAsync(MachineWorkflowContext context, DockerContainerInput input, AgentEnvironment agent, CancellationToken token)
    {
        input.Validate(); var failures = 0;
        await context.CallAsync(OperationsWorkflows.DockerInspect, input, token);
        try { await context.CallAsync(MachineWorkflows.DockerLogs, new DockerLogsInput(input.Container, 200), token); }
        catch (ChildWorkflowException) { failures++; await context.WarningAsync("Container logs could not be collected; inspect the failed child."); }
        try { await context.CallAsync(OperationsWorkflows.DockerEvents, new ContainerEventsInput(input.Container), token); }
        catch (ChildWorkflowException) { failures++; await context.WarningAsync("Container events could not be collected; inspect the failed child."); }
        var value = await ReadContainerAsync(context, input.Container, agent, token); var state = value.GetProperty("State");
        var health = state.TryGetProperty("Health", out var h) ? h.GetProperty("Status").GetString() : "not-configured";
        return await OperationOutput.ReportAsync(context, "Startup evidence assembled in the child workflow traces.", new
        {
            State = ContainerProjection(value), Reasons = new
            {
                DockerError = state.GetProperty("Error").GetString(), OomKilled = state.GetProperty("OOMKilled").GetBoolean(),
                ExitCode = state.GetProperty("ExitCode").GetInt32(), Health = health,
                Interpretation = "Exit codes, daemon errors and child logs are evidence; Running without a healthcheck does not prove application readiness."
            }
        }, failures == 0);
    }
    public static Task<OperationResult> StopAsync(MachineWorkflowContext context, ContainerActionInput input, AgentEnvironment agent, CancellationToken token)
    {
        input.Validate(); return ChangeAsync(context, input.Container, "stop", input.TimeoutSeconds, agent, token);
    }
    public static Task<OperationResult> StartAsync(MachineWorkflowContext context, DockerContainerInput input, AgentEnvironment agent, CancellationToken token)
    {
        input.Validate(); return ChangeAsync(context, input.Container, "start", 30, agent, token);
    }
    public static Task<OperationResult> RestartAsync(MachineWorkflowContext context, ContainerActionInput input, AgentEnvironment agent, CancellationToken token)
    {
        input.Validate(); return ChangeAsync(context, input.Container, "restart", input.TimeoutSeconds, agent, token);
    }
    public static async Task<OperationResult> SystemDfAsync(MachineWorkflowContext context,
        DockerSystemDfInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        input.Validate();
        var categories = await ReadSystemDiskUsageRowsAsync(context, agent, token);
        object? details = null;
        var complete = true;

        if (input.Verbose)
        {
            var verboseResult = await OperationOutput.CommandAsync(context,
                agent,
                "docker",
                Arguments("system", "df", "--verbose", "--format", "{{json .}}"),
                token,
                traceOutput: false);
            try
            {
                using var document = JsonDocument.Parse(verboseResult.Output);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var sections = new Dictionary<string, object>(StringComparer.Ordinal);
                    foreach (var property in document.RootElement.EnumerateObject())
                    {
                        if (property.Value.ValueKind == JsonValueKind.Array)
                        {
                            var total = property.Value.GetArrayLength();
                            var truncated = total > input.Limit;
                            if (truncated)
                            {
                                complete = false;
                                await context.WarningAsync($"Docker system df section '{property.Name}' has {total} items; only {input.Limit} are included.");
                            }

                            sections[property.Name] = new
                            {
                                TotalCount = total,
                                Truncated = truncated,
                                Items = property.Value.EnumerateArray().Take(input.Limit).Select(e => e.Clone()).ToArray()
                            };
                        }
                        else
                        {
                            sections[property.Name] = property.Value.Clone();
                        }
                    }

                    details = sections;
                }
            }
            catch (JsonException)
            {
                complete = false;
                await context.WarningAsync("Docker system df --verbose did not return structured JSON; returning summary categories only.");
            }
        }

        var summary = $"Docker storage usage collected across {categories.Length} categories.";
        return await OperationOutput.ReportAsync(context,
            summary,
            new
            {
                input.Verbose,
                input.Limit,
                Categories = categories,
                Details = details
            },
            complete);
    }

    public static async Task<OperationResult> ImagePruneAsync(MachineWorkflowContext context,
        DockerImagePruneInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        input.Validate();
        var before = FindDiskUsageCategory(await ReadSystemDiskUsageRowsAsync(context, agent, token), "Images");
        List<string> args = ["image", "prune", "--force"];
        if (input.All) args.Add("--all");
        if (input.Until != null)
        {
            args.Add("--filter");
            args.Add("until=" + input.Until);
        }

        var prune = await OperationOutput.CommandAsync(context,
            agent,
            "docker",
            Arguments(args.ToArray()),
            token,
            change: true,
            seconds: 300);
        var after = FindDiskUsageCategory(await ReadSystemDiskUsageRowsAsync(context, agent, token), "Images");

        var deletedCount = 0;
        var untaggedCount = 0;
        string? reclaimedSpace = null;
        foreach (var rawLine in prune.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("deleted:", StringComparison.OrdinalIgnoreCase)) deletedCount++;
            else if (line.StartsWith("untagged:", StringComparison.OrdinalIgnoreCase)) untaggedCount++;
            else if (TryParseReclaimedSpace(line, out var reclaimed)) reclaimedSpace = reclaimed;
        }

        var summary = string.IsNullOrWhiteSpace(reclaimedSpace)
            ? "Docker image prune completed."
            : $"Docker image prune completed; reclaimed {reclaimedSpace}.";
        return await OperationOutput.ReportAsync(context,
            summary,
            new
            {
                input.All,
                input.Until,
                DeletedCount = deletedCount,
                UntaggedCount = untaggedCount,
                ReclaimedSpace = reclaimedSpace,
                ImagesBefore = before,
                ImagesAfter = after
            });
    }

    public static async Task<OperationResult> BuilderPruneAsync(MachineWorkflowContext context,
        DockerBuilderPruneInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        input.Validate();
        var before = FindDiskUsageCategory(await ReadSystemDiskUsageRowsAsync(context, agent, token), "Build Cache");
        List<string> args = ["builder", "prune", "--force"];
        if (input.All) args.Add("--all");
        if (input.Until != null)
        {
            args.Add("--filter");
            args.Add("until=" + input.Until);
        }

        if (input.KeepStorage != null)
        {
            args.Add("--keep-storage");
            args.Add(input.KeepStorage);
        }

        var prune = await OperationOutput.CommandAsync(context,
            agent,
            "docker",
            Arguments(args.ToArray()),
            token,
            change: true,
            seconds: 300);
        var after = FindDiskUsageCategory(await ReadSystemDiskUsageRowsAsync(context, agent, token), "Build Cache");

        string? reclaimedSpace = null;
        foreach (var rawLine in prune.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (TryParseReclaimedSpace(line, out var reclaimed)) reclaimedSpace = reclaimed;
        }

        var summary = string.IsNullOrWhiteSpace(reclaimedSpace)
            ? "Docker build cache prune completed."
            : $"Docker build cache prune completed; reclaimed {reclaimedSpace}.";
        return await OperationOutput.ReportAsync(context,
            summary,
            new
            {
                input.All,
                input.Until,
                input.KeepStorage,
                ReclaimedSpace = reclaimedSpace,
                BuildCacheBefore = before,
                BuildCacheAfter = after
            });
    }

    public static async Task<OperationResult> ContainerPruneAsync(MachineWorkflowContext context,
        DockerContainerPruneInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        input.Validate();
        var before = FindDiskUsageCategory(await ReadSystemDiskUsageRowsAsync(context, agent, token), "Containers");
        List<string> args = ["container", "prune", "--force"];
        if (input.Until != null)
        {
            args.Add("--filter");
            args.Add("until=" + input.Until);
        }

        var prune = await OperationOutput.CommandAsync(context,
            agent,
            "docker",
            Arguments(args.ToArray()),
            token,
            change: true,
            seconds: 300);
        var after = FindDiskUsageCategory(await ReadSystemDiskUsageRowsAsync(context, agent, token), "Containers");

        var deletedCount = 0;
        var inDeletedSection = false;
        string? reclaimedSpace = null;
        foreach (var rawLine in prune.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Equals("Deleted Containers:", StringComparison.OrdinalIgnoreCase))
            {
                inDeletedSection = true;
                continue;
            }

            if (TryParseReclaimedSpace(line, out var reclaimed))
            {
                reclaimedSpace = reclaimed;
                inDeletedSection = false;
                continue;
            }

            if (inDeletedSection && line.Length is >= 12 and <= 64 && line.All(Uri.IsHexDigit))
                deletedCount++;
        }

        var summary = string.IsNullOrWhiteSpace(reclaimedSpace)
            ? "Docker container prune completed."
            : $"Docker container prune completed; reclaimed {reclaimedSpace}.";
        return await OperationOutput.ReportAsync(context,
            summary,
            new
            {
                input.Until,
                DeletedCount = deletedCount,
                ReclaimedSpace = reclaimedSpace,
                ContainersBefore = before,
                ContainersAfter = after
            });
    }

    private static bool TryParseReclaimedSpace(string line, out string? reclaimedSpace)
    {
        const string totalReclaimedPrefix = "Total reclaimed space:";
        const string totalPrefix = "Total:";
        if (line.StartsWith(totalReclaimedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            reclaimedSpace = line[totalReclaimedPrefix.Length..].Trim();
            return !string.IsNullOrWhiteSpace(reclaimedSpace);
        }

        if (line.StartsWith(totalPrefix, StringComparison.OrdinalIgnoreCase))
        {
            reclaimedSpace = line[totalPrefix.Length..].Trim();
            return !string.IsNullOrWhiteSpace(reclaimedSpace);
        }

        reclaimedSpace = null;
        return false;
    }

    private static async Task<JsonElement[]> ReadSystemDiskUsageRowsAsync(MachineWorkflowContext context,
        AgentEnvironment agent,
        CancellationToken token)
    {
        var result = await OperationOutput.CommandAsync(context,
            agent,
            "docker",
            Arguments("system", "df", "--format", "{{json .}}"),
            token,
            traceOutput: false);
        List<JsonElement> rows = [];
        foreach (var line in result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                    rows.Add(document.RootElement.Clone());
            }
            catch (JsonException)
            {
                // Ignore non-JSON diagnostic lines and fall back to parsed rows only.
            }
        }

        return rows.ToArray();
    }

    private static JsonElement? FindDiskUsageCategory(JsonElement[] rows, string typeName)
    {
        foreach (var row in rows)
        {
            if (row.TryGetProperty("Type", out var type) &&
                string.Equals(type.GetString(), typeName, StringComparison.OrdinalIgnoreCase))
                return row;
        }

        return null;
    }
    private static async Task<OperationResult> ChangeAsync(MachineWorkflowContext context, string container, string action, int timeout, AgentEnvironment agent, CancellationToken token)
    {
        var before = await ReadContainerAsync(context, container, agent, token);
        if (SwarmService(before) != null)
        {
            var swarmAction = action == "restart" ? "rolling-restart" : action;
            var serviceName = SwarmServiceName(before);
            var hint = string.IsNullOrWhiteSpace(serviceName)
                ? $"Use 'dms machine swarm service {swarmAction}' instead."
                : $"Use 'dms machine swarm service {swarmAction} --service {serviceName}' instead.";
            throw new ArgumentException($"This container is a Swarm task. {hint}");
        }
        List<string> args = [action]; if (action != "start") args.AddRange(["--timeout", timeout.ToString(CultureInfo.InvariantCulture)]); args.Add(container);
        await OperationOutput.CommandAsync(context, agent, "docker", Arguments(args.ToArray()), token, change: true, seconds: timeout + 30);
        var after = await ReadContainerAsync(context, container, agent, token);
        var expected = after.GetProperty("State").GetProperty("Running").GetBoolean() == (action != "stop");
        return await OperationOutput.ReportAsync(context, expected ? "Container reached the requested running state." : "Container did not retain the requested state.", ContainerProjection(after), expected);
    }
}
