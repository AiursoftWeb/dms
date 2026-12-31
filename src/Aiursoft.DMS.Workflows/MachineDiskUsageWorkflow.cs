using System.Globalization;
using System.Text.Json;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Workflows;

public sealed class MachineDiskUsageWorkflow(
    EmptyInput input,
    Func<IReadOnlyList<string>, IReadOnlyCollection<int>, Func<string, bool>, ProcessWorkflow>? processFactory = null)
    : MachineWorkflow<EmptyInput, DiskUsageResult>(MachineWorkflows.DiskUsage, input)
{
    private static readonly int[] PartialExitCodes = [1];

    public override async Task<DiskUsageResult> ExecuteAsync(MachineWorkflowContext context, EmptyInput input, CancellationToken token)
    {
        // Include source and fstype so Btrfs subvolumes and bind mounts sharing a backing device are not double-counted.
        string[] arguments =
        [
            "--local", "--block-size=1",
            "--exclude-type=tmpfs", "--exclude-type=devtmpfs", "--exclude-type=squashfs",
            "--exclude-type=iso9660", "--exclude-type=overlay", "--exclude-type=aufs", "--exclude-type=efivarfs",
            "--output=source,fstype,size,used,avail"
        ];

        var process = processFactory != null
            ? processFactory(arguments, PartialExitCodes, FilesystemUsageDiagnostics.IsValidDfByteRow)
            : new ProcessWorkflow(
                "/usr/bin/df",
                arguments,
                captureOutput: true,
                partialExitCodes: PartialExitCodes,
                isValidPartialStdoutLine: FilesystemUsageDiagnostics.IsValidDfByteRow);

        var output = await context.CallAsync(process, token);
        var result = JsonSerializer.Deserialize<ProcessResult>(output)
            ?? throw new InvalidDataException("The disk query returned no process result.");
        var parsed = Parse(result.Output, context.Id, partial: result.ExitCode != 0);

        if (parsed.DuplicateMountsSkipped > 0)
        {
            await context.TraceAsync(
                $"Deduplicated {parsed.DuplicateMountsSkipped} duplicate mount row(s) sharing a backing filesystem (such as Btrfs subvolumes or bind mounts); summed {parsed.Filesystems} unique local filesystem(s).");
        }

        if (result.ExitCode != 0)
        {
            await context.WarningAsync(
                $"df exited with code {result.ExitCode} while collecting local disk usage; returning partial deduplicated totals across {parsed.Filesystems} readable filesystem(s). {FilesystemUsageDiagnostics.Failure}");
        }

        return parsed;
    }

    public static DiskUsageResult Parse(string output, Guid workflowId, bool partial = false)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2) throw new InvalidDataException("No eligible local filesystems were reported.");

        long total = 0, used = 0, available = 0;
        var filesystems = 0;
        var duplicateMountsSkipped = 0;
        var seenSources = new HashSet<string>(StringComparer.Ordinal);

        foreach (var line in lines.Skip(1))
        {
            var columns = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            long size, occupied, free;
            string? dedupKey = null;

            if (columns.Length == 3)
            {
                if (!long.TryParse(columns[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out size)
                    || !long.TryParse(columns[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out occupied)
                    || !long.TryParse(columns[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out free)
                    || size < 0 || occupied < 0)
                {
                    throw new InvalidDataException("The disk query returned invalid byte counts.");
                }
            }
            else if (columns.Length >= 5)
            {
                if (!long.TryParse(columns[^3], NumberStyles.Integer, CultureInfo.InvariantCulture, out size)
                    || !long.TryParse(columns[^2], NumberStyles.Integer, CultureInfo.InvariantCulture, out occupied)
                    || !long.TryParse(columns[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out free)
                    || size < 0 || occupied < 0)
                {
                    throw new InvalidDataException("The disk query returned invalid byte counts.");
                }

                var fsType = columns[^4];
                var source = string.Join(' ', columns[..^4]);
                if (FilesystemUsageDiagnostics.ShouldDeduplicateBackingSource(source, fsType))
                {
                    dedupKey = $"{source}\0{fsType}";
                }
            }
            else
            {
                throw new InvalidDataException("The disk query returned invalid byte counts.");
            }

            if (dedupKey != null && !seenSources.Add(dedupKey))
            {
                duplicateMountsSkipped++;
                continue;
            }

            checked { total += size; used += occupied; available += free; }
            filesystems++;
        }

        if (filesystems == 0) throw new InvalidDataException("No eligible local filesystems were reported.");
        return new DiskUsageResult(workflowId, total, used, available, filesystems, partial, duplicateMountsSkipped);
    }
}
