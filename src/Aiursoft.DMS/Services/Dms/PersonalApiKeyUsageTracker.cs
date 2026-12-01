using System.Collections.Concurrent;
using Aiursoft.CSTools.Tools;
using Aiursoft.DMS.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.DMS.Services.Dms;

public sealed class PersonalApiKeyUsageTracker
{
    private sealed class KeyUsageAccumulator
    {
        private long _deltaUses;
        private long _lastUsedAtTicks;

        public void Record(long usedAtTicks)
        {
            Interlocked.Increment(ref _deltaUses);
            long current;
            while (usedAtTicks > (current = Volatile.Read(ref _lastUsedAtTicks)))
            {
                if (Interlocked.CompareExchange(ref _lastUsedAtTicks, usedAtTicks, current) == current)
                    break;
            }
        }

        public (long DeltaUses, DateTime LastUsedAt) TakeSnapshot()
        {
            var delta = Interlocked.Exchange(ref _deltaUses, 0);
            var ticks = Volatile.Read(ref _lastUsedAtTicks);
            return (delta, new DateTime(ticks, DateTimeKind.Utc));
        }

        public void Restore(long delta, long usedAtTicks)
        {
            if (delta <= 0) return;
            Interlocked.Add(ref _deltaUses, delta);
            long current;
            while (usedAtTicks > (current = Volatile.Read(ref _lastUsedAtTicks)))
            {
                if (Interlocked.CompareExchange(ref _lastUsedAtTicks, usedAtTicks, current) == current)
                    break;
            }
        }

        public bool IsIdle => Volatile.Read(ref _deltaUses) == 0;
    }

    private readonly ConcurrentDictionary<Guid, KeyUsageAccumulator> _pending = new();

    public TimeSpan FlushInterval { get; }
    public bool IsBuffered => FlushInterval > TimeSpan.Zero;

    public PersonalApiKeyUsageTracker() : this(EntryExtends.IsInUnitTests() ? TimeSpan.Zero : TimeSpan.FromSeconds(5)) { }

    internal PersonalApiKeyUsageTracker(TimeSpan flushInterval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(flushInterval, TimeSpan.Zero);
        FlushInterval = flushInterval;
    }

    public void Record(Guid keyId, DateTime usedAtUtc)
    {
        var ticks = DateTime.SpecifyKind(usedAtUtc, DateTimeKind.Utc).Ticks;
        var accumulator = _pending.GetOrAdd(keyId, _ => new KeyUsageAccumulator());
        accumulator.Record(ticks);
    }

    public async Task<int> FlushAsync(IServiceScopeFactory scopes, CancellationToken token)
    {
        if (_pending.IsEmpty) return 0;
        var updates = new List<(Guid KeyId, KeyUsageAccumulator Accumulator, long DeltaUses, DateTime LastUsedAt)>();
        foreach (var (keyId, accumulator) in _pending)
        {
            var (delta, lastUsedAt) = accumulator.TakeSnapshot();
            if (delta > 0)
                updates.Add((keyId, accumulator, delta, lastUsedAt));
            else if (accumulator.IsIdle)
                _pending.TryRemove(new KeyValuePair<Guid, KeyUsageAccumulator>(keyId, accumulator));
        }
        if (updates.Count == 0) return 0;

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var isRelational = db.Database.IsRelational();
        var flushed = 0;
        for (var i = 0; i < updates.Count; i++)
        {
            var (keyId, _, delta, lastUsedAt) = updates[i];
            try
            {
                if (isRelational)
                {
                    await db.PersonalApiKeys
                        .Where(k => k.Id == keyId)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(k => k.LastUsedAt, lastUsedAt)
                            .SetProperty(k => k.TotalUses, k => k.TotalUses + delta), token);
                }
                else
                {
                    var tracked = await db.PersonalApiKeys.SingleOrDefaultAsync(k => k.Id == keyId, token);
                    if (tracked != null)
                    {
                        tracked.LastUsedAt = tracked.LastUsedAt is { } existing && existing > lastUsedAt ? existing : lastUsedAt;
                        tracked.TotalUses += delta;
                        await db.SaveChangesAsync(token);
                    }
                }
                flushed++;
            }
            catch
            {
                for (var j = i; j < updates.Count; j++)
                    updates[j].Accumulator.Restore(updates[j].DeltaUses, updates[j].LastUsedAt.Ticks);
                throw;
            }
        }
        return flushed;
    }
}

public sealed class PersonalApiKeyUsageFlushService(
    IServiceScopeFactory scopes,
    PersonalApiKeyUsageTracker tracker,
    ILogger<PersonalApiKeyUsageFlushService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!tracker.IsBuffered) return;
        await Task.Yield();
        using var timer = new PeriodicTimer(tracker.FlushInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await tracker.FlushAsync(scopes, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Buffered personal API key usage flush failed; counters will be retried.");
            }

            try { await timer.WaitForNextTickAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (!tracker.IsBuffered) return;
        try
        {
            await tracker.FlushAsync(scopes, cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to flush remaining personal API key usage counters during shutdown.");
        }
    }
}
