using Aiursoft.DMS.Workflows.Operations;
using System.Text.Json;
using Aiursoft.DMS.Agent;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows;

namespace Aiursoft.DMS.Tests;

[TestClass]
public class AgentRebootTests
{
    [TestMethod]
    [DataRow(true, true)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public async Task RestartConfirmsOnlyANewBootOnTheOriginalInstallationBeforeDeadline(bool newBoot, bool beforeDeadline)
    {
        var directory = Directory.CreateTempSubdirectory("dms-reboot-recovery-").FullName;
        try
        {
            var state = Path.Combine(directory, "state"); var root = Path.Combine(directory, "root");
            Directory.CreateDirectory(Path.Combine(root, "proc/sys/kernel/random"));
            var previous = Guid.NewGuid().ToString(); var taskId = Guid.NewGuid(); Guid installation;
            using (var journal = new TaskJournal(Path.Combine(state, "journal")))
            {
                installation = journal.InstallationId;
                new AgentConfiguration("http://controller.invalid", Guid.NewGuid(), installation, "fixture", "", "dmsa_fixture", Guid.NewGuid()).Save(state);
                journal.Accept(new AgentMessage { TaskId = taskId, Definition = OperationsWorkflows.SystemReboot.Name, Version = OperationsWorkflows.SystemReboot.Version, Input = OperationsWorkflows.SystemReboot.Serialize(new RebootInput()) });
                journal.Start(taskId);
                var handoff = new RebootHandoff(taskId, taskId, null, installation, previous, DateTime.UtcNow.AddMinutes(beforeDeadline ? 5 : -5), "scheduled");
                await File.WriteAllTextAsync(Path.Combine(state, "reboot.json"), JsonSerializer.Serialize(handoff));
            }
            await File.WriteAllTextAsync(Path.Combine(root, "proc/sys/kernel/random/boot_id"), newBoot ? Guid.NewGuid().ToString() : previous);
            var nativeCalls = 0;
            using var recovered = new TaskJournal(Path.Combine(state, "journal")); Assert.AreEqual(RunState.NeedsVerification, recovered.Snapshot().Single().State);
            await new AgentReboot(state, recovered, new OperationHost(root, (_, _) => { nativeCalls++; throw new InvalidOperationException("Recovery must not execute a reboot."); })).ConfirmAsync();
            var task = recovered.Snapshot().Single();
            Assert.AreEqual(newBoot && beforeDeadline ? RunState.Succeeded : RunState.NeedsVerification, task.State);
            Assert.AreEqual(taskId, task.Id); Assert.AreEqual(installation, recovered.InstallationId); Assert.AreEqual(0, nativeCalls);
        }
        finally { Directory.Delete(directory, true); }
    }
    [TestMethod]
    public async Task CancellingAfterSchedulingRetainsAnUncertainHandoffAndDoesNotScheduleTwice()
    {
        var directory = Directory.CreateTempSubdirectory("dms-reboot-cancel-").FullName;
        TaskJournal? journal = null; CancellationTokenSource? stop = null;
        try
        {
            var state = Path.Combine(directory, "state"); var root = Path.Combine(directory, "root");
            Directory.CreateDirectory(Path.Combine(root, "proc/sys/kernel/random"));
            await File.WriteAllTextAsync(Path.Combine(root, "proc/sys/kernel/random/boot_id"), Guid.NewGuid().ToString());
            journal = new TaskJournal(Path.Combine(state, "journal")); var taskId = Guid.NewGuid();
            new AgentConfiguration("http://controller.invalid", Guid.NewGuid(), journal.InstallationId, "fixture", "", "dmsa_fixture", Guid.NewGuid()).Save(state);
            journal.Accept(new AgentMessage { TaskId = taskId, Definition = OperationsWorkflows.SystemReboot.Name, Version = "1", Input = OperationsWorkflows.SystemReboot.Serialize(new RebootInput()) }); journal.Start(taskId);
            stop = new CancellationTokenSource(); var commands = new List<NativeCommand>();
            Action cancel = stop.Cancel;
            var host = new OperationHost(root, (command, _) => { commands.Add(command); cancel(); return Task.FromResult(new NativeResult(0, "", "")); });
            var context = new MachineWorkflowContext(taskId, null, _ => Task.CompletedTask);
            await Assert.ThrowsAsync<WorkflowNeedsVerificationException>(() => new AgentReboot(state, journal, host).PrepareAsync(taskId, context, new RebootInput(), stop.Token));
            Assert.HasCount(1, commands); Assert.AreEqual("systemd-run", commands[0].Executable);
            Assert.IsTrue(commands[0].Arguments.Contains("/usr/bin/systemctl")); Assert.IsTrue(commands[0].Arguments.Contains("reboot"));
            var handoff = JsonSerializer.Deserialize<RebootHandoff>(await File.ReadAllTextAsync(Path.Combine(state, "reboot.json")))!;
            Assert.AreEqual("uncertain", handoff.Phase); Assert.AreEqual(taskId, handoff.WorkflowId);
        }
        finally { stop?.Dispose(); journal?.Dispose(); Directory.Delete(directory, true); }
    }

    [TestMethod]
    public async Task LifecycleDrainAllowsRebootAndPoweroffWithHistoricalNonLifecycleNeedsVerification()
    {
        var directory = Directory.CreateTempSubdirectory("dms-reboot-gate-nonlifecycle-").FullName;
        try
        {
            using var journal = new TaskJournal(directory);
            var scriptA = Guid.NewGuid();
            var scriptB = Guid.NewGuid();
            var aptId = Guid.NewGuid();
            foreach (var (id, def, ack) in new[]
                     {
                         (scriptA, OperationsWorkflows.SystemExecuteScript.Name, true),
                         (scriptB, OperationsWorkflows.SystemExecuteScript.Name, false),
                         (aptId, OperationsWorkflows.AptUpgrade.Name, true)
                     })
            {
                journal.Accept(new AgentMessage { TaskId = id, Definition = def });
                Assert.IsNotNull(journal.Start(id));
                await journal.ReportAsync(id, new WorkflowEvent { WorkflowId = id, Definition = def, State = RunState.NeedsVerification });
                if (ack) journal.Acknowledge(id, 1);
            }

            var agent = new AgentClient(new Uri("http://127.0.0.1:1"), "fixture-key", journal);
            var rebootId = Guid.NewGuid();
            var poweroffId = Guid.NewGuid();
            await agent.DrainForLifecycleAsync(rebootId, "rebooting", CancellationToken.None, TimeSpan.FromSeconds(5));
            await agent.DrainForLifecycleAsync(poweroffId, "powering off", CancellationToken.None, TimeSpan.FromSeconds(5));
        }
        finally { Directory.Delete(directory, true); }
    }

    [TestMethod]
    [DataRow(WorkflowNames.AgentUpgrade, "rebooting")]
    [DataRow(ScheduledAgentUpgradeWorkflow.DefinitionName, "rebooting")]
    [DataRow("machine.system.reboot", "rebooting")]
    [DataRow("machine.system.poweroff", "powering off")]
    public async Task LifecycleDrainImmediatelyRejectsUncertainLifecycleTasks(string definition, string operation)
    {
        var directory = Directory.CreateTempSubdirectory("dms-reboot-gate-lifecycle-").FullName;
        try
        {
            using var journal = new TaskJournal(directory);
            var stuck = Guid.NewGuid();
            journal.Accept(new AgentMessage { TaskId = stuck, Definition = definition });
            Assert.IsNotNull(journal.Start(stuck));
            await journal.ReportAsync(stuck, new WorkflowEvent { WorkflowId = stuck, Definition = definition, State = RunState.NeedsVerification });
            journal.Acknowledge(stuck, 1);

            var agent = new AgentClient(new Uri("http://127.0.0.1:1"), "fixture-key", journal);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                agent.DrainForLifecycleAsync(Guid.NewGuid(), operation, CancellationToken.None, TimeSpan.FromSeconds(30)));
            watch.Stop();
            StringAssert.Contains(exception.Message, "Reconcile uncertain lifecycle tasks");
            StringAssert.Contains(exception.Message, operation);
            Assert.IsLessThan(TimeSpan.FromSeconds(2), watch.Elapsed);
        }
        finally { Directory.Delete(directory, true); }
    }

    [TestMethod]
    public async Task LifecycleDrainWaitsForRunningTaskAndTimesOutIfStillRunning()
    {
        var directory = Directory.CreateTempSubdirectory("dms-reboot-gate-running-").FullName;
        try
        {
            using var journal = new TaskJournal(directory);
            var running = Guid.NewGuid();
            journal.Accept(new AgentMessage { TaskId = running, Definition = OperationsWorkflows.SystemExecuteScript.Name });
            Assert.IsNotNull(journal.Start(running));

            var agent = new AgentClient(new Uri("http://127.0.0.1:1"), "fixture-key", journal);
            var timeoutEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                agent.DrainForLifecycleAsync(Guid.NewGuid(), "rebooting", CancellationToken.None, TimeSpan.FromMilliseconds(350)));
            StringAssert.Contains(timeoutEx.Message, "Another machine workflow is still running.");

            // Once the running non-lifecycle script exits into NeedsVerification, reboot drain unblocks cleanly.
            var drainTask = agent.DrainForLifecycleAsync(Guid.NewGuid(), "rebooting", CancellationToken.None, TimeSpan.FromSeconds(5));
            await Task.Delay(150);
            Assert.IsFalse(drainTask.IsCompleted);
            await journal.ReportAsync(running, new WorkflowEvent
            {
                WorkflowId = running,
                Definition = OperationsWorkflows.SystemExecuteScript.Name,
                State = RunState.NeedsVerification
            });
            await drainTask.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { Directory.Delete(directory, true); }
    }

    [TestMethod]
    public async Task SendLoopStopsResendingSettledNeedsVerificationStatusAfterInitialSync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.UseWebSockets();

        var helloCount = 0;
        var statusMessages = new System.Collections.Concurrent.ConcurrentQueue<AgentMessage>();
        var twoHellos = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopping = new CancellationTokenSource();
        var token = stopping.Token;

        app.MapGet("/api/agent/channel", async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            while (await WebSocketJson.ReceiveAsync(socket, token) is { } message)
            {
                if (message.Kind == "hello" && Interlocked.Increment(ref helloCount) >= 2)
                    twoHellos.TrySetResult();
                else if (message.Kind == "status" && message.State == RunState.NeedsVerification)
                    statusMessages.Enqueue(message);
            }
        });
        await app.StartAsync();

        var directory = Directory.CreateTempSubdirectory("dms-sendloop-settled-").FullName;
        try
        {
            using var journal = new TaskJournal(directory);
            var taskId = Guid.NewGuid();
            journal.Accept(new AgentMessage { TaskId = taskId, Definition = OperationsWorkflows.SystemExecuteScript.Name });
            Assert.IsNotNull(journal.Start(taskId));
            await journal.ReportAsync(taskId, new WorkflowEvent
            {
                WorkflowId = taskId,
                Definition = OperationsWorkflows.SystemExecuteScript.Name,
                State = RunState.NeedsVerification
            });
            journal.Acknowledge(taskId, 1);

            var agent = new AgentClient(new Uri(app.Urls.Single()), "fixture-agent-key", journal);
            var execution = agent.RunAsync(token);
            try
            {
                // Waiting for 2 hello heartbeats guarantees >= 5s (past ResendCooldown).
                await twoHellos.Task.WaitAsync(TimeSpan.FromSeconds(15));
                await Task.Delay(600);
                Assert.HasCount(1, statusMessages);
            }
            finally
            {
                await stopping.CancelAsync();
                try { await execution.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }
        }
        finally
        {
            await app.StopAsync();
            Directory.Delete(directory, true);
        }
    }
}
