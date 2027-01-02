using System.Text.Json;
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

    private async Task<(string User, string Approver, Guid ProartFrps, Guid Proart, Guid Ningbo, Guid Global, Guid Hl, string Key)> ArrangeClusterAsync()
    {
        return await DatabaseAsync(async db =>
        {
            DmsTestPermissions.DeactivatePreviousMachines(db);
            var user = new User { UserName = "rollout-req-" + Guid.NewGuid().ToString("N"), Email = "req@example.test", DisplayName = "Requester" };
            var approver = new User { Id = Guid.NewGuid().ToString(), UserName = "rollout-approver-" + Guid.NewGuid().ToString("N"), DisplayName = "Approver" };
            // Insert Proart-frps before Proart to prove strict exact matching never hits Proart-frps.
            var proartFrps = new Machine { Name = "Proart-frps", KeyHash = DmsKeyAuthenticationHandler.Hash(DmsKeyAuthenticationHandler.CreateKey(true)) };
            var proart = new Machine { Name = "Proart", KeyHash = DmsKeyAuthenticationHandler.Hash(DmsKeyAuthenticationHandler.CreateKey(true)) };
            var ningbo = new Machine { Name = "aiursoftcn-ningbo", KeyHash = DmsKeyAuthenticationHandler.Hash(DmsKeyAuthenticationHandler.CreateKey(true)) };
            var global = new Machine { Name = "Global", KeyHash = DmsKeyAuthenticationHandler.Hash(DmsKeyAuthenticationHandler.CreateKey(true)) };
            var hl = new Machine { Name = "hlart", KeyHash = DmsKeyAuthenticationHandler.Hash(DmsKeyAuthenticationHandler.CreateKey(true)) };
            var personal = DmsKeyAuthenticationHandler.CreateKey(false);
            db.Users.AddRange(user, approver);
            db.Machines.AddRange(proartFrps, proart, ningbo, global, hl);
            db.PersonalApiKeys.Add(new PersonalApiKey
            {
                UserId = user.Id,
                Name = "Emergency rollout",
                KeyHash = DmsKeyAuthenticationHandler.Hash(personal),
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            });
            DmsTestPermissions.Risk(db, user.Id, RiskLevel.High, request: true, automatic: false, approve: false);
            DmsTestPermissions.Risk(db, approver.Id, RiskLevel.High, request: false, automatic: false, approve: true);
            await db.SaveChangesAsync();
            return (user.Id, approver.Id, proartFrps.Id, proart.Id, ningbo.Id, global.Id, hl.Id, personal);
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
    [DataRow("aiursoft/dms", "aiursoft/dms:latest")]
    [DataRow("aiursoft/kanban:latest", "aiursoft/kanban:latest")]
    public void InputValidationAcceptsWhitelistedPublicImages(string raw, string expectedNormalized)
    {
        var input = new EmergencyImageRolloutInput(raw);
        input.Validate();
        Assert.AreEqual(expectedNormalized, input.NormalizedImage());
        CollectionAssert.AreEqual(EmergencyImageRolloutTargets.All, input.ResolveTargets());
    }

    [TestMethod]
    [DataRow("aiursoft/internalimages/anduinos-internal:latest")]
    [DataRow("aiursoft/internalimages/minecraft:latest")]
    [DataRow("aiursoft/fmc:latest")]
    [DataRow("aiursoft/musicexam:latest")]
    [DataRow("aiursoft/*")]
    [DataRow("aiursoft/nupkg;id")]
    [DataRow("https://hub.aiursoft.com/aiursoft/nupkg:latest")]
    [DataRow("")]
    public void InputValidationRejectsInternalNonWhitelistedAndWildcardImages(string image)
    {
        var input = new EmergencyImageRolloutInput(image);
        Assert.Throws<ArgumentException>(() => input.Validate());
    }

    [TestMethod]
    public void InputValidationAllowsCnOnlySubsetForInternalImageButBlocksDockerHubOrDownstream()
    {
        new EmergencyImageRolloutInput("aiursoft/fmc:latest", [EmergencyImageRolloutTargets.Cn]).Validate();
        Assert.Throws<ArgumentException>(() =>
            new EmergencyImageRolloutInput("aiursoft/fmc:latest", [EmergencyImageRolloutTargets.DockerHub]).Validate());
        Assert.Throws<ArgumentException>(() =>
            new EmergencyImageRolloutInput("aiursoft/fmc:latest", [EmergencyImageRolloutTargets.Global]).Validate());
        Assert.Throws<ArgumentException>(() =>
            new EmergencyImageRolloutInput("aiursoft/fmc:latest", [EmergencyImageRolloutTargets.Hl]).Validate());
        Assert.Throws<ArgumentException>(() =>
            new EmergencyImageRolloutInput("aiursoft/nupkg:latest", ["invalid-target"]).Validate());
    }

    [TestMethod]
    [DataRow("hub.aiursoft.com/aiursoft/nupkg:latest@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "aiursoft/nupkg:latest", true)]
    [DataRow("pubhub.aiursoft.com/aiursoft/nupkg:latest", "aiursoft/nupkg:latest", true)]
    [DataRow("hub.hlwuxi.com/aiursoft/nupkg:latest", "aiursoft/nupkg:latest", true)]
    [DataRow("aiursoft/nupkg", "aiursoft/nupkg:latest", true)]
    [DataRow("hub.aiursoft.com/aiursoft/dms:latest", "aiursoft/nupkg:latest", false)]
    public void SwarmRolloutImageMatchesAcrossRegistriesAndDigests(string serviceImage, string targetImage, bool expected)
    {
        Assert.AreEqual(expected, SwarmRolloutImageWorkflow.ServiceImageMatches(serviceImage, targetImage));
    }

    [TestMethod]
    public void BuildTargetSpecImageStripsOldDigestAndPinsNewDigest()
    {
        const string oldImg = "pubhub.aiursoft.com/aiursoft/dms:latest@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        Assert.AreEqual(
            $"pubhub.aiursoft.com/aiursoft/dms:latest@{SampleDigest}",
            SwarmRolloutImageWorkflow.BuildTargetSpecImage(oldImg, SampleDigest));
        Assert.AreEqual(
            "pubhub.aiursoft.com/aiursoft/dms:latest",
            SwarmRolloutImageWorkflow.BuildTargetSpecImage(oldImg, null));
        Assert.AreEqual(
            $"hub.hlwuxi.com/aiursoft/nupkg:latest@{SampleDigest}",
            SwarmRolloutImageWorkflow.BuildTargetSpecImage("hub.hlwuxi.com/aiursoft/nupkg:latest", SampleDigest));
    }

    [TestMethod]
    public async Task FullFourStepRolloutExecutesDeterministicallyAndVerifiesSwarmConvergence()
    {
        var setup = await ArrangeClusterAsync();
        var cli = await Client.DmsCommandApp.Create().TestRunAsync([
            "cluster", "emergency-image-rollout",
            "--image", "aiursoft/nupkg:latest",
            "--all-machines",
            "--reason", "Emergency security patch rollout",
            "--dms-server-endpoint", Http.BaseAddress!.ToString(),
            "--api-key", setup.Key,
            "--output-format", "json"
        ]);
        Assert.AreEqual(0, cli.ProgramReturn, cli.StdErr);

        var box = await DatabaseAsync(db => db.Lockboxes.AsNoTracking().SingleAsync(l => l.RequesterId == setup.User));
        Assert.AreEqual(RiskLevel.High, box.Risk);
        Assert.AreEqual(DecisionState.Pending, box.Decision);
        Assert.AreEqual(WorkflowNames.EmergencyImageRollout, box.Definition);

        using (var scope = Server!.Services.CreateScope())
            box = await scope.ServiceProvider.GetRequiredService<WorkflowService>().DecideAsync(setup.Approver, box.Id, true, "Approved High-risk emergency rollout");
        var rootId = box.WorkflowId!.Value;

        // Step 1: Proart digest inspection
        var step1 = (await WaitForQueuedChildrenAsync(rootId, 1)).Single();
        Assert.AreEqual(setup.Proart, step1.MachineId);
        Assert.AreEqual(WorkflowNames.BoxPullerInspectDigest, step1.Definition);
        await CompleteChildAsync(step1.Id, RunState.Succeeded,
            new BoxPullerInspectDigestResult("aiursoft/nupkg:latest", SampleDigest, SampleContainer, "dockerhub"));

        // Step 2: Proart parallel dockerhub + cn pullers
        var step2 = await WaitForQueuedChildrenAsync(rootId, 2);
        Assert.IsTrue(step2.All(c => c.MachineId == setup.Proart && c.Definition == WorkflowNames.PullerForceUpdate));
        var pullerTypes = step2.Select(c => MachineWorkflows.PullerForceUpdate.ReadInput(c.Input).Puller).ToArray();
        CollectionAssert.AreEquivalent(new[] { "dockerhub", "cn" }, pullerTypes);
        foreach (var child in step2)
        {
            var p = MachineWorkflows.PullerForceUpdate.ReadInput(child.Input).Puller;
            await CompleteChildAsync(child.Id, RunState.Succeeded,
                new PullerForceUpdateResult("aiursoft/nupkg:latest", SampleContainer, p, "SingleImage"));
        }

        // Step 3: Downstream parallel Global & Hl pullers (both use local 'main' puller from public Docker Hub)
        var step3 = await WaitForQueuedChildrenAsync(rootId, 2);
        CollectionAssert.AreEquivalent(new[] { setup.Global, setup.Hl }, step3.Select(c => c.MachineId!.Value).ToArray());
        foreach (var child in step3)
        {
            var pullerInput = MachineWorkflows.PullerForceUpdate.ReadInput(child.Input);
            Assert.AreEqual("main", pullerInput.Puller);
            Assert.AreEqual("aiursoft/nupkg:latest", pullerInput.Image);
            await CompleteChildAsync(child.Id, RunState.Succeeded,
                new PullerForceUpdateResult("aiursoft/nupkg:latest", SampleContainer, "main", "SingleImage"));
        }

        // Step 4: Swarm rollout on Proart, aiursoftcn-ningbo, Global, Hl (Proart-frps never touched)
        var step4 = await WaitForQueuedChildrenAsync(rootId, 4);
        CollectionAssert.AreEquivalent(new[] { setup.Proart, setup.Ningbo, setup.Global, setup.Hl }, step4.Select(c => c.MachineId!.Value).ToArray());
        Assert.IsFalse(step4.Any(c => c.MachineId == setup.ProartFrps));
        Assert.IsTrue(step4.All(c => c.Definition == WorkflowNames.SwarmRolloutImage));
        foreach (var child in step4)
        {
            var swarmInput = MachineWorkflows.SwarmRolloutImage.ReadInput(child.Input);
            Assert.AreEqual(SampleDigest, swarmInput.ExpectedDigest);
            await CompleteChildAsync(child.Id, RunState.Succeeded, new SwarmRolloutImageResult(
                "aiursoft/nupkg:latest",
                [new SwarmRolloutServiceOutcome("nupkg_app", "svc-1", SampleDigest, 1, 1, true, "Succeeded", "Converged")]));
        }

        var parent = await WaitAsync(rootId, r => r.State.Terminal());
        Assert.AreEqual(RunState.Succeeded, parent.State, parent.Result);
        var result = ClusterWorkflows.EmergencyImageRollout.ReadResult(parent.Result);
        Assert.AreEqual("aiursoft/nupkg:latest", result.Image);
        Assert.AreEqual(SampleDigest, result.PinnedDigest);
        Assert.IsFalse(result.RequiresVerification);
        Assert.HasCount(4, result.Outcomes);
        Assert.IsTrue(result.Outcomes.All(o => o.PullerStatus == "Succeeded"));
        Assert.AreEqual("Succeeded", result.Outcomes.Single(o => o.Target == "cn").SwarmStatus);
        Assert.AreEqual("Succeeded", result.Outcomes.Single(o => o.Target == "global").SwarmStatus);
        Assert.AreEqual("Succeeded", result.Outcomes.Single(o => o.Target == "hl").SwarmStatus);
    }

    [TestMethod]
    public async Task CnOnlyRolloutRunsPullerOnProartAndSwarmRolloutOnAiursoftCnNingbo()
    {
        var setup = await ArrangeClusterAsync();
        LockboxRequest box;
        using (var scope = Server!.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<WorkflowService>();
            box = await service.SubmitAsync(setup.User, ClusterWorkflows.EmergencyImageRollout.Request(
                new EmergencyImageRolloutInput("aiursoft/fmc:latest", [EmergencyImageRolloutTargets.Cn], TriggerSwarmUpdate: true),
                "Emergency CN-only private image rollout",
                allMachines: true));
            box = await service.DecideAsync(setup.Approver, box.Id, true, "Approved CN-only rollout");
        }
        var rootId = box.WorkflowId!.Value;

        var step1 = (await WaitForQueuedChildrenAsync(rootId, 1)).Single();
        Assert.AreEqual(setup.Proart, step1.MachineId);
        Assert.AreEqual("cn", MachineWorkflows.BoxPullerInspectDigest.ReadInput(step1.Input).Puller);
        await CompleteChildAsync(step1.Id, RunState.Succeeded,
            new BoxPullerInspectDigestResult("aiursoft/fmc:latest", SampleDigest, SampleContainer, "cn"));

        var step2 = (await WaitForQueuedChildrenAsync(rootId, 1)).Single();
        Assert.AreEqual(setup.Proart, step2.MachineId);
        Assert.AreEqual("cn", MachineWorkflows.PullerForceUpdate.ReadInput(step2.Input).Puller);
        await CompleteChildAsync(step2.Id, RunState.Succeeded,
            new PullerForceUpdateResult("aiursoft/fmc:latest", SampleContainer, "cn", "SingleImage"));

        var step4 = (await WaitForQueuedChildrenAsync(rootId, 1)).Single();
        Assert.AreEqual(setup.Ningbo, step4.MachineId);
        Assert.AreEqual(WorkflowNames.SwarmRolloutImage, step4.Definition);
        Assert.AreEqual(SampleDigest, MachineWorkflows.SwarmRolloutImage.ReadInput(step4.Input).ExpectedDigest);
        await CompleteChildAsync(step4.Id, RunState.Succeeded, new SwarmRolloutImageResult(
            "aiursoft/fmc:latest",
            [new SwarmRolloutServiceOutcome("fmc_app", "svc-cn", SampleDigest, 1, 1, true, "Succeeded", "Converged")]));

        var parent = await WaitAsync(rootId, r => r.State.Terminal());
        Assert.AreEqual(RunState.Succeeded, parent.State, parent.Result);
        var result = ClusterWorkflows.EmergencyImageRollout.ReadResult(parent.Result);
        Assert.HasCount(1, result.Outcomes);
        Assert.AreEqual("Succeeded", result.Outcomes[0].PullerStatus);
        Assert.AreEqual("Succeeded", result.Outcomes[0].SwarmStatus);
    }

    [TestMethod]
    public async Task BusyExit75OnOneNodeReportsPerNodeNeedsVerificationForIdempotentRerun()
    {
        var setup = await ArrangeClusterAsync();
        LockboxRequest box;
        using (var scope = Server!.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<WorkflowService>();
            box = await service.SubmitAsync(setup.User, ClusterWorkflows.EmergencyImageRollout.Request(
                new EmergencyImageRolloutInput("aiursoft/nupkg:latest", TriggerSwarmUpdate: false),
                "Test exit 75 busy handling",
                allMachines: true));
            box = await service.DecideAsync(setup.Approver, box.Id, true, "Approved");
        }
        var rootId = box.WorkflowId!.Value;

        var step1 = (await WaitForQueuedChildrenAsync(rootId, 1)).Single();
        await CompleteChildAsync(step1.Id, RunState.Succeeded,
            new BoxPullerInspectDigestResult("aiursoft/nupkg:latest", SampleDigest, SampleContainer, "dockerhub"));

        var step2 = await WaitForQueuedChildrenAsync(rootId, 2);
        foreach (var child in step2)
        {
            var p = MachineWorkflows.PullerForceUpdate.ReadInput(child.Input).Puller;
            await CompleteChildAsync(child.Id, RunState.Succeeded,
                new PullerForceUpdateResult("aiursoft/nupkg:latest", SampleContainer, p, "SingleImage"));
        }

        // Global succeeds, Hl returns exit 75 (busy)
        var step3 = await WaitForQueuedChildrenAsync(rootId, 2);
        foreach (var child in step3)
        {
            if (child.MachineId == setup.Hl)
                await CompleteChildAsync(child.Id, RunState.Failed, "Process exited with code 75.");
            else
                await CompleteChildAsync(child.Id, RunState.Succeeded,
                    new PullerForceUpdateResult("aiursoft/nupkg:latest", SampleContainer, "main", "SingleImage"));
        }

        var parent = await WaitAsync(rootId, r => r.State is RunState.NeedsVerification || r.State.Terminal());
        Assert.AreEqual(RunState.NeedsVerification, parent.State, parent.Result);
        var result = ClusterWorkflows.EmergencyImageRollout.ReadResult(parent.Result);
        Assert.IsTrue(result.RequiresVerification);
        Assert.IsFalse(result.TriggerSwarmUpdate);
        var hlOutcome = result.Outcomes.Single(o => o.Target == "hl");
        Assert.AreEqual("NeedsVerification", hlOutcome.PullerStatus);
        Assert.IsTrue(hlOutcome.Busy);
        var globalOutcome = result.Outcomes.Single(o => o.Target == "global");
        Assert.AreEqual("Succeeded", globalOutcome.PullerStatus);
        Assert.IsFalse(globalOutcome.Busy);
    }

    [TestMethod]
    public async Task ProartDockerHubFailureSkipsDownstreamGlobalAndHlWhilePreservingCn()
    {
        var setup = await ArrangeClusterAsync();
        LockboxRequest box;
        using (var scope = Server!.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<WorkflowService>();
            box = await service.SubmitAsync(setup.User, ClusterWorkflows.EmergencyImageRollout.Request(
                new EmergencyImageRolloutInput("aiursoft/nupkg:latest", TriggerSwarmUpdate: false),
                "Test upstream failure short-circuit",
                allMachines: true));
            box = await service.DecideAsync(setup.Approver, box.Id, true, "Approved");
        }
        var rootId = box.WorkflowId!.Value;

        var step1 = (await WaitForQueuedChildrenAsync(rootId, 1)).Single();
        await CompleteChildAsync(step1.Id, RunState.Succeeded,
            new BoxPullerInspectDigestResult("aiursoft/nupkg:latest", SampleDigest, SampleContainer, "dockerhub"));

        var step2 = await WaitForQueuedChildrenAsync(rootId, 2);
        foreach (var child in step2)
        {
            var p = MachineWorkflows.PullerForceUpdate.ReadInput(child.Input).Puller;
            if (p == "dockerhub")
                await CompleteChildAsync(child.Id, RunState.Failed, "Process exited with code 70.");
            else
                await CompleteChildAsync(child.Id, RunState.Succeeded,
                    new PullerForceUpdateResult("aiursoft/nupkg:latest", SampleContainer, p, "SingleImage"));
        }

        var parent = await WaitAsync(rootId, r => r.State.Terminal());
        Assert.AreEqual(RunState.Warning, parent.State, parent.Result);
        var result = ClusterWorkflows.EmergencyImageRollout.ReadResult(parent.Result);
        Assert.AreEqual("Failed", result.Outcomes.Single(o => o.Target == "dockerhub").PullerStatus);
        Assert.AreEqual("Succeeded", result.Outcomes.Single(o => o.Target == "cn").PullerStatus);
        Assert.AreEqual("Skipped", result.Outcomes.Single(o => o.Target == "global").PullerStatus);
        Assert.AreEqual("Skipped", result.Outcomes.Single(o => o.Target == "hl").PullerStatus);
    }
}
