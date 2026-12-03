using System.Text.Json;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows;

namespace Aiursoft.DMS.Agent;

public sealed class JournalTask
{
    public ScheduledInvocation? Schedule { get; set; }
    public Guid Id { get; set; }
    public string Definition { get; set; } = string.Empty;
    public string Input { get; set; } = "{}";
    public string Version { get; set; } = WorkflowNames.Version;
    public RunState State { get; set; } = RunState.Accepted;
    public long Sequence { get; set; }
    public Queue<WorkflowEvent> Pending { get; set; } = new();
    public AgentRelease? ScheduledUpgradeRelease { get; set; }
    public LockboxContext? Lockbox { get; set; }

    // Rebuilt from the checkpoint and records on open; never serialized into either.
    internal long FileLength;
    internal bool HasRecords;
    internal long ReclaimableBytes;
    internal long PendingBytes;
    internal DateTime LastModifiedUtc = DateTime.UtcNow;
    internal readonly Queue<int> EventSizes = new();

    internal JournalTask Copy() => (JournalTask)MemberwiseClone();

    internal JournalTask DeepCopy(int pendingLimit)
    {
        var pending = new Queue<WorkflowEvent>(Math.Min(Pending.Count, pendingLimit));
        var count = 0;
        foreach (var item in Pending)
        {
            if (count >= pendingLimit) break;
            pending.Enqueue(CloneEvent(item));
            count++;
        }
        return new JournalTask
        {
            Schedule = Schedule,
            Id = Id,
            Definition = Definition,
            Input = Input,
            Version = Version,
            State = State,
            Sequence = Sequence,
            Pending = pending,
            ScheduledUpgradeRelease = ScheduledUpgradeRelease,
            Lockbox = Lockbox
        };
    }

    private static WorkflowEvent CloneEvent(WorkflowEvent source) => new()
    {
        Version = source.Version,
        Input = source.Input,
        Sequence = source.Sequence,
        WorkflowId = source.WorkflowId,
        ParentId = source.ParentId,
        Definition = source.Definition,
        State = source.State,
        IsTrace = source.IsTrace,
        Source = source.Source,
        Message = source.Message,
        Result = source.Result,
        Time = source.Time
    };

    internal void AddEvent(WorkflowEvent item, int size)
    {
        if (item.Sequence != checked(Sequence + 1)) throw new InvalidDataException("Discontinuous Agent journal sequence.");
        Pending.Enqueue(item);
        EventSizes.Enqueue(size);
        PendingBytes += size;
        Sequence = item.Sequence;
        if (!item.IsTrace && item.WorkflowId == Id) State = item.State;
    }

    internal void Confirm(long sequence)
    {
        while (Pending.TryPeek(out var item) && item.Sequence <= sequence)
        {
            Pending.Dequeue();
            var size = EventSizes.Dequeue();
            PendingBytes -= size;
            ReclaimableBytes += size;
        }
    }
}

public sealed partial class TaskJournal : IDisposable
{
    private const int CaughtUpJournalBytes = 64 * 1024;
    private const int CheckpointThresholdBytes = 256 * 1024;
    internal static readonly TimeSpan DefaultRetention = TimeSpan.FromDays(7);
    public Guid InstallationId { get; }
    private readonly string _path;
    private readonly object _gate = new();
    private readonly FileStream _lock;
    private readonly Dictionary<Guid, JournalTask> _tasks;
    private readonly HashSet<Guid> _activeTaskIds = [];
    private readonly Dictionary<string, List<JournalTask>> _scheduledTasks = new(StringComparer.Ordinal);

    public TaskJournal(string path)
    {
        _path = Path.GetFullPath(path);
        Directory.CreateDirectory(_path);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _lock = new FileStream(Path.Combine(_path, "agent.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var identityFile = Path.Combine(_path, "installation-id");
            if (File.Exists(identityFile)) InstallationId = Guid.Parse(File.ReadAllText(identityFile));
            else
            {
                InstallationId = Guid.NewGuid();
                using var stream = new FileStream(identityFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(System.Text.Encoding.UTF8.GetBytes(InstallationId.ToString()));
                stream.Flush(flushToDisk: true);
                SyncDirectory();
            }
            _tasks = Directory.EnumerateFiles(_path, "*.json").Select(ReadTask).ToDictionary(t => t.Id);
            foreach (var task in _tasks.Values)
            {
                if (task.State is RunState.Running or RunState.CancelRequested)
                {
                    if (task.State == RunState.Running && task.Definition == ScheduledAgentUpgradeWorkflow.DefinitionName && task.Schedule != null &&
                        task.ScheduledUpgradeRelease == null)
                    {
                        SaveState(task, RunState.Accepted);
                    }
                    else
                    {
                        Append(task, new WorkflowEvent { WorkflowId = task.Id, Definition = task.Definition, State = RunState.NeedsVerification });
                    }
                }
                TrackTask(task);
            }
            PruneCompletedCore(DateTime.UtcNow, DefaultRetention);
        }
        catch { _lock.Dispose(); throw; }
    }

    public IReadOnlyList<JournalTask> Snapshot(bool activeOnly = false) => Snapshot(activeOnly, int.MaxValue);

    internal IReadOnlyList<JournalTask> Snapshot(bool activeOnly, int pendingLimit)
    {
        lock (_gate)
        {
            if (activeOnly)
            {
                var result = new List<JournalTask>(_activeTaskIds.Count);
                foreach (var id in _activeTaskIds)
                {
                    if (_tasks.TryGetValue(id, out var task))
                        result.Add(task.DeepCopy(pendingLimit));
                }
                return result;
            }
            var all = new List<JournalTask>(_tasks.Count);
            foreach (var task in _tasks.Values)
                all.Add(task.DeepCopy(pendingLimit));
            return all;
        }
    }

    internal RunState? GetState(Guid id)
    {
        lock (_gate) return _tasks.TryGetValue(id, out var task) ? task.State : null;
    }

    internal (int Active, int Pending) Counts()
    {
        lock (_gate)
        {
            var active = 0;
            var pending = 0;
            foreach (var id in _activeTaskIds)
            {
                if (!_tasks.TryGetValue(id, out var task)) continue;
                if (!task.State.Terminal()) active++;
                pending += task.Pending.Count;
            }
            return (active, pending);
        }
    }

    private static bool IsLifecycleWorkflow(string definition) =>
        definition is WorkflowNames.AgentUpgrade or ScheduledAgentUpgradeWorkflow.DefinitionName ||
        definition == OperationsWorkflows.SystemReboot.Name ||
        definition == OperationsWorkflows.SystemPoweroff.Name;

    internal bool HasUncertainLifecycleTask(Guid except)
    {
        // Historical verification survives the Agent restart. A lifecycle helper can
        // still act outside the Agent process, so its uncertain outcome blocks maintenance.
        lock (_gate)
        {
            foreach (var id in _activeTaskIds)
            {
                if (id == except || !_tasks.TryGetValue(id, out var task)) continue;
                if (task.State == RunState.NeedsVerification && IsLifecycleWorkflow(task.Definition))
                    return true;
            }
            return false;
        }
    }

    internal bool BlocksLifecycleOperation(Guid except)
    {
        // Historical verification survives the Agent restart. A lifecycle helper can
        // still act outside the Agent process, so its uncertain outcome blocks maintenance.
        lock (_gate)
        {
            foreach (var id in _activeTaskIds)
            {
                if (id == except || !_tasks.TryGetValue(id, out var task)) continue;
                if (task.State is RunState.Running or RunState.CancelRequested ||
                    (task.State == RunState.NeedsVerification && IsLifecycleWorkflow(task.Definition)))
                    return true;
            }
            return false;
        }
    }

    internal bool BlocksAgentUpgrade(Guid except) => BlocksLifecycleOperation(except);

    public int PruneCompleted(DateTime utcNow, TimeSpan? retention = null)
    {
        if (utcNow.Kind != DateTimeKind.Utc) throw new ArgumentException("Prune time must be UTC.", nameof(utcNow));
        var effectiveRetention = retention ?? DefaultRetention;
        ArgumentOutOfRangeException.ThrowIfLessThan(effectiveRetention, TimeSpan.Zero);
        lock (_gate)
        {
            EnsureWritable();
            return PruneCompletedCore(utcNow, effectiveRetention);
        }
    }

    private int PruneCompletedCore(DateTime utcNow, TimeSpan retention)
    {
        var cutoff = utcNow - retention;
        // Always retain the latest occurrence per ScheduleId so cron deduplication survives pruning and restarts.
        var latestBySchedule = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var (scheduleId, list) in _scheduledTasks)
        {
            JournalTask? latest = null;
            foreach (var candidate in list)
            {
                if (latest == null || candidate.Schedule!.ScheduledAt > latest.Schedule!.ScheduledAt)
                    latest = candidate;
            }
            if (latest != null)
                latestBySchedule[scheduleId] = latest.Id;
        }

        List<JournalTask>? toRemove = null;
        foreach (var task in _tasks.Values)
        {
            if (!task.State.Terminal() || task.Pending.Count > 0) continue;
            if (task.LastModifiedUtc >= cutoff) continue;
            if (task.Schedule != null &&
                latestBySchedule.TryGetValue(task.Schedule.ScheduleId, out var keepId) &&
                keepId == task.Id)
                continue;
            toRemove ??= [];
            toRemove.Add(task);
        }

        if (toRemove is not { Count: > 0 }) return 0;

        var deletedFiles = false;
        foreach (var task in toRemove)
        {
            var file = Path.Combine(_path, $"{task.Id:N}.json");
            if (File.Exists(file))
            {
                File.Delete(file);
                deletedFiles = true;
            }
            var temp = file + ".tmp";
            if (File.Exists(temp)) File.Delete(temp);
            _tasks.Remove(task.Id);
            _activeTaskIds.Remove(task.Id);
            if (task.Schedule != null && _scheduledTasks.TryGetValue(task.Schedule.ScheduleId, out var list))
            {
                list.Remove(task);
                if (list.Count == 0) _scheduledTasks.Remove(task.Schedule.ScheduleId);
            }
        }

        if (deletedFiles)
        {
            try { SyncDirectory(); }
            catch { _faulted = true; throw; }
        }
        return toRemove.Count;
    }

    internal void SetScheduledUpgradeRelease(Guid taskId, AgentRelease release)
    {
        lock (_gate)
        {
            var task = _tasks[taskId];
            if (task.Definition != ScheduledAgentUpgradeWorkflow.DefinitionName || task.Schedule == null || task.State != RunState.Running ||
                task.ScheduledUpgradeRelease != null)
                throw new InvalidOperationException("The scheduled upgrade is no longer waiting for a release.");
            var checkpoint = task.Copy();
            checkpoint.ScheduledUpgradeRelease = release;
            Save(task, checkpoint);
            task.ScheduledUpgradeRelease = release;
        }
    }

    public JournalTask? AcceptScheduled(string definition, string version, ScheduledInvocation occurrence, bool reconcileAfterInterruption = false)
    {
        lock (_gate)
        {
            if (_scheduledTasks.TryGetValue(occurrence.ScheduleId, out var previous))
            {
                if (previous.Any(t => !t.State.Terminal() && !(reconcileAfterInterruption && t.State == RunState.NeedsVerification))) return null;
                // A startup run consumes its minute too. Repeated ticks/restarts never replay that occurrence.
                if (previous.Any(t => t.Schedule!.ScheduledAt >= occurrence.ScheduledAt)) return null;
            }
            var task = new JournalTask { Id = Guid.NewGuid(), Definition = definition, Version = version, Schedule = occurrence };
            Save(task);
            _tasks.Add(task.Id, task);
            TrackTask(task);
            return task;
        }
    }

    public void Accept(AgentMessage message)
    {
        lock (_gate)
        {
            if (FindExistingTask(message) != null) return;
            var task = new JournalTask { Id = message.TaskId, Definition = message.Definition, Input = message.Input, Version = message.Version, Lockbox = message.Lockbox };
            Save(task);
            _tasks.Add(task.Id, task);
            TrackTask(task);
        }
    }

    public bool RejectBeforeStart(AgentMessage message, string reason)
    {
        lock (_gate)
        {
            var task = FindExistingTask(message);
            if (task != null && task.State != RunState.Accepted) return false;
            var isNew = task == null;
            task ??= new JournalTask { Id = message.TaskId, Definition = message.Definition, Input = message.Input, Version = message.Version, Lockbox = message.Lockbox };
            Append(task, new WorkflowEvent
            {
                WorkflowId = task.Id, Definition = task.Definition, Version = task.Version,
                State = RunState.Failed,
                Result = JsonSerializer.Serialize(new { ErrorCode = "UnsupportedWorkflow", Error = reason })
            });
            if (isNew) _tasks.TryAdd(task.Id, task);
            TrackTask(task);
            return true;
        }
    }

    private JournalTask? FindExistingTask(AgentMessage message)
    {
        if (!_tasks.TryGetValue(message.TaskId, out var task)) return null;
        if (task.Definition != message.Definition || task.Input != message.Input || task.Version != message.Version)
            throw new InvalidDataException("Task ID changed parameters.");
        return task;
    }

    public JournalTask? Start(Guid id)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var task) || task.State != RunState.Accepted) return null;
            SaveState(task, RunState.Running); // Persist before any side effect.
            UpdateActiveIndex(task);
            return task;
        }
    }

    public Task ReportAsync(Guid taskId, WorkflowEvent item)
    {
        lock (_gate)
        {
            var task = _tasks[taskId];
            Append(task, item);
            UpdateActiveIndex(task);
        }
        return Task.CompletedTask;
    }

    private void Append(JournalTask task, WorkflowEvent item)
    {
        item.Sequence = checked(task.Sequence + 1);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(item);
        if (task.PendingBytes + bytes.Length > 32L * 1024 * 1024)
        {
            // Allow each distinct root outcome once, including recovery of an oversized legacy task.
            var outcome = !item.IsTrace && item.WorkflowId == task.Id && (item.State.Terminal() || item.State == RunState.NeedsVerification);
            if (!outcome || bytes.Length > WebSocketJson.MaximumMessageBytes ||
                task.Pending.Any(e => !e.IsTrace && e.WorkflowId == task.Id && e.State == item.State))
                throw new IOException("Agent task journal exceeds 32 MiB of unacknowledged events.");
        }
        var stored = JsonSerializer.Deserialize<WorkflowEvent>(bytes)!;
        if (task.FileLength == 0)
        {
            // A rejected first offer and its failure must appear in the same initial checkpoint.
            task.AddEvent(stored, bytes.Length);
            Save(task);
            return;
        }
        AppendRecord(task, bytes);
        task.AddEvent(stored, bytes.Length);
    }

    public void Acknowledge(Guid id, long sequence)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var task) || sequence > task.Sequence ||
                !task.Pending.TryPeek(out var first) || first.Sequence > sequence) return;
            // A busy, connected task can catch up after every line. Reuse its current file
            // until compaction is worthwhile, and always release finished tasks' bodies.
            if (sequence == task.Sequence && (task.State != RunState.Running || task.FileLength >= CaughtUpJournalBytes))
            {
                var checkpoint = task.Copy();
                checkpoint.Pending = new Queue<WorkflowEvent>();
                Save(task, checkpoint);
                task.Confirm(sequence);
                task.ReclaimableBytes = 0;
                UpdateActiveIndex(task);
                return;
            }
            var ack = JsonSerializer.SerializeToUtf8Bytes(sequence);
            AppendRecord(task, ack);
            task.Confirm(sequence);
            task.ReclaimableBytes += ack.Length + 2;
            // Bound obsolete prefixes without rewriting a large suffix on every acknowledgement.
            if (task.ReclaimableBytes >= CheckpointThresholdBytes && task.ReclaimableBytes >= task.PendingBytes) Save(task);
            UpdateActiveIndex(task);
        }
    }

    public bool CancelBeforeStart(Guid id)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var task) || task.State != RunState.Accepted) return false;
            Append(task, new WorkflowEvent { WorkflowId = id, Definition = task.Definition, State = RunState.Cancelled });
            UpdateActiveIndex(task);
            return true;
        }
    }

    private void SaveState(JournalTask task, RunState state)
    {
        var checkpoint = task.Copy();
        checkpoint.State = state;
        Save(task, checkpoint);
        task.State = state;
    }

    private void TrackTask(JournalTask task)
    {
        UpdateActiveIndex(task);
        if (task.Schedule != null)
        {
            if (!_scheduledTasks.TryGetValue(task.Schedule.ScheduleId, out var list))
            {
                list = [];
                _scheduledTasks[task.Schedule.ScheduleId] = list;
            }
            if (!list.Contains(task))
                list.Add(task);
        }
    }

    private void UpdateActiveIndex(JournalTask task)
    {
        if (!task.State.Terminal() || task.Pending.Count > 0)
            _activeTaskIds.Add(task.Id);
        else
            _activeTaskIds.Remove(task.Id);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                if (!_faulted)
                    foreach (var task in _tasks.Values.Where(t => t.HasRecords)) Save(task);
            }
            finally { _disposed = true; _lock.Dispose(); }
        }
    }
}
