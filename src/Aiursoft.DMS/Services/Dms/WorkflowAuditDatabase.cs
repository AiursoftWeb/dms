using Aiursoft.DMS.Entities;
using ClickHouse.Client.Copy;

namespace Aiursoft.DMS.Services.Dms;

public sealed partial class TraceDatabase
{
    private static readonly string[] AuditColumnNames =
    [
        "EventId", "ControllerSequence", "Kind", "OccurredAt", "RecordedAt",
        "WorkflowId", "RootWorkflowId", "ParentWorkflowId", "LockboxId", "Location",
        "MachineId", "InstallationId", "Definition", "Version", "RequesterId",
        "ApproverId", "AutomaticApproval", "RequestedRisk", "RequestedDefinition", "RequestedVersion",
        "Decision", "DecidedAt", "PreviousState", "State", "Origin",
        "Trigger", "ScheduleId", "ScheduleExpression", "ScheduledAt", "TargetMachineIds"
    ];

    public Task InsertAuditAsync(WorkflowAuditOutbox row, CancellationToken token = default) =>
        InsertAuditsAsync([row], token);

    public async Task InsertAuditsAsync(IReadOnlyList<WorkflowAuditOutbox> rows, CancellationToken token = default)
    {
        if (rows.Count == 0) return;
        try
        {
            var connection = await GetConnection();
            using var copy = new ClickHouseBulkCopy(connection)
            {
                DestinationTableName = "DmsWorkflowAudit",
                ColumnNames = AuditColumnNames,
                BatchSize = rows.Count
            };
            await copy.InitAsync();
            await copy.WriteToServerAsync(rows.Select(ToAuditBulkRow), token);
        }
        catch
        {
            InvalidateAuditSchemaCache();
            throw;
        }
    }

    internal static object[] ToAuditBulkRow(WorkflowAuditOutbox row)
    {
        var item = row.Read();
        return
        [
            row.EventId.ToString(),
            row.Id,
            item.Kind.ToString(),
            item.OccurredAt,
            item.RecordedAt,
            (object?)item.WorkflowId?.ToString() ?? DBNull.Value,
            (object?)item.RootWorkflowId?.ToString() ?? DBNull.Value,
            (object?)item.ParentWorkflowId?.ToString() ?? DBNull.Value,
            (object?)item.LockboxId?.Value.ToString() ?? DBNull.Value,
            (object?)item.Location?.ToString() ?? DBNull.Value,
            (object?)item.MachineId?.ToString() ?? DBNull.Value,
            (object?)item.InstallationId?.ToString() ?? DBNull.Value,
            item.Definition,
            item.Version,
            (object?)item.RequesterId ?? DBNull.Value,
            (object?)item.ApproverId ?? DBNull.Value,
            (object?)item.AutomaticApproval ?? DBNull.Value,
            (object?)item.RequestedRisk?.ToString() ?? DBNull.Value,
            (object?)item.RequestedDefinition ?? DBNull.Value,
            (object?)item.RequestedVersion ?? DBNull.Value,
            (object?)item.Decision?.ToString() ?? DBNull.Value,
            (object?)item.DecidedAt ?? DBNull.Value,
            (object?)item.PreviousState?.ToString() ?? DBNull.Value,
            (object?)item.State?.ToString() ?? DBNull.Value,
            item.Origin.ToString(),
            item.Trigger.ToString(),
            (object?)item.ScheduleId ?? DBNull.Value,
            (object?)item.ScheduleExpression ?? DBNull.Value,
            (object?)item.ScheduledAt ?? DBNull.Value,
            (item.TargetMachineIds ?? []).Select(id => id.ToString()).ToArray()
        ];
    }
}
