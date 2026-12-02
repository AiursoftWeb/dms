using Aiursoft.DMS.Entities;
using EFCoreSecondLevelCacheInterceptor;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.DMS.Services.Dms;

public sealed class WorkflowAuditArchive(TemplateDbContext db, TraceDatabase database)
{
    internal const int BatchSize = 500;
    public int Pending { get; private set; }
    public bool HasMore { get; private set; }

    public async Task FlushAsync(CancellationToken token)
    {
        HasMore = false;
        Pending = await db.WorkflowAuditOutbox.NotCacheable().CountAsync(token);
        if (!database.Enabled || Pending == 0) return;
        var batch = await db.WorkflowAuditOutbox.AsNoTracking().NotCacheable().OrderBy(e => e.Id).Take(BatchSize).ToListAsync(token);
        if (batch.Count == 0) return;
        await database.EnsureAuditInitializedAsync(token);
        await database.InsertAuditsAsync(batch, token);
        // A crash here repeats the same immutable EventIds; ClickHouse FINAL deduplicates them.
        var ids = batch.Select(row => row.Id).ToArray();
        await db.WorkflowAuditOutbox.Where(e => ids.Contains(e.Id)).ExecuteDeleteAsync(token);
        Pending = Math.Max(0, Pending - batch.Count);
        HasMore = batch.Count == BatchSize && Pending > 0;
    }
}
