using System.Collections.Concurrent;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows;

namespace Aiursoft.DMS.Tests;

[TestClass]
public class DiskUsageTests
{
    [TestMethod]
    public void FilesystemTotalsUseByteCountsAndDoNotInventReservedSpace()
    {
        var id = Guid.NewGuid();
        var result = MachineDiskUsageWorkflow.Parse("Taille Utilisé Disponible\r\n 100 20 70\r\n 9007199254740991 1 9007199254740980\n", id);
        Assert.AreEqual(id, result.WorkflowId); Assert.AreEqual(2, result.Filesystems);
        Assert.AreEqual(9007199254741091L, result.TotalBytes);
        Assert.AreEqual(21L, result.UsedBytes); Assert.AreEqual(9007199254741050L, result.AvailableBytes);
        Assert.AreNotEqual(result.TotalBytes - result.UsedBytes, result.AvailableBytes);
    }

    [TestMethod]
    public void NegativeAvailableSpaceIsPreservedRatherThanClamped()
    {
        var result = MachineDiskUsageWorkflow.Parse("Size Used Avail\n100 100 -10\n", Guid.NewGuid());
        Assert.AreEqual(-10L, result.AvailableBytes);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("Size Used Avail\n")]
    [DataRow("Size Used Avail\n100 bad 50\n")]
    [DataRow("Size Used Avail\n100 20 -\n")]
    [DataRow("Size Used Avail\n100 20 70 extra\n")]
    [DataRow("Size Used Avail\n-100 20 70\n")]
    [DataRow("Size Used Avail\n100 -20 70\n")]
    public void MissingOrInvalidFilesystemValuesDoNotBecomeSuccessfulZeroTotals(string output) =>
        Assert.Throws<InvalidDataException>(() => MachineDiskUsageWorkflow.Parse(output, Guid.NewGuid()));

    [TestMethod]
    public void EqualSizedDistinctFilesystemsAreNotDeduplicatedByTheirCounters()
    {
        var result = MachineDiskUsageWorkflow.Parse("Size Used Avail\n100 20 70\n100 20 70\n", Guid.NewGuid());
        Assert.AreEqual(200L, result.TotalBytes); Assert.AreEqual(2, result.Filesystems);

        var detailed = MachineDiskUsageWorkflow.Parse(
            "Filesystem Type 1B-blocks Used Avail\n/dev/sda1 ext4 100 20 70\n/dev/sdb1 ext4 100 20 70\n",
            Guid.NewGuid());
        Assert.AreEqual(200L, detailed.TotalBytes);
        Assert.AreEqual(2, detailed.Filesystems);
        Assert.AreEqual(0, detailed.DuplicateMountsSkipped);
    }

    [TestMethod]
    public void BtrfsSubvolumesAndBindMountsSharingBackingSourceAreDeduplicated()
    {
        const string btrfsDf =
            "Filesystem Type 1B-blocks Used Avail\n" +
            "/dev/nvme0n1p2 btrfs 867059105792 397341913088 454586077184\n" +
            "/dev/nvme0n1p2 btrfs 867059105792 397341913088 454586077184\n" +
            "/dev/nvme0n1p2 btrfs 867059105792 397341913088 454586077184\n" +
            "/dev/nvme0n1p1 vfat 535805952 6389760 529416192\n";

        var result = MachineDiskUsageWorkflow.Parse(btrfsDf, Guid.NewGuid());
        Assert.AreEqual(2, result.Filesystems);
        Assert.AreEqual(2, result.DuplicateMountsSkipped);
        Assert.AreEqual(867059105792L + 535805952L, result.TotalBytes);
        Assert.AreEqual(397341913088L + 6389760L, result.UsedBytes);
        Assert.AreEqual(454586077184L + 529416192L, result.AvailableBytes);
    }

    [TestMethod]
    public async Task MachineDiskUsageWarnsOnBrokenFuseMountWithValidRowsAndFailsWithZeroRows()
    {
        var partialEvents = new ConcurrentQueue<WorkflowEvent>();
        var partialWorkflow = new MachineDiskUsageWorkflow(new EmptyInput(),
            (_, partialExits, validator) => new ProcessWorkflow(
                "/bin/sh",
                ["-c", "printf 'Filesystem Type 1B-blocks Used Avail\\n/dev/nvme0n1p2 btrfs 1000 470 500\\n/dev/nvme0n1p2 btrfs 1000 470 500\\n'; printf 'df: /root/.gvfs: Transport endpoint is not connected\\n' >&2; exit 1"],
                captureOutput: true,
                partialExitCodes: partialExits,
                isValidPartialStdoutLine: validator));
        var partialId = Guid.NewGuid();
        var raw = await new MachineWorkflowContext(partialId, null, e => { partialEvents.Enqueue(e); return Task.CompletedTask; })
            .RunAsync(partialWorkflow, CancellationToken.None);
        var parsed = MachineWorkflows.DiskUsage.ReadResult(raw);
        Assert.IsTrue(parsed.Partial);
        Assert.AreEqual(1, parsed.Filesystems);
        Assert.AreEqual(1, parsed.DuplicateMountsSkipped);
        Assert.AreEqual(1000L, parsed.TotalBytes);
        Assert.AreEqual(RunState.Warning, partialEvents.Last(e => !e.IsTrace && e.WorkflowId == partialId).State);
        var trace = string.Join('\n', partialEvents.Where(e => e.IsTrace).Select(e => e.Message));
        StringAssert.Contains(trace, "/root/.gvfs");
        StringAssert.Contains(trace, "Deduplicated 1 duplicate mount");

        var failEvents = new ConcurrentQueue<WorkflowEvent>();
        var failWorkflow = new MachineDiskUsageWorkflow(new EmptyInput(),
            (_, partialExits, validator) => new ProcessWorkflow(
                "/bin/sh",
                ["-c", "printf 'df: /root/.gvfs: Transport endpoint is not connected\\n' >&2; exit 1"],
                captureOutput: true,
                partialExitCodes: partialExits,
                isValidPartialStdoutLine: validator));
        var failId = Guid.NewGuid();
        await Assert.ThrowsAsync<ChildWorkflowException>(() =>
            new MachineWorkflowContext(failId, null, e => { failEvents.Enqueue(e); return Task.CompletedTask; })
                .RunAsync(failWorkflow, CancellationToken.None));
        Assert.AreEqual(RunState.Failed, failEvents.Last(e => !e.IsTrace && e.WorkflowId == failId).State);
    }

    [TestMethod]
    public void FilesystemSumCannotSilentlyOverflow() =>
        Assert.Throws<OverflowException>(() => MachineDiskUsageWorkflow.Parse($"Size Used Avail\n{long.MaxValue} 0 0\n1 0 0\n", Guid.NewGuid()));

    [TestMethod]
    public async Task MachineDiskUsageExecutesRealDf()
    {
        var events = new ConcurrentQueue<WorkflowEvent>();
        var id = Guid.NewGuid();
        var raw = await new MachineWorkflowContext(id, null, e => { events.Enqueue(e); return Task.CompletedTask; })
            .RunAsync(new MachineDiskUsageWorkflow(new EmptyInput()), CancellationToken.None);
        var parsed = MachineWorkflows.DiskUsage.ReadResult(raw);
        Assert.IsGreaterThanOrEqualTo(1, parsed.Filesystems);
        Assert.IsGreaterThan(0L, parsed.TotalBytes);
        Assert.IsFalse(parsed.Partial);
        Assert.AreEqual(RunState.Succeeded, events.Last(e => !e.IsTrace && e.WorkflowId == id).State);
    }
}
