using System.Globalization;
using System.Text.Json;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Workflows;

public sealed class DirectoryUsageWorkflow(
    DirectoryUsageInput input,
    Func<string, IReadOnlyList<string>, IReadOnlyCollection<int>, Func<string, bool>, Action<string>, ProcessWorkflow>? processFactory = null)
    : MachineWorkflow<DirectoryUsageInput, ProcessResult>(MachineWorkflows.DirectoryUsage, input)
{
    private static readonly int[] PartialExitCodes = [1, 124];

    public override async Task<ProcessResult> ExecuteAsync(MachineWorkflowContext context, DirectoryUsageInput value, CancellationToken token)
    {
        value.Validate();
        var timeoutSeconds = value.EffectiveTimeoutSeconds;
        await context.TraceAsync(
            $"Directory usage scan: path={JsonSerializer.Serialize(value.Path)}; max_depth={value.Depth}; timeout_seconds={timeoutSeconds}. {FilesystemUsageDiagnostics.DuAccountingNote}");

        var observedRows = 0;
        void OnLine(string line)
        {
            if (FilesystemUsageDiagnostics.IsValidDuByteRow(line)) observedRows++;
        }

        string[] arguments =
        [
            "-n", "19",
            "/usr/bin/ionice", "-c", "3",
            "/usr/bin/timeout", "--kill-after=5s", $"{timeoutSeconds.ToString(CultureInfo.InvariantCulture)}s",
            "/usr/bin/du",
            "--one-file-system", "--no-dereference", "--block-size=1",
            "--max-depth=" + value.Depth.ToString(CultureInfo.InvariantCulture),
            "--", value.Path
        ];

        var process = processFactory != null
            ? processFactory("/usr/bin/nice", arguments, PartialExitCodes, FilesystemUsageDiagnostics.IsValidDuByteRow, OnLine)
            : new ProcessWorkflow(
                "/usr/bin/nice",
                arguments,
                partialExitCodes: PartialExitCodes,
                isValidPartialStdoutLine: FilesystemUsageDiagnostics.IsValidDuByteRow,
                onStdoutLine: OnLine);

        try
        {
            var result = JsonSerializer.Deserialize<ProcessResult>(await context.CallAsync(process, token))!;
            if (result.ExitCode != 0)
            {
                var reason = result.ExitCode == 124
                    ? $"the {timeoutSeconds}-second scan limit was reached (exit_code=124)"
                    : $"some paths could not be read or changed during the live scan (exit_code={result.ExitCode})";
                await context.WarningAsync(
                    $"Directory usage scan completed with partial results ({observedRows} byte row(s) emitted): {reason}. Inspect stderr in the process subworkflow trace and retry a narrower --path or larger --timeout-seconds if needed; do not infer a complete disk inventory from partial output.");
                return result;
            }

            await context.TraceAsync($"Directory usage scan completed within its configured scope ({observedRows} byte row(s)); byte counts are in the process subworkflow trace.");
            return result;
        }
        catch (ChildWorkflowException exception)
        {
            await context.TraceAsync($"Directory usage scan failed with no usable output. Any emitted byte counts and native errors remain in subworkflow {exception.WorkflowId}. Exit code 124 means the {timeoutSeconds}-second scan limit was reached; other errors can identify inaccessible mounts or files removed during a live scan. Inspect stderr and retry a narrower --path; do not infer a complete disk inventory from partial output.", "error");
            throw;
        }
        catch (OperationCanceledException)
        {
            await context.TraceAsync("Directory usage scan was cancelled. Output already emitted by the process subworkflow is partial; it does not establish a complete disk inventory.", "error");
            throw;
        }
    }
}

internal static class FilesystemUsageDiagnostics
{
    public const string Scope = "Collecting local filesystem usage. Several mount rows may refer to the same backing filesystem (including Btrfs subvolumes or bind mounts); do not add those rows as independent disk capacity.";
    public const string Failure = "df reports overall failure when any inspected mount cannot be read, even if other filesystem rows were emitted. Inspect stderr for the affected mount (for example a disconnected FUSE mount). Retain emitted rows as partial evidence for the filesystems they name; they do not establish that every mount was readable.";
    public const string DuAccountingNote = "Allocated bytes, one filesystem, no symlink traversal, low CPU/IO priority. Other filesystems/subvolumes may be excluded; on Btrfs, subvolumes, snapshots, shared extents/reflinks, and compression mean du totals cannot be summed across subvolumes or compared 1:1 against df pool usage; du and df measure different things.";

    public static bool IsValidDuByteRow(string line)
    {
        if (string.IsNullOrEmpty(line)) return false;
        var tab = line.IndexOf('\t');
        if (tab <= 0 || tab >= line.Length - 1) return false;
        return long.TryParse(line[..tab].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    public static bool IsValidDfByteRow(string line)
    {
        var cols = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (cols.Length == 3)
        {
            return long.TryParse(cols[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var size3) && size3 >= 0
                && long.TryParse(cols[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var used3) && used3 >= 0
                && long.TryParse(cols[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
        }

        if (cols.Length >= 5)
        {
            // Support both `--output=source,fstype,size,used,avail` (5 cols)
            // and `--output=source,fstype,size,used,avail,pcent,target` (7+ cols, target/source may contain spaces).
            // Check 5-column form from the right first: [source...] [fstype] [size] [used] [avail]
            if (long.TryParse(cols[^3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var size5) && size5 >= 0
                && long.TryParse(cols[^2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var used5) && used5 >= 0
                && long.TryParse(cols[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                return true;
            }

            // Check 7-column form: [source...] [fstype] [size] [used] [avail] [pcent] [target...]
            for (var i = 2; i <= cols.Length - 5; i++)
            {
                if (long.TryParse(cols[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var size7) && size7 >= 0
                    && long.TryParse(cols[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var used7) && used7 >= 0
                    && long.TryParse(cols[i + 2], NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
                    && (cols[i + 3] == "-" || cols[i + 3].EndsWith('%')))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool TryParseDfSourceAndType(string line, out string source, out string fsType)
    {
        source = string.Empty;
        fsType = string.Empty;
        var cols = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (cols.Length < 5) return false;

        // 5-column: [source...] [fstype] [size] [used] [avail]
        if (long.TryParse(cols[^3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var s5) && s5 >= 0
            && long.TryParse(cols[^2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var u5) && u5 >= 0
            && long.TryParse(cols[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            fsType = cols[^4];
            source = string.Join(' ', cols[..^4]);
            return source.Length > 0 && fsType.Length > 0;
        }

        // 7-column: [source...] [fstype] [size/itotal] [used/iused] [avail/iavail] [pcent/ipcent] [target...]
        for (var i = 2; i <= cols.Length - 5; i++)
        {
            var isNumericOrDash = (cols[i] == "-" || (long.TryParse(cols[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v0) && v0 >= 0))
                && (cols[i + 1] == "-" || (long.TryParse(cols[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v1) && v1 >= 0))
                && (cols[i + 2] == "-" || long.TryParse(cols[i + 2], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                && (cols[i + 3] == "-" || cols[i + 3].EndsWith('%'));
            if (isNumericOrDash && cols[i + 4].StartsWith('/'))
            {
                fsType = cols[i - 1];
                source = string.Join(' ', cols[..(i - 1)]);
                return source.Length > 0 && fsType.Length > 0;
            }
        }

        return false;
    }

    public static bool IsValidDfInodeRow(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;
        var cols = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (cols.Length < 6) return false;

        // Standard `df --inodes` without --output has 6+ cols: Filesystem Inodes IUsed IFree IUse% Mounted on
        // Scoped `--output=source,fstype,itotal,iused,iavail,ipcent,target` has 7+ cols.
        // In both formats, at least one column is an inode count (non-negative long or "-") followed by IUse% ("-" or ends with '%') and target starting with '/'.
        for (var i = 1; i <= cols.Length - 5; i++)
        {
            var c0 = cols[i] == "-" || (long.TryParse(cols[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) && t >= 0);
            var c1 = cols[i + 1] == "-" || (long.TryParse(cols[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var u) && u >= 0);
            var c2 = cols[i + 2] == "-" || long.TryParse(cols[i + 2], NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
            var c3 = cols[i + 3] == "-" || cols[i + 3].EndsWith('%');
            var c4 = cols[i + 4].StartsWith('/');
            if (c0 && c1 && c2 && c3 && c4) return true;
        }

        return false;
    }

    public static bool ShouldDeduplicateBackingSource(string source, string fsType) =>
        source.StartsWith('/')
        || source.Contains('=')
        || string.Equals(fsType, "btrfs", StringComparison.OrdinalIgnoreCase);

    public static string BuildBtrfsAndDuplicateNote(int totalRows, int uniqueSources, int btrfsRows)
    {
        var parts = new List<string>();
        var duplicateRows = totalRows - uniqueSources;
        if (btrfsRows > 0)
        {
            parts.Add($"Observed {btrfsRows} Btrfs mount row(s); Btrfs subvolumes share underlying pool capacity and report dynamic inodes (0/-), so subvolume rows must not be summed.");
        }
        if (duplicateRows > 0)
        {
            parts.Add($"Observed {duplicateRows} duplicate mount row(s) sharing the same backing filesystem source ({uniqueSources} unique filesystem(s) across {totalRows} rows).");
        }
        return string.Join(' ', parts);
    }
}

public sealed class DockerDiskUsageWorkflow(string dockerExecutable = "/usr/bin/docker")
    : MachineWorkflow<EmptyInput, ProcessResult>(MachineWorkflows.DockerDiskUsage, new EmptyInput())
{
    public override async Task<ProcessResult> ExecuteAsync(MachineWorkflowContext context, EmptyInput value, CancellationToken token)
    {
        await context.TraceAsync("Docker reports estimated reclaimable space. This is an inspection only; no images, containers, volumes or build cache are removed.");
        return JsonSerializer.Deserialize<ProcessResult>(await context.CallAsync(new ProcessWorkflow(dockerExecutable,
            ["--host", "unix:///var/run/docker.sock", "system", "df", "--verbose"]), token))!;
    }
}
