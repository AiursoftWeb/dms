using System.Net.WebSockets;
using System.Text.Json;
using Aiursoft.DMS.Agent;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.InMemory;
using Aiursoft.DMS.Services.Dms;
using Aiursoft.DMS.Sqlite;
using Aiursoft.DMS.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.DMS.Tests;

[TestClass]
public class PerformanceOverhaulTests
{
    private sealed class StubWebSocket : WebSocket
    {
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class SingleDbScopeFactory(DbContextOptions<InMemoryContext> options) : IServiceScopeFactory
    {
        public IServiceScope CreateScope()
        {
            var services = new ServiceCollection();
            services.AddSingleton<TemplateDbContext>(_ => new InMemoryContext(options));
            return services.BuildServiceProvider().CreateScope();
        }
    }

    private static DbContextOptions<InMemoryContext> CreateInMemoryOptions(string name) =>
        new DbContextOptionsBuilder<InMemoryContext>()
            .UseInMemoryDatabase(name)
            .Options;

    [TestMethod]
    public void AgentSessionCooldownPreventsRepeatedOffersUntilExpiryOrReconnect()
    {
        var taskId = Guid.NewGuid();
        var t0 = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var cooldown = WorkflowScheduler.ReofferCooldown;

        using var session = new AgentSession(new StubWebSocket(), "hash");
        Assert.IsTrue(session.ShouldSendOffer(taskId, t0, cooldown));
        session.MarkOfferSent(taskId, t0);
        Assert.IsFalse(session.ShouldSendOffer(taskId, t0.AddSeconds(1), cooldown));
        Assert.IsFalse(session.ShouldSendOffer(taskId, t0.AddSeconds(14), cooldown));
        Assert.IsTrue(session.ShouldSendOffer(taskId, t0.AddSeconds(15), cooldown));

        Assert.IsTrue(session.ShouldSendCancel(taskId, t0, cooldown));
        session.MarkCancelSent(taskId, t0);
        Assert.IsFalse(session.ShouldSendCancel(taskId, t0.AddSeconds(5), cooldown));
        Assert.IsTrue(session.ShouldSendCancel(taskId, t0.AddSeconds(15), cooldown));

        // A reconnect creates a fresh AgentSession, so offers are immediately eligible again.
        using var reconnected = new AgentSession(new StubWebSocket(), "hash");
        Assert.IsTrue(reconnected.ShouldSendOffer(taskId, t0.AddSeconds(1), cooldown));
    }

    [TestMethod]
    public async Task WorkflowSchedulerTickCoreDeduplicatesOffersAndResetsOnReconnect()
    {
        var options = CreateInMemoryOptions($"scheduler-cooldown-{Guid.NewGuid():N}");
        var scopeFactory = new SingleDbScopeFactory(options);
        var gate = new ControllerGate();
        var sessions = new AgentSessions();
        var machineWorkflows = new MachineWorkflowRegistry();
        var config = new ConfigurationBuilder().Build();
        var clusterWorkflows = new ClusterWorkflowRegistry(new DmsArtifactStore(config));
        var catalog = new WorkflowCatalog(machineWorkflows, clusterWorkflows);
        var traceStore = new TraceStore(config);
        var runtime = new ClusterWorkflowRuntime(scopeFactory, gate, clusterWorkflows, machineWorkflows, traceStore);
        var scheduler = new WorkflowScheduler(scopeFactory, gate, sessions, runtime, clusterWorkflows, catalog, NullLogger<WorkflowScheduler>.Instance);

        var machineId = Guid.NewGuid();
        var rootId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var lockboxId = Guid.NewGuid();

        await using (var db = new InMemoryContext(options))
        {
            db.Machines.Add(new Machine { Id = machineId, Name = "node-1", KeyHash = "hash-1" });
            db.WorkflowLaunches.Add(new WorkflowLaunch
            {
                RootId = rootId,
                RequesterId = "user-1",
                Definition = MachineWorkflows.AgentStatus.Name,
                Version = MachineWorkflows.AgentStatus.Version,
                Risk = RiskLevel.Safe,
                TargetMachines = JsonSerializer.Serialize(new[] { machineId }),
                Parameters = JsonSerializer.Serialize(new OperationRequest
                {
                    RequestId = Guid.NewGuid(),
                    Workflow = MachineWorkflows.AgentStatus.Name,
                    MachineIds = [machineId],
                    Reason = "cooldown test"
                }),
                DecidedAt = DateTime.UtcNow
            });
            db.WorkflowRuns.Add(new WorkflowRun
            {
                Id = taskId,
                RootId = rootId,
                LockboxId = lockboxId,
                MachineId = machineId,
                IsMachineTask = true,
                Definition = MachineWorkflows.AgentStatus.Name,
                Version = MachineWorkflows.AgentStatus.Version,
                State = RunState.Queued
            });
            await db.SaveChangesAsync();
        }

        var firstSession = sessions.Register(machineId, new StubWebSocket(), "hash-1");
        firstSession.Ready = true;

        await using (var db = new InMemoryContext(options))
        {
            var first = await scheduler.TickCoreAsync(db, CancellationToken.None);
            Assert.HasCount(1, first);
            Assert.AreEqual("offer", first[0].Message.Kind);
            Assert.AreEqual(taskId, first[0].WorkflowId);

            // Second tick immediately after must NOT re-offer while on the same session inside cooldown.
            var second = await scheduler.TickCoreAsync(db, CancellationToken.None);
            Assert.HasCount(0, second);
            Assert.AreEqual(RunState.Offered, (await db.WorkflowRuns.SingleAsync(r => r.Id == taskId)).State);

            // Reconnect registers a new AgentSession, so the scheduler immediately re-offers.
            var reconnected = sessions.Register(machineId, new StubWebSocket(), "hash-1");
            reconnected.Ready = true;
            var third = await scheduler.TickCoreAsync(db, CancellationToken.None);
            Assert.HasCount(1, third);
            Assert.AreEqual(taskId, third[0].WorkflowId);
        }
    }

    [TestMethod]
    public async Task ReadAuditBufferBatchesAndFlushesOnShutdown()
    {
        var options = CreateInMemoryOptions($"read-audit-buffer-{Guid.NewGuid():N}");
        var scopeFactory = new SingleDbScopeFactory(options);
        var buffer = new ReadAuditBuffer(TimeSpan.FromHours(1), capacity: 600);
        Assert.IsTrue(buffer.IsBuffered);

        for (var i = 0; i < 550; i++)
            Assert.IsTrue(buffer.Enqueue(new AuditEvent { ActorId = "actor-1", Action = "workflow.definitions", Detail = $"#{i}" }));

        // Enqueueing beyond capacity drops excess writes and increments drop counter.
        for (var i = 0; i < 60; i++)
            buffer.Enqueue(new AuditEvent { ActorId = "actor-1", Action = "workflow.definitions", Detail = $"overflow-{i}" });
        Assert.AreEqual(10L, buffer.TakeDroppedCount());
        Assert.AreEqual(0L, buffer.TakeDroppedCount());

        // Single batch flushes at most DefaultBatchSize (500).
        var firstFlush = await buffer.FlushOnceAsync(scopeFactory, CancellationToken.None);
        Assert.AreEqual(ReadAuditBuffer.DefaultBatchSize, firstFlush);

        // StopAsync on the hosted service drains the remaining 100 entries.
        using var service = new AuditLogFlushService(scopeFactory, buffer, NullLogger<AuditLogFlushService>.Instance);
        await service.StopAsync(CancellationToken.None);

        await using var verify = new InMemoryContext(options);
        Assert.AreEqual(600, await verify.AuditEvents.CountAsync());
    }

    [TestMethod]
    public async Task PersonalApiKeyUsageTrackerAggregatesCountersAndFlushesOnShutdown()
    {
        var options = CreateInMemoryOptions($"key-usage-{Guid.NewGuid():N}");
        var scopeFactory = new SingleDbScopeFactory(options);
        var keyId = Guid.NewGuid();
        var t1 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 12, 1, 10, 0, 5, DateTimeKind.Utc);

        await using (var db = new InMemoryContext(options))
        {
            db.PersonalApiKeys.Add(new PersonalApiKey
            {
                Id = keyId,
                UserId = "user-1",
                Name = "bench-key",
                KeyHash = "hash-bench",
                Prefix = "dmsu_1234",
                ExpiresAt = DateTime.UtcNow.AddDays(30),
                TotalUses = 10
            });
            await db.SaveChangesAsync();
        }

        var tracker = new PersonalApiKeyUsageTracker(TimeSpan.FromHours(1));
        Assert.IsTrue(tracker.IsBuffered);
        for (var i = 0; i < 25; i++)
            tracker.Record(keyId, i == 10 ? t2 : t1);

        using var service = new PersonalApiKeyUsageFlushService(scopeFactory, tracker, NullLogger<PersonalApiKeyUsageFlushService>.Instance);
        await service.StopAsync(CancellationToken.None);

        await using var verify = new InMemoryContext(options);
        var persisted = await verify.PersonalApiKeys.SingleAsync(k => k.Id == keyId);
        Assert.AreEqual(35L, persisted.TotalUses);
        Assert.AreEqual(t2, persisted.LastUsedAt);
    }

    [TestMethod]
    public async Task EligibleApproversCacheCachesPerRiskLevelWhenEnabled()
    {
        var cached = new EligibleApproversCache(TimeSpan.FromMinutes(1));
        var calls = 0;
        var expected = new[]
        {
            new EligibleApproversCache.ApproverCandidate("u1", "Sam", "sam", false, null, false)
        };

        var first = await cached.GetOrLoadAsync(RiskLevel.Medium, () =>
        {
            calls++;
            return Task.FromResult<IReadOnlyList<EligibleApproversCache.ApproverCandidate>>(expected);
        });
        var second = await cached.GetOrLoadAsync(RiskLevel.Medium, () =>
        {
            calls++;
            return Task.FromResult<IReadOnlyList<EligibleApproversCache.ApproverCandidate>>([]);
        });

        Assert.AreEqual(1, calls);
        Assert.HasCount(1, first);
        Assert.HasCount(1, second);

        // Zero TTL (unit test default) always reloads.
        var uncached = new EligibleApproversCache(TimeSpan.Zero);
        var uncachedCalls = 0;
        await uncached.GetOrLoadAsync(RiskLevel.Medium, () =>
        {
            uncachedCalls++;
            return Task.FromResult<IReadOnlyList<EligibleApproversCache.ApproverCandidate>>(expected);
        });
        await uncached.GetOrLoadAsync(RiskLevel.Medium, () =>
        {
            uncachedCalls++;
            return Task.FromResult<IReadOnlyList<EligibleApproversCache.ApproverCandidate>>(expected);
        });
        Assert.AreEqual(2, uncachedCalls);
    }

    [TestMethod]
    public void TraceDatabaseToAuditBulkRowMapsAllColumnsAndNulls()
    {
        var workflowId = Guid.NewGuid();
        var target = Guid.NewGuid();
        var now = new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc);
        var entry = new WorkflowAuditEntry(
            WorkflowAuditKind.WorkflowCreated, now, now,
            workflowId, workflowId, null, null,
            WorkflowLocation.Machine, target, null,
            MachineWorkflows.AgentStatus.Name, MachineWorkflows.AgentStatus.Version,
            "user-1", null, null, null, null, null,
            null, null, null, RunState.Queued,
            WorkflowOrigin.Manual, WorkflowTrigger.ManualRequest,
            null, null, null, [target]);
        var outbox = new WorkflowAuditOutbox
        {
            Id = 42,
            EventId = Guid.NewGuid(),
            Metadata = JsonSerializer.Serialize(entry)
        };

        var row = TraceDatabase.ToAuditBulkRow(outbox);
        Assert.HasCount(30, row);
        Assert.AreEqual(outbox.EventId.ToString(), row[0]);
        Assert.AreEqual(42L, row[1]);
        Assert.AreEqual(DBNull.Value, row[7]); // ParentWorkflowId
        Assert.AreEqual(DBNull.Value, row[8]); // LockboxId
        CollectionAssert.AreEqual(new[] { target.ToString() }, (string[])row[29]);
    }

    [TestMethod]
    public async Task TaskJournalActiveIndexDeepCopyAndSafeRetentionPruningPreserveInvariants()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var oldTime = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
            var recentTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            var pruneNow = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

            var oldCompletedId = Guid.NewGuid();
            var recentCompletedId = Guid.NewGuid();
            var oldUnackedId = Guid.NewGuid();
            var oldNeedsVerificationId = Guid.NewGuid();
            Guid oldScheduleEarlierId;
            Guid oldScheduleLatestId;

            using (var journal = new TaskJournal(directory.FullName))
            {
                // 1. Old completed + acknowledged -> MUST be pruned.
                journal.Accept(new AgentMessage { TaskId = oldCompletedId, Definition = MachineWorkflows.AgentStatus.Name });
                Assert.IsNotNull(journal.Start(oldCompletedId));
                await journal.ReportAsync(oldCompletedId, new WorkflowEvent { WorkflowId = oldCompletedId, Definition = MachineWorkflows.AgentStatus.Name, State = RunState.Succeeded });
                journal.Acknowledge(oldCompletedId, 1);

                // 2. Recent completed + acknowledged -> MUST be kept.
                journal.Accept(new AgentMessage { TaskId = recentCompletedId, Definition = MachineWorkflows.AgentStatus.Name });
                Assert.IsNotNull(journal.Start(recentCompletedId));
                await journal.ReportAsync(recentCompletedId, new WorkflowEvent { WorkflowId = recentCompletedId, Definition = MachineWorkflows.AgentStatus.Name, State = RunState.Succeeded });
                journal.Acknowledge(recentCompletedId, 1);

                // 3. Old completed + UNACKNOWLEDGED -> MUST be kept.
                journal.Accept(new AgentMessage { TaskId = oldUnackedId, Definition = MachineWorkflows.AgentStatus.Name });
                Assert.IsNotNull(journal.Start(oldUnackedId));
                await journal.ReportAsync(oldUnackedId, new WorkflowEvent { WorkflowId = oldUnackedId, Definition = MachineWorkflows.AgentStatus.Name, State = RunState.Succeeded });

                // 4. Old NeedsVerification + acknowledged -> MUST be kept forever.
                journal.Accept(new AgentMessage { TaskId = oldNeedsVerificationId, Definition = WorkflowNames.AgentUpgrade });
                Assert.IsNotNull(journal.Start(oldNeedsVerificationId));
                await journal.ReportAsync(oldNeedsVerificationId, new WorkflowEvent { WorkflowId = oldNeedsVerificationId, Definition = WorkflowNames.AgentUpgrade, State = RunState.NeedsVerification });
                journal.Acknowledge(oldNeedsVerificationId, 1);

                // 5. Two old completed scheduled tasks for the same ScheduleId -> earlier pruned, latest kept!
                var s1 = journal.AcceptScheduled(MachineWorkflows.AgentStatus.Name, MachineWorkflows.AgentStatus.Version,
                    new ScheduledInvocation("sched-daily", "0 0 * * *", oldTime, WorkflowTrigger.Cron))!;
                oldScheduleEarlierId = s1.Id;
                Assert.IsNotNull(journal.Start(s1.Id));
                await journal.ReportAsync(s1.Id, new WorkflowEvent { WorkflowId = s1.Id, Definition = s1.Definition, State = RunState.Succeeded });
                journal.Acknowledge(s1.Id, 1);

                var s2 = journal.AcceptScheduled(MachineWorkflows.AgentStatus.Name, MachineWorkflows.AgentStatus.Version,
                    new ScheduledInvocation("sched-daily", "0 0 * * *", oldTime.AddDays(1), WorkflowTrigger.Cron))!;
                oldScheduleLatestId = s2.Id;
                Assert.IsNotNull(journal.Start(s2.Id));
                await journal.ReportAsync(s2.Id, new WorkflowEvent { WorkflowId = s2.Id, Definition = s2.Definition, State = RunState.Succeeded });
                journal.Acknowledge(s2.Id, 1);

                // Verify DeepCopy isolation & O(active) queries before reopen.
                var active = journal.Snapshot(activeOnly: true);
                CollectionAssert.AreEquivalent(new[] { oldUnackedId, oldNeedsVerificationId }, active.Select(t => t.Id).ToArray());
                var unackedCopy = active.Single(t => t.Id == oldUnackedId);
                unackedCopy.Pending.Peek().Message = "mutated";
                Assert.AreEqual(string.Empty, journal.Snapshot(activeOnly: true).Single(t => t.Id == oldUnackedId).Pending.Peek().Message);
                Assert.AreEqual((1, 1), journal.Counts());
                Assert.IsTrue(journal.BlocksAgentUpgrade(Guid.Empty));
                Assert.AreEqual(RunState.Succeeded, journal.GetState(oldCompletedId));
            }

            // Backdate file timestamps to simulate 30-day-old files vs 12-hour-old file.
            foreach (var id in new[] { oldCompletedId, oldUnackedId, oldNeedsVerificationId, oldScheduleEarlierId, oldScheduleLatestId })
                File.SetLastWriteTimeUtc(Path.Combine(directory.FullName, $"{id:N}.json"), oldTime);
            File.SetLastWriteTimeUtc(Path.Combine(directory.FullName, $"{recentCompletedId:N}.json"), recentTime);

            // Reopening TaskJournal automatically prunes eligible old completed files on startup!
            using (var reopened = new TaskJournal(directory.FullName))
            {
                var remaining = reopened.Snapshot(activeOnly: false).Select(t => t.Id).ToArray();
                CollectionAssert.AreEquivalent(
                    new[] { recentCompletedId, oldUnackedId, oldNeedsVerificationId, oldScheduleLatestId },
                    remaining);
                Assert.IsFalse(File.Exists(Path.Combine(directory.FullName, $"{oldCompletedId:N}.json")));
                Assert.IsFalse(File.Exists(Path.Combine(directory.FullName, $"{oldScheduleEarlierId:N}.json")));
                Assert.IsTrue(File.Exists(Path.Combine(directory.FullName, $"{oldScheduleLatestId:N}.json")));

                // Cron deduplication MUST still reject replaying the latest pruned-period occurrence.
                var duplicate = reopened.AcceptScheduled(MachineWorkflows.AgentStatus.Name, MachineWorkflows.AgentStatus.Version,
                    new ScheduledInvocation("sched-daily", "0 0 * * *", oldTime.AddDays(1), WorkflowTrigger.Cron));
                Assert.IsNull(duplicate);

                // Manual prune at pruneNow is idempotent (0 removed).
                Assert.AreEqual(0, reopened.PruneCompleted(pruneNow));
            }
        }
        finally { directory.Delete(true); }
    }

    [TestMethod]
    public async Task SqliteMigrationCreatesPerformanceIndexes()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var dbPath = Path.Combine(directory.FullName, "indexes.db");
            var options = new DbContextOptionsBuilder<SqliteContext>()
                .UseSqlite($"DataSource={dbPath}")
                .Options;
            await using var db = new SqliteContext(options);
            await db.Database.MigrateAsync();

            var indexes = new HashSet<string>(StringComparer.Ordinal);
            await db.Database.OpenConnectionAsync();
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index'";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                indexes.Add(reader.GetString(0));

            foreach (var expected in new[]
            {
                "IX_Lockboxes_CreatedAt",
                "IX_Lockboxes_Decision_CreatedAt",
                "IX_Lockboxes_Decision_ExpiresAt",
                "IX_Lockboxes_ApproverId_Automatic_DecidedAt",
                "IX_Lockboxes_RequesterId_CreatedAt",
                "IX_WorkflowRuns_Definition_State_StartedAt",
                "IX_WorkflowRuns_MachineId_ScheduleId_ScheduledAt"
            })
            {
                Assert.IsTrue(indexes.Contains(expected), $"Expected index '{expected}' to be created by migration.");
            }
        }
        finally { directory.Delete(true); }
    }
}
