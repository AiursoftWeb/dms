using System.Threading.Channels;
using Aiursoft.CSTools.Tools;
using Aiursoft.DMS.Entities;

namespace Aiursoft.DMS.Services.Dms;

public sealed class ReadAuditBuffer
{
    internal const int DefaultBatchSize = 500;
    private const int DefaultCapacity = 50_000;
    private readonly Channel<AuditEvent> _channel;
    private long _droppedCount;

    public TimeSpan FlushInterval { get; }
    public bool IsBuffered => FlushInterval > TimeSpan.Zero;

    public ReadAuditBuffer() : this(EntryExtends.IsInUnitTests() ? TimeSpan.Zero : TimeSpan.FromSeconds(1)) { }

    internal ReadAuditBuffer(TimeSpan flushInterval, int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(flushInterval, TimeSpan.Zero);
        FlushInterval = flushInterval;
        _channel = Channel.CreateBounded<AuditEvent>(new BoundedChannelOptions(capacity)
        {
            // Wait + TryWrite returns false immediately without blocking when full, allowing accurate drop counting.
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    }

    public bool Enqueue(AuditEvent entry)
    {
        if (_channel.Writer.TryWrite(entry)) return true;
        Interlocked.Increment(ref _droppedCount);
        return false;
    }

    public long TakeDroppedCount() => Interlocked.Exchange(ref _droppedCount, 0);

    internal List<AuditEvent> DrainBatch(int maxCount = DefaultBatchSize)
    {
        var batch = new List<AuditEvent>(Math.Min(maxCount, 64));
        while (batch.Count < maxCount && _channel.Reader.TryRead(out var entry))
            batch.Add(entry);
        return batch;
    }

    internal async Task<int> FlushOnceAsync(IServiceScopeFactory scopes, CancellationToken token, int batchSize = DefaultBatchSize)
    {
        var batch = DrainBatch(batchSize);
        if (batch.Count == 0) return 0;
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            db.AuditEvents.AddRange(batch);
            await db.SaveChangesAsync(token);
            return batch.Count;
        }
        catch
        {
            // Best-effort requeue so transient database hiccups do not lose buffered read audits.
            foreach (var entry in batch)
                Enqueue(entry);
            throw;
        }
    }

    internal async Task<int> FlushAllAsync(IServiceScopeFactory scopes, CancellationToken token, int batchSize = DefaultBatchSize)
    {
        var total = 0;
        while (true)
        {
            var flushed = await FlushOnceAsync(scopes, token, batchSize);
            total += flushed;
            if (flushed < batchSize) break;
        }
        return total;
    }
}

public sealed class AuditLogFlushService(
    IServiceScopeFactory scopes,
    ReadAuditBuffer buffer,
    ILogger<AuditLogFlushService> logger) : BackgroundService
{
    private DateTime _lastDropWarningUtc;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!buffer.IsBuffered) return;
        await Task.Yield();
        using var timer = new PeriodicTimer(buffer.FlushInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await buffer.FlushAllAsync(scopes, stoppingToken);
                ReportDropsIfNeeded();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Buffered read-audit flush failed; entries will be retried.");
            }

            try { await timer.WaitForNextTickAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (!buffer.IsBuffered) return;
        try
        {
            await buffer.FlushAllAsync(scopes, cancellationToken);
            ReportDropsIfNeeded();
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to flush remaining buffered read-audit entries during shutdown.");
        }
    }

    private void ReportDropsIfNeeded()
    {
        var now = DateTime.UtcNow;
        if (now - _lastDropWarningUtc < TimeSpan.FromMinutes(1)) return;
        var dropped = buffer.TakeDroppedCount();
        if (dropped > 0)
        {
            logger.LogWarning("Read-audit buffer overflowed and dropped {Dropped} read-only audit entries.", dropped);
            _lastDropWarningUtc = now;
        }
    }
}
