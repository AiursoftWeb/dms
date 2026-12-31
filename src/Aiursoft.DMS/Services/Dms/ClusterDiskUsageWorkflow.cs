using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Services.Dms;

public sealed class ClusterDiskUsageWorkflow : ClusterWorkflow<EmptyInput, ClusterDiskUsageResult>
{
    public override async Task<ClusterDiskUsageResult> ExecuteAsync(WorkflowExecutionContext context, EmptyInput input, CancellationToken token)
    {
        long total = 0, used = 0, available = 0;
        var machines = new List<MachineDiskUsage>();
        foreach (var machine in await context.GetApprovedMachinesAsync(token))
        {
            var result = await context.CallMachineAsync(MachineWorkflows.DiskUsage, machine, input, token);
            if (result.DuplicateMountsSkipped > 0)
            {
                await context.TraceAsync(
                    $"Machine {machine} deduplicated {result.DuplicateMountsSkipped} duplicate mount row(s) sharing a backing filesystem (such as Btrfs subvolumes or bind mounts).",
                    token);
            }
            if (result.Partial)
            {
                await context.TraceAsync(
                    $"Machine {machine} returned partial disk usage totals (non-zero df exit); inspect machine workflow {result.WorkflowId}.",
                    token);
                await context.WarningAsync(token);
            }
            checked { total += result.TotalBytes; used += result.UsedBytes; available += result.AvailableBytes; }
            machines.Add(new MachineDiskUsage(machine, result));
        }
        return new ClusterDiskUsageResult(total, used, available, machines.Count, machines);
    }
}
