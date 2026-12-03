using System.Collections.Concurrent;
using Aiursoft.CSTools.Tools;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Services.Dms;

public sealed class EligibleApproversCache
{
    internal sealed record ApproverCandidate(
        string UserId,
        string DisplayName,
        string? UserName,
        bool LockoutEnabled,
        DateTimeOffset? LockoutEnd,
        bool CanApproveSelf);

    private sealed record CachedEntry(IReadOnlyList<ApproverCandidate> Candidates, DateTime ExpiresAtUtc);

    private readonly ConcurrentDictionary<RiskLevel, CachedEntry> _entries = new();

    public TimeSpan CacheDuration { get; }

    public EligibleApproversCache() : this(EntryExtends.IsInUnitTests() ? TimeSpan.Zero : TimeSpan.FromSeconds(5)) { }

    internal EligibleApproversCache(TimeSpan cacheDuration)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cacheDuration, TimeSpan.Zero);
        CacheDuration = cacheDuration;
    }

    internal async Task<IReadOnlyList<ApproverCandidate>> GetOrLoadAsync(
        RiskLevel risk,
        Func<Task<IReadOnlyList<ApproverCandidate>>> loader)
    {
        if (CacheDuration <= TimeSpan.Zero)
            return await loader();

        var now = DateTime.UtcNow;
        if (_entries.TryGetValue(risk, out var cached) && cached.ExpiresAtUtc > now)
            return cached.Candidates;

        var loaded = await loader();
        _entries[risk] = new CachedEntry(loaded, DateTime.UtcNow.Add(CacheDuration));
        return loaded;
    }
}
