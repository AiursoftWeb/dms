using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Workflows.Operations;

public static partial class BcacheOperations
{
    private const int MaxDiscoveredDevices = 100;
    private const int MaxSuperblockProbes = 64;

    private static readonly string[] CoreBackingFields =
    [
        "cache_mode",
        "state",
        "dirty_data",
        "sequential_cutoff",
        "writeback_percent",
        "writeback_running",
        "running"
    ];

    private static readonly string[] ExtendedBackingFields =
    [
        "label",
        "readahead",
        "writeback_delay",
        "writeback_metadata",
        "writeback_rate",
        "writeback_rate_minimum",
        "writeback_rate_update_seconds",
        "writeback_rate_p_term_inverse",
        "writeback_rate_i_term_inverse",
        "writeback_rate_debug",
        "stop_when_cache_set_failed",
        "io_disable",
        "bypassed"
    ];

    private static readonly string[] StatWindows =
    [
        "stats_five_minute",
        "stats_hour",
        "stats_day",
        "stats_total"
    ];

    private static readonly string[] StatFields =
    [
        "cache_hit_ratio",
        "cache_hits",
        "cache_misses",
        "cache_bypass_hits",
        "cache_bypass_misses",
        "cache_miss_collisions",
        "cache_readaheads",
        "bypassed"
    ];

    private static readonly string[] CacheSetFields =
    [
        "block_size",
        "bucket_size",
        "cache_available_percent",
        "congested",
        "congested_read_threshold_us",
        "congested_write_threshold_us",
        "btree_cache_size",
        "average_key_size",
        "journal_delay_ms",
        "errors",
        "io_error_limit",
        "io_error_halflife",
        "root_usage_percent",
        "tree_depth",
        "active_journal_entries",
        "bset_tree_stats"
    ];

    private static readonly string[] CacheSetInternalFields =
    [
        "btree_nodes",
        "bset_tree_stats",
        "writeback_keys_done",
        "writeback_keys_failed",
        "btree_gc_average_duration_ms",
        "btree_gc_max_duration_ms",
        "btree_gc_last_sec"
    ];

    private static readonly string[] CacheDeviceFields =
    [
        "discard",
        "cache_replacement_policy",
        "written",
        "btree_written",
        "metadata_written",
        "io_errors",
        "nbuckets",
        "freelist_percent",
        "priority_stats"
    ];

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    public static async Task<OperationResult> BcacheInfoAsync(
        MachineWorkflowContext context,
        BcacheInfoInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        input.Validate();
        if (input.ExportArtifact && agent.Artifacts == null)
            throw new NotSupportedException("This Agent host has no artifact transport.");

        var host = OperationOutput.Host(agent);
        var (lsblkAvailable, blockByName) = await ReadLsblkIndexAsync(host, token);
        var (findmntAvailable, mountsBySource) = await ReadFindmntIndexAsync(host, token);

        var cacheSets = await ReadCacheSetsAsync(host, blockByName, token);
        var cacheSetByUuid = cacheSets.ToDictionary(c => c.Uuid, StringComparer.OrdinalIgnoreCase);

        var backingDevices = await ReadBackingDevicesAsync(host, cacheSetByUuid, blockByName, mountsBySource, token);
        var knownBackingDevNames = new HashSet<string>(
            backingDevices.Where(d => d.BackingDeviceName != null).Select(d => d.BackingDeviceName!),
            StringComparer.Ordinal);
        var knownCacheDevNames = new HashSet<string>(
            cacheSets.SelectMany(c => c.CacheDevices).Where(cd => cd.BlockDeviceName != null).Select(cd => cd.BlockDeviceName!),
            StringComparer.Ordinal);

        var unregisteredOrInactive = await ReadInactiveBcacheBlockDevicesAsync(host, knownBackingDevNames, knownCacheDevNames, token);

        var probeTargets = knownBackingDevNames
            .Concat(knownCacheDevNames)
            .Concat(unregisteredOrInactive.Select(u => u.DeviceName))
            .Where(name => SafeBlockNameRegex().IsMatch(name))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .Take(MaxSuperblockProbes)
            .ToArray();

        var (superblockToolAvailable, superblocks) = await ReadSuperblocksAsync(host, probeTargets, token);

        var topology = backingDevices.Select(device => new
        {
            device.BcacheDevice,
            device.DevicePath,
            device.BackingDevice,
            BackingDeviceInfo = device.BackingDeviceName != null && blockByName.TryGetValue(device.BackingDeviceName, out var bInfo) ? bInfo : null,
            device.CacheSetUuid,
            device.CacheDevices,
            device.Holders,
            device.Mounts,
            device.ActiveCacheMode,
            device.State,
            device.Running,
            device.DirtyData,
            device.DirtyBytes
        }).ToArray();

        var hasAnyBcache = backingDevices.Count > 0 || cacheSets.Count > 0 || unregisteredOrInactive.Count > 0;
        var summary = hasAnyBcache
            ? $"Bcache topology and details collected ({backingDevices.Count} bcache device(s), {cacheSets.Count} cache set(s))."
            : "No bcache devices or cache sets are present.";

        var report = new
        {
            Summary = new
            {
                BcacheDeviceCount = backingDevices.Count,
                CacheSetCount = cacheSets.Count,
                OrphanedCacheSetCount = cacheSets.Count(c => c.Orphaned),
                InactiveBlockDeviceCount = unregisteredOrInactive.Count,
                LsblkAvailable = lsblkAvailable,
                FindmntAvailable = findmntAvailable,
                SuperblockToolAvailable = superblockToolAvailable
            },
            Topology = topology,
            BackingDevices = backingDevices,
            CacheSets = cacheSets,
            InactiveDevices = unregisteredOrInactive,
            Superblocks = superblocks
        };

        ArtifactReference? artifact = null;
        var compactJson = JsonSerializer.Serialize(report);
        if ((input.ExportArtifact || compactJson.Length > 8192) && agent.Artifacts != null)
        {
            var file = Path.Combine(Path.GetTempPath(), "dms-bcache-info-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var prettyJson = JsonSerializer.Serialize(report, IndentedJson);
                await File.WriteAllTextAsync(file, prettyJson, new UTF8Encoding(false), token);
                artifact = await agent.Artifacts.UploadAsync(context.Id, file, "bcache-info.json", "file", token);
            }
            finally
            {
                if (File.Exists(file)) File.Delete(file);
            }
        }

        return await OperationOutput.ReportAsync(context, summary, report, complete: true, artifact: artifact);
    }

    public static async Task<OperationResult> BcacheTuneAsync(
        MachineWorkflowContext context,
        BcacheTuneInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        input.Validate();
        var host = OperationOutput.Host(agent);

        var normalizedDevice = input.Device != null ? BcacheValidation.NormalizeBcacheDevice(input.Device) : null;
        var cacheSet = input.CacheSet != null ? BcacheValidation.ValidateCacheSet(input.CacheSet) : null;
        var cacheSlot = input.CacheSlot != null ? BcacheValidation.ValidateCacheSlot(input.CacheSlot) : null;

        List<(string Scope, string Parameter, string SysfsPath, string RequestedValue)> plan = [];

        if (normalizedDevice != null)
        {
            var bcacheDir = $"/sys/block/{normalizedDevice}/bcache";
            if (!Directory.Exists(host.FilePath(bcacheDir)))
                throw new IOException($"Bcache device '{normalizedDevice}' does not exist under {bcacheDir}.");

            if (input.CacheMode != null)
                plan.Add(("backing", "cache_mode", $"{bcacheDir}/cache_mode", BcacheValidation.ValidateCacheMode(input.CacheMode)));
            if (input.SequentialCutoff != null)
                plan.Add(("backing", "sequential_cutoff", $"{bcacheDir}/sequential_cutoff", BcacheValidation.ValidateSizeToken(input.SequentialCutoff, "sequential-cutoff")));
            if (input.WritebackPercent != null)
                plan.Add(("backing", "writeback_percent", $"{bcacheDir}/writeback_percent", input.WritebackPercent.Value.ToString(CultureInfo.InvariantCulture)));
            if (input.WritebackDelay != null)
                plan.Add(("backing", "writeback_delay", $"{bcacheDir}/writeback_delay", input.WritebackDelay.Value.ToString(CultureInfo.InvariantCulture)));
            if (input.WritebackRateMinimum != null)
                plan.Add(("backing", "writeback_rate_minimum", $"{bcacheDir}/writeback_rate_minimum", input.WritebackRateMinimum.Value.ToString(CultureInfo.InvariantCulture)));
            if (input.WritebackRunning != null)
                plan.Add(("backing", "writeback_running", $"{bcacheDir}/writeback_running", input.WritebackRunning.Value ? "1" : "0"));
            if (input.Readahead != null)
                plan.Add(("backing", "readahead", $"{bcacheDir}/readahead", BcacheValidation.ValidateSizeToken(input.Readahead, "readahead")));
        }

        if (cacheSet != null)
        {
            var csetDir = $"/sys/fs/bcache/{cacheSet}";
            if (!Directory.Exists(host.FilePath(csetDir)))
                throw new IOException($"Bcache cache set '{cacheSet}' does not exist under {csetDir}.");

            if (input.CongestedReadThresholdUs != null)
                plan.Add(("cache_set", "congested_read_threshold_us", $"{csetDir}/congested_read_threshold_us", input.CongestedReadThresholdUs.Value.ToString(CultureInfo.InvariantCulture)));
            if (input.CongestedWriteThresholdUs != null)
                plan.Add(("cache_set", "congested_write_threshold_us", $"{csetDir}/congested_write_threshold_us", input.CongestedWriteThresholdUs.Value.ToString(CultureInfo.InvariantCulture)));
            if (input.JournalDelayMs != null)
                plan.Add(("cache_set", "journal_delay_ms", $"{csetDir}/journal_delay_ms", input.JournalDelayMs.Value.ToString(CultureInfo.InvariantCulture)));

            if (cacheSlot != null)
            {
                var slotDir = $"{csetDir}/{cacheSlot}";
                if (!Directory.Exists(host.FilePath(slotDir)))
                    throw new IOException($"Bcache cache device slot '{cacheSlot}' does not exist under {slotDir}.");

                if (input.Discard != null)
                    plan.Add(("cache_slot", "discard", $"{slotDir}/discard", input.Discard.Value ? "1" : "0"));
                if (input.CacheReplacementPolicy != null)
                    plan.Add(("cache_slot", "cache_replacement_policy", $"{slotDir}/cache_replacement_policy", BcacheValidation.ValidateReplacementPolicy(input.CacheReplacementPolicy)));
            }
        }

        // Preflight: verify every target sysfs file exists before mutating anything.
        var beforeValues = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in plan)
        {
            if (!File.Exists(host.FilePath(item.SysfsPath)))
                throw new IOException($"Target bcache sysfs attribute '{item.SysfsPath}' does not exist.");
            beforeValues[item.SysfsPath] = await TryReadSysfsAsync(host, item.SysfsPath, token) ?? "unavailable";
        }

        List<object> changes = [];
        foreach (var item in plan)
        {
            await context.TraceAsync($"Updating {item.SysfsPath}: '{beforeValues[item.SysfsPath]}' -> '{item.RequestedValue}'.");
            await host.WriteSysfsAsync(item.SysfsPath, item.RequestedValue, token);
            var after = await TryReadSysfsAsync(host, item.SysfsPath, token) ?? "unavailable";
            changes.Add(new
            {
                item.Scope,
                item.Parameter,
                Path = item.SysfsPath,
                Requested = item.RequestedValue,
                Before = beforeValues[item.SysfsPath],
                After = after
            });
        }

        return await OperationOutput.ReportAsync(context,
            $"Applied {changes.Count} bcache runtime parameter change(s) and verified readback.",
            new
            {
                Device = normalizedDevice,
                CacheSet = cacheSet,
                CacheSlot = cacheSlot,
                Changes = changes
            });
    }

    public static async Task<OperationResult> BcacheFlushAsync(
        MachineWorkflowContext context,
        BcacheFlushInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        input.Validate();
        var host = OperationOutput.Host(agent);
        var device = BcacheValidation.NormalizeBcacheDevice(input.Device);
        var bcacheDir = $"/sys/block/{device}/bcache";
        if (!Directory.Exists(host.FilePath(bcacheDir)))
            throw new IOException($"Bcache device '{device}' does not exist under {bcacheDir}.");

        var initial = await ReadFlushSnapshotAsync(host, bcacheDir, token);
        await context.TraceAsync(
            $"Initial bcache state for {device}: state={initial.State}, dirty_data={initial.DirtyData}, cache_mode={initial.ActiveCacheMode ?? initial.CacheMode}.");

        if (IsFlushed(initial) && !input.SwitchToWritethrough)
        {
            return await OperationOutput.ReportAsync(context,
                $"Bcache device '{device}' already has no dirty data.",
                new
                {
                    Device = device,
                    State = "Flushed",
                    AlreadyClean = true,
                    Before = initial,
                    After = initial,
                    TemporaryOverridesRestored = Array.Empty<object>(),
                    Samples = Array.Empty<object>()
                });
        }

        var cacheModePath = $"{bcacheDir}/cache_mode";
        var writebackRunningPath = $"{bcacheDir}/writeback_running";
        var writebackPercentPath = $"{bcacheDir}/writeback_percent";
        var writebackRateMinPath = $"{bcacheDir}/writeback_rate_minimum";

        if (input.SwitchToWritethrough)
        {
            if (!File.Exists(host.FilePath(cacheModePath)))
                throw new IOException($"Target bcache sysfs attribute '{cacheModePath}' does not exist.");
            await context.TraceAsync($"Switching {device} cache_mode to writethrough.");
            await host.WriteSysfsAsync(cacheModePath, "writethrough", token);
        }

        List<(string Path, string Parameter, string OriginalValue)> temporaryOverrides = [];
        List<object> samples = [];
        List<object> restored = [];

        try
        {
            if (File.Exists(host.FilePath(writebackRunningPath)) && initial.WritebackRunning != "1")
            {
                temporaryOverrides.Add((writebackRunningPath, "writeback_running", initial.WritebackRunning));
                await host.WriteSysfsAsync(writebackRunningPath, "1", token);
            }

            if (File.Exists(host.FilePath(writebackPercentPath)) && initial.WritebackPercent != "0")
            {
                temporaryOverrides.Add((writebackPercentPath, "writeback_percent", initial.WritebackPercent));
                await host.WriteSysfsAsync(writebackPercentPath, "0", token);
            }

            if (input.TemporaryWritebackRateMinimum != null && File.Exists(host.FilePath(writebackRateMinPath)))
            {
                var targetRate = input.TemporaryWritebackRateMinimum.Value.ToString(CultureInfo.InvariantCulture);
                if (initial.WritebackRateMinimum != targetRate)
                {
                    temporaryOverrides.Add((writebackRateMinPath, "writeback_rate_minimum", initial.WritebackRateMinimum));
                    await host.WriteSysfsAsync(writebackRateMinPath, targetRate, token);
                }
            }

            var deadline = DateTimeOffset.UtcNow.AddSeconds(input.WaitSeconds);
            FlushSnapshot current;
            do
            {
                token.ThrowIfCancellationRequested();
                current = await ReadFlushSnapshotAsync(host, bcacheDir, token);
                samples.Add(new
                {
                    ObservedAtUtc = DateTimeOffset.UtcNow,
                    current.State,
                    current.DirtyData,
                    current.DirtyBytes,
                    current.WritebackRate
                });
                await context.TraceAsync(
                    $"Flush poll {device}: state={current.State}, dirty_data={current.DirtyData}, writeback_rate={current.WritebackRate}.");

                if (IsFlushed(current))
                    break;

                if (DateTimeOffset.UtcNow >= deadline)
                    break;

                var remainingSeconds = (deadline - DateTimeOffset.UtcNow).TotalSeconds;
                var delaySeconds = Math.Min(input.PollIntervalSeconds, Math.Max(0.1, remainingSeconds));
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), token);
            } while (true);

            // Restore temporary pacing overrides before reading final state.
            await RestoreOverridesAsync(host, temporaryOverrides, restored);
            temporaryOverrides.Clear();

            var finalSnapshot = await ReadFlushSnapshotAsync(host, bcacheDir, token);
            var flushed = IsFlushed(finalSnapshot);
            var message = flushed
                ? $"Bcache device '{device}' flushed cleanly (dirty_data={finalSnapshot.DirtyData})."
                : $"Bcache device '{device}' still has dirty data ({finalSnapshot.DirtyData}) after {input.WaitSeconds}s wait window; temporary pacing settings were restored.";

            return await OperationOutput.ReportAsync(context,
                message,
                new
                {
                    Device = device,
                    State = flushed ? "Flushed" : "PendingVerification",
                    AlreadyClean = false,
                    SwitchedToWritethrough = input.SwitchToWritethrough,
                    input.WaitSeconds,
                    Before = initial,
                    After = finalSnapshot,
                    TemporaryOverridesRestored = restored,
                    Samples = samples
                },
                complete: flushed);
        }
        finally
        {
            if (temporaryOverrides.Count > 0)
            {
                await RestoreOverridesAsync(host, temporaryOverrides, restored);
            }
        }
    }

    private static async Task RestoreOverridesAsync(
        OperationHost host,
        List<(string Path, string Parameter, string OriginalValue)> overrides,
        List<object> restored)
    {
        for (var i = overrides.Count - 1; i >= 0; i--)
        {
            var (path, parameter, originalValue) = overrides[i];
            if (originalValue == "unavailable") continue;
            try
            {
                await host.WriteSysfsAsync(path, originalValue, CancellationToken.None);
                var readback = await TryReadSysfsAsync(host, path, CancellationToken.None) ?? "unavailable";
                restored.Add(new { Parameter = parameter, Path = path, RestoredTo = originalValue, Readback = readback });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                restored.Add(new { Parameter = parameter, Path = path, RestoredTo = originalValue, Error = ex.Message });
            }
        }
    }

    // ReSharper disable NotAccessedPositionalProperty.Global
    public sealed record FlushSnapshot(
        string CacheMode,
        string? ActiveCacheMode,
        string State,
        string Running,
        string DirtyData,
        long? DirtyBytes,
        string WritebackPercent,
        string WritebackRunning,
        string WritebackRate,
        string WritebackRateMinimum);
    // ReSharper restore NotAccessedPositionalProperty.Global

    private static async Task<FlushSnapshot> ReadFlushSnapshotAsync(OperationHost host, string bcacheDir, CancellationToken token)
    {
        var cacheMode = await TryReadSysfsAsync(host, $"{bcacheDir}/cache_mode", token) ?? "unavailable";
        var state = await TryReadSysfsAsync(host, $"{bcacheDir}/state", token) ?? "unavailable";
        var running = await TryReadSysfsAsync(host, $"{bcacheDir}/running", token) ?? "unavailable";
        var dirtyData = await TryReadSysfsAsync(host, $"{bcacheDir}/dirty_data", token) ?? "unavailable";
        var wbPercent = await TryReadSysfsAsync(host, $"{bcacheDir}/writeback_percent", token) ?? "unavailable";
        var wbRunning = await TryReadSysfsAsync(host, $"{bcacheDir}/writeback_running", token) ?? "unavailable";
        var wbRate = await TryReadSysfsAsync(host, $"{bcacheDir}/writeback_rate", token) ?? "unavailable";
        var wbRateMin = await TryReadSysfsAsync(host, $"{bcacheDir}/writeback_rate_minimum", token) ?? "unavailable";
        return new FlushSnapshot(
            cacheMode,
            ParseActiveBracketedOption(cacheMode),
            state,
            running,
            dirtyData,
            TryParseBcacheBytes(dirtyData),
            wbPercent,
            wbRunning,
            wbRate,
            wbRateMin);
    }

    private static bool IsFlushed(FlushSnapshot snapshot)
    {
        if (snapshot.DirtyBytes != 0) return false;
        if (snapshot.State != "unavailable" && string.Equals(snapshot.State, "dirty", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    public static long? TryParseBcacheBytes(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var match = HumanSizeRegex().Match(raw.Trim());
        if (!match.Success) return null;
        if (!double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            return null;
        if (number < 0 || double.IsNaN(number) || double.IsInfinity(number)) return null;
        if (number == 0) return 0;

        var unit = match.Groups[2].Value.ToLowerInvariant();
        var multiplier = unit switch
        {
            "" or "b" => 1d,
            "k" or "kb" or "kib" => 1024d,
            "m" or "mb" or "mib" => 1024d * 1024d,
            "g" or "gb" or "gib" => 1024d * 1024d * 1024d,
            "t" or "tb" or "tib" => 1024d * 1024d * 1024d * 1024d,
            "p" or "pb" or "pib" => 1024d * 1024d * 1024d * 1024d * 1024d,
            _ => -1d
        };
        if (multiplier < 0) return null;
        var bytes = number * multiplier;
        return bytes > long.MaxValue ? long.MaxValue : (long)Math.Round(bytes);
    }

    private static string? ParseActiveBracketedOption(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var start = raw.IndexOf('[', StringComparison.Ordinal);
        var end = start >= 0 ? raw.IndexOf(']', start + 1) : -1;
        return start >= 0 && end > start + 1 ? raw.Substring(start + 1, end - start - 1) : null;
    }

    // ReSharper disable NotAccessedPositionalProperty.Global
    public sealed record BlockDeviceMetadata(
        string Name,
        string? KName,
        string? Path,
        string? Type,
        long? SizeBytes,
        string? Model,
        bool? Rotational,
        string? FsType,
        string? Uuid,
        string? Label,
        string? MountPoint,
        string? ParentKName);

    public sealed record MountRecord(
        string Target,
        string Source,
        string? FsType,
        string? Options,
        string? MajMin);

    public sealed record CacheDeviceInfo(
        string Slot,
        string? BlockDeviceName,
        string? BlockDevicePath,
        BlockDeviceMetadata? BlockInfo,
        Dictionary<string, string> Parameters,
        string? ActiveReplacementPolicy);

    public sealed record AttachedBdevRef(
        string Slot,
        string? BackingDeviceName,
        string? BcacheDeviceName);

    public sealed record CacheSetInfo(
        string Uuid,
        bool Orphaned,
        Dictionary<string, string> Parameters,
        Dictionary<string, string> Internal,
        IReadOnlyList<CacheDeviceInfo> CacheDevices,
        IReadOnlyList<AttachedBdevRef> AttachedBackingDevices,
        Dictionary<string, Dictionary<string, string>> Stats);

    public sealed record BackingDeviceInfo(
        string BcacheDevice,
        string DevicePath,
        long? SizeBytes,
        string? BackingDeviceName,
        string? BackingDevice,
        string? CacheSetUuid,
        string? CacheSetLink,
        IReadOnlyList<string> CacheDevices,
        IReadOnlyList<string> Slaves,
        IReadOnlyList<string> Holders,
        IReadOnlyList<MountRecord> Mounts,
        string CacheMode,
        string? ActiveCacheMode,
        string State,
        string Running,
        string DirtyData,
        long? DirtyBytes,
        Dictionary<string, string> Parameters,
        Dictionary<string, Dictionary<string, string>> Stats);

    public sealed record InactiveBcacheDeviceInfo(
        string DeviceName,
        string DevicePath,
        string SysfsBcachePath,
        string Role,
        Dictionary<string, string> Parameters);
    // ReSharper restore NotAccessedPositionalProperty.Global

    private static async Task<IReadOnlyList<CacheSetInfo>> ReadCacheSetsAsync(
        OperationHost host,
        Dictionary<string, BlockDeviceMetadata> blockByName,
        CancellationToken token)
    {
        List<CacheSetInfo> sets = [];
        var fsBcache = host.FilePath("/sys/fs/bcache");
        if (!Directory.Exists(fsBcache)) return sets;

        foreach (var dir in Directory.EnumerateDirectories(fsBcache).OrderBy(d => d, StringComparer.Ordinal).Take(MaxDiscoveredDevices))
        {
            var uuid = Path.GetFileName(dir);
            if (string.IsNullOrWhiteSpace(uuid)) continue;

            var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in CacheSetFields)
            {
                var value = await TryReadSysfsAsync(host, $"/sys/fs/bcache/{uuid}/{field}", token);
                if (value != null) parameters[field] = value;
            }

            var internalMetrics = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in CacheSetInternalFields)
            {
                var value = await TryReadSysfsAsync(host, $"/sys/fs/bcache/{uuid}/internal/{field}", token);
                if (value != null) internalMetrics[field] = value;
            }

            List<CacheDeviceInfo> cacheDevices = [];
            List<AttachedBdevRef> attachedBdevs = [];

            foreach (var entry in Directory.EnumerateFileSystemEntries(dir).OrderBy(e => e, StringComparer.Ordinal))
            {
                var entryName = Path.GetFileName(entry);
                if (CacheSlotEntryRegex().IsMatch(entryName))
                {
                    var link = ReadLinkTarget(entry);
                    var blockName = ExtractBlockDeviceFromBcacheLink(link);
                    var slotParams = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var field in CacheDeviceFields)
                    {
                        var value = await TryReadSysfsAsync(host, $"/sys/fs/bcache/{uuid}/{entryName}/{field}", token);
                        if (value != null) slotParams[field] = value;
                    }

                    slotParams.TryGetValue("cache_replacement_policy", out var rawPolicy);
                    cacheDevices.Add(new CacheDeviceInfo(
                        entryName,
                        blockName,
                        blockName != null ? $"/dev/{blockName}" : null,
                        blockName != null && blockByName.TryGetValue(blockName, out var info) ? info : null,
                        slotParams,
                        ParseActiveBracketedOption(rawPolicy)));
                }
                else if (BdevSlotEntryRegex().IsMatch(entryName))
                {
                    var link = ReadLinkTarget(entry);
                    var backingName = ExtractBlockDeviceFromBcacheLink(link);
                    var devLink = ReadLinkTarget(Path.Combine(entry, "dev"));
                    var bcacheName = ExtractLastSegment(devLink);
                    attachedBdevs.Add(new AttachedBdevRef(entryName, backingName, bcacheName));
                }
            }

            var stats = await ReadStatWindowsAsync(host, $"/sys/fs/bcache/{uuid}", token);
            sets.Add(new CacheSetInfo(
                uuid,
                attachedBdevs.Count == 0,
                parameters,
                internalMetrics,
                cacheDevices,
                attachedBdevs,
                stats));
        }

        return sets;
    }

    private static async Task<IReadOnlyList<BackingDeviceInfo>> ReadBackingDevicesAsync(
        OperationHost host,
        Dictionary<string, CacheSetInfo> cacheSetByUuid,
        Dictionary<string, BlockDeviceMetadata> blockByName,
        Dictionary<string, List<MountRecord>> mountsBySource,
        CancellationToken token)
    {
        List<BackingDeviceInfo> devices = [];
        var sysBlock = host.FilePath("/sys/block");
        if (!Directory.Exists(sysBlock)) return devices;

        foreach (var path in Directory.EnumerateDirectories(sysBlock, "bcache*").OrderBy(p => p, StringComparer.Ordinal).Take(MaxDiscoveredDevices))
        {
            var name = Path.GetFileName(path);
            var bcacheSubdir = $"/sys/block/{name}/bcache";
            var bcacheFullPath = host.FilePath(bcacheSubdir);

            var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in CoreBackingFields)
            {
                parameters[field] = await TryReadSysfsAsync(host, $"{bcacheSubdir}/{field}", token) ?? "unavailable";
            }

            foreach (var field in ExtendedBackingFields)
            {
                var value = await TryReadSysfsAsync(host, $"{bcacheSubdir}/{field}", token);
                if (value != null) parameters[field] = value;
            }

            var stats = await ReadStatWindowsAsync(host, bcacheSubdir, token);

            var slavesDir = new DirectoryInfo(host.FilePath($"/sys/block/{name}/slaves"));
            var slaves = slavesDir.Exists
                ? slavesDir.EnumerateFileSystemInfos().Select(f => f.Name).OrderBy(s => s, StringComparer.Ordinal).ToArray()
                : [];

            var holdersDir = new DirectoryInfo(host.FilePath($"/sys/block/{name}/holders"));
            var holders = holdersDir.Exists
                ? holdersDir.EnumerateFileSystemInfos().Select(f => f.Name).OrderBy(h => h, StringComparer.Ordinal).ToArray()
                : [];

            var cacheLinkTarget = ReadLinkTarget(host.FilePath($"{bcacheSubdir}/cache"));
            var cacheSetUuid = ExtractLastSegment(cacheLinkTarget);

            var cacheDevices = new List<string>();
            var cacheDevNameSet = new HashSet<string>(StringComparer.Ordinal);
            if (cacheSetUuid != null && cacheSetByUuid.TryGetValue(cacheSetUuid, out var cset))
            {
                foreach (var cd in cset.CacheDevices)
                {
                    if (cd.BlockDeviceName != null)
                    {
                        cacheDevNameSet.Add(cd.BlockDeviceName);
                        cacheDevices.Add($"/dev/{cd.BlockDeviceName}");
                    }
                }
            }

            // Determine backing device name: prefer symlink target of /sys/block/bcacheN/bcache,
            // then cache-set bdev mapping, then non-cache slave fallback.
            var bcacheLinkTarget = ReadLinkTarget(bcacheFullPath);
            var backingDevName = ExtractBlockDeviceFromBcacheLink(bcacheLinkTarget);
            if (backingDevName == null && cacheSetUuid != null && cacheSetByUuid.TryGetValue(cacheSetUuid, out var csetRef))
            {
                backingDevName = csetRef.AttachedBackingDevices
                    .FirstOrDefault(b => string.Equals(b.BcacheDeviceName, name, StringComparison.Ordinal))
                    ?.BackingDeviceName;
            }
            if (backingDevName == null)
            {
                backingDevName = slaves.FirstOrDefault(s => !cacheDevNameSet.Contains(s));
            }

            long? sizeBytes = null;
            var rawSectors = await TryReadSysfsAsync(host, $"/sys/block/{name}/size", token);
            if (long.TryParse(rawSectors, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sectors) && sectors >= 0)
                sizeBytes = sectors * 512L;
            else if (blockByName.TryGetValue(name, out var bcacheMeta))
                sizeBytes = bcacheMeta.SizeBytes;

            var mounts = CollectUpperMounts(host, name, holders, blockByName, mountsBySource);

            var cacheMode = parameters["cache_mode"];
            var dirtyData = parameters["dirty_data"];
            devices.Add(new BackingDeviceInfo(
                name,
                $"/dev/{name}",
                sizeBytes,
                backingDevName,
                backingDevName != null ? $"/dev/{backingDevName}" : null,
                cacheSetUuid,
                cacheLinkTarget ?? "not-attached",
                cacheDevices,
                slaves,
                holders,
                mounts,
                cacheMode,
                ParseActiveBracketedOption(cacheMode),
                parameters["state"],
                parameters["running"],
                dirtyData,
                TryParseBcacheBytes(dirtyData),
                parameters,
                stats));
        }

        return devices;
    }

    private static async Task<IReadOnlyList<InactiveBcacheDeviceInfo>> ReadInactiveBcacheBlockDevicesAsync(
        OperationHost host,
        HashSet<string> knownBackingDevNames,
        HashSet<string> knownCacheDevNames,
        CancellationToken token)
    {
        List<InactiveBcacheDeviceInfo> results = [];
        var sysBlock = host.FilePath("/sys/block");
        if (!Directory.Exists(sysBlock)) return results;

        var scanned = 0;
        foreach (var diskDir in Directory.EnumerateDirectories(sysBlock).OrderBy(d => d, StringComparer.Ordinal))
        {
            if (scanned++ >= 512) break;
            var diskName = Path.GetFileName(diskDir);
            if (diskName.StartsWith("bcache", StringComparison.Ordinal)) continue;

            await CheckInactiveBcacheNodeAsync(host, diskName, $"/sys/block/{diskName}/bcache", knownBackingDevNames, knownCacheDevNames, results, token);

            foreach (var subDir in Directory.EnumerateDirectories(diskDir).OrderBy(d => d, StringComparer.Ordinal))
            {
                if (scanned++ >= 512) break;
                var partName = Path.GetFileName(subDir);
                if (!partName.StartsWith(diskName, StringComparison.Ordinal)) continue;
                await CheckInactiveBcacheNodeAsync(host, partName, $"/sys/block/{diskName}/{partName}/bcache", knownBackingDevNames, knownCacheDevNames, results, token);
            }
        }

        return results;
    }

    private static async Task CheckInactiveBcacheNodeAsync(
        OperationHost host,
        string devName,
        string bcacheSysfsPath,
        HashSet<string> knownBackingDevNames,
        HashSet<string> knownCacheDevNames,
        List<InactiveBcacheDeviceInfo> results,
        CancellationToken token)
    {
        if (knownBackingDevNames.Contains(devName) || knownCacheDevNames.Contains(devName)) return;
        var fullPath = host.FilePath(bcacheSysfsPath);
        if (!Directory.Exists(fullPath)) return;

        var isCache = File.Exists(Path.Combine(fullPath, "nbuckets")) || File.Exists(Path.Combine(fullPath, "cache_replacement_policy"));
        var role = isCache ? "cache" : "backing";
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in isCache ? CacheDeviceFields : CoreBackingFields)
        {
            var value = await TryReadSysfsAsync(host, $"{bcacheSysfsPath}/{field}", token);
            if (value != null) parameters[field] = value;
        }

        results.Add(new InactiveBcacheDeviceInfo(devName, $"/dev/{devName}", bcacheSysfsPath, role, parameters));
    }

    private static IReadOnlyList<MountRecord> CollectUpperMounts(
        OperationHost host,
        string rootBlockName,
        IReadOnlyList<string> directHolders,
        Dictionary<string, BlockDeviceMetadata> blockByName,
        Dictionary<string, List<MountRecord>> mountsBySource)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { rootBlockName };
        var queue = new Queue<(string Name, int Depth)>();
        queue.Enqueue((rootBlockName, 0));
        foreach (var holder in directHolders)
        {
            if (visited.Add(holder)) queue.Enqueue((holder, 1));
        }

        var found = new List<MountRecord>();
        var seenMountKey = new HashSet<string>(StringComparer.Ordinal);

        while (queue.Count > 0)
        {
            var (current, depth) = queue.Dequeue();
            var candidates = new List<string> { $"/dev/{current}" };
            if (blockByName.TryGetValue(current, out var meta))
            {
                if (!string.IsNullOrWhiteSpace(meta.Path)) candidates.Add(meta.Path);
                if (!string.IsNullOrWhiteSpace(meta.Name) && meta.Name != current)
                {
                    candidates.Add($"/dev/mapper/{meta.Name}");
                    candidates.Add($"/dev/{meta.Name}");
                }
            }

            foreach (var source in candidates.Distinct(StringComparer.Ordinal))
            {
                if (mountsBySource.TryGetValue(source, out var list))
                {
                    foreach (var m in list)
                    {
                        if (seenMountKey.Add($"{m.Source}|{m.Target}")) found.Add(m);
                    }
                }
            }

            if (depth < 6)
            {
                var holdersDir = new DirectoryInfo(host.FilePath($"/sys/block/{current}/holders"));
                if (holdersDir.Exists)
                {
                    foreach (var h in holdersDir.EnumerateFileSystemInfos())
                    {
                        if (visited.Add(h.Name)) queue.Enqueue((h.Name, depth + 1));
                    }
                }
            }
        }

        return found;
    }

    private static async Task<Dictionary<string, Dictionary<string, string>>> ReadStatWindowsAsync(
        OperationHost host,
        string baseSysfsPath,
        CancellationToken token)
    {
        var windows = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var window in StatWindows)
        {
            var windowDir = host.FilePath($"{baseSysfsPath}/{window}");
            if (!Directory.Exists(windowDir)) continue;

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in StatFields)
            {
                var value = await TryReadSysfsAsync(host, $"{baseSysfsPath}/{window}/{field}", token);
                if (value != null) values[field] = value;
            }

            if (values.Count > 0) windows[window] = values;
        }

        return windows;
    }

    private static async Task<(bool Available, Dictionary<string, BlockDeviceMetadata> Index)> ReadLsblkIndexAsync(
        OperationHost host,
        CancellationToken token)
    {
        var index = new Dictionary<string, BlockDeviceMetadata>(StringComparer.Ordinal);
        try
        {
            var result = await host.RunAsync(new NativeCommand("lsblk",
                ["--json", "--bytes", "--exclude", "7", "--output", "NAME,KNAME,PATH,TYPE,SIZE,MODEL,ROTA,FSTYPE,UUID,LABEL,MOUNTPOINT,PKNAME"],
                TimeoutSeconds: 15), token);
            if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Output)) return (false, index);

            using var doc = JsonDocument.Parse(result.Output);
            if (doc.RootElement.TryGetProperty("blockdevices", out var arr) && arr.ValueKind == JsonValueKind.Array)
                IndexLsblkNodes(arr, index);
            return (true, index);
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or JsonException)
        {
            return (false, index);
        }
    }

    private static void IndexLsblkNodes(JsonElement array, Dictionary<string, BlockDeviceMetadata> index)
    {
        foreach (var node in array.EnumerateArray())
        {
            var name = ReadJsonString(node, "name");
            var kname = ReadJsonString(node, "kname");
            if (!string.IsNullOrWhiteSpace(name) || !string.IsNullOrWhiteSpace(kname))
            {
                var meta = new BlockDeviceMetadata(
                    name ?? kname!,
                    kname,
                    ReadJsonString(node, "path"),
                    ReadJsonString(node, "type"),
                    ReadJsonLong(node, "size"),
                    ReadJsonString(node, "model")?.Trim(),
                    ReadJsonBool(node, "rota"),
                    ReadJsonString(node, "fstype"),
                    ReadJsonString(node, "uuid"),
                    ReadJsonString(node, "label"),
                    ReadJsonString(node, "mountpoint"),
                    ReadJsonString(node, "pkname"));
                if (!string.IsNullOrWhiteSpace(kname)) index[kname] = meta;
                if (!string.IsNullOrWhiteSpace(name)) index.TryAdd(name, meta);
            }

            if (node.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
                IndexLsblkNodes(children, index);
        }
    }

    private static async Task<(bool Available, Dictionary<string, List<MountRecord>> Index)> ReadFindmntIndexAsync(
        OperationHost host,
        CancellationToken token)
    {
        var index = new Dictionary<string, List<MountRecord>>(StringComparer.Ordinal);
        try
        {
            var result = await host.RunAsync(new NativeCommand("findmnt",
                ["--json", "--bytes", "--output", "TARGET,SOURCE,FSTYPE,OPTIONS,MAJ:MIN"],
                TimeoutSeconds: 15), token);
            if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Output)) return (false, index);

            using var doc = JsonDocument.Parse(result.Output);
            if (doc.RootElement.TryGetProperty("filesystems", out var arr) && arr.ValueKind == JsonValueKind.Array)
                IndexFindmntNodes(arr, index);
            return (true, index);
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or JsonException)
        {
            return (false, index);
        }
    }

    private static void IndexFindmntNodes(JsonElement array, Dictionary<string, List<MountRecord>> index)
    {
        foreach (var node in array.EnumerateArray())
        {
            var target = ReadJsonString(node, "target");
            var source = ReadJsonString(node, "source");
            if (!string.IsNullOrWhiteSpace(target) && !string.IsNullOrWhiteSpace(source))
            {
                // Strip btrfs subvolume suffix e.g. /dev/bcache0[/@] for source lookup while keeping raw source.
                var lookupSource = source;
                var bracket = source.IndexOf('[', StringComparison.Ordinal);
                if (bracket > 0) lookupSource = source[..bracket];

                var record = new MountRecord(
                    target,
                    source,
                    ReadJsonString(node, "fstype"),
                    ReadJsonString(node, "options"),
                    ReadJsonString(node, "maj:min"));
                if (!index.TryGetValue(lookupSource, out var list))
                {
                    list = [];
                    index[lookupSource] = list;
                }
                list.Add(record);
            }

            if (node.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
                IndexFindmntNodes(children, index);
        }
    }

    private static async Task<(bool? Available, Dictionary<string, Dictionary<string, string>> Superblocks)> ReadSuperblocksAsync(
        OperationHost host,
        IReadOnlyList<string> deviceNames,
        CancellationToken token)
    {
        var results = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        if (deviceNames.Count == 0) return (null, results);

        var toolAvailable = true;
        foreach (var name in deviceNames)
        {
            var devicePath = $"/dev/{name}";
            try
            {
                var res = await host.RunAsync(new NativeCommand("bcache-super-show", [devicePath], TimeoutSeconds: 15), token);
                if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.Output)) continue;
                var parsed = ParseSuperblockOutput(res.Output);
                if (parsed.Count > 0) results[devicePath] = parsed;
            }
            catch (NotSupportedException)
            {
                toolAvailable = false;
                break;
            }
            catch (IOException)
            {
                // Ignore individual device read failures.
            }
        }

        return (toolAvailable, results);
    }

    private static Dictionary<string, string> ParseSuperblockOutput(string output)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;
            var match = SuperblockLineRegex().Match(line);
            if (match.Success)
            {
                fields[match.Groups[1].Value] = match.Groups[2].Value.Trim();
            }
        }

        return fields;
    }

    private static async Task<string?> TryReadSysfsAsync(OperationHost host, string path, CancellationToken token)
    {
        try
        {
            return (await host.ReadAsync(path, token, maximum: 65536)).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ReadLinkTarget(string fullPath)
    {
        try
        {
            return new DirectoryInfo(fullPath).LinkTarget ?? new FileInfo(fullPath).LinkTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ExtractBlockDeviceFromBcacheLink(string? linkTarget)
    {
        if (string.IsNullOrWhiteSpace(linkTarget)) return null;
        var parts = linkTarget.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        if (string.Equals(parts[^1], "bcache", StringComparison.Ordinal) && parts.Length >= 2)
        {
            var candidate = parts[^2];
            return candidate is not ("." or "..") ? candidate : null;
        }

        var last = parts[^1];
        return last is not ("." or "..") ? last : null;
    }

    private static string? ExtractLastSegment(string? linkTarget)
    {
        if (string.IsNullOrWhiteSpace(linkTarget)) return null;
        var parts = linkTarget.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 && parts[^1] is not ("." or "..") ? parts[^1] : null;
    }

    private static string? ReadJsonString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var val)) return null;
        return val.ValueKind switch
        {
            JsonValueKind.String => val.GetString(),
            JsonValueKind.Number => val.GetRawText(),
            _ => null
        };
    }

    private static long? ReadJsonLong(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var val)) return null;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out var l)) return l;
        if (val.ValueKind == JsonValueKind.String && long.TryParse(val.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    private static bool? ReadJsonBool(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var val)) return null;
        return val.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when val.TryGetInt32(out var i) => i != 0,
            JsonValueKind.String => val.GetString() is "1" or "true" or "True",
            _ => null
        };
    }

    [GeneratedRegex(@"\Acache[0-9]+\z")]
    private static partial Regex CacheSlotEntryRegex();

    [GeneratedRegex(@"\Abdev[0-9]+\z")]
    private static partial Regex BdevSlotEntryRegex();

    [GeneratedRegex(@"\A[a-zA-Z0-9._-]+\z")]
    private static partial Regex SafeBlockNameRegex();

    [GeneratedRegex(@"\A([0-9]+(?:\.[0-9]+)?)\s*([a-zA-Z]*)\z")]
    private static partial Regex HumanSizeRegex();

    [GeneratedRegex(@"\A([a-zA-Z0-9._-]+)\s+(.+)\z")]
    private static partial Regex SuperblockLineRegex();
}
