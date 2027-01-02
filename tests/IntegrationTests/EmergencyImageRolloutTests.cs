using System.Text.Json;
using Aiursoft.DMS.Client;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.Services.Authentication;
using Aiursoft.DMS.Services.Dms;
using Aiursoft.DMS.Workflows;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.DMS.Tests.IntegrationTests;

[TestClass]
public class EmergencyImageRolloutTests : TestBase
{
    private const string SampleDigest = "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string SampleContainer = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private Task<T> DatabaseAsync<T>(Func<TemplateDbContext, Task<T>> action) =>
        Server!.Services.GetRequiredService<ControllerGate>().RunAsync(async () =>
        {
            using var scope = Server.Services.CreateScope();
            return await action(scope.ServiceProvider.GetRequiredService<TemplateDbContext>());
        });

    private async Task<(string User, string Approver, Guid NodeA, Guid NodeB, Guid NodeC, Guid NodeD)> ArrangeClusterAsync()
    {
        return await DatabaseAsync(async db =>
        {
            DmsTestPermissions.DeactivatePreviousMachines(db);
            var user = new User { UserName = "rollout-req-" + Guid.NewGuid().ToString("N"), Email = "req@example.test", DisplayName = "Requester" };
            var approver = new User { Id = Guid.NewGuid().ToString(), UserName = "rollout-approver-" + Guid.NewGuid().ToString("N"), DisplayName = "Approver" };
            var nodeA = new Machine { Name = "sync-hub-node", KeyHash = DmsKeyAuthenticationHandler.Hash(DmsKeyAuthenticationHandler.CreateKey(true)) };
            var nodeB = new Machine { Name = "edge-node-1", KeyHash = DmsKeyAuthenticationHandler.Hash(DmsKeyAuthenticationHandler.CreateKey(true)) };
            var nodeC = new Machine { Name = "edge-node-2", KeyHash = DmsKeyAuthenticationHandler.Hash(DmsKeyAuthenticationHandler.CreateKey(true)) };
            var nodeD = new Machine { Name = "app-node-1", KeyHash = DmsKeyAuthenticationHandler.Hash(DmsKeyAuthenticationHandler.CreateKey(true)) };
            db.Users.AddRange(user, approver);
            db.Machines.AddRange(nodeA, nodeB, nodeC, nodeD);
            DmsTestPermissions.Risk(db, user.Id, RiskLevel.High, request: true, automatic: false, approve: false);
            DmsTestPermissions.Risk(db, approver.Id, RiskLevel.High, request: false, automatic: false, approve: true);
            await db.SaveChangesAsync();
            return (user.Id, approver.Id, nodeA.Id, nodeB.Id, nodeC.Id, nodeD.Id);
        });
    }

    private async Task<WorkflowRun> WaitAsync(Guid id, Func<WorkflowRun, bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            var run = await DatabaseAsync(db => db.WorkflowRuns.AsNoTracking().SingleAsync(r => r.Id == id));
            if (predicate(run)) return run;
            await Task.Delay(50, timeout.Token);
        }
    }

    private async Task<List<WorkflowRun>> WaitForQueuedChildrenAsync(Guid parentId, int expectedCount)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var queued = await DatabaseAsync(db => db.WorkflowRuns.AsNoTracking()
                .Where(r => r.ParentId == parentId && r.State == RunState.Queued)
                .OrderBy(r => r.CreatedAt)
                .ToListAsync());
            if (queued.Count >= expectedCount) return queued;
            await Task.Delay(50, timeout.Token);
        }
    }

    private Task CompleteChildAsync(Guid childId, RunState state, object? result) => DatabaseAsync(async db =>
    {
        var child = await db.WorkflowRuns.SingleAsync(r => r.Id == childId);
        child.State = state;
        child.Result = result is string raw ? raw : JsonSerializer.Serialize(result);
        child.FinishedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return true;
    });

    [TestMethod]
    [DataRow("aiursoft/nupkg:latest", "aiursoft/nupkg:latest")]
    [DataRow("aiursoft/rms", "aiursoft/rms:latest")]
    [DataRow("example/app-service:v1.2.3", "example/app-service:v1.2.3")]
    public void InputValidationAcceptsGenericConcreteOciImages(string raw, string expectedNormalized)
    {
        var machineId = Guid.NewGuid();
        var input = new EmergencyImageRolloutInput(
            raw,
            SyncStages: [[new EmergencyImageSyncStep(machineId, "cn")]],
            RolloutMachineIds: [machineId]);
        input.Validate();
        Assert.AreEqual(expectedNormalized, input.NormalizedImage());
    }

    [TestMethod]
    [DataRow("aiursoft/*")]
    [DataRow("aiursoft/nupkg;id")]
    [DataRow("https://hub.example.test/aiursoft/nupkg:latest")]
    [DataRow("")]
    public void InputValidationRejectsInvalidOrWildcardImages(string image)
    {
        var input = new EmergencyImageRolloutInput(image, RolloutMachineIds: [Guid.NewGuid()]);
        Assert.Throws<ArgumentException>(() => input.Validate());
    }

    [TestMethod]
    public void InputValidationRejectsEmptyPlanInvalidPullerAndDuplicateStageSteps()
    {
        var m = Guid.NewGuid();
        Assert.Throws<ArgumentException>(() => new EmergencyImageRolloutInput("aiursoft/app:latest").Validate());
        Assert.Throws<ArgumentException>(() => new EmergencyImageRolloutInput("aiursoft/app:latest", SyncStages: [[]]).Validate());
        Assert.Throws<ArgumentException>(() => new EmergencyImageRolloutInput("aiursoft/app:latest", SyncStages: [[new EmergencyImageSyncStep(Guid.Empty, "cn")]]).Validate());
        Assert.Throws<ArgumentException>(() => new EmergencyImageRolloutInput("aiursoft/app:latest", SyncStages: [[new EmergencyImageSyncStep(m, "invalid")]]).Validate());
        Assert.Throws<ArgumentException>(() => new EmergencyImageRolloutInput("aiursoft/app:latest", SyncStages: [[new EmergencyImageSyncStep(m, "cn"), new EmergencyImageSyncStep(m, "cn")]]).Validate());
        Assert.Throws<ArgumentException>(() => new EmergencyImageRolloutInput("aiursoft/app:latest", RolloutMachineIds: [Guid.Empty]).Validate());
    }

    [TestMethod]
    public void SwarmRolloutUpdateUriPreservesCurrentSpecRegistryAuth()
    {
        var uri = SwarmRolloutImageWorkflow.BuildUpdateServiceUri("svc-private-app", 42);
        Assert.AreEqual("services/svc-private-app/update?version=42&registryAuthFrom=spec", uri);
    }

    [TestMethod]
    public void CliParserResolvesMultiStageHostnamesAndBuildsLeastPrivilegeMachineUnion()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var idC = Guid.NewGuid();
        var idD = Guid.NewGuid();
        var inventory = new List<MachineSummary>
        {
            new(idA, "sync-host", "1.68.1", DateTime.UtcNow, false),
            new(idB, "edge-1", "1.68.1", DateTime.UtcNow, false),
            new(idC, "edge-2", "1.68.1", DateTime.UtcNow, false),
            new(idD, "app-1", "1.68.1", DateTime.UtcNow, false)
        };

        var input = EmergencyImageRolloutCommand.BuildRolloutInput(
            "aiursoft/app:latest",
            ["SYNC-HOST:dockerhub,sync-host:cn", "edge-1:main,edge-2:main"],
            ["app-1", idB.ToString()],
            pinDigest: true,
            inventory);

        Assert.AreEqual(2, input.SyncStages!.Count);
        Assert.AreEqual(2, input.SyncStages[0].Count);
        Assert.AreEqual((idA, "dockerhub"), (input.SyncStages[0][0].MachineId, input.SyncStages[0][0].Puller));
        Assert.AreEqual((idA, "cn"), (input.SyncStages[0][1].MachineId, input.SyncStages[0][1].Puller));
        Assert.AreEqual((idB, "main"), (input.SyncStages[1][0].MachineId, input.SyncStages[1][0].Puller));
        Assert.AreEqual((idC, "main"), (input.SyncStages[1][1].MachineId, input.SyncStages[1][1].Puller));
        CollectionAssert.AreEqual(new[] { idD, idB }, input.RolloutMachineIds!);
        CollectionAssert.AreEqual(new[] { idA, idB, idC, idD }, input.GetReferencedMachineIds());

        // Unknown hostname fails fast
        Assert.Throws<ArgumentException>(() => EmergencyImageRolloutCommand.BuildRolloutInput(
            "aiursoft/app:latest", ["missing-host:cn"], null, true, inventory));

        // Malformed sync-stage entry fails fast
        Assert.Throws<ArgumentException>(() => EmergencyImageRolloutCommand.ParseSyncStages(["host-without-puller"]));
        Assert.Throws<ArgumentException>(() => EmergencyImageRolloutCommand.ParseSyncStages(["sync-host:bogus"]));
    }

    [TestMethod]
    public async Task UnapprovedMachineOutsideLockboxSnapshotIsBlockedBeforeAnyDispatch()
    {
        var setup = await ArrangeClusterAsync();
        LockboxRequest box;
        using (var scope = Server!.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<WorkflowService>();
            // Only NodeA is approved in the Lockbox machine snapshot, while RolloutMachineIds attempts to reach NodeD!
            box = await service.SubmitAsync(setup.User, ClusterWorkflows.EmergencyImageRollout.Request(
                new EmergencyImageRolloutInput(
                    "aiursoft/rms:latest",
                    SyncStages: [[new EmergencyImageSyncStep(setup.NodeA, "cn")]],
                    RolloutMachineIds: [setup.NodeD]),
                "Attempt unauthorized machine dispatch",
                machines: [setup.NodeA]));
            box = await service.DecideAsync(setup.Approver, box.Id, true, "Approved");
        }
        var rootId = box.WorkflowId!.Value;

        var parent = await WaitAsync(rootId, r => r.State.Terminal());
        Assert.AreEqual(RunState.Failed, parent.State);
        StringAssert.Contains(parent.Result, "unapproved machine");

        var childCount = await DatabaseAsync(db => db.WorkflowRuns.CountAsync(r => r.ParentId == rootId));
        Assert.AreEqual(0, childCount, "No child workflow may be dispatched when any machine is outside the Lockbox approved snapshot.");
    }

    [TestMethod]
    public async Task MultiStageSerialAndIntraStageParallelSyncThenParallelSwarmRolloutSucceeds()
    {
        var setup = await ArrangeClusterAsync();
        LockboxRequest box;
        using (var scope = Server!.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<WorkflowService>();
            box = await service.SubmitAsync(setup.User, ClusterWorkflows.EmergencyImageRollout.Request(
                new EmergencyImageRolloutInput(
                    "aiursoft/nupkg:latest",
                    SyncStages:
                    [
                        [new EmergencyImageSyncStep(setup.NodeA, "dockerhub"), new EmergencyImageSyncStep(setup.NodeA, "cn")],
                        [new EmergencyImageSyncStep(setup.NodeB, "main"), new EmergencyImageSyncStep(setup.NodeC, "main")]
                    ],
                    RolloutMachineIds: [setup.NodeA, setup.NodeB, setup.NodeC, setup.NodeD],
                    PinDigest: true),
                "Multi-stage generic rollout",
                machines: [setup.NodeA, setup.NodeB, setup.NodeC, setup.NodeD]));
            box = await service.DecideAsync(setup.Approver, box.Id, true, "Approved");
        }
        var rootId = box.WorkflowId!.Value;

        // Step 1: Pin digest on first inspectable step of Stage 0
        var pin = (await WaitForQueuedChildrenAsync(rootId, 1)).Single();
        Assert.AreEqual(MachineWorkflows.BoxPullerInspectDigest.Name, pin.Definition);
        Assert.AreEqual(setup.NodeA, pin.MachineId);
        Assert.AreEqual("dockerhub", MachineWorkflows.BoxPullerInspectDigest.ReadInput(pin.Input).Puller);
        await CompleteChildAsync(pin.Id, RunState.Succeeded,
            new BoxPullerInspectDigestResult("aiursoft/nupkg:latest", SampleDigest, SampleContainer, "dockerhub"));

        // Stage 0: 2 parallel pullers on NodeA
        var stage0 = await WaitForQueuedChildrenAsync(rootId, 2);
        CollectionAssert.AreEquivalent(new[] { "dockerhub", "cn" },
            stage0.Select(c => MachineWorkflows.PullerForceUpdate.ReadInput(c.Input).Puller).ToArray());
        foreach (var child in stage0)
        {
            var p = MachineWorkflows.PullerForceUpdate.ReadInput(child.Input).Puller;
            await CompleteChildAsync(child.Id, RunState.Succeeded,
                new PullerForceUpdateResult("aiursoft/nupkg:latest", SampleContainer, p, "SingleImage"));
        }

        // Stage 1: 2 parallel downstream pullers on NodeB and NodeC
        var stage1 = await WaitForQueuedChildrenAsync(rootId, 2);
        CollectionAssert.AreEquivalent(new[] { setup.NodeB, setup.NodeC },
            stage1.Select(c => c.MachineId!.Value).ToArray());
        foreach (var child in stage1)
        {
            await CompleteChildAsync(child.Id, RunState.Succeeded,
                new PullerForceUpdateResult("aiursoft/nupkg:latest", SampleContainer, "main", "SingleImage"));
        }

        // Rollout: 4 parallel SwarmRolloutImage runs with ExpectedDigest == SampleDigest
        var rollouts = await WaitForQueuedChildrenAsync(rootId, 4);
        CollectionAssert.AreEquivalent(new[] { setup.NodeA, setup.NodeB, setup.NodeC, setup.NodeD },
            rollouts.Select(c => c.MachineId!.Value).ToArray());
        foreach (var child in rollouts)
        {
            var swarmIn = MachineWorkflows.SwarmRolloutImage.ReadInput(child.Input);
            Assert.AreEqual(SampleDigest, swarmIn.ExpectedDigest);
            await CompleteChildAsync(child.Id, RunState.Succeeded,
                new SwarmRolloutImageResult("aiursoft/nupkg:latest",
                [
                    new SwarmRolloutServiceOutcome("app_svc", "svc-" + child.MachineId, SampleDigest, 1, 1, true, "Succeeded", "Converged.")
                ]));
        }

        var parent = await WaitAsync(rootId, r => r.State.Terminal());
        Assert.AreEqual(RunState.Succeeded, parent.State, parent.Result);
        var result = ClusterWorkflows.EmergencyImageRollout.ReadResult(parent.Result);
        Assert.AreEqual(SampleDigest, result.PinnedDigest);
        Assert.AreEqual(4, result.SyncOutcomes.Count);
        Assert.AreEqual(4, result.RolloutOutcomes.Count);
        Assert.IsTrue(result.SyncOutcomes.All(o => o.Status == "Succeeded"));
        Assert.IsTrue(result.RolloutOutcomes.All(o => o.Status == "Succeeded"));
    }

    [TestMethod]
    public async Task Stage0FailureShortCircuitsSubsequentStagesAndSwarmRollout()
    {
        var setup = await ArrangeClusterAsync();
        LockboxRequest box;
        using (var scope = Server!.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<WorkflowService>();
            box = await service.SubmitAsync(setup.User, ClusterWorkflows.EmergencyImageRollout.Request(
                new EmergencyImageRolloutInput(
                    "aiursoft/rms:latest",
                    SyncStages:
                    [
                        [new EmergencyImageSyncStep(setup.NodeA, "cn")],
                        [new EmergencyImageSyncStep(setup.NodeB, "main")]
                    ],
                    RolloutMachineIds: [setup.NodeD],
                    PinDigest: false),
                "Verify stage failure short-circuit",
                machines: [setup.NodeA, setup.NodeB, setup.NodeD]));
            box = await service.DecideAsync(setup.Approver, box.Id, true, "Approved");
        }
        var rootId = box.WorkflowId!.Value;

        var stage0 = (await WaitForQueuedChildrenAsync(rootId, 1)).Single();
        Assert.AreEqual(MachineWorkflows.PullerForceUpdate.Name, stage0.Definition);
        await CompleteChildAsync(stage0.Id, RunState.Failed, "Process exited with code 70.");

        var parent = await WaitAsync(rootId, r => r.State.Terminal());
        Assert.AreEqual(RunState.Warning, parent.State, parent.Result);
        var result = ClusterWorkflows.EmergencyImageRollout.ReadResult(parent.Result);
        Assert.IsNull(result.PinnedDigest);
        Assert.AreEqual("Failed", result.SyncOutcomes.Single(o => o.StageIndex == 0).Status);
        Assert.AreEqual("Skipped", result.SyncOutcomes.Single(o => o.StageIndex == 1).Status);
        Assert.AreEqual("Skipped", result.RolloutOutcomes.Single().Status);
    }

    [TestMethod]
    public async Task BusyExit75MarksNeedsVerificationAndSkipsRollout()
    {
        var setup = await ArrangeClusterAsync();
        LockboxRequest box;
        using (var scope = Server!.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<WorkflowService>();
            box = await service.SubmitAsync(setup.User, ClusterWorkflows.EmergencyImageRollout.Request(
                new EmergencyImageRolloutInput(
                    "aiursoft/rms:latest",
                    SyncStages: [[new EmergencyImageSyncStep(setup.NodeA, "cn")]],
                    RolloutMachineIds: [setup.NodeD],
                    PinDigest: false),
                "Verify exit 75 busy handling",
                machines: [setup.NodeA, setup.NodeD]));
            box = await service.DecideAsync(setup.Approver, box.Id, true, "Approved");
        }
        var rootId = box.WorkflowId!.Value;

        var stage0 = (await WaitForQueuedChildrenAsync(rootId, 1)).Single();
        await CompleteChildAsync(stage0.Id, RunState.Failed, "Process exited with code 75.");

        var parent = await WaitAsync(rootId, r => r.State is RunState.NeedsVerification || r.State.Terminal());
        Assert.AreEqual(RunState.NeedsVerification, parent.State, parent.Result);
        var result = ClusterWorkflows.EmergencyImageRollout.ReadResult(parent.Result);
        Assert.IsTrue(result.RequiresVerification);
        Assert.AreEqual("NeedsVerification", result.SyncOutcomes.Single().Status);
        Assert.IsTrue(result.SyncOutcomes.Single().Busy);
        Assert.AreEqual("Skipped", result.RolloutOutcomes.Single().Status);
    }

    [TestMethod]
    public async Task PureRolloutWithoutSyncStagesSkipsPinningAndRollsOutDirectly()
    {
        var setup = await ArrangeClusterAsync();
        LockboxRequest box;
        using (var scope = Server!.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<WorkflowService>();
            box = await service.SubmitAsync(setup.User, ClusterWorkflows.EmergencyImageRollout.Request(
                new EmergencyImageRolloutInput(
                    "aiursoft/rms:latest",
                    SyncStages: null,
                    RolloutMachineIds: [setup.NodeD],
                    PinDigest: true),
                "Pure Swarm rollout",
                machines: [setup.NodeD]));
            box = await service.DecideAsync(setup.Approver, box.Id, true, "Approved");
        }
        var rootId = box.WorkflowId!.Value;

        var rollout = (await WaitForQueuedChildrenAsync(rootId, 1)).Single();
        Assert.AreEqual(MachineWorkflows.SwarmRolloutImage.Name, rollout.Definition);
        Assert.AreEqual(setup.NodeD, rollout.MachineId);
        Assert.IsNull(MachineWorkflows.SwarmRolloutImage.ReadInput(rollout.Input).ExpectedDigest);
        await CompleteChildAsync(rollout.Id, RunState.Succeeded,
            new SwarmRolloutImageResult("aiursoft/rms:latest",
            [
                new SwarmRolloutServiceOutcome("rms_app", "svc-rms", SampleDigest, 1, 1, true, "Succeeded", "Converged.")
            ]));

        var parent = await WaitAsync(rootId, r => r.State.Terminal());
        Assert.AreEqual(RunState.Succeeded, parent.State, parent.Result);
        var result = ClusterWorkflows.EmergencyImageRollout.ReadResult(parent.Result);
        Assert.IsNull(result.PinnedDigest);
        Assert.AreEqual(0, result.SyncOutcomes.Count);
        Assert.AreEqual("Succeeded", result.RolloutOutcomes.Single().Status);
    }

    [TestMethod]
    public async Task InspectDigestScriptLogsInWithStdinCredentialsOnColdContainerWithoutLeakingSecret()
    {
        if (!OperatingSystem.IsLinux()) return;
        var tempDir = Path.Combine(Path.GetTempPath(), "dms-inspect-login-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var logFile = Path.Combine(tempDir, "calls.log");
            var stdinFile = Path.Combine(tempDir, "stdin.log");
            var fakeRegctl = Path.Combine(tempDir, "regctl");
            await File.WriteAllTextAsync(fakeRegctl, $$"""
                #!/bin/sh
                set -eu
                printf '%s\n' "$*" >> '{{logFile}}'
                if [ "$1" = "registry" ] && [ "$2" = "login" ]; then
                    cat > '{{stdinFile}}'
                    echo "Login Succeeded (should be silenced)"
                    exit 0
                fi
                if [ "$1" = "image" ] && [ "$2" = "digest" ]; then
                    echo '{{SampleDigest}}'
                    exit 0
                fi
                exit 2
                """);
            File.SetUnixFileMode(fakeRegctl, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var psi = new System.Diagnostics.ProcessStartInfo("/bin/sh")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(BoxPullerInspectDigestWorkflow.InspectScript);
            psi.ArgumentList.Add("dms-digest");
            psi.ArgumentList.Add("aiursoft/rms:latest");
            psi.Environment["REGCTL_BIN"] = fakeRegctl;
            psi.Environment["FROM_REGISTRY"] = "hub.aiursoft.com/";
            psi.Environment["DOCKER_USERNAME"] = "puller-bot";
            psi.Environment["DOCKER_PASSWORD"] = "top-secret-password";

            using var proc = System.Diagnostics.Process.Start(psi)!;
            var stdout = await proc.StandardOutput.ReadToEndAsync();
            var stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            Assert.AreEqual(0, proc.ExitCode, stderr);
            Assert.AreEqual(SampleDigest, stdout.Trim());
            Assert.AreEqual(string.Empty, stderr);

            var calls = await File.ReadAllLinesAsync(logFile);
            CollectionAssert.AreEqual(
                new[]
                {
                    "registry login hub.aiursoft.com -u puller-bot --pass-stdin",
                    "image digest hub.aiursoft.com/aiursoft/rms:latest"
                },
                calls);
            Assert.IsFalse(string.Join("\n", calls).Contains("top-secret-password", StringComparison.Ordinal));
            Assert.AreEqual("top-secret-password", (await File.ReadAllTextAsync(stdinFile)).Trim());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task InspectDigestScriptSkipsRegistryLoginWhenCredentialsAreUnset()
    {
        if (!OperatingSystem.IsLinux()) return;
        var tempDir = Path.Combine(Path.GetTempPath(), "dms-inspect-anon-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var logFile = Path.Combine(tempDir, "calls.log");
            var fakeRegctl = Path.Combine(tempDir, "regctl");
            await File.WriteAllTextAsync(fakeRegctl, $$"""
                #!/bin/sh
                set -eu
                printf '%s\n' "$*" >> '{{logFile}}'
                if [ "$1" = "image" ] && [ "$2" = "digest" ]; then
                    echo '{{SampleDigest}}'
                    exit 0
                fi
                exit 2
                """);
            File.SetUnixFileMode(fakeRegctl, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var psi = new System.Diagnostics.ProcessStartInfo("/bin/sh")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(BoxPullerInspectDigestWorkflow.InspectScript);
            psi.ArgumentList.Add("dms-digest");
            psi.ArgumentList.Add("aiursoft/rms:latest");
            psi.Environment["REGCTL_BIN"] = fakeRegctl;
            psi.Environment["FROM_REGISTRY"] = "hub.aiursoft.com";
            psi.Environment.Remove("DOCKER_USERNAME");
            psi.Environment.Remove("DOCKER_PASSWORD");

            using var proc = System.Diagnostics.Process.Start(psi)!;
            var stdout = await proc.StandardOutput.ReadToEndAsync();
            var stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            Assert.AreEqual(0, proc.ExitCode, stderr);
            Assert.AreEqual(SampleDigest, stdout.Trim());

            var calls = await File.ReadAllLinesAsync(logFile);
            CollectionAssert.AreEqual(
                new[] { "image digest hub.aiursoft.com/aiursoft/rms:latest" },
                calls);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task SwarmRolloutResolveTargetDigestResolvesViaDistributionApiAndFailsClosedOnAuthError()
    {
        // 1. Explicit ExpectedDigest bypasses distribution API and pins cleanly.
        var called = false;
        using var unusedClient = new HttpClient(new StubHttpHandler(_ =>
        {
            called = true;
            return new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError);
        }));
        unusedClient.BaseAddress = new Uri("http://localhost/");
        var explicitDigest = await SwarmRolloutImageWorkflow.ResolveTargetDigestAsync(
            unusedClient, "hub.aiursoft.cn/aiursoft/rms:latest", SampleDigest, CancellationToken.None);
        Assert.AreEqual(SampleDigest, explicitDigest);
        Assert.IsFalse(called);
        Assert.AreEqual(
            $"hub.aiursoft.cn/aiursoft/rms:latest@{SampleDigest}",
            SwarmRolloutImageWorkflow.BuildTargetSpecImage("hub.aiursoft.cn/aiursoft/rms:latest@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", explicitDigest));

        // 2. Null ExpectedDigest resolves fresh remote digest via Docker Engine distribution/{image}/json.
        string? requestedPath = null;
        using var okClient = new HttpClient(new StubHttpHandler(req =>
        {
            requestedPath = req.RequestUri?.PathAndQuery;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { Descriptor = new { digest = SampleDigest } }))
            };
        }));
        okClient.BaseAddress = new Uri("http://localhost/");
        var resolved = await SwarmRolloutImageWorkflow.ResolveTargetDigestAsync(
            okClient, "aiursoft/nupkg:latest", null, CancellationToken.None);
        Assert.AreEqual(SampleDigest, resolved);
        Assert.AreEqual("/distribution/aiursoft%2Fnupkg%3Alatest/json", requestedPath);

        // 3. Private registry 401 without ExpectedDigest fails closed rather than sending a bare :latest tag.
        using var unauthorizedClient = new HttpClient(new StubHttpHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized)));
        unauthorizedClient.BaseAddress = new Uri("http://localhost/");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SwarmRolloutImageWorkflow.ResolveTargetDigestAsync(
                unauthorizedClient, "hub.aiursoft.cn/aiursoft/rms:latest", null, CancellationToken.None));

        // 4. BuildTargetSpecImage strictly refuses empty/invalid digest.
        Assert.Throws<ArgumentException>(() =>
            SwarmRolloutImageWorkflow.BuildTargetSpecImage("hub.aiursoft.cn/aiursoft/rms:latest", string.Empty));
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
