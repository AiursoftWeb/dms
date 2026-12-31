using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Workflows.Operations;

public interface IAgentArtifactTransport
{
    Task<ArtifactReference> UploadAsync(Guid workflowId, string file, string name, string kind, CancellationToken token);
    Task DownloadAsync(ArtifactReference artifact, string file, CancellationToken token);
}

public sealed record NativeCommand(string Executable, IReadOnlyList<string> Arguments, int TimeoutSeconds = 60,
    string? StandardInput = null, IReadOnlyDictionary<string, string>? Environment = null, int MaxCharacters = 4194304,
    string? WorkingDirectory = null, int? MaxErrorCharacters = null);
public sealed record NativeResult(int ExitCode, string Output, string Error,
    bool OutputTruncated = false, bool ErrorTruncated = false,
    long TotalOutputCharacters = 0, long TotalErrorCharacters = 0);

// Injectable only by compiled hosts/tests, never by a submitted workflow parameter.
public sealed class OperationHost(string root = "/", Func<NativeCommand, CancellationToken, Task<NativeResult>>? native = null,
    Func<HttpClient>? dockerHttp = null)
{
    public const int DefaultMaxErrorCharacters = 1048576;

    public static OperationHost Default { get; } = new();
    public string FilePath(string path) => root == "/" ? path : Path.Combine(root, path.TrimStart('/'));
    public string ProfilesPath => FilePath("/etc/aiursoft-dms-agent/database-connections.json");
    public HttpClient CreateDockerClient() => dockerHttp != null ? dockerHttp() : DockerOperations.ArchiveClient();
    public async Task<string> ReadAsync(string path, CancellationToken token, int maximum = 1048576)
    {
        await using var file = new FileStream(FilePath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length > maximum) throw new IOException("The requested metadata file exceeds its bounded read limit.");
        using var reader = new StreamReader(file);
        var value = await reader.ReadToEndAsync(token);
        if (value.Length > maximum) throw new IOException("The metadata grew beyond its bounded read limit.");
        return value;
    }
    public async Task WriteSysfsAsync(string path, string value, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(value + "\n");
        await using var file = new FileStream(FilePath(path), FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite);
        await file.WriteAsync(bytes, token);
        await file.FlushAsync(token);
    }
    public bool Exists(string path) => File.Exists(FilePath(path)) || Directory.Exists(FilePath(path));
    public Task<NativeResult> RunAsync(NativeCommand command, CancellationToken token) => native != null ? native(command, token) : RunNativeAsync(command, token);

    public static string Tool(string name)
    {
        foreach (var directory in new[] { "/usr/bin", "/usr/sbin", "/bin", "/sbin" })
        {
            var path = Path.Combine(directory, name);
            if (File.Exists(path)) return path;
        }
        throw new NotSupportedException($"Required tool '{name}' is not installed. Install it in a separately approved package operation.");
    }

    private static async Task<NativeResult> RunNativeAsync(NativeCommand command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var executable = command.Executable.StartsWith('/') ? command.Executable : Tool(command.Executable);
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = command.StandardInput != null,
            WorkingDirectory = command.WorkingDirectory ?? string.Empty
        };
        foreach (var argument in command.Arguments) process.StartInfo.ArgumentList.Add(argument);
        process.StartInfo.Environment["LC_ALL"] = "C.UTF-8";
        if (command.Environment != null)
            foreach (var pair in command.Environment) process.StartInfo.Environment[pair.Key] = pair.Value;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(command.TimeoutSeconds));
        process.Start();
        using var registration = deadline.Token.Register(static state => Kill((Process)state!), process);
        try
        {
            var maxOutput = Math.Max(0, command.MaxCharacters);
            var maxError = Math.Max(0, command.MaxErrorCharacters ?? Math.Min(maxOutput, DefaultMaxErrorCharacters));
            var outputTask = DrainAsync(process.StandardOutput, maxOutput, deadline.Token, process);
            var errorTask = DrainAsync(process.StandardError, maxError, deadline.Token, process);
            if (command.StandardInput != null)
            {
                await process.StandardInput.WriteAsync(command.StandardInput.AsMemory(), deadline.Token);
                process.StandardInput.Close();
            }
            await Task.WhenAll(outputTask, errorTask, process.WaitForExitAsync(deadline.Token));
            var output = await outputTask;
            var error = await errorTask;
            return new NativeResult(process.ExitCode, output.Text, error.Text,
                output.Truncated, error.Truncated, output.TotalCharacters, error.TotalCharacters);
        }
        catch
        {
            Kill(process);
            try { await process.WaitForExitAsync(CancellationToken.None); } catch (InvalidOperationException) { }
            throw;
        }
    }

    private readonly record struct DrainResult(string Text, bool Truncated, long TotalCharacters);

    // Always drain streams to EOF so verbose child processes (e.g. docker build, regctl, apt) are never blocked
    // on a full pipe or killed mid-mutation, while strictly bounding Agent memory with head+tail retention.
    private static async Task<DrainResult> DrainAsync(StreamReader reader, int maximum, CancellationToken token, Process process)
    {
        var head = new StringBuilder();
        var headText = string.Empty;
        char[]? tailBuffer = null;
        var tailWritePos = 0;
        var tailFilled = 0;
        var truncated = false;
        long totalCharacters = 0;
        var buffer = new char[4096];
        try
        {
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) != 0)
            {
                totalCharacters += count;
                if (!truncated)
                {
                    if (head!.Length + count <= maximum)
                    {
                        head.Append(buffer, 0, count);
                        continue;
                    }

                    truncated = true;
                    var headLimit = maximum / 4;
                    var tailLimit = maximum - headLimit;
                    tailBuffer = tailLimit > 0 ? new char[tailLimit] : null;
                    if (head.Length < headLimit)
                    {
                        var toHead = Math.Min(count, headLimit - head.Length);
                        head.Append(buffer, 0, toHead);
                        headText = head.ToString();
                        if (tailBuffer != null && count > toHead)
                            AppendToRing(buffer.AsSpan(toHead, count - toHead), tailBuffer, ref tailWritePos, ref tailFilled);
                    }
                    else
                    {
                        headText = headLimit > 0 ? head.ToString(0, headLimit) : string.Empty;
                        if (tailBuffer != null)
                        {
                            if (head.Length > headLimit)
                            {
                                var overflowHead = head.ToString(headLimit, head.Length - headLimit);
                                AppendToRing(overflowHead.AsSpan(), tailBuffer, ref tailWritePos, ref tailFilled);
                            }
                            AppendToRing(buffer.AsSpan(0, count), tailBuffer, ref tailWritePos, ref tailFilled);
                        }
                    }
                    head = null;
                }
                else if (tailBuffer != null)
                {
                    AppendToRing(buffer.AsSpan(0, count), tailBuffer, ref tailWritePos, ref tailFilled);
                }
            }
        }
        catch { Kill(process); throw; }

        if (!truncated) return new DrainResult(head!.ToString(), false, totalCharacters);
        if (maximum == 0) return new DrainResult(string.Empty, true, totalCharacters);

        var tailText = tailBuffer != null ? ReadRing(tailBuffer, tailWritePos, tailFilled) : string.Empty;
        var omitted = totalCharacters - headText.Length - tailFilled;
        var notice = $"\n... [DMS output truncated: omitted {omitted} of {totalCharacters} characters; showing first {headText.Length} and last {tailFilled} characters] ...\n";
        return new DrainResult(string.Concat(headText, notice, tailText), true, totalCharacters);
    }

    private static void AppendToRing(ReadOnlySpan<char> chunk, char[] ring, ref int writePos, ref int filled)
    {
        if (chunk.IsEmpty || ring.Length == 0) return;
        if (chunk.Length >= ring.Length)
        {
            chunk[^ring.Length..].CopyTo(ring);
            writePos = 0;
            filled = ring.Length;
            return;
        }

        var firstPart = Math.Min(chunk.Length, ring.Length - writePos);
        chunk[..firstPart].CopyTo(ring.AsSpan(writePos, firstPart));
        var remaining = chunk.Length - firstPart;
        if (remaining > 0)
            chunk[firstPart..].CopyTo(ring.AsSpan(0, remaining));
        writePos = (writePos + chunk.Length) % ring.Length;
        filled = Math.Min(ring.Length, filled + chunk.Length);
    }

    private static string ReadRing(char[] ring, int writePos, int filled)
    {
        if (filled == 0) return string.Empty;
        if (filled < ring.Length) return new string(ring, 0, filled);
        return string.Create(ring.Length, (ring, writePos), static (span, state) =>
        {
            var tailLength = state.ring.Length - state.writePos;
            state.ring.AsSpan(state.writePos, tailLength).CopyTo(span);
            if (state.writePos > 0)
                state.ring.AsSpan(0, state.writePos).CopyTo(span[tailLength..]);
        });
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
    }
}

public sealed class OperationWorkflow<TInput>(MachineWorkflowDefinition<TInput, OperationResult> definition,
    TInput input, Func<MachineWorkflowContext, TInput, AgentEnvironment, CancellationToken, Task<OperationResult>> body,
    AgentEnvironment environment) : MachineWorkflow<TInput, OperationResult>(definition, input)
{
    public override async Task<OperationResult> ExecuteAsync(MachineWorkflowContext context, TInput value, CancellationToken token)
    {
        var seconds = value switch
        {
            SampleInput sample => sample.Seconds + 10, SmartTestInput smart => smart.WaitSeconds + 90,
            FilesystemDuTopInput duTop => duTop.EffectiveTimeoutSeconds + 30,
            BcacheFlushInput flush => flush.WaitSeconds + 90,
            ScriptInput script => script.TimeoutSeconds + 10, DatabaseSqlInput sql => sql.TimeoutSeconds + 30,
            DatabaseUpsertInput upsert => upsert.TimeoutSeconds + 30,
            SwarmChangeInput service => service.TimeoutSeconds + 90,
            SwarmRollingRestartInput restart => restart.TimeoutSeconds + 90,
            RebootInput => 960, PoweroffInput poweroff => Math.Max(180, poweroff.DelaySeconds + 60),
            PackageInput or PackageUpgradeInput or AptApplyInput => 1980, CopyPathInput or ImportPathInput or ContainerCopyInput => 660,
            ExportPathInput or ContainerExportInput => 900,
            DockerImagePruneInput or DockerBuilderPruneInput or DockerContainerPruneInput or JournalVacuumInput => 360,
            StatHubInstallInput => 600,
            _ when Name == OperationsWorkflows.AptUpdate.Name => 630, _ => 180
        };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        var elapsed = Stopwatch.StartNew();
        await context.TraceAsync($"Starting operation {Name}; execution_limit_seconds={seconds}.");
        var result = await body(context, value, environment, deadline.Token);
        if (!result.Complete && !context.HasWarnings) await context.WarningAsync(result.Summary);
        await context.TraceAsync($"Operation completed: {result.Summary} Complete={result.Complete && !context.HasWarnings}; elapsed_ms={elapsed.ElapsedMilliseconds}.");
        return context.HasWarnings ? result with { Complete = false } : result;
    }
}

public static class OperationOutput
{
    public static OperationHost Host(AgentEnvironment environment) => environment.Operations ?? OperationHost.Default;
    public static async Task<OperationResult> ReportAsync(MachineWorkflowContext context, string summary, object data,
        bool complete = true, ArtifactReference? artifact = null)
    {
        var json = JsonSerializer.Serialize(data);
        for (var offset = 0; offset < json.Length; offset += 4096)
            await context.TraceAsync(json.Substring(offset, Math.Min(4096, json.Length - offset)), "data");
        if (!complete) await context.WarningAsync(summary);
        return new OperationResult(summary, complete, artifact, json.Length <= 8192 ? JsonSerializer.Deserialize<JsonElement>(json) : null);
    }
    public static async Task<NativeResult> CommandAsync(MachineWorkflowContext context, AgentEnvironment environment,
        string tool, IReadOnlyList<string> arguments, CancellationToken token, bool change = false,
        int seconds = 60, string? stdin = null, IReadOnlyDictionary<string, string>? variables = null,
        bool traceOutput = true, int[]? allowedExitCodes = null, string? workingDirectory = null)
    {
        token.ThrowIfCancellationRequested();
        await context.TraceAsync($"Executing fixed operation with {tool}; timeout {seconds}s.");
        // Resolve absence before the effect boundary. A missing tool did not perform a mutation.
        var host = Host(environment);
        var elapsed = Stopwatch.StartNew();
        var started = false;
        var completed = false;
        try
        {
            started = true;
            var result = await host.RunAsync(new NativeCommand(tool, arguments, seconds, stdin, variables, WorkingDirectory: workingDirectory), token);
            completed = true;
            if (traceOutput)
            {
                await TraceTextAsync(context, result.Output);
                await TraceTextAsync(context, result.Error, "stderr");
            }
            var totalStdout = result.TotalOutputCharacters > 0 ? result.TotalOutputCharacters : result.Output.Length;
            var totalStderr = result.TotalErrorCharacters > 0 ? result.TotalErrorCharacters : result.Error.Length;
            var truncation = result.OutputTruncated || result.ErrorTruncated
                ? $"; stdout_truncated={result.OutputTruncated}; stderr_truncated={result.ErrorTruncated}; total_stdout_characters={totalStdout}; total_stderr_characters={totalStderr}"
                : string.Empty;
            await context.TraceAsync($"Fixed operation finished: tool={tool}; exit_code={result.ExitCode}; elapsed_ms={elapsed.ElapsedMilliseconds}; stdout_characters={result.Output.Length}; stderr_characters={result.Error.Length}; raw_output_traced={traceOutput}{truncation}.");
            if (!(allowedExitCodes ?? [0]).Contains(result.ExitCode) && traceOutput)
                await context.TraceAsync("The fixed operation did not confirm success. Already emitted stdout/stderr is retained in this workflow trace; stdout may contain partial results.", "error");
            if (!(allowedExitCodes ?? [0]).Contains(result.ExitCode)) throw new IOException($"{tool} exited with code {result.ExitCode}.");
            return result;
        }
        catch (OperationCanceledException) when (!change)
        {
            await context.TraceAsync(token.IsCancellationRequested
                ? $"Fixed operation stopped: tool={tool}; cancellation requested by the caller or workflow deadline; elapsed_ms={elapsed.ElapsedMilliseconds}. Buffered native output may be unavailable."
                : $"Fixed operation stopped: tool={tool}; its {seconds}-second native process limit was reached; elapsed_ms={elapsed.ElapsedMilliseconds}. Buffered native output may be unavailable; narrow the operation scope before retrying.", "error");
            throw;
        }
        catch (Exception exception) when (change && started && exception is not (NotSupportedException or WorkflowNeedsVerificationException))
        {
            if (exception is OperationCanceledException)
            {
                await context.TraceAsync(token.IsCancellationRequested
                    ? $"Fixed operation stopped: tool={tool}; cancellation requested by the caller or workflow deadline; elapsed_ms={elapsed.ElapsedMilliseconds}. Buffered native output may be unavailable."
                    : $"Fixed operation stopped: tool={tool}; its {seconds}-second native process limit was reached; elapsed_ms={elapsed.ElapsedMilliseconds}. Buffered native output may be unavailable.", "error");
            }
            else if (!completed)
            {
                await context.TraceAsync($"Fixed operation did not complete: tool={tool}; error={exception.GetType().Name}; elapsed_ms={elapsed.ElapsedMilliseconds}.", "error");
            }
            await context.TraceAsync("The change did not confirm completion. Inspect its actual effects before submitting another request; no automatic retry.", "error");
            throw new WorkflowNeedsVerificationException(context.Id);
        }
    }
    public static async Task TraceTextAsync(MachineWorkflowContext context, string value, string source = "stdout")
    {
        var offset = 0;
        while (offset < value.Length)
        {
            var maxLength = Math.Min(4096, value.Length - offset);
            var length = maxLength;
            if (offset + maxLength < value.Length)
            {
                var lastNewline = value.LastIndexOf('\n', offset + maxLength - 1, maxLength);
                if (lastNewline >= offset) length = lastNewline - offset + 1;
            }
            await context.TraceAsync(value.Substring(offset, length), source);
            offset += length;
        }
    }
}
