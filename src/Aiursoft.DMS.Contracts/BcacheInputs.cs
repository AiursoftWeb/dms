using System.Text.RegularExpressions;

namespace Aiursoft.DMS.Contracts;

public static partial class BcacheValidation
{
    public static string NormalizeBcacheDevice(string? device)
    {
        if (string.IsNullOrWhiteSpace(device))
            throw new ArgumentException("Specify a bcache device name such as bcache0 or /dev/bcache0.");
        var trimmed = device.Trim();
        var match = BcacheDeviceRegex().Match(trimmed);
        if (!match.Success)
            throw new ArgumentException("Use a bcache device name such as bcache0 or /dev/bcache0.");
        return match.Groups[1].Value;
    }

    public static string ValidateCacheSet(string? cacheSet)
    {
        if (string.IsNullOrWhiteSpace(cacheSet))
            throw new ArgumentException("Specify a bcache cache set UUID.");
        var trimmed = cacheSet.Trim();
        if (!CacheSetUuidRegex().IsMatch(trimmed))
            throw new ArgumentException("Use a valid bcache cache set UUID.");
        return trimmed;
    }

    public static string ValidateCacheSlot(string? slot)
    {
        if (string.IsNullOrWhiteSpace(slot))
            throw new ArgumentException("Specify a cache device slot such as cache0.");
        var trimmed = slot.Trim();
        if (!CacheSlotRegex().IsMatch(trimmed))
            throw new ArgumentException("Use a cache device slot such as cache0.");
        return trimmed;
    }

    public static string ValidateSizeToken(string value, string optionName)
    {
        var trimmed = value.Trim();
        if (!SizeTokenRegex().IsMatch(trimmed))
            throw new ArgumentException($"Invalid {optionName} value. Use bytes or a k/M/G/T suffix, such as 0 or 4M.");
        return trimmed;
    }

    public static string ValidateCacheMode(string value)
    {
        var trimmed = value.Trim();
        if (trimmed is not ("writethrough" or "writeback" or "writearound" or "none"))
            throw new ArgumentException("Cache mode must be writethrough, writeback, writearound, or none.");
        return trimmed;
    }

    public static string ValidateReplacementPolicy(string value)
    {
        var trimmed = value.Trim();
        if (trimmed is not ("lru" or "fifo" or "random"))
            throw new ArgumentException("Cache replacement policy must be lru, fifo, or random.");
        return trimmed;
    }

    [GeneratedRegex(@"\A(?:/dev/)?(bcache[0-9]{1,4})\z")]
    private static partial Regex BcacheDeviceRegex();

    [GeneratedRegex(@"\A[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\z")]
    private static partial Regex CacheSetUuidRegex();

    [GeneratedRegex(@"\Acache[0-9]{1,3}\z")]
    private static partial Regex CacheSlotRegex();

    [GeneratedRegex(@"\A[0-9]{1,15}[kKmMgGtT]?\z")]
    private static partial Regex SizeTokenRegex();
}

public sealed record BcacheInfoInput(bool ExportArtifact = false) : IOperationInput
{
    public void Validate()
    {
    }
}

public sealed record BcacheTuneInput(
    string? Device = null,
    string? CacheSet = null,
    string? CacheSlot = null,
    string? CacheMode = null,
    string? SequentialCutoff = null,
    int? WritebackPercent = null,
    int? WritebackDelay = null,
    int? WritebackRateMinimum = null,
    bool? WritebackRunning = null,
    string? Readahead = null,
    int? CongestedReadThresholdUs = null,
    int? CongestedWriteThresholdUs = null,
    int? JournalDelayMs = null,
    bool? Discard = null,
    string? CacheReplacementPolicy = null) : IOperationInput
{
    public bool HasBackingSettings =>
        CacheMode != null
        || SequentialCutoff != null
        || WritebackPercent != null
        || WritebackDelay != null
        || WritebackRateMinimum != null
        || WritebackRunning != null
        || Readahead != null;

    public bool HasCacheSetSettings =>
        CongestedReadThresholdUs != null
        || CongestedWriteThresholdUs != null
        || JournalDelayMs != null;

    public bool HasCacheSlotSettings =>
        Discard != null
        || CacheReplacementPolicy != null;

    public void Validate()
    {
        if (!HasBackingSettings && !HasCacheSetSettings && !HasCacheSlotSettings)
            throw new ArgumentException("Specify at least one bcache parameter to tune.");

        if (Device != null)
            BcacheValidation.NormalizeBcacheDevice(Device);
        if (CacheSet != null)
            BcacheValidation.ValidateCacheSet(CacheSet);
        if (CacheSlot != null)
        {
            if (CacheSet == null)
                throw new ArgumentException("--cache-slot requires --cache-set.");
            BcacheValidation.ValidateCacheSlot(CacheSlot);
        }

        if (HasBackingSettings && Device == null)
            throw new ArgumentException("Backing device settings require --device.");
        if (HasCacheSetSettings && CacheSet == null)
            throw new ArgumentException("Cache set settings require --cache-set.");
        if (HasCacheSlotSettings && (CacheSet == null || CacheSlot == null))
            throw new ArgumentException("Cache device settings require both --cache-set and --cache-slot.");

        if (CacheMode != null)
            BcacheValidation.ValidateCacheMode(CacheMode);
        if (SequentialCutoff != null)
            BcacheValidation.ValidateSizeToken(SequentialCutoff, "sequential-cutoff");
        if (WritebackPercent is < 0 or > 40)
            throw new ArgumentException("writeback-percent must be between 0 and 40.");
        if (WritebackDelay is < 0 or > 3600)
            throw new ArgumentException("writeback-delay must be between 0 and 3600 seconds.");
        if (WritebackRateMinimum is < 1 or > 1000000)
            throw new ArgumentException("writeback-rate-minimum must be between 1 and 1000000.");
        if (Readahead != null)
            BcacheValidation.ValidateSizeToken(Readahead, "readahead");
        if (CongestedReadThresholdUs is < 0 or > 10000000)
            throw new ArgumentException("congested-read-threshold-us must be between 0 and 10000000.");
        if (CongestedWriteThresholdUs is < 0 or > 10000000)
            throw new ArgumentException("congested-write-threshold-us must be between 0 and 10000000.");
        if (JournalDelayMs is < 0 or > 60000)
            throw new ArgumentException("journal-delay-ms must be between 0 and 60000.");
        if (CacheReplacementPolicy != null)
            BcacheValidation.ValidateReplacementPolicy(CacheReplacementPolicy);
    }
}

public sealed record BcacheFlushInput(
    string Device,
    int WaitSeconds = 120,
    bool SwitchToWritethrough = false,
    int? TemporaryWritebackRateMinimum = null,
    int PollIntervalSeconds = 2) : IOperationInput
{
    public void Validate()
    {
        BcacheValidation.NormalizeBcacheDevice(Device);
        if (WaitSeconds is < 0 or > 900)
            throw new ArgumentException("Wait must be 0 to 900 seconds.");
        if (TemporaryWritebackRateMinimum is < 1 or > 1000000)
            throw new ArgumentException("temporary-writeback-rate-minimum must be between 1 and 1000000.");
        if (PollIntervalSeconds is < 1 or > 30)
            throw new ArgumentException("poll-interval-seconds must be between 1 and 30.");
    }
}
