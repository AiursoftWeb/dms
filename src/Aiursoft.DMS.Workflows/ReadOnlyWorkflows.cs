using System.Text.Json;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Workflows;

public sealed class AgentStatusWorkflow(Guid installationId, string version, int activeTasks, int pendingEvents) : MachineWorkflow
{
    public override string Name => WorkflowNames.AgentStatus;
    public override async Task<string> ExecuteAsync(MachineWorkflowContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = JsonSerializer.Serialize(new { InstallationId = installationId, Version = version, ActiveTasks = activeTasks, PendingEvents = pendingEvents });
        await context.TraceAsync(result);
        return result;
    }
}

public sealed class ServiceStatusWorkflow(string service) : MachineWorkflow
{
    public override string Name => WorkflowNames.ServiceStatus;
    public override string Input => JsonSerializer.Serialize(new ServiceInput(service));
    public override async Task<string> ExecuteAsync(MachineWorkflowContext context, CancellationToken token)
    {
        if (!RestartServiceWorkflow.ValidService(service)) throw new ArgumentException("A concrete .service unit name is required.");
        var result = await context.CallAsync(new ProcessWorkflow("/usr/bin/systemctl",
            ["show", "--property=Id,LoadState,ActiveState,SubState,UnitFileState", "--", service], captureOutput: true), token);
        if (JsonSerializer.Deserialize<ProcessResult>(result)!.Output.Split('\n').Contains("LoadState=not-found"))
            throw new InvalidOperationException("The requested service unit was not found.");
        return result;
    }
}

public sealed class ListBlockDevicesWorkflow : MachineWorkflow
{
    public override string Name => WorkflowNames.ListBlockDevices;
    public override async Task<string> ExecuteAsync(MachineWorkflowContext context, CancellationToken token)
    {
        var result = await context.CallAsync(new ProcessWorkflow("/usr/bin/lsblk",
            ["--json", "--bytes", "--exclude", "7", "--output", "NAME,TYPE,SIZE,FSTYPE,MOUNTPOINT"], captureOutput: true), token);
        // Validate the fixed command's structured payload before publishing it as a result.
        using var document = JsonDocument.Parse(JsonSerializer.Deserialize<ProcessResult>(result)!.Output);
        return result;
    }
}

public sealed class DiskFreeWorkflow(
    FilesystemScopeInput? input = null,
    Func<string, IReadOnlyList<string>, IReadOnlyCollection<int>, Func<string, bool>, Action<string>, ProcessWorkflow>? processFactory = null) : MachineWorkflow
{
    private static readonly int[] PartialExitCodes = [1];
    private readonly FilesystemScopeInput _input = input ?? new FilesystemScopeInput();

    public override string Name => WorkflowNames.DiskFree;
    public override string Input => MachineWorkflows.DiskFree.Serialize(_input);

    public override async Task<string> ExecuteAsync(MachineWorkflowContext context, CancellationToken token)
    {
        _input.Validate();
        var scopeText = _input.Path == null
            ? FilesystemUsageDiagnostics.Scope
            : $"Collecting filesystem usage scoped to path {JsonSerializer.Serialize(_input.Path)}. {FilesystemUsageDiagnostics.Scope}";
        await context.TraceAsync(scopeText);

        var rowCount = 0;
        var btrfsRows = 0;
        var seenSources = new HashSet<string>(StringComparer.Ordinal);
        var uniqueCount = 0;
        void OnLine(string line)
        {
            if (!FilesystemUsageDiagnostics.IsValidDfByteRow(line)) return;
            rowCount++;
            if (FilesystemUsageDiagnostics.TryParseDfSourceAndType(line, out var source, out var fsType))
            {
                if (string.Equals(fsType, "btrfs", StringComparison.OrdinalIgnoreCase)) btrfsRows++;
                if (!FilesystemUsageDiagnostics.ShouldDeduplicateBackingSource(source, fsType)
                    || seenSources.Add($"{source}\0{fsType}"))
                {
                    uniqueCount++;
                }
            }
            else
            {
                uniqueCount++;
            }
        }

        string[] arguments = _input.Path == null
            ? [
                "--block-size=1", "--output=source,fstype,size,used,avail,pcent,target", "--local",
                "--exclude-type=overlay", "--exclude-type=tmpfs", "--exclude-type=devtmpfs",
                "--exclude-type=squashfs", "--exclude-type=efivarfs"
            ]
            : [
                "--block-size=1", "--output=source,fstype,size,used,avail,pcent,target", "--", _input.Path
            ];

        var process = processFactory != null
            ? processFactory("/usr/bin/df", arguments, PartialExitCodes, FilesystemUsageDiagnostics.IsValidDfByteRow, OnLine)
            : new ProcessWorkflow(
                "/usr/bin/df",
                arguments,
                partialExitCodes: PartialExitCodes,
                isValidPartialStdoutLine: FilesystemUsageDiagnostics.IsValidDfByteRow,
                onStdoutLine: OnLine);

        try
        {
            var rawResult = await context.CallAsync(process, token);
            var parsed = JsonSerializer.Deserialize<ProcessResult>(rawResult)!;
            var accountingNote = FilesystemUsageDiagnostics.BuildBtrfsAndDuplicateNote(rowCount, uniqueCount, btrfsRows);
            if (!string.IsNullOrEmpty(accountingNote))
                await context.TraceAsync(accountingNote);

            if (parsed.ExitCode != 0)
            {
                await context.WarningAsync(
                    $"df exited with code {parsed.ExitCode} after emitting {rowCount} readable filesystem row(s). {FilesystemUsageDiagnostics.Failure}");
                return rawResult;
            }

            await context.TraceAsync($"Local filesystem byte usage collected ({rowCount} row(s), {uniqueCount} unique filesystem(s)); capacity rows are in the process subworkflow trace.");
            return rawResult;
        }
        catch (ChildWorkflowException exception)
        {
            await context.TraceAsync($"{FilesystemUsageDiagnostics.Failure} Native output is in subworkflow {exception.WorkflowId}.", "error");
            throw;
        }
    }
}
