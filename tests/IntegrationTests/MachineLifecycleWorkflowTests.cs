using System.Net.WebSockets;
using Aiursoft.DMS.Authorization;
using Aiursoft.DMS.Client;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.Services.Authentication;
using Aiursoft.DMS.Services.Dms;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DMS.Tests.IntegrationTests;

[TestClass]
public class MachineLifecycleWorkflowTests : TestBase
{
    private sealed class FakeWebSocket : WebSocket
    {
        private WebSocketState _state = WebSocketState.Open;

        public bool Aborted { get; private set; }
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort()
        {
            Aborted = true;
            _state = WebSocketState.Aborted;
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override void Dispose() => _state = WebSocketState.Closed;

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            Task.FromCanceled<WebSocketReceiveResult>(cancellationToken);

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed record TestFixture(
        string RequesterId,
        string RequesterKey,
        string ApproverId,
        Guid TargetMachineId,
        string TargetMachineKeyHash,
        Guid PeerMachineId);

    private Task<T> DatabaseAsync<T>(Func<TemplateDbContext, Task<T>> action) =>
        Server!.Services.GetRequiredService<ControllerGate>().RunAsync(async () =>
        {
            using var scope = Server.Services.CreateScope();
            return await action(scope.ServiceProvider.GetRequiredService<TemplateDbContext>());
        });

    private Task<TestFixture> ArrangeAsync(bool grantMediumRequest = true) => DatabaseAsync(async db =>
    {
        DmsTestPermissions.DeactivatePreviousMachines(db);
        var requester = new User
        {
            UserName = "lifecycle-req-" + Guid.NewGuid().ToString("N"),
            Email = "lifecycle-req@example.test",
            DisplayName = "Lifecycle Requester"
        };
        var approver = new User
        {
            UserName = "lifecycle-app-" + Guid.NewGuid().ToString("N"),
            Email = "lifecycle-app@example.test",
            DisplayName = "Lifecycle Approver"
        };
        db.Users.AddRange(requester, approver);

        var requesterKey = DmsKeyAuthenticationHandler.CreateKey(false);
        db.PersonalApiKeys.Add(new PersonalApiKey
        {
            UserId = requester.Id,
            Name = "Lifecycle CLI",
            KeyHash = DmsKeyAuthenticationHandler.Hash(requesterKey),
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        });

        DmsTestPermissions.Risk(db, requester.Id, RiskLevel.Safe, request: true, automatic: true);
        if (grantMediumRequest)
            DmsTestPermissions.Risk(db, requester.Id, RiskLevel.Medium, request: true);
        DmsTestPermissions.Risk(db, approver.Id, RiskLevel.Medium, approve: true);
        DmsTestPermissions.Set(db, requester.Id, AppPermissionNames.CanReadDmsOperations);
        DmsTestPermissions.Set(db, approver.Id, AppPermissionNames.CanReadDmsOperations);

        var targetKeyHash = DmsKeyAuthenticationHandler.Hash(DmsKeyAuthenticationHandler.CreateKey(true));
        var peerKeyHash = DmsKeyAuthenticationHandler.Hash(DmsKeyAuthenticationHandler.CreateKey(true));
        var target = new Machine { Name = "retiring-ms", KeyHash = targetKeyHash };
        var peer = new Machine { Name = "active-global", KeyHash = peerKeyHash };
        db.Machines.AddRange(target, peer);
        await db.SaveChangesAsync();

        return new TestFixture(requester.Id, requesterKey, approver.Id, target.Id, targetKeyHash, peer.Id);
    });

    private async Task<WorkflowRun> WaitForTerminalAsync(Guid workflowId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var run = await DatabaseAsync(db => db.WorkflowRuns.AsNoTracking().SingleAsync(r => r.Id == workflowId, timeout.Token));
            if (run.State.Terminal()) return run;
            await Task.Delay(50, timeout.Token);
        }
    }

    [TestMethod]
    public async Task CatalogExposesDisableAndEnableAsMediumRiskClusterWorkflowsWithoutTargets()
    {
        var setup = await ArrangeAsync();
        using var scope = Server!.Services.CreateScope();
        var catalog = await scope.ServiceProvider.GetRequiredService<WorkflowService>().ListDefinitionsAsync(setup.RequesterId);

        foreach (var name in new[] { ClusterWorkflows.DisableMachine.Name, ClusterWorkflows.EnableMachine.Name })
        {
            var definition = catalog.Definitions.Single(d => d.Name == name);
            Assert.AreEqual(WorkflowLocation.Cluster, definition.Location);
            Assert.AreEqual(RiskLevel.Medium, definition.Risk);
            Assert.AreEqual("1", definition.Version);
            Assert.IsFalse(definition.RequiresTargets);
            Assert.IsTrue(definition.CanRequest);
            Assert.IsFalse(definition.AutoApprove);
        }
    }

    [TestMethod]
    public async Task SubmissionValidationChecksPermissionsExistenceTargetsAndCurrentState()
    {
        var noGrant = await ArrangeAsync(grantMediumRequest: false);
        using (var scope = Server!.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<WorkflowService>();
            var forbidden = await Assert.ThrowsAsync<DmsException>(() => service.SubmitAsync(noGrant.RequesterId,
                ClusterWorkflows.DisableMachine.Request(new DisableMachineInput(noGrant.TargetMachineId), "Retire machine")));
            Assert.AreEqual(403, forbidden.StatusCode);
        }

        var setup = await ArrangeAsync();
        using (var scope = Server!.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<WorkflowService>();

            var missingDisable = await Assert.ThrowsAsync<DmsException>(() => service.SubmitAsync(setup.RequesterId,
                ClusterWorkflows.DisableMachine.Request(new DisableMachineInput(Guid.NewGuid()), "Retire unknown machine")));
            Assert.AreEqual(404, missingDisable.StatusCode);

            var missingEnable = await Assert.ThrowsAsync<DmsException>(() => service.SubmitAsync(setup.RequesterId,
                ClusterWorkflows.EnableMachine.Request(new EnableMachineInput(Guid.NewGuid()), "Re-enable unknown machine")));
            Assert.AreEqual(404, missingEnable.StatusCode);

            var alreadyEnabled = await Assert.ThrowsAsync<DmsException>(() => service.SubmitAsync(setup.RequesterId,
                ClusterWorkflows.EnableMachine.Request(new EnableMachineInput(setup.TargetMachineId), "Already enabled")));
            Assert.AreEqual(409, alreadyEnabled.StatusCode);

            var rejectsTargets = await Assert.ThrowsAsync<DmsException>(() => service.SubmitAsync(setup.RequesterId,
                ClusterWorkflows.DisableMachine.Request(new DisableMachineInput(setup.TargetMachineId), "Do not pass targets", [setup.TargetMachineId])));
            Assert.AreEqual(400, rejectsTargets.StatusCode);

            var invalidInput = await Assert.ThrowsAsync<DmsException>(() => service.SubmitAsync(setup.RequesterId, new OperationRequest
            {
                Workflow = ClusterWorkflows.DisableMachine.Name,
                Input = "{\"MachineId\":\"00000000-0000-0000-0000-000000000000\"}",
                Reason = "Empty GUID"
            }));
            Assert.AreEqual(400, invalidInput.StatusCode);
        }

        await DatabaseAsync(async db =>
        {
            var machine = await db.Machines.SingleAsync(m => m.Id == setup.TargetMachineId);
            machine.Disabled = true;
            await db.SaveChangesAsync();
            return true;
        });

        using (var scope = Server!.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<WorkflowService>();
            var alreadyDisabled = await Assert.ThrowsAsync<DmsException>(() => service.SubmitAsync(setup.RequesterId,
                ClusterWorkflows.DisableMachine.Request(new DisableMachineInput(setup.TargetMachineId), "Already disabled")));
            Assert.AreEqual(409, alreadyDisabled.StatusCode);
        }
    }

    [TestMethod]
    public async Task DisableAndEnableMachineLifecycleRunsEndToEndViaCliAndLockbox()
    {
        var setup = await ArrangeAsync();
        var sessions = Server!.Services.GetRequiredService<AgentSessions>();
        using var socket = new FakeWebSocket();
        var session = sessions.Register(setup.TargetMachineId, socket, setup.TargetMachineKeyHash);
        try
        {
            var seeded = await DatabaseAsync(async db =>
            {
                var batchRootId = Guid.NewGuid();
                var batchRun = new WorkflowRun
                {
                    Id = batchRootId,
                    RootId = batchRootId,
                    RequesterId = setup.RequesterId,
                    Definition = WorkflowNames.Batch,
                    Input = "{}",
                    Version = WorkflowNames.Version,
                    State = RunState.Running,
                    StartedAt = DateTime.UtcNow.AddMinutes(-5)
                };
                var peerChild = new WorkflowRun
                {
                    RootId = batchRootId,
                    ParentId = batchRootId,
                    RequesterId = setup.RequesterId,
                    MachineId = setup.PeerMachineId,
                    Definition = WorkflowNames.Performance,
                    Input = "{}",
                    Version = WorkflowNames.Version,
                    IsMachineTask = true,
                    State = RunState.Succeeded,
                    StartedAt = DateTime.UtcNow.AddMinutes(-5),
                    FinishedAt = DateTime.UtcNow.AddMinutes(-4)
                };
                var queuedChild = new WorkflowRun
                {
                    RootId = batchRootId,
                    ParentId = batchRootId,
                    RequesterId = setup.RequesterId,
                    MachineId = setup.TargetMachineId,
                    Definition = WorkflowNames.Performance,
                    Input = "{}",
                    Version = WorkflowNames.Version,
                    IsMachineTask = true,
                    State = RunState.Queued
                };
                var unstartedOffered = new WorkflowRun
                {
                    RootId = Guid.NewGuid(),
                    RequesterId = setup.RequesterId,
                    MachineId = setup.TargetMachineId,
                    Definition = WorkflowNames.Performance,
                    Input = "{}",
                    Version = WorkflowNames.Version,
                    IsMachineTask = true,
                    State = RunState.Offered
                };
                unstartedOffered.RootId = unstartedOffered.Id;

                var runningTask = new WorkflowRun
                {
                    RootId = Guid.NewGuid(),
                    RequesterId = setup.RequesterId,
                    MachineId = setup.TargetMachineId,
                    Definition = WorkflowNames.Performance,
                    Input = "{}",
                    Version = WorkflowNames.Version,
                    IsMachineTask = true,
                    State = RunState.Running,
                    StartedAt = DateTime.UtcNow.AddMinutes(-1)
                };
                runningTask.RootId = runningTask.Id;

                var historicalDone = new WorkflowRun
                {
                    RootId = Guid.NewGuid(),
                    RequesterId = setup.RequesterId,
                    MachineId = setup.TargetMachineId,
                    Definition = WorkflowNames.Performance,
                    Input = "{}",
                    Version = WorkflowNames.Version,
                    IsMachineTask = true,
                    State = RunState.Succeeded,
                    StartedAt = DateTime.UtcNow.AddHours(-2),
                    FinishedAt = DateTime.UtcNow.AddHours(-2)
                };
                historicalDone.RootId = historicalDone.Id;

                db.WorkflowRuns.AddRange(batchRun, peerChild, queuedChild, unstartedOffered, runningTask, historicalDone);
                await db.SaveChangesAsync();
                return (batchRun.Id, queuedChild.Id, unstartedOffered.Id, runningTask.Id, historicalDone.Id);
            });

            var disableCli = await DmsCommandApp.Create().TestRunAsync([
                "machine", "disable",
                "--machine-id", setup.TargetMachineId.ToString(),
                "--reason", "Decommission retired host ms",
                "--dms-server-endpoint", Http.BaseAddress!.ToString(),
                "--api-key", setup.RequesterKey,
                "--output-format", "json"
            ]);
            Assert.AreEqual(0, disableCli.ProgramReturn, disableCli.StdErr);
            var disableLockboxId = LockboxId.Parse(JObject.Parse(disableCli.StdOut)["Data"]!["LockboxId"]!.Value<string>()!).Value;

            var disableLockbox = await DatabaseAsync(db => db.Lockboxes.AsNoTracking().SingleAsync(l => l.Id == disableLockboxId));
            Assert.AreEqual(DecisionState.Pending, disableLockbox.Decision);
            Assert.AreEqual(RiskLevel.Medium, disableLockbox.Risk);
            var disableSnapshot = LockboxSnapshot.Read(disableLockbox);
            Assert.IsNotNull(disableSnapshot.Command);
            Assert.IsTrue(disableSnapshot.Command.IsEquivalentCli);
            Assert.AreEqual(
                $"dms machine disable --machine-id {setup.TargetMachineId} --reason 'Decommission retired host ms'",
                LockboxSnapshot.ReadStatusCommand(disableLockbox));

            LockboxRequest approvedDisable;
            using (var scope = Server.Services.CreateScope())
                approvedDisable = await scope.ServiceProvider.GetRequiredService<WorkflowService>()
                    .DecideAsync(setup.ApproverId, disableLockboxId, approve: true, "Approved retirement");

            var disableRun = await WaitForTerminalAsync(approvedDisable.WorkflowId!.Value);
            Assert.AreEqual(RunState.Succeeded, disableRun.State);
            var disableResult = ClusterWorkflows.DisableMachine.ReadResult(disableRun.Result);
            Assert.AreEqual(setup.TargetMachineId, disableResult.Id);
            Assert.AreEqual("retiring-ms", disableResult.Name);
            Assert.IsTrue(disableResult.Disabled);
            Assert.IsTrue(disableResult.SessionAborted);
            Assert.AreEqual(2, disableResult.CancelledPendingTasks);
            Assert.AreEqual(1, disableResult.TasksMarkedNeedsVerification);
            Assert.IsTrue(socket.Aborted);
            Assert.AreEqual(WebSocketState.Aborted, socket.State);

            await DatabaseAsync(async db =>
            {
                var target = await db.Machines.AsNoTracking().SingleAsync(m => m.Id == setup.TargetMachineId);
                Assert.IsTrue(target.Disabled);

                var batch = await db.WorkflowRuns.AsNoTracking().SingleAsync(r => r.Id == seeded.Item1);
                Assert.AreEqual(RunState.Cancelled, batch.State);
                Assert.IsNotNull(batch.FinishedAt);

                var queued = await db.WorkflowRuns.AsNoTracking().SingleAsync(r => r.Id == seeded.Item2);
                Assert.AreEqual(RunState.Cancelled, queued.State);
                Assert.IsNotNull(queued.FinishedAt);

                var offered = await db.WorkflowRuns.AsNoTracking().SingleAsync(r => r.Id == seeded.Item3);
                Assert.AreEqual(RunState.Cancelled, offered.State);
                Assert.IsNotNull(offered.FinishedAt);

                var running = await db.WorkflowRuns.AsNoTracking().SingleAsync(r => r.Id == seeded.Item4);
                Assert.AreEqual(RunState.NeedsVerification, running.State);
                StringAssert.Contains(running.Result, "Machine was disabled while the task was in progress.");

                var historical = await db.WorkflowRuns.AsNoTracking().SingleAsync(r => r.Id == seeded.Item5);
                Assert.AreEqual(RunState.Succeeded, historical.State);
                return true;
            });

            // --all-machines skips the disabled machine.
            using (var scope = Server.Services.CreateScope())
            {
                var allWhileDisabled = await scope.ServiceProvider.GetRequiredService<WorkflowService>().SubmitAsync(
                    setup.RequesterId,
                    MachineWorkflows.Performance.Request(new EmptyInput(), "Check fleet while disabled", allMachines: true));
                var targets = LockboxSnapshot.ReadTargets(allWhileDisabled);
                CollectionAssert.AreEqual(new[] { setup.PeerMachineId }, targets);
            }

            // Re-enable the disabled machine via CLI + Lockbox.
            var enableCli = await DmsCommandApp.Create().TestRunAsync([
                "machine", "enable",
                "--machine-id", setup.TargetMachineId.ToString(),
                "--reason", "Bring host back into service",
                "--dms-server-endpoint", Http.BaseAddress!.ToString(),
                "--api-key", setup.RequesterKey,
                "--output-format", "json"
            ]);
            Assert.AreEqual(0, enableCli.ProgramReturn, enableCli.StdErr);
            var enableLockboxId = LockboxId.Parse(JObject.Parse(enableCli.StdOut)["Data"]!["LockboxId"]!.Value<string>()!).Value;

            var enableLockbox = await DatabaseAsync(db => db.Lockboxes.AsNoTracking().SingleAsync(l => l.Id == enableLockboxId));
            Assert.AreEqual(DecisionState.Pending, enableLockbox.Decision);
            Assert.AreEqual(
                $"dms machine enable --machine-id {setup.TargetMachineId} --reason 'Bring host back into service'",
                LockboxSnapshot.ReadStatusCommand(enableLockbox));

            LockboxRequest approvedEnable;
            using (var scope = Server.Services.CreateScope())
                approvedEnable = await scope.ServiceProvider.GetRequiredService<WorkflowService>()
                    .DecideAsync(setup.ApproverId, enableLockboxId, approve: true, "Approved re-enable");

            var enableRun = await WaitForTerminalAsync(approvedEnable.WorkflowId!.Value);
            Assert.AreEqual(RunState.Succeeded, enableRun.State);
            var enableResult = ClusterWorkflows.EnableMachine.ReadResult(enableRun.Result);
            Assert.AreEqual(setup.TargetMachineId, enableResult.Id);
            Assert.AreEqual("retiring-ms", enableResult.Name);
            Assert.IsFalse(enableResult.Disabled);

            await DatabaseAsync(async db =>
            {
                var target = await db.Machines.AsNoTracking().SingleAsync(m => m.Id == setup.TargetMachineId);
                Assert.IsFalse(target.Disabled);
                return true;
            });

            // --all-machines includes the re-enabled machine again.
            using (var scope = Server.Services.CreateScope())
            {
                var allAfterEnable = await scope.ServiceProvider.GetRequiredService<WorkflowService>().SubmitAsync(
                    setup.RequesterId,
                    MachineWorkflows.Performance.Request(new EmptyInput(), "Check fleet after re-enable", allMachines: true));
                var targets = LockboxSnapshot.ReadTargets(allAfterEnable);
                CollectionAssert.AreEquivalent(new[] { setup.PeerMachineId, setup.TargetMachineId }, targets);
            }
        }
        finally
        {
            sessions.Remove(setup.TargetMachineId, session);
        }
    }

    [TestMethod]
    public async Task CliHelpExposesDisableAndEnableMachineCommands()
    {
        var cli = DmsCommandApp.Create();
        var disableHelp = await cli.TestRunAsync(["machine", "disable", "--help"]);
        Assert.AreEqual(0, disableHelp.ProgramReturn, disableHelp.StdErr);
        StringAssert.Contains(disableHelp.StdOut, "--machine-id");
        StringAssert.Contains(disableHelp.StdOut, "--reason");
        StringAssert.Contains(disableHelp.StdOut, "disconnect its active Agent session");

        var enableHelp = await cli.TestRunAsync(["machine", "enable", "--help"]);
        Assert.AreEqual(0, enableHelp.ProgramReturn, enableHelp.StdErr);
        StringAssert.Contains(enableHelp.StdOut, "--machine-id");
        StringAssert.Contains(enableHelp.StdOut, "--reason");
        StringAssert.Contains(enableHelp.StdOut, "Re-enable a previously disabled machine");
    }
}
