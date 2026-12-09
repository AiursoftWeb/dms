using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows.Operations;

namespace Aiursoft.DMS.Workflows;

public sealed partial class BoxDeployStackWorkflow(
    BoxDeployStackInput input,
    AgentEnvironment? agent = null,
    string root = "/swarm-vol",
    string git = "/usr/bin/git",
    string gitConfigurationPath = BoxGitConfiguration.FilePath,
    int pollIntervalMs = 1000,
    int settleWindowMs = 2000)
    : MachineWorkflow<BoxDeployStackInput, BoxDeployStackResult>(MachineWorkflows.BoxDeployStack, input)
{
    private const int MaxComposeBytes = 1024 * 1024;
    private const int MaxEnvBytes = 128 * 1024;
    private static readonly UTF8Encoding Utf8Strict = new(false, true);

    private readonly record struct UpdateStatusSnapshot(string? State, string? Message, string? StartedAt, string? CompletedAt);

    private sealed record PreDeployServiceSnapshot(
        long VersionIndex,
        UpdateStatusSnapshot UpdateStatus,
        HashSet<string> KnownProblemTaskIds);

    public override async Task<BoxDeployStackResult> ExecuteAsync(MachineWorkflowContext context, BoxDeployStackInput value, CancellationToken token)
    {
        value.Validate();
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Box deployment requires Linux.");

        var directory = Path.GetFullPath(root);
        await using var deploymentLock = BoxRepository.AcquireLock(directory);
        var repository = BoxRepository.FindRepository(directory);

        string previousCommit;
        string commit;
        if (value.Pull)
        {
            await context.TraceAsync($"Selected Box {repository}. Updating master before deploying single stack '{value.Stack}'.");
            var update = await BoxRepository.UpdateAsync(context, repository, git, gitConfigurationPath, token);
            previousCommit = update.PreviousCommit;
            commit = update.Commit;
        }
        else
        {
            await context.TraceAsync($"Selected Box {repository}. Deploying single stack '{value.Stack}' from current checkout without git pull.");
            previousCommit = await BoxRepository.PreflightRevisionAsync(context, repository, git, token);
            commit = previousCommit;
        }

        var composePath = ResolveComposePath(repository, value.Stack);
        var relativeCompose = Path.GetRelativePath(repository, composePath);
        var template = await ReadRegularUtf8FileAsync(composePath, MaxComposeBytes, token);
        var variables = await LoadEnvironmentVariablesAsync(repository, token);
        var rendered = RenderCompose(template, variables, value.Stack);

        var stackDirectory = Path.GetDirectoryName(composePath)!;
        var host = agent?.Operations ?? OperationHost.Default;
        var secretsToScrub = variables.Values
            .Where(v => v.Length >= 4)
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(v => v.Length)
            .ToArray();

        Dictionary<string, PreDeployServiceSnapshot> preDeploySnapshot = new(StringComparer.Ordinal);
        if (value.WaitRollout)
        {
            preDeploySnapshot = await CapturePreDeploySnapshotAsync(host, value.Stack, token);
        }

        await context.TraceAsync($"Deploying stage-4 stack '{value.Stack}' from {relativeCompose} at commit {commit} (in-memory template render, resolve-image={value.ResolveImage}, wait-rollout={value.WaitRollout}).");
        token.ThrowIfCancellationRequested();

        var elapsed = Stopwatch.StartNew();
        var affected = false;
        BoxDeployStackServiceStatus[]? serviceStatuses = null;
        var rolloutVerified = false;
        try
        {
            affected = true;
            var result = await host.RunAsync(new NativeCommand(
                "docker",
                DockerOperations.Arguments(
                    "stack", "deploy",
                    "--detach", "--prune", "--with-registry-auth",
                    "--resolve-image", value.ResolveImage,
                    "-c", "-", value.Stack),
                TimeoutSeconds: 300,
                StandardInput: rendered,
                WorkingDirectory: stackDirectory), token);

            var safeOut = ScrubSecrets(result.Output, secretsToScrub);
            var safeErr = ScrubSecrets(result.Error, secretsToScrub);
            if (safeOut.Length > 0) await OperationOutput.TraceTextAsync(context, safeOut);
            if (safeErr.Length > 0) await OperationOutput.TraceTextAsync(context, safeErr, "stderr");
            await context.TraceAsync($"docker stack deploy finished: stack={value.Stack}; resolve_image={value.ResolveImage}; exit_code={result.ExitCode}; elapsed_ms={elapsed.ElapsedMilliseconds}.");
            if (result.ExitCode != 0)
                throw new IOException($"docker stack deploy exited with code {result.ExitCode}.");

            if (value.WaitRollout)
            {
                serviceStatuses = await VerifyStackRolloutAsync(
                    context,
                    host,
                    value.Stack,
                    value.RolloutTimeoutSeconds,
                    preDeploySnapshot,
                    token);
                rolloutVerified = true;
            }
        }
        catch (Exception exception) when (affected && exception is not (NotSupportedException or WorkflowNeedsVerificationException))
        {
            await context.TraceAsync($"Stack deployment verification failed: {ScrubSecrets(exception.Message, secretsToScrub)}", "error");
            await context.TraceAsync("Stack deployment did not confirm completion. Swarm services in this stack may already have changed; inspect service rollout status before retrying.", "error");
            throw new WorkflowNeedsVerificationException(context.Id);
        }

        if (rolloutVerified)
        {
            await context.TraceAsync($"Stack '{value.Stack}' deployment and Swarm rollout verification succeeded ({serviceStatuses?.Length ?? 0} service(s) converged).");
        }
        else
        {
            await context.TraceAsync($"Stack '{value.Stack}' deployment command completed with rollout verification skipped (--no-wait-rollout). Inspect Swarm rollout status separately.");
        }

        return new BoxDeployStackResult(
            repository,
            previousCommit,
            commit,
            value.Stack,
            relativeCompose,
            0,
            HealthVerified: false,
            ResolveImage: value.ResolveImage,
            RolloutVerified: rolloutVerified,
            Services: serviceStatuses);
    }

    private async Task<Dictionary<string, PreDeployServiceSnapshot>> CapturePreDeploySnapshotAsync(
        OperationHost host,
        string stack,
        CancellationToken token)
    {
        Dictionary<string, PreDeployServiceSnapshot> snapshot = new(StringComparer.Ordinal);
        try
        {
            using var http = host.CreateDockerClient();
            var services = await ReadStackServicesAsync(http, stack, token);
            foreach (var service in services)
            {
                var id = service.GetProperty("ID").GetString();
                if (string.IsNullOrEmpty(id)) continue;
                var version = service.GetProperty("Version").GetProperty("Index").GetInt64();
                var updateStatus = ReadUpdateStatus(service);
                var tasks = await ReadServiceTasksAsync(http, id, token);
                var knownProblemTaskIds = tasks
                    .Where(t => IsProblemTaskState(ReadTaskState(t)))
                    .Select(t => t.GetProperty("ID").GetString())
                    .Where(tid => !string.IsNullOrEmpty(tid))
                    .Cast<string>()
                    .ToHashSet(StringComparer.Ordinal);
                snapshot[id] = new PreDeployServiceSnapshot(version, updateStatus, knownProblemTaskIds);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Best-effort pre-deploy baseline; post-deploy verification will surface Docker API failures explicitly.
        }
        return snapshot;
    }

    private async Task<BoxDeployStackServiceStatus[]> VerifyStackRolloutAsync(
        MachineWorkflowContext context,
        OperationHost host,
        string stack,
        int timeoutSeconds,
        IReadOnlyDictionary<string, PreDeployServiceSnapshot> preDeploySnapshot,
        CancellationToken token)
    {
        using var http = host.CreateDockerClient();
        var started = Stopwatch.StartNew();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        BoxDeployStackServiceStatus[] lastStatuses = [];

        while (true)
        {
            token.ThrowIfCancellationRequested();
            var services = await ReadStackServicesAsync(http, stack, token);
            if (services.Length == 0)
            {
                if (DateTimeOffset.UtcNow >= deadline)
                    throw new IOException($"No Swarm services were found for stack '{stack}' within {timeoutSeconds}s.");
                await Task.Delay(pollIntervalMs, token);
                continue;
            }

            List<BoxDeployStackServiceStatus> currentStatuses = new(services.Length);
            var allConverged = true;
            var anyFreshActivityObserved = false;

            foreach (var service in services)
            {
                var id = service.GetProperty("ID").GetString()!;
                var spec = service.GetProperty("Spec");
                var name = spec.GetProperty("Name").GetString() ?? id;
                var version = service.GetProperty("Version").GetProperty("Index").GetInt64();
                var updateStatus = ReadUpdateStatus(service);
                var tasks = await ReadServiceTasksAsync(http, id, token);

                preDeploySnapshot.TryGetValue(id, out var baseline);
                var isStalePreDeployStatus = baseline != null
                    && baseline.UpdateStatus.State != null
                    && updateStatus == baseline.UpdateStatus;
                if (baseline == null || (!isStalePreDeployStatus && !string.IsNullOrEmpty(updateStatus.State)))
                    anyFreshActivityObserved = true;

                // Fail fast on fresh paused / rollback update state.
                if (!isStalePreDeployStatus
                    && updateStatus.State is "paused" or "rollback_started" or "rollback_paused" or "rollback_completed")
                {
                    var detail = string.IsNullOrWhiteSpace(updateStatus.Message) ? string.Empty : $": {updateStatus.Message}";
                    throw new IOException($"Service '{name}' rollout halted with UpdateStatus.State='{updateStatus.State}'{detail}.");
                }

                // Fail fast on any newly rejected or failed task created after pre-deploy snapshot.
                string? recentTaskError = null;
                foreach (var task in tasks)
                {
                    var taskState = ReadTaskState(task);
                    if (!IsProblemTaskState(taskState)) continue;
                    var taskId = task.GetProperty("ID").GetString() ?? string.Empty;
                    if (baseline != null && baseline.KnownProblemTaskIds.Contains(taskId)) continue;
                    var err = ReadTaskError(task);
                    recentTaskError = string.IsNullOrWhiteSpace(err) ? taskState : $"{taskState}: {err}";
                    throw new IOException($"Service '{name}' task '{taskId}' entered '{taskState}'{(string.IsNullOrWhiteSpace(err) ? string.Empty : $": {err}")}.");
                }

                var evaluation = EvaluateServiceConvergence(service, tasks, updateStatus, isStalePreDeployStatus);
                currentStatuses.Add(new BoxDeployStackServiceStatus(
                    name,
                    updateStatus.State,
                    updateStatus.Message,
                    evaluation.RunningTasks,
                    evaluation.DesiredReplicas,
                    evaluation.Converged,
                    recentTaskError));

                if (!evaluation.Converged)
                    allConverged = false;
            }

            lastStatuses = currentStatuses.ToArray();

            // Wait a brief settle window when Swarm has not yet emitted a fresh update transition so we do not
            // falsely declare convergence before Swarm begins scheduling replacement tasks.
            var settled = started.ElapsedMilliseconds >= settleWindowMs || anyFreshActivityObserved;
            var anyUpdating = lastStatuses.Any(s => string.Equals(s.UpdateState, "updating", StringComparison.Ordinal));
            if (allConverged && !anyUpdating && settled)
            {
                foreach (var s in lastStatuses)
                {
                    await context.TraceAsync($"Rollout verified: service={s.Service}; update_state={s.UpdateState ?? "none"}; running={s.RunningTasks}/{s.DesiredReplicas}.");
                }
                return lastStatuses;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                var summary = string.Join("; ", lastStatuses.Select(s =>
                    $"{s.Service}(state={s.UpdateState ?? "none"}, running={s.RunningTasks}/{s.DesiredReplicas}, converged={s.Converged})"));
                throw new IOException($"Swarm rollout for stack '{stack}' did not converge within {timeoutSeconds}s: {summary}.");
            }

            await Task.Delay(pollIntervalMs, token);
        }
    }

    private static (int RunningTasks, int DesiredReplicas, bool Converged) EvaluateServiceConvergence(
        JsonElement service,
        JsonElement[] tasks,
        UpdateStatusSnapshot updateStatus,
        bool isStalePreDeployStatus)
    {
        var spec = service.GetProperty("Spec");
        var mode = spec.GetProperty("Mode");
        bool isGlobal;
        int desiredReplicas;
        if (mode.TryGetProperty("Replicated", out var replicated))
        {
            isGlobal = false;
            desiredReplicas = replicated.GetProperty("Replicas").GetInt32();
        }
        else if (mode.TryGetProperty("Global", out _))
        {
            isGlobal = true;
            desiredReplicas = 1;
        }
        else
        {
            return (0, 0, true);
        }

        var specImage = spec.GetProperty("TaskTemplate").GetProperty("ContainerSpec").GetProperty("Image").GetString();
        var desiredRunning = tasks.Where(t => t.GetProperty("DesiredState").GetString() == "running").ToArray();
        var runningMatching = desiredRunning.Count(t =>
            ReadTaskState(t) == "running"
            && string.Equals(
                t.GetProperty("Spec").GetProperty("ContainerSpec").GetProperty("Image").GetString(),
                specImage,
                StringComparison.Ordinal));
        var nonRunningTerminal = tasks
            .Where(t => t.GetProperty("DesiredState").GetString() != "running")
            .All(t => IsTerminalTaskState(ReadTaskState(t)));

        var countOk = isGlobal ? runningMatching >= 1 : runningMatching == desiredReplicas && desiredRunning.Length == desiredReplicas;
        var updateStateOk = isStalePreDeployStatus
            || string.IsNullOrEmpty(updateStatus.State)
            || updateStatus.State == "completed";

        return (runningMatching, desiredReplicas, countOk && nonRunningTerminal && updateStateOk);
    }

    private static async Task<JsonElement[]> ReadStackServicesAsync(HttpClient http, string stack, CancellationToken token)
    {
        var filter = Uri.EscapeDataString(JsonSerializer.Serialize(new
        {
            label = new[] { $"com.docker.stack.namespace={stack}" }
        }));
        using var response = await http.GetAsync("services?filters=" + filter, token);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        return document.RootElement.EnumerateArray().Select(s => s.Clone()).ToArray();
    }

    private static async Task<JsonElement[]> ReadServiceTasksAsync(HttpClient http, string serviceId, CancellationToken token)
    {
        var filter = Uri.EscapeDataString(JsonSerializer.Serialize(new { service = new[] { serviceId } }));
        using var response = await http.GetAsync("tasks?filters=" + filter, token);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        return document.RootElement.EnumerateArray().Select(t => t.Clone()).ToArray();
    }

    private static UpdateStatusSnapshot ReadUpdateStatus(JsonElement service)
    {
        if (!service.TryGetProperty("UpdateStatus", out var updateStatus) || updateStatus.ValueKind != JsonValueKind.Object)
            return default;
        var state = updateStatus.TryGetProperty("State", out var stateEl) && stateEl.ValueKind == JsonValueKind.String
            ? stateEl.GetString()
            : null;
        var message = updateStatus.TryGetProperty("Message", out var msgEl) && msgEl.ValueKind == JsonValueKind.String
            ? msgEl.GetString()
            : null;
        var startedAt = updateStatus.TryGetProperty("StartedAt", out var startedEl) && startedEl.ValueKind == JsonValueKind.String
            ? startedEl.GetString()
            : null;
        var completedAt = updateStatus.TryGetProperty("CompletedAt", out var completedEl) && completedEl.ValueKind == JsonValueKind.String
            ? completedEl.GetString()
            : null;
        return new UpdateStatusSnapshot(state, message, startedAt, completedAt);
    }

    private static string? ReadTaskState(JsonElement task) =>
        task.TryGetProperty("Status", out var status)
        && status.ValueKind == JsonValueKind.Object
        && status.TryGetProperty("State", out var state)
        && state.ValueKind == JsonValueKind.String
            ? state.GetString()
            : null;

    private static string? ReadTaskError(JsonElement task) =>
        task.TryGetProperty("Status", out var status)
        && status.ValueKind == JsonValueKind.Object
        && status.TryGetProperty("Err", out var err)
        && err.ValueKind == JsonValueKind.String
            ? err.GetString()
            : null;

    private static bool IsProblemTaskState(string? state) =>
        state is "rejected" or "failed";

    private static bool IsTerminalTaskState(string? state) =>
        state is "shutdown" or "complete" or "failed" or "rejected" or "remove" or "orphaned";

    internal static string ResolveComposePath(string repository, string stack)
    {
        var candidates = new[]
        {
            Path.Combine(repository, "stage4", "stacks", stack, "docker-compose.yml"),
            Path.Combine(repository, "stage4", stack, "docker-compose.yml")
        };

        foreach (var candidate in candidates)
        {
            var full = Path.GetFullPath(candidate);
            if (!full.StartsWith(repository.TrimEnd('/') + "/", StringComparison.Ordinal))
                throw new IOException("Resolved compose file escapes the Box repository.");
            if (!File.Exists(full)) continue;
            SafeOperationPaths.Check(full);
            if (Directory.Exists(full))
                throw new IOException($"Expected a regular compose file at {full}.");
            return full;
        }

        throw new FileNotFoundException($"No stage-4 docker-compose.yml found for stack '{stack}' under stage4/stacks/{stack} or stage4/{stack}.");
    }

    internal static async Task<Dictionary<string, string>> LoadEnvironmentVariablesAsync(string repository, CancellationToken token)
    {
        Dictionary<string, string> values = new(StringComparer.Ordinal);
        foreach (var fileName in new[] { ".env", ".env.prod" })
        {
            var path = Path.Combine(repository, fileName);
            if (!File.Exists(path)) continue;
            SafeOperationPaths.Check(path);
            if (Directory.Exists(path))
                throw new InvalidOperationException($"{fileName} must be a regular file.");
            var content = await ReadRegularUtf8FileAsync(path, MaxEnvBytes, token);
            ParseEnvInto(content, values);
        }
        return values;
    }

    internal static void ParseEnvInto(string content, Dictionary<string, string> destination)
    {
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            var delimiter = trimmed.IndexOf('=');
            if (delimiter < 1) continue;
            var key = trimmed[..delimiter].TrimEnd();
            var value = trimmed[(delimiter + 1)..];
            destination[key] = value;
        }
    }

    internal static string RenderCompose(string template, IReadOnlyDictionary<string, string> variables, string stack)
    {
        HashSet<string> missing = new(StringComparer.Ordinal);
        var rendered = PlaceholderPattern().Replace(template, match =>
        {
            var key = match.Groups[1].Value;
            if (variables.TryGetValue(key, out var value))
                return value;
            missing.Add(key);
            return match.Value;
        });

        if (missing.Count > 0)
            throw new InvalidOperationException($"Cannot deploy stack '{stack}': missing Box environment key(s): {string.Join(", ", missing.Order(StringComparer.Ordinal))}.");
        return rendered;
    }

    private static async Task<string> ReadRegularUtf8FileAsync(string path, int maxBytes, CancellationToken token)
    {
        var info = new FileInfo(path);
        if (info.LinkTarget != null || !info.Exists)
            throw new IOException($"File '{Path.GetFileName(path)}' must be an existing regular file.");
        if (info.Length > maxBytes)
            throw new IOException($"File '{Path.GetFileName(path)}' exceeds the maximum supported size of {maxBytes} bytes.");
        return await File.ReadAllTextAsync(path, Utf8Strict, token);
    }

    private static string ScrubSecrets(string text, string[] secrets)
    {
        if (string.IsNullOrEmpty(text) || secrets.Length == 0) return text;
        var result = text;
        foreach (var secret in secrets)
            result = result.Replace(secret, "[redacted]", StringComparison.Ordinal);
        return result;
    }

    [GeneratedRegex(@"\{\{([A-Za-z_][A-Za-z0-9_]*)\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderPattern();
}
