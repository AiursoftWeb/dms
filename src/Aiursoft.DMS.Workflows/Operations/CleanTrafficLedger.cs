using System.Text;
using System.Text.Json;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Workflows.Operations;

internal static class CleanTrafficLedgerStates
{
    public const string ActiveManual = "active-manual";
    public const string PromotedUpstream = "promoted-upstream";
    public const string DroppedByRefresh = "dropped-by-refresh";
    public const string Unbanned = "unbanned";
    public const string Flushed = "flushed";
    public const string Uninstalled = "uninstalled";
}

internal sealed class CleanTrafficLedgerEntry
{
    public string Entry { get; set; } = string.Empty;
    public string Family { get; set; } = string.Empty;
    public string SetName { get; set; } = string.Empty;
    public string State { get; set; } = CleanTrafficLedgerStates.ActiveManual;
    public DateTimeOffset AddedAtUtc { get; set; }
    public string? AddedById { get; set; }
    public string? AddedByName { get; set; }
    public string? Reason { get; set; }
    public string? Incident { get; set; }
    public string? LockboxId { get; set; }
    public Guid WorkflowId { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public string LastEvent { get; set; } = string.Empty;
    public string? LastEventById { get; set; }
    public string? LastEventByName { get; set; }
    public string? LastEventReason { get; set; }
    public string? LastEventLockboxId { get; set; }
    public Guid? LastEventWorkflowId { get; set; }
}

internal sealed class CleanTrafficLedgerDocument
{
    public int Version { get; set; } = 1;
    public DateTimeOffset? UpdatedAtUtc { get; set; }
    public DateTimeOffset? LastRefreshAtUtc { get; set; }
    public List<CleanTrafficLedgerEntry> Entries { get; set; } = [];
}

internal sealed class CleanTrafficLedger(OperationHost host)
{
    public const string DirectoryPath = "/var/lib/aiursoft-dms-clean-traffic";
    public const string FilePath = "/var/lib/aiursoft-dms-clean-traffic/entries.json";
    private const int MaxInactiveEntries = 500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public CleanTrafficLedgerDocument ReadReadOnly()
    {
        var dirPath = host.FilePath(DirectoryPath);
        if (!Directory.Exists(dirPath))
            return new CleanTrafficLedgerDocument();

        var dirInfo = new DirectoryInfo(dirPath);
        if (dirInfo.LinkTarget != null)
            throw new IOException("The Clean Traffic ledger directory is a symbolic link.");

        return ReadFileInternal(dirPath);
    }

    public async Task<CleanTrafficLedgerDocument> UpdateAsync(
        Action<CleanTrafficLedgerDocument> mutate,
        CancellationToken token)
    {
        var dirPath = EnsurePrivateDirectory();
        await using var _ = await AcquireLockAsync(dirPath, token);
        var document = ReadFileInternal(dirPath);
        mutate(document);
        PruneInactiveEntries(document);
        document.UpdatedAtUtc = DateTimeOffset.UtcNow;
        WriteFileAtomically(dirPath, document);
        return document;
    }

    public static void RecordBan(
        CleanTrafficLedgerDocument document,
        CleanTrafficCidr target,
        string? incident,
        MachineWorkflowContext context,
        DateTimeOffset now)
    {
        var actorId = context.Lockbox?.RequesterId;
        var actorName = context.Lockbox?.RequesterName;
        var reason = context.Lockbox?.Reason;
        var lockboxId = context.Lockbox?.LockboxId.ToString();

        var existing = document.Entries.FirstOrDefault(e =>
            string.Equals(e.Entry, target.CanonicalEntry, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(e.Family, target.Family, StringComparison.Ordinal));

        if (existing == null)
        {
            document.Entries.Add(new CleanTrafficLedgerEntry
            {
                Entry = target.CanonicalEntry,
                Family = target.Family,
                SetName = target.SetName,
                State = CleanTrafficLedgerStates.ActiveManual,
                AddedAtUtc = now,
                AddedById = actorId,
                AddedByName = actorName,
                Reason = reason,
                Incident = incident,
                LockboxId = lockboxId,
                WorkflowId = context.Id,
                UpdatedAtUtc = now,
                LastEvent = "ban",
                LastEventById = actorId,
                LastEventByName = actorName,
                LastEventReason = reason,
                LastEventLockboxId = lockboxId,
                LastEventWorkflowId = context.Id
            });
            return;
        }

        if (existing.State != CleanTrafficLedgerStates.ActiveManual)
        {
            existing.AddedAtUtc = now;
            existing.AddedById = actorId;
            existing.AddedByName = actorName;
            existing.LockboxId = lockboxId;
            existing.WorkflowId = context.Id;
        }

        existing.SetName = target.SetName;
        existing.State = CleanTrafficLedgerStates.ActiveManual;
        if (!string.IsNullOrWhiteSpace(reason))
            existing.Reason = reason;
        if (incident != null)
            existing.Incident = incident;
        existing.UpdatedAtUtc = now;
        existing.LastEvent = "ban";
        existing.LastEventById = actorId;
        existing.LastEventByName = actorName;
        existing.LastEventReason = reason;
        existing.LastEventLockboxId = lockboxId;
        existing.LastEventWorkflowId = context.Id;
    }

    public static void RecordUnban(
        CleanTrafficLedgerDocument document,
        CleanTrafficCidr target,
        MachineWorkflowContext context,
        DateTimeOffset now)
    {
        var actorId = context.Lockbox?.RequesterId;
        var actorName = context.Lockbox?.RequesterName;
        var reason = context.Lockbox?.Reason;
        var lockboxId = context.Lockbox?.LockboxId.ToString();

        var existing = document.Entries.FirstOrDefault(e =>
            string.Equals(e.Entry, target.CanonicalEntry, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(e.Family, target.Family, StringComparison.Ordinal));

        if (existing == null)
        {
            document.Entries.Add(new CleanTrafficLedgerEntry
            {
                Entry = target.CanonicalEntry,
                Family = target.Family,
                SetName = target.SetName,
                State = CleanTrafficLedgerStates.Unbanned,
                AddedAtUtc = now,
                AddedById = actorId,
                AddedByName = actorName,
                Reason = reason,
                LockboxId = lockboxId,
                WorkflowId = context.Id,
                UpdatedAtUtc = now,
                LastEvent = "unban",
                LastEventById = actorId,
                LastEventByName = actorName,
                LastEventReason = reason,
                LastEventLockboxId = lockboxId,
                LastEventWorkflowId = context.Id
            });
            return;
        }

        existing.State = CleanTrafficLedgerStates.Unbanned;
        existing.UpdatedAtUtc = now;
        existing.LastEvent = "unban";
        existing.LastEventById = actorId;
        existing.LastEventByName = actorName;
        existing.LastEventReason = reason;
        existing.LastEventLockboxId = lockboxId;
        existing.LastEventWorkflowId = context.Id;
    }

    public static (List<CleanTrafficLedgerEntry> Dropped, List<CleanTrafficLedgerEntry> Promoted) RecordRefresh(
        CleanTrafficLedgerDocument document,
        IReadOnlySet<string> survivingManualEntries,
        MachineWorkflowContext context,
        DateTimeOffset now)
    {
        var actorId = context.Lockbox?.RequesterId;
        var actorName = context.Lockbox?.RequesterName;
        var reason = context.Lockbox?.Reason;
        var lockboxId = context.Lockbox?.LockboxId.ToString();

        List<CleanTrafficLedgerEntry> dropped = [];
        List<CleanTrafficLedgerEntry> promoted = [];
        foreach (var entry in document.Entries.Where(e => e.State == CleanTrafficLedgerStates.ActiveManual))
        {
            var key = $"{entry.Family}:{entry.Entry}";
            if (survivingManualEntries.Contains(key))
            {
                entry.State = CleanTrafficLedgerStates.PromotedUpstream;
                entry.LastEvent = "refresh-promoted";
                promoted.Add(entry);
            }
            else
            {
                entry.State = CleanTrafficLedgerStates.DroppedByRefresh;
                entry.LastEvent = "refresh-dropped";
                dropped.Add(entry);
            }

            entry.UpdatedAtUtc = now;
            entry.LastEventById = actorId;
            entry.LastEventByName = actorName;
            entry.LastEventReason = reason;
            entry.LastEventLockboxId = lockboxId;
            entry.LastEventWorkflowId = context.Id;
        }

        document.LastRefreshAtUtc = now;
        return (dropped, promoted);
    }

    public static List<CleanTrafficLedgerEntry> RecordFlush(
        CleanTrafficLedgerDocument document,
        string flushSet,
        MachineWorkflowContext context,
        DateTimeOffset now)
    {
        var actorId = context.Lockbox?.RequesterId;
        var actorName = context.Lockbox?.RequesterName;
        var reason = context.Lockbox?.Reason;
        var lockboxId = context.Lockbox?.LockboxId.ToString();

        List<CleanTrafficLedgerEntry> cleared = [];
        foreach (var entry in document.Entries.Where(e =>
                     e.State == CleanTrafficLedgerStates.ActiveManual &&
                     (flushSet == "all" || string.Equals(e.Family, flushSet, StringComparison.Ordinal))))
        {
            entry.State = CleanTrafficLedgerStates.Flushed;
            entry.UpdatedAtUtc = now;
            entry.LastEvent = "flush";
            entry.LastEventById = actorId;
            entry.LastEventByName = actorName;
            entry.LastEventReason = reason;
            entry.LastEventLockboxId = lockboxId;
            entry.LastEventWorkflowId = context.Id;
            cleared.Add(entry);
        }

        return cleared;
    }

    public static List<CleanTrafficLedgerEntry> RecordUninstall(
        CleanTrafficLedgerDocument document,
        MachineWorkflowContext context,
        DateTimeOffset now)
    {
        var actorId = context.Lockbox?.RequesterId;
        var actorName = context.Lockbox?.RequesterName;
        var reason = context.Lockbox?.Reason;
        var lockboxId = context.Lockbox?.LockboxId.ToString();

        List<CleanTrafficLedgerEntry> cleared = [];
        foreach (var entry in document.Entries.Where(e => e.State == CleanTrafficLedgerStates.ActiveManual))
        {
            entry.State = CleanTrafficLedgerStates.Uninstalled;
            entry.UpdatedAtUtc = now;
            entry.LastEvent = "uninstall";
            entry.LastEventById = actorId;
            entry.LastEventByName = actorName;
            entry.LastEventReason = reason;
            entry.LastEventLockboxId = lockboxId;
            entry.LastEventWorkflowId = context.Id;
            cleared.Add(entry);
        }

        return cleared;
    }

    private string EnsurePrivateDirectory()
    {
        var dirPath = host.FilePath(DirectoryPath);
        var dirInfo = new DirectoryInfo(dirPath);
        if (dirInfo.LinkTarget != null)
            throw new IOException("The Clean Traffic ledger directory is a symbolic link.");

        if (OperatingSystem.IsLinux())
        {
            const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(dirInfo.FullName, privateMode);
            if (File.GetUnixFileMode(dirInfo.FullName) != privateMode)
                File.SetUnixFileMode(dirInfo.FullName, privateMode);
        }
        else
        {
            Directory.CreateDirectory(dirInfo.FullName);
        }

        return dirInfo.FullName;
    }

    private static async Task<FileStream> AcquireLockAsync(string dirPath, CancellationToken token)
    {
        var lockPath = Path.Combine(dirPath, "lock");
        if (File.Exists(lockPath) && new FileInfo(lockPath).LinkTarget != null)
            throw new IOException("The Clean Traffic ledger lock file is a symbolic link.");

        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException exception) when (exception.HResult == 11 || exception.HResult == 32)
            {
                await Task.Delay(50, token);
            }
        }
    }

    private static CleanTrafficLedgerDocument ReadFileInternal(string dirPath)
    {
        var targetPath = Path.Combine(dirPath, "entries.json");
        if (!File.Exists(targetPath))
            return new CleanTrafficLedgerDocument();

        var fileInfo = new FileInfo(targetPath);
        if (fileInfo.LinkTarget != null)
            throw new IOException("The Clean Traffic ledger file is a symbolic link.");

        var json = File.ReadAllText(targetPath, Encoding.UTF8);
        if (string.IsNullOrWhiteSpace(json))
            return new CleanTrafficLedgerDocument();

        return JsonSerializer.Deserialize<CleanTrafficLedgerDocument>(json, JsonOptions)
            ?? throw new InvalidDataException("Clean Traffic ledger file is invalid JSON.");
    }

    private static void WriteFileAtomically(string dirPath, CleanTrafficLedgerDocument document)
    {
        var targetPath = Path.Combine(dirPath, "entries.json");
        if (File.Exists(targetPath) && new FileInfo(targetPath).LinkTarget != null)
            throw new IOException("The Clean Traffic ledger file is a symbolic link.");

        var tempPath = Path.Combine(dirPath, $"entries.{Guid.NewGuid():N}.tmp");
        var json = JsonSerializer.Serialize(document, JsonOptions) + "\n";
        File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(tempPath, targetPath, overwrite: true);
    }

    private static void PruneInactiveEntries(CleanTrafficLedgerDocument document)
    {
        var active = document.Entries
            .Where(e => e.State == CleanTrafficLedgerStates.ActiveManual)
            .ToList();
        var inactive = document.Entries
            .Where(e => e.State != CleanTrafficLedgerStates.ActiveManual)
            .OrderByDescending(e => e.UpdatedAtUtc)
            .Take(MaxInactiveEntries)
            .ToList();
        document.Entries = [.. active, .. inactive];
    }
}
