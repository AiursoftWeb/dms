using System.Text.Json;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using EFCoreSecondLevelCacheInterceptor;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Aiursoft.DMS.Services.Dms;

public enum BoxSecretUrgency
{
    ExpiredSev1 = 0,
    CriticalSev2 = 1,
    UrgentSev3 = 2,
    InvalidMetadataSev3 = 3,
    WarningSev4 = 4,
    Unannotated = 5,
    HealthyDated = 6
}

public sealed record BoxSecretOverviewItem(
    Guid MachineId,
    string MachineName,
    string RepositoryName,
    string KeyName,
    bool Configured,
    BoxSecretMetadataState MetadataState,
    BoxSecretUrgency Urgency,
    string? AlertSeverity,
    string? ExpiresAt,
    int? DaysRemaining,
    string? UpdatedAt,
    string? Note,
    DateTimeOffset ObservedAtUtc);

// ReSharper disable NotAccessedPositionalProperty.Global
public sealed record BoxSecretMachineOverview(
    Guid MachineId,
    string MachineName,
    Guid AuditRunId,
    bool HasBoxEnv,
    string? RepositoryName,
    DateTimeOffset ObservedAtUtc,
    int TotalKeys,
    int NeverExpiresCount,
    int DatedCount,
    int UnannotatedCount,
    int InvalidCount,
    int ExpiringOrExpiredCount,
    IReadOnlyList<string> UnannotatedKeys);

public sealed record BoxSecretAuditSnapshot(
    IReadOnlySet<Guid> ActiveMachineIds,
    IReadOnlyList<BoxSecretMachineOverview> AuditedMachines,
    IReadOnlyList<BoxSecretOverviewItem> Items)
{
    public IReadOnlyList<BoxSecretMachineOverview> BoxMachines { get; } =
        AuditedMachines.Where(m => m.HasBoxEnv).ToArray();

    public int TotalBoxKeys => BoxMachines.Sum(m => m.TotalKeys);
    public int NeverExpiresCount => BoxMachines.Sum(m => m.NeverExpiresCount);
    public int ExpiredSev1Count => Items.Count(i => i.Urgency == BoxSecretUrgency.ExpiredSev1);
    public int CriticalSev2Count => Items.Count(i => i.Urgency == BoxSecretUrgency.CriticalSev2);
    public int UrgentSev3Count => Items.Count(i => i.Urgency == BoxSecretUrgency.UrgentSev3);
    public int InvalidCount => Items.Count(i => i.Urgency == BoxSecretUrgency.InvalidMetadataSev3);
    public int WarningSev4Count => Items.Count(i => i.Urgency == BoxSecretUrgency.WarningSev4);
    public int UnannotatedCount => Items.Count(i => i.Urgency == BoxSecretUrgency.Unannotated);
    public int HealthyDatedCount => Items.Count(i => i.Urgency == BoxSecretUrgency.HealthyDated);
    public int AttentionCount => ExpiredSev1Count + CriticalSev2Count + UrgentSev3Count + InvalidCount + WarningSev4Count;
}

public sealed class BoxSecretAuditOverview(TemplateDbContext db, IOptions<BoxSecretAlertOptions> options)
{
    public static (BoxSecretUrgency Urgency, string? AlertSeverity) ClassifyDated(int daysRemaining, BoxSecretAlertOptions policy)
    {
        if (daysRemaining <= -policy.ExpiredSev1Days)
            return (BoxSecretUrgency.ExpiredSev1, "sev1");
        if (daysRemaining <= policy.CriticalDays)
            return (BoxSecretUrgency.CriticalSev2, "sev2");
        if (daysRemaining <= policy.UrgentDays)
            return (BoxSecretUrgency.UrgentSev3, "sev3");
        if (daysRemaining <= policy.WarningDays)
            return (BoxSecretUrgency.WarningSev4, "sev4");
        return (BoxSecretUrgency.HealthyDated, null);
    }

    public Task<BoxSecretAuditSnapshot> ReadAsync(DateOnly todayUtc, CancellationToken token) =>
        ReadAsync(todayUtc, options.Value, token);

    public async Task<BoxSecretAuditSnapshot> ReadAsync(DateOnly todayUtc, BoxSecretAlertOptions policy, CancellationToken token)
    {
        var machines = await db.Machines.AsNoTracking().NotCacheable()
            .Where(m => !m.Disabled)
            .Select(m => new { m.Id, m.Name })
            .ToListAsync(token);

        var activeIds = machines.Select(m => m.Id).ToHashSet();
        if (activeIds.Count == 0)
            return new BoxSecretAuditSnapshot(activeIds, [], []);

        var machineNames = machines.ToDictionary(m => m.Id, m => m.Name);

        var runHeaders = await db.WorkflowRuns.AsNoTracking().NotCacheable()
            .Where(run => run.Definition == WorkflowNames.BoxAuditSecretExpiry
                && run.State == RunState.Succeeded
                && run.MachineId.HasValue
                && activeIds.Contains(run.MachineId.Value))
            .Select(run => new
            {
                MachineId = run.MachineId!.Value,
                run.Id,
                Timestamp = run.FinishedAt ?? run.CreatedAt
            })
            .ToListAsync(token);

        if (runHeaders.Count == 0)
            return new BoxSecretAuditSnapshot(activeIds, [], []);

        var latestRunIds = runHeaders
            .GroupBy(r => r.MachineId)
            .Select(g => g.OrderByDescending(x => x.Timestamp).ThenByDescending(x => x.Id).First().Id)
            .ToArray();

        var latestRuns = await db.WorkflowRuns.AsNoTracking().NotCacheable()
            .Where(run => latestRunIds.Contains(run.Id))
            .Select(run => new
            {
                run.Id,
                MachineId = run.MachineId!.Value,
                run.Result
            })
            .ToListAsync(token);

        var auditedMachines = new List<BoxSecretMachineOverview>(latestRuns.Count);
        var items = new List<BoxSecretOverviewItem>();

        foreach (var run in latestRuns)
        {
            if (string.IsNullOrWhiteSpace(run.Result))
                continue;
            BoxSecretAuditResult audit;
            try
            {
                audit = MachineWorkflows.BoxAuditSecretExpiry.ReadResult(run.Result);
            }
            catch (Exception error) when (error is JsonException or InvalidDataException)
            {
                continue;
            }

            var machineName = machineNames.GetValueOrDefault(run.MachineId, run.MachineId.ToString("D"));
            var repoName = audit.RepositoryName ?? "Box";
            var expiringCount = 0;

            if (audit.HasBoxEnv)
            {
                foreach (var dated in audit.DatedKeys)
                {
                    if (!BoxSecretMetadataPolicy.TryParseDate(dated.ExpiresAt, out var expiryDate))
                    {
                        items.Add(new BoxSecretOverviewItem(
                            run.MachineId, machineName, repoName, dated.Name, dated.Configured,
                            BoxSecretMetadataState.Invalid, BoxSecretUrgency.InvalidMetadataSev3, "sev3",
                            dated.ExpiresAt, null, dated.UpdatedAt, dated.Note, audit.ObservedAtUtc));
                        expiringCount++;
                        continue;
                    }

                    var daysRemaining = expiryDate.DayNumber - todayUtc.DayNumber;
                    var (urgency, severity) = ClassifyDated(daysRemaining, policy);
                    if (severity != null) expiringCount++;
                    items.Add(new BoxSecretOverviewItem(
                        run.MachineId, machineName, repoName, dated.Name, dated.Configured,
                        BoxSecretMetadataState.Dated, urgency, severity,
                        dated.ExpiresAt, daysRemaining, dated.UpdatedAt, dated.Note, audit.ObservedAtUtc));
                }

                foreach (var invalidKey in audit.InvalidKeys)
                {
                    expiringCount++;
                    items.Add(new BoxSecretOverviewItem(
                        run.MachineId, machineName, repoName, invalidKey, Configured: true,
                        BoxSecretMetadataState.Invalid, BoxSecretUrgency.InvalidMetadataSev3, "sev3",
                        null, null, null, null, audit.ObservedAtUtc));
                }

                foreach (var unannotatedKey in audit.UnannotatedKeys)
                {
                    items.Add(new BoxSecretOverviewItem(
                        run.MachineId, machineName, repoName, unannotatedKey, Configured: true,
                        BoxSecretMetadataState.Unannotated, BoxSecretUrgency.Unannotated,
                        policy.AlertOnUnannotated ? "sev4" : null,
                        null, null, null, null, audit.ObservedAtUtc));
                }
            }

            auditedMachines.Add(new BoxSecretMachineOverview(
                run.MachineId,
                machineName,
                run.Id,
                audit.HasBoxEnv,
                audit.RepositoryName,
                audit.ObservedAtUtc,
                audit.TotalKeys,
                audit.NeverExpiresCount,
                audit.DatedCount,
                audit.UnannotatedCount,
                audit.InvalidCount,
                expiringCount,
                audit.UnannotatedKeys));
        }

        var orderedMachines = auditedMachines
            .OrderByDescending(m => m.ExpiringOrExpiredCount)
            .ThenBy(m => m.MachineName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.MachineId)
            .ToArray();

        var orderedItems = items
            .OrderBy(i => i.Urgency)
            .ThenBy(i => i.DaysRemaining ?? int.MaxValue)
            .ThenBy(i => i.MachineName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.KeyName, StringComparer.Ordinal)
            .ToArray();

        return new BoxSecretAuditSnapshot(activeIds, orderedMachines, orderedItems);
    }
}
