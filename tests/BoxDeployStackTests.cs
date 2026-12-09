using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Aiursoft.DMS.Client;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows;
using Aiursoft.DMS.Workflows.Operations;

namespace Aiursoft.DMS.Tests;

[TestClass]
public class BoxDeployStackTests
{
    private sealed class TempBox : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("dms-box-stack-").FullName;
        public string Source { get; }
        public string Repository { get; }

        public TempBox()
        {
            Source = Path.Combine(Root, "origin.git");
            var work = Path.Combine(Root, "seed");
            Repository = Path.Combine(Root, "boxforproart");
            Directory.CreateDirectory(Source);
            Directory.CreateDirectory(work);

            RunGit(Source, "init", "--bare", "--initial-branch=master");
            RunGit(work, "init", "--initial-branch=master");
            RunGit(work, "config", "user.name", "Test");
            RunGit(work, "config", "user.email", "test@example.test");
            RunGit(work, "config", "commit.gpgsign", "false");

            File.WriteAllText(Path.Combine(work, "deploy.sh"), "#!/bin/bash\nexit 0\n");
            File.WriteAllText(Path.Combine(work, ".env"), "REGISTRY_HOST=hub.example.test\nLOG_LEVEL=info\n");
            Directory.CreateDirectory(Path.Combine(work, "stage4", "stacks", "prbot"));
            File.WriteAllText(Path.Combine(work, "stage4", "stacks", "prbot", "docker-compose.yml"),
                "services:\n  app:\n    image: {{REGISTRY_HOST}}/aiursoft/prbot:latest\n    environment:\n      - LOG_LEVEL={{LOG_LEVEL}}\n      - API_SECRET={{PRBOT_SECRET}}\n      - HOST={{.Node.Hostname}}\n");

            RunGit(work, "add", ".");
            RunGit(work, "commit", "-m", "initial");
            RunGit(work, "remote", "add", "origin", Source);
            RunGit(work, "push", "origin", "master");

            RunGit(Root, "clone", Source, Repository);
            RunGit(Repository, "remote", "set-url", "origin", "https://gitlab.aiursoft.com/aiursoft/boxforproart.git");
            RunGit(Repository, "config", $"url.{Source}.insteadOf", "https://gitlab.aiursoft.com/aiursoft/boxforproart.git");
            File.WriteAllText(Path.Combine(Repository, ".env.prod"), "LOG_LEVEL=debug\nPRBOT_SECRET=UltraSecretToken9876\n");
        }

        public void AdvanceStackCompose(string newCompose)
        {
            var work = Path.Combine(Root, "seed");
            File.WriteAllText(Path.Combine(work, "stage4", "stacks", "prbot", "docker-compose.yml"), newCompose);
            RunGit(work, "add", ".");
            RunGit(work, "commit", "-m", "update stack");
            RunGit(work, "push", "origin", "master");
        }

        private static void RunGit(string cwd, params string[] args)
        {
            var psi = new ProcessStartInfo("/usr/bin/git")
            {
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {stderr}");
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class StubDockerHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private static HttpResponseMessage JsonResponse(object payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

    private static object MakeService(string id, string name, long version, string image, int replicas, object? updateStatus = null) => new
    {
        ID = id,
        Version = new { Index = version },
        Spec = new
        {
            Name = name,
            Mode = new { Replicated = new { Replicas = replicas } },
            TaskTemplate = new { ContainerSpec = new { Image = image } }
        },
        UpdateStatus = updateStatus
    };

    private static object MakeTask(string id, string desiredState, string state, string image, string? err = null) => new
    {
        ID = id,
        DesiredState = desiredState,
        Status = new { State = state, Err = err },
        Spec = new { ContainerSpec = new { Image = image } }
    };

    [TestMethod]
    public void ContractEnforcesMediumRiskAndValidParameters()
    {
        Assert.AreEqual(RiskLevel.Medium, MachineWorkflows.BoxDeployStack.Risk);
        Assert.AreEqual("2", MachineWorkflows.BoxDeployStack.Version);
        Assert.IsTrue(MachineWorkflows.BoxDeployStack.PublicEntry);
        Assert.IsTrue(new MachineWorkflowRegistry().Contains(MachineWorkflows.BoxDeployStack.Name));
        foreach (var bad in new[] { "", "..", "../etc", "a/b", "a b", "a;id", "-flag" })
            Assert.Throws<ArgumentException>(() => MachineWorkflows.BoxDeployStack.Serialize(new BoxDeployStackInput(bad)));

        foreach (var badResolve in new[] { "", "auto", "true", "CHANGED" })
            Assert.Throws<ArgumentException>(() => MachineWorkflows.BoxDeployStack.Serialize(new BoxDeployStackInput("prbot", ResolveImage: badResolve)));

        foreach (var badTimeout in new[] { 0, 4, 601 })
            Assert.Throws<ArgumentException>(() => MachineWorkflows.BoxDeployStack.Serialize(new BoxDeployStackInput("prbot", RolloutTimeoutSeconds: badTimeout)));

        var defaultInput = MachineWorkflows.BoxDeployStack.ReadInput("{\"Stack\":\"prbot\"}");
        Assert.AreEqual("changed", defaultInput.ResolveImage);
        Assert.IsTrue(defaultInput.WaitRollout);
        Assert.AreEqual(60, defaultInput.RolloutTimeoutSeconds);
    }

    [TestMethod]
    public void RenderComposeSubstitutesVariablesPreservesGoTemplatesAndFailsOnMissingKeys()
    {
        var template = "image: {{REGISTRY}}/app\ntoken: {{SECRET}}\nnode: {{.Node.Hostname}}";
        var rendered = BoxDeployStackWorkflow.RenderCompose(template, new Dictionary<string, string>
        {
            ["REGISTRY"] = "hub.test",
            ["SECRET"] = "s3cr3t/with&special"
        }, "demo");
        Assert.AreEqual("image: hub.test/app\ntoken: s3cr3t/with&special\nnode: {{.Node.Hostname}}", rendered);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            BoxDeployStackWorkflow.RenderCompose(template, new Dictionary<string, string> { ["REGISTRY"] = "hub.test" }, "demo"));
        StringAssert.Contains(ex.Message, "SECRET");
        Assert.DoesNotContain("hub.test", ex.Message);
    }

    [TestMethod]
    public async Task DeployStackPullsRendersUsesResolveImageChangedVerifiesRolloutAndScrubsSecrets()
    {
        using var box = new TempBox();
        box.AdvanceStackCompose(
            "services:\n  app:\n    image: {{REGISTRY_HOST}}/aiursoft/prbot:v2\n    environment:\n      - LOG_LEVEL={{LOG_LEVEL}}\n      - API_SECRET={{PRBOT_SECRET}}\n      - NODE={{.Node.Hostname}}\n");

        NativeCommand? capturedDocker = null;
        var serviceCalls = 0;
        var deployed = false;
        var host = new OperationHost(
            native: (cmd, _) =>
            {
                capturedDocker = cmd;
                deployed = true;
                return Task.FromResult(new NativeResult(0, "Updating service prbot_app (debug UltraSecretToken9876)\n", ""));
            },
            dockerHttp: () => new HttpClient(new StubDockerHandler(req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path.EndsWith("/services", StringComparison.Ordinal))
                {
                    if (!deployed)
                    {
                        return JsonResponse(new[]
                        {
                            MakeService("svc-1", "prbot_app", 10, "hub.example.test/aiursoft/prbot:latest@sha256:old", 1,
                                new { State = "completed", StartedAt = "2026-12-01T00:00:00Z", CompletedAt = "2026-12-01T00:00:10Z" })
                        });
                    }
                    serviceCalls++;
                    var updateState = serviceCalls == 1
                        ? new { State = "updating", StartedAt = "2026-12-09T14:00:00Z", CompletedAt = (string?)null }
                        : new { State = "completed", StartedAt = "2026-12-09T14:00:00Z", CompletedAt = (string?)"2026-12-09T14:00:05Z" };
                    return JsonResponse(new[]
                    {
                        MakeService("svc-1", "prbot_app", 11, "hub.example.test/aiursoft/prbot:v2@sha256:new", 1, updateState)
                    });
                }
                if (path.EndsWith("/tasks", StringComparison.Ordinal))
                {
                    if (!deployed)
                    {
                        // Pre-existing historical rejected task must NOT fail this new deployment.
                        return JsonResponse(new[]
                        {
                            MakeTask("old-rejected-1", "shutdown", "rejected", "hub.example.test/aiursoft/prbot:bad", "historical error"),
                            MakeTask("task-old", "running", "running", "hub.example.test/aiursoft/prbot:latest@sha256:old")
                        });
                    }
                    return JsonResponse(new[]
                    {
                        MakeTask("old-rejected-1", "shutdown", "rejected", "hub.example.test/aiursoft/prbot:bad", "historical error"),
                        MakeTask("task-old", "shutdown", "shutdown", "hub.example.test/aiursoft/prbot:latest@sha256:old"),
                        MakeTask("task-new", "running", "running", "hub.example.test/aiursoft/prbot:v2@sha256:new")
                    });
                }
                throw new InvalidOperationException("Unexpected docker request: " + req.RequestUri);
            })) { BaseAddress = new Uri("http://docker/") });

        var agent = new AgentEnvironment(Guid.NewGuid(), "1.0.0", 0, 0, Operations: host);
        var events = new ConcurrentQueue<WorkflowEvent>();
        var context = new MachineWorkflowContext(Guid.NewGuid(), null, e => { events.Enqueue(e); return Task.CompletedTask; }, agent, new MachineWorkflowRegistry());
        var workflow = new BoxDeployStackWorkflow(
            new BoxDeployStackInput("prbot", Pull: true),
            agent,
            root: box.Root,
            gitConfigurationPath: Path.Combine(box.Root, "no-git-cfg"),
            pollIntervalMs: 1,
            settleWindowMs: 0);

        var raw = await context.RunAsync(workflow, CancellationToken.None);
        var result = MachineWorkflows.BoxDeployStack.ReadResult(raw);

        Assert.AreEqual(box.Repository, result.Repository);
        Assert.AreEqual("prbot", result.Stack);
        Assert.AreEqual("stage4/stacks/prbot/docker-compose.yml", result.ComposeFile);
        Assert.AreEqual(0, result.ExitCode);
        Assert.IsFalse(result.HealthVerified);
        Assert.AreEqual("changed", result.ResolveImage);
        Assert.IsTrue(result.RolloutVerified);
        Assert.IsNotNull(result.Services);
        Assert.AreEqual(1, result.Services.Length);
        Assert.AreEqual("prbot_app", result.Services[0].Service);
        Assert.AreEqual("completed", result.Services[0].UpdateState);
        Assert.IsTrue(result.Services[0].Converged);
        Assert.AreNotEqual(result.PreviousCommit, result.Commit);
        Assert.IsNotNull(capturedDocker);
        Assert.AreEqual("docker", capturedDocker.Executable);
        var args = capturedDocker.Arguments.ToArray();
        CollectionAssert.Contains(args, "--resolve-image");
        var resolveIndex = Array.IndexOf(args, "--resolve-image");
        Assert.AreEqual("changed", args[resolveIndex + 1]);
        CollectionAssert.Contains(args, "--prune");
        CollectionAssert.Contains(args, "--with-registry-auth");
        CollectionAssert.Contains(args, "prbot");
        Assert.AreEqual(Path.Combine(box.Repository, "stage4", "stacks", "prbot"), capturedDocker.WorkingDirectory);
        StringAssert.Contains(capturedDocker.StandardInput!, "hub.example.test/aiursoft/prbot:v2");
        StringAssert.Contains(capturedDocker.StandardInput!, "LOG_LEVEL=debug");
        StringAssert.Contains(capturedDocker.StandardInput!, "API_SECRET=UltraSecretToken9876");
        StringAssert.Contains(capturedDocker.StandardInput!, "{{.Node.Hostname}}");

        var trace = string.Join('\n', events.Where(e => e.IsTrace).Select(e => e.Message));
        Assert.DoesNotContain("UltraSecretToken9876", trace);
        StringAssert.Contains(trace, "[redacted]");
    }

    [TestMethod]
    public async Task DeployStackFailsVerificationWhenNewTaskIsRejectedOrRolloutPauses()
    {
        using var box = new TempBox();
        var deployed = false;
        var host = new OperationHost(
            native: (_, _) =>
            {
                deployed = true;
                return Task.FromResult(new NativeResult(0, "Updating service prbot_app\n", ""));
            },
            dockerHttp: () => new HttpClient(new StubDockerHandler(req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path.EndsWith("/services", StringComparison.Ordinal))
                {
                    return JsonResponse(new[]
                    {
                        MakeService("svc-1", "prbot_app", deployed ? 11 : 10, "hub.example.test/aiursoft/prbot:latest@sha256:bad", 1,
                            deployed
                                ? new { State = "updating", StartedAt = "2026-12-09T14:00:00Z", CompletedAt = (string?)null }
                                : new { State = "completed", StartedAt = "2026-12-01T00:00:00Z", CompletedAt = (string?)"2026-12-01T00:00:10Z" })
                    });
                }
                if (path.EndsWith("/tasks", StringComparison.Ordinal))
                {
                    if (!deployed)
                        return JsonResponse(new[] { MakeTask("task-old", "running", "running", "hub.example.test/aiursoft/prbot:latest@sha256:old") });
                    return JsonResponse(new[]
                    {
                        MakeTask("task-old", "running", "running", "hub.example.test/aiursoft/prbot:latest@sha256:old"),
                        MakeTask("task-bad", "shutdown", "rejected", "hub.example.test/aiursoft/prbot:latest@sha256:bad", "No such image: hub.example.test/aiursoft/prbot:latest@sha256:bad")
                    });
                }
                throw new InvalidOperationException("Unexpected docker request: " + req.RequestUri);
            })) { BaseAddress = new Uri("http://docker/") });

        var agent = new AgentEnvironment(Guid.NewGuid(), "1.0.0", 0, 0, Operations: host);
        var events = new ConcurrentQueue<WorkflowEvent>();
        var context = new MachineWorkflowContext(Guid.NewGuid(), null, e => { events.Enqueue(e); return Task.CompletedTask; }, agent, new MachineWorkflowRegistry());
        var wf = new BoxDeployStackWorkflow(
            new BoxDeployStackInput("prbot", Pull: false),
            agent,
            root: box.Root,
            gitConfigurationPath: Path.Combine(box.Root, "no-git-cfg"),
            pollIntervalMs: 1,
            settleWindowMs: 0);

        await Assert.ThrowsAsync<WorkflowNeedsVerificationException>(() => context.RunAsync(wf, CancellationToken.None));
        var trace = string.Join('\n', events.Where(e => e.IsTrace).Select(e => e.Message));
        StringAssert.Contains(trace, "No such image");
        StringAssert.Contains(trace, "rejected");
    }

    [TestMethod]
    public async Task DeployStackFailsVerificationWhenRolloutEntersPausedState()
    {
        using var box = new TempBox();
        var deployed = false;
        var host = new OperationHost(
            native: (_, _) =>
            {
                deployed = true;
                return Task.FromResult(new NativeResult(0, "Updating service prbot_app\n", ""));
            },
            dockerHttp: () => new HttpClient(new StubDockerHandler(req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path.EndsWith("/services", StringComparison.Ordinal))
                {
                    return JsonResponse(new[]
                    {
                        MakeService("svc-1", "prbot_app", deployed ? 11 : 10, "hub.example.test/aiursoft/prbot:latest", 1,
                            deployed
                                ? new { State = "paused", Message = "update paused due to failure or early termination of task", StartedAt = "2026-12-09T14:00:00Z" }
                                : new { State = "completed", Message = "update completed", StartedAt = "2026-12-01T00:00:00Z" })
                    });
                }
                if (path.EndsWith("/tasks", StringComparison.Ordinal))
                    return JsonResponse(new[] { MakeTask("task-old", "running", "running", "hub.example.test/aiursoft/prbot:latest") });
                throw new InvalidOperationException("Unexpected docker request: " + req.RequestUri);
            })) { BaseAddress = new Uri("http://docker/") });

        var agent = new AgentEnvironment(Guid.NewGuid(), "1.0.0", 0, 0, Operations: host);
        var events = new ConcurrentQueue<WorkflowEvent>();
        var context = new MachineWorkflowContext(Guid.NewGuid(), null, e => { events.Enqueue(e); return Task.CompletedTask; }, agent, new MachineWorkflowRegistry());
        var wf = new BoxDeployStackWorkflow(
            new BoxDeployStackInput("prbot", Pull: false, ResolveImage: "always"),
            agent,
            root: box.Root,
            gitConfigurationPath: Path.Combine(box.Root, "no-git-cfg"),
            pollIntervalMs: 1,
            settleWindowMs: 0);

        await Assert.ThrowsAsync<WorkflowNeedsVerificationException>(() => context.RunAsync(wf, CancellationToken.None));
        var trace = string.Join('\n', events.Where(e => e.IsTrace).Select(e => e.Message));
        StringAssert.Contains(trace, "UpdateStatus.State='paused'");
    }

    [TestMethod]
    public async Task DeployStackWithoutPullAndWithoutRolloutWaitSkipsFetchAndDockerApi()
    {
        using var box = new TempBox();
        var dockerCalled = false;
        var dockerApiCalled = false;
        var host = new OperationHost(
            native: (_, _) =>
            {
                dockerCalled = true;
                return Task.FromResult(new NativeResult(0, "ok\n", ""));
            },
            dockerHttp: () =>
            {
                dockerApiCalled = true;
                throw new InvalidOperationException("Docker API should not be queried when WaitRollout is false.");
            });
        var agent = new AgentEnvironment(Guid.NewGuid(), "1.0.0", 0, 0, Operations: host);
        var context = new MachineWorkflowContext(Guid.NewGuid(), null, _ => Task.CompletedTask, agent, new MachineWorkflowRegistry());

        var wf = new BoxDeployStackWorkflow(
            new BoxDeployStackInput("prbot", Pull: false, WaitRollout: false),
            agent,
            root: box.Root,
            gitConfigurationPath: Path.Combine(box.Root, "no-git-cfg"));
        var res = MachineWorkflows.BoxDeployStack.ReadResult(await context.RunAsync(wf, CancellationToken.None));
        Assert.AreEqual(res.PreviousCommit, res.Commit);
        Assert.IsTrue(dockerCalled);
        Assert.IsFalse(dockerApiCalled);
        Assert.IsFalse(res.RolloutVerified);

        // Replace compose with symlink -> refused before docker
        dockerCalled = false;
        var compose = Path.Combine(box.Repository, "stage4", "stacks", "prbot", "docker-compose.yml");
        var outside = Path.Combine(box.Root, "outside.yml");
        File.WriteAllText(outside, "services: {}\n");
        File.Delete(compose);
        File.CreateSymbolicLink(compose, outside);
        var repo = box.Repository;
        Assert.Throws<IOException>(() => BoxDeployStackWorkflow.ResolveComposePath(repo, "prbot"));
        Assert.IsFalse(dockerCalled);
    }

    [TestMethod]
    public async Task BoxDeployStackCliHelpExposesStackNoPullResolveImageAndRolloutOptions()
    {
        var help = await DmsCommandApp.Create().TestRunAsync(["machine", "box", "deploy-stack", "--help"]);
        Assert.AreEqual(0, help.ProgramReturn, help.StdErr);
        StringAssert.Contains(help.StdOut, "--stack");
        StringAssert.Contains(help.StdOut, "--no-pull");
        StringAssert.Contains(help.StdOut, "--resolve-image");
        StringAssert.Contains(help.StdOut, "--no-wait-rollout");
        StringAssert.Contains(help.StdOut, "--rollout-timeout");
        Assert.DoesNotContain("[default: true]", help.StdOut);
    }
}
