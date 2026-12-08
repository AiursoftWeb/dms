using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows;
using Aiursoft.DMS.Workflows.Operations;

namespace Aiursoft.DMS.Tests;

[TestClass]
public class BcacheWorkflowTests
{
    private const string SampleCacheSetUuid = "11111111-2222-3333-4444-555555555555";
    private const string OrphanCacheSetUuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

    private sealed class MemoryArtifactTransport : IAgentArtifactTransport
    {
        public Dictionary<Guid, (string Name, string Kind, byte[] Bytes)> Uploaded { get; } = [];

        public async Task<ArtifactReference> UploadAsync(Guid workflowId, string file, string name, string kind, CancellationToken token)
        {
            var bytes = await File.ReadAllBytesAsync(file, token);
            var id = Guid.NewGuid();
            Uploaded[id] = (name, kind, bytes);
            return new ArtifactReference(id, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length, kind, name);
        }

        public async Task DownloadAsync(ArtifactReference artifact, string file, CancellationToken token)
        {
            var item = Uploaded[artifact.Id];
            await File.WriteAllBytesAsync(file, item.Bytes, token);
        }
    }

    private static async Task<(OperationResult Result, WorkflowEvent[] Events)> RunAsync<TInput>(
        MachineWorkflowDefinition<TInput, OperationResult> definition,
        TInput input,
        OperationHost host,
        IAgentArtifactTransport? artifacts = null)
    {
        var registry = new MachineWorkflowRegistry();
        var agent = new AgentEnvironment(Guid.NewGuid(), "1.0.0", 0, 0, Artifacts: artifacts, Operations: host);
        var workflow = registry.Create(definition.Name, definition.Serialize(input), agent);
        var events = new ConcurrentQueue<WorkflowEvent>();
        var context = new MachineWorkflowContext(Guid.NewGuid(), null, e =>
        {
            events.Enqueue(e);
            return Task.CompletedTask;
        }, agent, registry);
        var raw = await context.RunAsync(workflow, CancellationToken.None);
        return (definition.ReadResult(raw), events.ToArray());
    }

    private static string TraceData(IEnumerable<WorkflowEvent> events) =>
        string.Concat(events.Where(e => e.IsTrace && e.Source == "data").Select(e => e.Message));

    [TestMethod]
    public async Task BcacheInfoCollectsFullTopologyParametersStatsSuperblocksAndExportsArtifact()
    {
        var root = Directory.CreateTempSubdirectory("dms-bcache-info-").FullName;
        try
        {
            // Underlying physical backing & cache device sysfs dirs
            var backingSysBcache = Directory.CreateDirectory(Path.Combine(root, "sys/devices/pci0000/block/sda/sda1/bcache")).FullName;
            var cacheSysBcache = Directory.CreateDirectory(Path.Combine(root, "sys/devices/pci0000/block/nvme0n1/nvme0n1p2/bcache")).FullName;
            var inactiveBacking = Directory.CreateDirectory(Path.Combine(root, "sys/block/sdb/sdb1/bcache")).FullName;
            await File.WriteAllTextAsync(Path.Combine(inactiveBacking, "state"), "no cache\n");
            await File.WriteAllTextAsync(Path.Combine(inactiveBacking, "running"), "0\n");

            // Populate backing bcache sysfs
            await File.WriteAllTextAsync(Path.Combine(backingSysBcache, "cache_mode"), "writethrough [writeback] writearound none\n");
            await File.WriteAllTextAsync(Path.Combine(backingSysBcache, "state"), "dirty\n");
            await File.WriteAllTextAsync(Path.Combine(backingSysBcache, "running"), "1\n");
            await File.WriteAllTextAsync(Path.Combine(backingSysBcache, "dirty_data"), "12.5M\n");
            await File.WriteAllTextAsync(Path.Combine(backingSysBcache, "sequential_cutoff"), "4.0M\n");
            await File.WriteAllTextAsync(Path.Combine(backingSysBcache, "writeback_percent"), "10\n");
            await File.WriteAllTextAsync(Path.Combine(backingSysBcache, "writeback_running"), "1\n");
            await File.WriteAllTextAsync(Path.Combine(backingSysBcache, "writeback_delay"), "30\n");
            await File.WriteAllTextAsync(Path.Combine(backingSysBcache, "writeback_rate"), "4.0M\n");
            await File.WriteAllTextAsync(Path.Combine(backingSysBcache, "writeback_rate_minimum"), "8\n");
            await File.WriteAllTextAsync(Path.Combine(backingSysBcache, "readahead"), "0.0k\n");
            await File.WriteAllTextAsync(Path.Combine(backingSysBcache, "label"), "data-pool\n");

            var stats5m = Directory.CreateDirectory(Path.Combine(backingSysBcache, "stats_five_minute")).FullName;
            await File.WriteAllTextAsync(Path.Combine(stats5m, "cache_hit_ratio"), "92\n");
            await File.WriteAllTextAsync(Path.Combine(stats5m, "cache_hits"), "920\n");
            await File.WriteAllTextAsync(Path.Combine(stats5m, "cache_misses"), "80\n");
            var statsTotal = Directory.CreateDirectory(Path.Combine(backingSysBcache, "stats_total")).FullName;
            await File.WriteAllTextAsync(Path.Combine(statsTotal, "cache_hit_ratio"), "88\n");
            await File.WriteAllTextAsync(Path.Combine(statsTotal, "cache_hits"), "88000\n");
            await File.WriteAllTextAsync(Path.Combine(statsTotal, "cache_misses"), "12000\n");

            // Populate cache device sysfs
            await File.WriteAllTextAsync(Path.Combine(cacheSysBcache, "discard"), "1\n");
            await File.WriteAllTextAsync(Path.Combine(cacheSysBcache, "cache_replacement_policy"), "[lru] fifo random\n");
            await File.WriteAllTextAsync(Path.Combine(cacheSysBcache, "written"), "256.0G\n");
            await File.WriteAllTextAsync(Path.Combine(cacheSysBcache, "btree_written"), "12.0G\n");
            await File.WriteAllTextAsync(Path.Combine(cacheSysBcache, "metadata_written"), "24.0G\n");
            await File.WriteAllTextAsync(Path.Combine(cacheSysBcache, "io_errors"), "0\n");
            await File.WriteAllTextAsync(Path.Combine(cacheSysBcache, "nbuckets"), "1048576\n");

            // Active cache set + orphan cache set
            var csetDir = Directory.CreateDirectory(Path.Combine(root, $"sys/fs/bcache/{SampleCacheSetUuid}")).FullName;
            await File.WriteAllTextAsync(Path.Combine(csetDir, "block_size"), "4.0k\n");
            await File.WriteAllTextAsync(Path.Combine(csetDir, "bucket_size"), "512.0k\n");
            await File.WriteAllTextAsync(Path.Combine(csetDir, "cache_available_percent"), "67\n");
            await File.WriteAllTextAsync(Path.Combine(csetDir, "congested"), "0\n");
            await File.WriteAllTextAsync(Path.Combine(csetDir, "congested_read_threshold_us"), "2000\n");
            await File.WriteAllTextAsync(Path.Combine(csetDir, "congested_write_threshold_us"), "20000\n");
            await File.WriteAllTextAsync(Path.Combine(csetDir, "journal_delay_ms"), "100\n");
            var csetInternal = Directory.CreateDirectory(Path.Combine(csetDir, "internal")).FullName;
            await File.WriteAllTextAsync(Path.Combine(csetInternal, "btree_nodes"), "42\n");
            Directory.CreateSymbolicLink(Path.Combine(csetDir, "cache0"), cacheSysBcache);
            Directory.CreateSymbolicLink(Path.Combine(csetDir, "bdev0"), backingSysBcache);

            var orphanDir = Directory.CreateDirectory(Path.Combine(root, $"sys/fs/bcache/{OrphanCacheSetUuid}")).FullName;
            await File.WriteAllTextAsync(Path.Combine(orphanDir, "cache_available_percent"), "100\n");

            // /sys/block/bcache0 with symlinks, slaves, holders
            var bcache0Dir = Directory.CreateDirectory(Path.Combine(root, "sys/block/bcache0")).FullName;
            await File.WriteAllTextAsync(Path.Combine(bcache0Dir, "size"), "209715200\n");
            Directory.CreateSymbolicLink(Path.Combine(bcache0Dir, "bcache"), backingSysBcache);
            Directory.CreateSymbolicLink(Path.Combine(backingSysBcache, "cache"), csetDir);
            Directory.CreateSymbolicLink(Path.Combine(backingSysBcache, "dev"), bcache0Dir);

            var slavesDir = Directory.CreateDirectory(Path.Combine(bcache0Dir, "slaves")).FullName;
            await File.WriteAllTextAsync(Path.Combine(slavesDir, "sda1"), "");
            await File.WriteAllTextAsync(Path.Combine(slavesDir, "nvme0n1p2"), "");
            var holdersDir = Directory.CreateDirectory(Path.Combine(bcache0Dir, "holders")).FullName;
            await File.WriteAllTextAsync(Path.Combine(holdersDir, "dm-0"), "");

            var lsblkJson = """
            {
              "blockdevices": [
                {
                  "name": "sda", "kname": "sda", "path": "/dev/sda", "type": "disk", "size": 4000787030016, "model": "WDC WD40", "rota": true,
                  "children": [
                    {
                      "name": "sda1", "kname": "sda1", "path": "/dev/sda1", "type": "part", "size": 107374182400, "rota": true, "fstype": "bcache", "pkname": "sda",
                      "children": [
                        {
                          "name": "bcache0", "kname": "bcache0", "path": "/dev/bcache0", "type": "disk", "size": 107374182400, "fstype": "crypto_LUKS",
                          "children": [
                            { "name": "data_crypt", "kname": "dm-0", "path": "/dev/mapper/data_crypt", "type": "crypt", "size": 107357405184, "fstype": "ext4", "mountpoint": "/srv/data" }
                          ]
                        }
                      ]
                    }
                  ]
                },
                {
                  "name": "nvme0n1", "kname": "nvme0n1", "path": "/dev/nvme0n1", "type": "disk", "size": 1000204886016, "model": "Samsung 990 PRO", "rota": false,
                  "children": [
                    { "name": "nvme0n1p2", "kname": "nvme0n1p2", "path": "/dev/nvme0n1p2", "type": "part", "size": 536870912000, "rota": false, "fstype": "bcache", "pkname": "nvme0n1" }
                  ]
                }
              ]
            }
            """;

            var findmntJson = """
            {
              "filesystems": [
                {
                  "target": "/", "source": "/dev/nvme0n1p1", "fstype": "ext4", "options": "rw", "maj:min": "259:1",
                  "children": [
                    { "target": "/srv/data", "source": "/dev/mapper/data_crypt", "fstype": "ext4", "options": "rw,noatime", "maj:min": "252:0" }
                  ]
                }
              ]
            }
            """;

            var host = new OperationHost(root, (cmd, _) =>
            {
                if (cmd.Executable == "lsblk") return Task.FromResult(new NativeResult(0, lsblkJson, ""));
                if (cmd.Executable == "findmnt") return Task.FromResult(new NativeResult(0, findmntJson, ""));
                if (cmd.Executable == "bcache-super-show")
                {
                    var dev = cmd.Arguments[0];
                    var output = dev == "/dev/sda1"
                        ? "sb.magic\t\tok\nsb.version\t\t1 [backing device]\ndev.label\t\tdata-pool\ndev.uuid\t\t99999999-1111-2222-3333-444444444444\ncset.uuid\t\t11111111-2222-3333-4444-555555555555\n"
                        : "sb.magic\t\tok\nsb.version\t\t3 [cache device]\ndev.uuid\t\t88888888-1111-2222-3333-444444444444\ncset.uuid\t\t11111111-2222-3333-4444-555555555555\n";
                    return Task.FromResult(new NativeResult(0, output, ""));
                }
                throw new NotSupportedException(cmd.Executable);
            });

            var artifacts = new MemoryArtifactTransport();
            var (result, events) = await RunAsync(
                OperationsWorkflows.LayoutBcacheInfo,
                new BcacheInfoInput(ExportArtifact: true),
                host,
                artifacts);

            Assert.IsTrue(result.Complete);
            Assert.IsNotNull(result.Artifact);
            Assert.AreEqual("bcache-info.json", result.Artifact.Name);
            Assert.IsTrue(artifacts.Uploaded.ContainsKey(result.Artifact.Id));

            using var doc = JsonDocument.Parse(TraceData(events));
            var json = doc.RootElement;
            Assert.AreEqual(1, json.GetProperty("Summary").GetProperty("BcacheDeviceCount").GetInt32());
            Assert.AreEqual(2, json.GetProperty("Summary").GetProperty("CacheSetCount").GetInt32());
            Assert.AreEqual(1, json.GetProperty("Summary").GetProperty("OrphanedCacheSetCount").GetInt32());
            Assert.AreEqual(1, json.GetProperty("Summary").GetProperty("InactiveBlockDeviceCount").GetInt32());
            Assert.IsTrue(json.GetProperty("Summary").GetProperty("SuperblockToolAvailable").GetBoolean());

            var topo = json.GetProperty("Topology")[0];
            Assert.AreEqual("bcache0", topo.GetProperty("BcacheDevice").GetString());
            Assert.AreEqual("/dev/sda1", topo.GetProperty("BackingDevice").GetString());
            Assert.AreEqual(SampleCacheSetUuid, topo.GetProperty("CacheSetUuid").GetString());
            Assert.AreEqual("/dev/nvme0n1p2", topo.GetProperty("CacheDevices")[0].GetString());
            Assert.AreEqual("dm-0", topo.GetProperty("Holders")[0].GetString());
            Assert.AreEqual("/srv/data", topo.GetProperty("Mounts")[0].GetProperty("Target").GetString());
            Assert.AreEqual("writeback", topo.GetProperty("ActiveCacheMode").GetString());
            Assert.AreEqual("dirty", topo.GetProperty("State").GetString());
            Assert.AreEqual(13107200L, topo.GetProperty("DirtyBytes").GetInt64());

            var backing = json.GetProperty("BackingDevices")[0];
            Assert.AreEqual("92", backing.GetProperty("Stats").GetProperty("stats_five_minute").GetProperty("cache_hit_ratio").GetString());
            Assert.AreEqual("data-pool", backing.GetProperty("Parameters").GetProperty("label").GetString());

            var cset = json.GetProperty("CacheSets").EnumerateArray().First(c => c.GetProperty("Uuid").GetString() == SampleCacheSetUuid);
            Assert.IsFalse(cset.GetProperty("Orphaned").GetBoolean());
            Assert.AreEqual("67", cset.GetProperty("Parameters").GetProperty("cache_available_percent").GetString());
            Assert.AreEqual("42", cset.GetProperty("Internal").GetProperty("btree_nodes").GetString());
            Assert.AreEqual("lru", cset.GetProperty("CacheDevices")[0].GetProperty("ActiveReplacementPolicy").GetString());
            Assert.AreEqual("/dev/nvme0n1p2", cset.GetProperty("CacheDevices")[0].GetProperty("BlockDevicePath").GetString());

            var orphan = json.GetProperty("CacheSets").EnumerateArray().First(c => c.GetProperty("Uuid").GetString() == OrphanCacheSetUuid);
            Assert.IsTrue(orphan.GetProperty("Orphaned").GetBoolean());

            Assert.AreEqual("1 [backing device]", json.GetProperty("Superblocks").GetProperty("/dev/sda1").GetProperty("sb.version").GetString());
            Assert.AreEqual("sdb1", json.GetProperty("InactiveDevices")[0].GetProperty("DeviceName").GetString());

            // Verify exported artifact parses identically as JSON
            using var exportedDoc = JsonDocument.Parse(artifacts.Uploaded[result.Artifact.Id].Bytes);
            Assert.AreEqual(1, exportedDoc.RootElement.GetProperty("Summary").GetProperty("BcacheDeviceCount").GetInt32());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task BcacheInfoGracefullyDegradesWhenOptionalToolsOrDevicesAreMissing()
    {
        var root = Directory.CreateTempSubdirectory("dms-bcache-empty-").FullName;
        try
        {
            var host = new OperationHost(root, (cmd, _) => throw new NotSupportedException($"missing {cmd.Executable}"));
            var (result, _) = await RunAsync(OperationsWorkflows.LayoutBcacheInfo, new BcacheInfoInput(), host);
            Assert.IsTrue(result.Complete);
            Assert.IsNull(result.Artifact);
            StringAssert.Contains(result.Summary, "No bcache");
            Assert.AreEqual(0, result.Facts!.Value.GetProperty("Summary").GetProperty("BcacheDeviceCount").GetInt32());
            Assert.IsFalse(result.Facts.Value.GetProperty("Summary").GetProperty("LsblkAvailable").GetBoolean());
            Assert.IsFalse(result.Facts.Value.GetProperty("Summary").GetProperty("FindmntAvailable").GetBoolean());
            Assert.AreEqual(JsonValueKind.Null, result.Facts.Value.GetProperty("Summary").GetProperty("SuperblockToolAvailable").ValueKind);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task BcacheTuneUpdatesWhitelistedBackingAndCacheSettingsAndVerifiesReadback()
    {
        var root = Directory.CreateTempSubdirectory("dms-bcache-tune-").FullName;
        try
        {
            var bcacheDir = Directory.CreateDirectory(Path.Combine(root, "sys/block/bcache0/bcache")).FullName;
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "cache_mode"), "[writethrough] writeback writearound none\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "sequential_cutoff"), "4.0M\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "writeback_percent"), "10\n");

            var csetDir = Directory.CreateDirectory(Path.Combine(root, $"sys/fs/bcache/{SampleCacheSetUuid}")).FullName;
            await File.WriteAllTextAsync(Path.Combine(csetDir, "congested_read_threshold_us"), "2000\n");
            var slotDir = Directory.CreateDirectory(Path.Combine(csetDir, "cache0")).FullName;
            await File.WriteAllTextAsync(Path.Combine(slotDir, "discard"), "0\n");
            await File.WriteAllTextAsync(Path.Combine(slotDir, "cache_replacement_policy"), "[lru] fifo random\n");

            var input = new BcacheTuneInput(
                Device: "/dev/bcache0",
                CacheSet: SampleCacheSetUuid,
                CacheSlot: "cache0",
                CacheMode: "writeback",
                SequentialCutoff: "16M",
                WritebackPercent: 20,
                CongestedReadThresholdUs: 4000,
                Discard: true,
                CacheReplacementPolicy: "fifo");

            var (result, _) = await RunAsync(OperationsWorkflows.LayoutBcacheTune, input, new OperationHost(root));
            Assert.IsTrue(result.Complete);
            Assert.AreEqual(RiskLevel.Medium, OperationsWorkflows.LayoutBcacheTune.Risk);
            Assert.AreEqual("writeback", (await File.ReadAllTextAsync(Path.Combine(bcacheDir, "cache_mode"))).Trim());
            Assert.AreEqual("16M", (await File.ReadAllTextAsync(Path.Combine(bcacheDir, "sequential_cutoff"))).Trim());
            Assert.AreEqual("20", (await File.ReadAllTextAsync(Path.Combine(bcacheDir, "writeback_percent"))).Trim());
            Assert.AreEqual("4000", (await File.ReadAllTextAsync(Path.Combine(csetDir, "congested_read_threshold_us"))).Trim());
            Assert.AreEqual("1", (await File.ReadAllTextAsync(Path.Combine(slotDir, "discard"))).Trim());
            Assert.AreEqual("fifo", (await File.ReadAllTextAsync(Path.Combine(slotDir, "cache_replacement_policy"))).Trim());
            Assert.AreEqual(6, result.Facts!.Value.GetProperty("Changes").GetArrayLength());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task BcacheTunePreflightFailsWithoutPartialMutationWhenAttributeIsMissing()
    {
        var root = Directory.CreateTempSubdirectory("dms-bcache-tune-preflight-").FullName;
        try
        {
            var bcacheDir = Directory.CreateDirectory(Path.Combine(root, "sys/block/bcache0/bcache")).FullName;
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "cache_mode"), "[writethrough] writeback writearound none\n");
            // sequential_cutoff deliberately absent

            var input = new BcacheTuneInput(Device: "bcache0", CacheMode: "writeback", SequentialCutoff: "8M");
            await Assert.ThrowsAsync<IOException>(() =>
                RunAsync(OperationsWorkflows.LayoutBcacheTune, input, new OperationHost(root)));

            // Verify cache_mode was NOT partially mutated before preflight failed.
            Assert.AreEqual("[writethrough] writeback writearound none", (await File.ReadAllTextAsync(Path.Combine(bcacheDir, "cache_mode"))).Trim());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public void BcacheTuneValidationRejectsInvalidScopesAndOutOfRangeValues()
    {
        Assert.Throws<ArgumentException>(() => new BcacheTuneInput().Validate());
        Assert.Throws<ArgumentException>(() => new BcacheTuneInput(CacheMode: "writeback").Validate());
        Assert.Throws<ArgumentException>(() => new BcacheTuneInput(CongestedReadThresholdUs: 1000).Validate());
        Assert.Throws<ArgumentException>(() => new BcacheTuneInput(CacheSet: SampleCacheSetUuid, Discard: true).Validate());
        Assert.Throws<ArgumentException>(() => new BcacheTuneInput(CacheSlot: "cache0", Discard: true).Validate());
        Assert.Throws<ArgumentException>(() => new BcacheTuneInput(Device: "../sda", CacheMode: "writeback").Validate());
        Assert.Throws<ArgumentException>(() => new BcacheTuneInput(Device: "bcache0", CacheMode: "unsafe").Validate());
        Assert.Throws<ArgumentException>(() => new BcacheTuneInput(Device: "bcache0", WritebackPercent: 41).Validate());
        Assert.Throws<ArgumentException>(() => new BcacheTuneInput(Device: "bcache0", SequentialCutoff: "4M;rm").Validate());
        Assert.Throws<ArgumentException>(() => new BcacheTuneInput(CacheSet: "not-a-uuid", JournalDelayMs: 50).Validate());
        Assert.Throws<ArgumentException>(() => new BcacheTuneInput(CacheSet: SampleCacheSetUuid, CacheSlot: "cache0", CacheReplacementPolicy: "mru").Validate());
    }

    [TestMethod]
    public async Task BcacheFlushDrainsDirtyDataRestoresTemporaryOverridesAndKeepsWritethroughWhenRequested()
    {
        var root = Directory.CreateTempSubdirectory("dms-bcache-flush-").FullName;
        try
        {
            var bcacheDir = Directory.CreateDirectory(Path.Combine(root, "sys/block/bcache0/bcache")).FullName;
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "cache_mode"), "writethrough [writeback] writearound none\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "state"), "dirty\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "running"), "1\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "dirty_data"), "64.0M\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "writeback_percent"), "10\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "writeback_running"), "0\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "writeback_rate"), "8.0M\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "writeback_rate_minimum"), "8\n");

            // Simulate kernel finishing writeback shortly after flush begins.
            var drainTask = Task.Run(async () =>
            {
                await Task.Delay(300);
                await File.WriteAllTextAsync(Path.Combine(bcacheDir, "dirty_data"), "0.0k\n");
                await File.WriteAllTextAsync(Path.Combine(bcacheDir, "state"), "clean\n");
            });

            var (result, _) = await RunAsync(
                OperationsWorkflows.LayoutBcacheFlush,
                new BcacheFlushInput("bcache0", WaitSeconds: 5, SwitchToWritethrough: true, TemporaryWritebackRateMinimum: 20000, PollIntervalSeconds: 1),
                new OperationHost(root));
            await drainTask;

            Assert.IsTrue(result.Complete);
            Assert.AreEqual(RiskLevel.Medium, OperationsWorkflows.LayoutBcacheFlush.Risk);
            Assert.AreEqual("Flushed", result.Facts!.Value.GetProperty("State").GetString());
            // Writethrough persists when requested; temporary pacing settings are restored.
            Assert.AreEqual("writethrough", (await File.ReadAllTextAsync(Path.Combine(bcacheDir, "cache_mode"))).Trim());
            Assert.AreEqual("10", (await File.ReadAllTextAsync(Path.Combine(bcacheDir, "writeback_percent"))).Trim());
            Assert.AreEqual("0", (await File.ReadAllTextAsync(Path.Combine(bcacheDir, "writeback_running"))).Trim());
            Assert.AreEqual("8", (await File.ReadAllTextAsync(Path.Combine(bcacheDir, "writeback_rate_minimum"))).Trim());
            Assert.AreEqual(3, result.Facts.Value.GetProperty("TemporaryOverridesRestored").GetArrayLength());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task BcacheFlushReturnsPendingVerificationAndRestoresOverridesOnTimeout()
    {
        var root = Directory.CreateTempSubdirectory("dms-bcache-flush-timeout-").FullName;
        try
        {
            var bcacheDir = Directory.CreateDirectory(Path.Combine(root, "sys/block/bcache0/bcache")).FullName;
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "cache_mode"), "writethrough [writeback] writearound none\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "state"), "dirty\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "running"), "1\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "dirty_data"), "512.0M\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "writeback_percent"), "15\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "writeback_running"), "1\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "writeback_rate"), "2.0M\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "writeback_rate_minimum"), "16\n");

            var (result, _) = await RunAsync(
                OperationsWorkflows.LayoutBcacheFlush,
                new BcacheFlushInput("bcache0", WaitSeconds: 0, SwitchToWritethrough: false, TemporaryWritebackRateMinimum: 50000),
                new OperationHost(root));

            Assert.IsFalse(result.Complete);
            Assert.AreEqual("PendingVerification", result.Facts!.Value.GetProperty("State").GetString());
            Assert.AreEqual("15", (await File.ReadAllTextAsync(Path.Combine(bcacheDir, "writeback_percent"))).Trim());
            Assert.AreEqual("16", (await File.ReadAllTextAsync(Path.Combine(bcacheDir, "writeback_rate_minimum"))).Trim());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task BcacheFlushAlreadyCleanReturnsImmediatelyWithoutMutatingPacingSettings()
    {
        var root = Directory.CreateTempSubdirectory("dms-bcache-flush-clean-").FullName;
        try
        {
            var bcacheDir = Directory.CreateDirectory(Path.Combine(root, "sys/block/bcache0/bcache")).FullName;
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "cache_mode"), "writethrough [writeback] writearound none\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "state"), "clean\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "running"), "1\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "dirty_data"), "0.0k\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "writeback_percent"), "12\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "writeback_running"), "1\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "writeback_rate"), "0.0k\n");
            await File.WriteAllTextAsync(Path.Combine(bcacheDir, "writeback_rate_minimum"), "8\n");

            var (result, _) = await RunAsync(
                OperationsWorkflows.LayoutBcacheFlush,
                new BcacheFlushInput("bcache0", WaitSeconds: 10, SwitchToWritethrough: false, TemporaryWritebackRateMinimum: 9000),
                new OperationHost(root));

            Assert.IsTrue(result.Complete);
            Assert.IsTrue(result.Facts!.Value.GetProperty("AlreadyClean").GetBoolean());
            Assert.AreEqual(0, result.Facts.Value.GetProperty("TemporaryOverridesRestored").GetArrayLength());
            Assert.AreEqual("12", (await File.ReadAllTextAsync(Path.Combine(bcacheDir, "writeback_percent"))).Trim());
            Assert.AreEqual("8", (await File.ReadAllTextAsync(Path.Combine(bcacheDir, "writeback_rate_minimum"))).Trim());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task BcacheInfoRequiresArtifactTransportWhenExportArtifactIsExplicitlyRequested()
    {
        var root = Directory.CreateTempSubdirectory("dms-bcache-no-transport-").FullName;
        try
        {
            var host = new OperationHost(root, (_, _) => throw new NotSupportedException("no tool"));
            await Assert.ThrowsAsync<NotSupportedException>(() =>
                RunAsync(OperationsWorkflows.LayoutBcacheInfo, new BcacheInfoInput(ExportArtifact: true), host));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    [DataRow("0", 0L)]
    [DataRow("0.0k", 0L)]
    [DataRow("512", 512L)]
    [DataRow("4.0k", 4096L)]
    [DataRow("12.5M", 13107200L)]
    [DataRow("1.5G", 1610612736L)]
    public void TryParseBcacheBytesParsesKernelHumanSizes(string raw, long expected)
    {
        Assert.AreEqual(expected, BcacheOperations.TryParseBcacheBytes(raw));
    }
}
