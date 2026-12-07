using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aiursoft.DMS.Client;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows;
using Aiursoft.DMS.Workflows.Operations;

namespace Aiursoft.DMS.Tests;

[TestClass]
public class SwarmEnhancedOperationsTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }

    private static async Task<(OperationResult Result, List<WorkflowEvent> Events)> RunAsync<TInput>(
        MachineWorkflowDefinition<TInput, OperationResult> definition,
        TInput input,
        OperationHost host)
    {
        var registry = new MachineWorkflowRegistry();
        var agent = new AgentEnvironment(Guid.NewGuid(), "1.0.0", 0, 0, Operations: host);
        var workflow = registry.Create(definition.Name, definition.Serialize(input), agent);
        List<WorkflowEvent> events = [];
        var context = new MachineWorkflowContext(Guid.NewGuid(), null,
            e => { events.Add(e); return Task.CompletedTask; }, agent, registry);
        var raw = await context.RunAsync(workflow, CancellationToken.None);
        return (definition.ReadResult(raw), events);
    }

    private static string ServiceJson(string id, string name, long version, long forceUpdate, string? updateOrder = "start-first",
        string? updateState = null, string[]? env = null, bool global = false, string? customMode = null,
        string? updateStartedAt = null, string? updateCompletedAt = null)
    {
        JsonObject modeObj = customMode != null
            ? new JsonObject { [customMode] = new JsonObject() }
            : global
                ? new JsonObject { ["Global"] = new JsonObject() }
                : new JsonObject { ["Replicated"] = new JsonObject { ["Replicas"] = 1 } };
        var spec = new JsonObject
        {
            ["Name"] = name,
            ["Mode"] = modeObj,
            ["TaskTemplate"] = new JsonObject
            {
                ["ForceUpdate"] = forceUpdate,
                ["ContainerSpec"] = new JsonObject
                {
                    ["Image"] = "hub.aiursoft.com/aiursoft/news:latest",
                    ["Env"] = env != null ? new JsonArray(env.Select(e => JsonValue.Create(e)).ToArray()) : new JsonArray()
                }
            }
        };
        if (updateOrder != null)
            spec["UpdateConfig"] = new JsonObject { ["Order"] = updateOrder };
        var service = new JsonObject
        {
            ["ID"] = id,
            ["Version"] = new JsonObject { ["Index"] = version },
            ["Spec"] = spec
        };
        if (updateState != null)
        {
            var statusObj = new JsonObject { ["State"] = updateState };
            if (updateStartedAt != null) statusObj["StartedAt"] = updateStartedAt;
            if (updateCompletedAt != null) statusObj["CompletedAt"] = updateCompletedAt;
            service["UpdateStatus"] = statusObj;
        }
        return new JsonArray(service).ToJsonString();
    }

    private static string TasksJson(params (string Id, string Desired, string State, long ForceUpdate, string? ContainerId)[] tasks)
    {
        var arr = new JsonArray();
        foreach (var t in tasks)
        {
            var status = new JsonObject { ["State"] = t.State };
            if (t.ContainerId != null)
                status["ContainerStatus"] = new JsonObject { ["ContainerID"] = t.ContainerId };
            arr.Add(new JsonObject
            {
                ["ID"] = t.Id,
                ["NodeID"] = "node-1",
                ["DesiredState"] = t.Desired,
                ["Status"] = status,
                ["Spec"] = new JsonObject
                {
                    ["ForceUpdate"] = t.ForceUpdate,
                    ["ContainerSpec"] = new JsonObject { ["Image"] = "hub.aiursoft.com/aiursoft/news:latest" }
                }
            });
        }
        return arr.ToJsonString();
    }

    [TestMethod]
    public async Task RollingRestartGuardRefusesStopFirstWithoutAllowDowntime()
    {
        var posted = false;
        var host = new OperationHost(
            native: (_, _) => Task.FromResult(new NativeResult(0, ServiceJson("svc1", "news_web", 10, 0, updateOrder: "stop-first"), "")),
            dockerHttp: () => new HttpClient(new StubHandler(req =>
            {
                if (req.Method == HttpMethod.Post) posted = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(TasksJson(("old-task", "running", "running", 0, null)), Encoding.UTF8, "application/json")
                });
            })) { BaseAddress = new Uri("http://docker/") });

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            RunAsync(OperationsWorkflows.SwarmServiceRollingRestart, new SwarmRollingRestartInput("news_web"), host));
        StringAssert.Contains(ex.Message, "stop-first");
        StringAssert.Contains(ex.Message, "--allow-downtime");
        Assert.IsFalse(posted);
    }

    [TestMethod]
    public async Task RollingRestartIncrementsForceUpdateAndWaitsForReplacementTask()
    {
        Assert.AreEqual(RiskLevel.Medium, OperationsWorkflows.SwarmServiceRollingRestart.Risk);
        var inspectCount = 0;
        long? postedForceUpdate = null;
        string? postedUri = null;
        var pollCount = 0;

        var host = new OperationHost(
            native: (_, _) =>
            {
                inspectCount++;
                // First inspect before POST: version=10, ForceUpdate=2; after POST: version=11, ForceUpdate=3
                var json = inspectCount == 1
                    ? ServiceJson("svc1", "news_web", 10, 2, updateOrder: "start-first")
                    : ServiceJson("svc1", "news_web", 11, 3, updateOrder: "start-first", updateState: pollCount == 0 ? "updating" : "completed");
                return Task.FromResult(new NativeResult(0, json, ""));
            },
            dockerHttp: () => new HttpClient(new StubHandler(async req =>
            {
                if (req.Method == HttpMethod.Post)
                {
                    postedUri = req.RequestUri!.PathAndQuery;
                    var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync())!;
                    postedForceUpdate = body["TaskTemplate"]!["ForceUpdate"]!.GetValue<long>();
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
                }
                if (req.RequestUri!.AbsolutePath.EndsWith("/tasks", StringComparison.Ordinal))
                {
                    string tasks;
                    if (postedForceUpdate == null)
                    {
                        tasks = TasksJson(("old-task-1", "running", "running", 2, "c1"));
                    }
                    else if (pollCount++ == 0)
                    {
                        // Still same old task running with ForceUpdate=2 -> MUST NOT report converged!
                        tasks = TasksJson(("old-task-1", "running", "running", 2, "c1"));
                    }
                    else
                    {
                        tasks = TasksJson(
                            ("old-task-1", "shutdown", "shutdown", 2, "c1"),
                            ("new-task-2", "running", "running", 3, "c2"));
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(tasks, Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            })) { BaseAddress = new Uri("http://docker/") });

        var (result, _) = await RunAsync(OperationsWorkflows.SwarmServiceRollingRestart,
            new SwarmRollingRestartInput("news_web", AllowDowntime: false, TimeoutSeconds: 30), host);

        Assert.AreEqual("/services/svc1/update?version=10", postedUri);
        Assert.AreEqual(3L, postedForceUpdate);
        Assert.IsTrue(result.Complete);
        Assert.AreEqual(2, pollCount);
        Assert.AreEqual(3L, result.Facts!.Value.GetProperty("TargetForceUpdate").GetInt64());
    }

    [TestMethod]
    public async Task RollingRestartNeedsVerificationIfSwarmRollsBack()
    {
        var inspectCount = 0;
        var host = new OperationHost(
            native: (_, _) =>
            {
                inspectCount++;
                var json = inspectCount == 1
                    ? ServiceJson("svc1", "news_web", 10, 0, updateOrder: "stop-first")
                    : ServiceJson("svc1", "news_web", 11, 0, updateOrder: "stop-first", updateState: "rollback_completed");
                return Task.FromResult(new NativeResult(0, json, ""));
            },
            dockerHttp: () => new HttpClient(new StubHandler(req =>
            {
                if (req.Method == HttpMethod.Post)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(TasksJson(("old-1", "running", "running", 0, "c1")), Encoding.UTF8, "application/json")
                });
            })) { BaseAddress = new Uri("http://docker/") });

        await Assert.ThrowsAsync<WorkflowNeedsVerificationException>(() =>
            RunAsync(OperationsWorkflows.SwarmServiceRollingRestart,
                new SwarmRollingRestartInput("news_web", AllowDowntime: true, TimeoutSeconds: 30), host));
    }

    [TestMethod]
    public async Task EnvSummaryRedactsSensitiveKeysAndCredentialValuesWithoutLeakingSecrets()
    {
        Assert.AreEqual(RiskLevel.Low, OperationsWorkflows.SwarmServiceEnvSummary.Risk);
        const string secretPassword = "SuperSecretDbPassword123!";
        const string secretToken = "glpat-AbCdEfGhIjKlMnOpQrSt";
        const string secretConnStr = "Server=db;Database=app;Uid=root;Password=InlineConnSecret99;";
        const string secretUri = "https://oauth2:mysecretpass@gitlab.aiursoft.com/aiursoft/repo.git";

        var specEnv = new[]
        {
            "ASPNETCORE_ENVIRONMENT=Production",
            "PrBot__LocalizationTargetLanguages__27=hr-HR",
            $"MYSQL_ROOT_PASSWORD={secretPassword}",
            $"CUSTOM_ENDPOINT={secretUri}",
            $"APP_DSN={secretConnStr}"
        };
        var runtimeEnv = new[]
        {
            "ASPNETCORE_ENVIRONMENT=Production",
            $"GITLAB_PAT_VALUE={secretToken}"
        };

        var host = new OperationHost(
            native: (_, _) => Task.FromResult(new NativeResult(0, ServiceJson("svc1", "prbot_app", 5, 0, env: specEnv), "")),
            dockerHttp: () => new HttpClient(new StubHandler(req =>
            {
                if (req.RequestUri!.AbsolutePath.EndsWith("/tasks", StringComparison.Ordinal))
                {
                    var tasks = TasksJson(
                        ("t-local", "running", "running", 0, "local-container-1"),
                        ("t-remote", "running", "running", 0, "remote-container-2"));
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(tasks, Encoding.UTF8, "application/json")
                    });
                }
                if (req.RequestUri.AbsolutePath.Contains("local-container-1", StringComparison.Ordinal))
                {
                    var body = new JsonObject
                    {
                        ["Config"] = new JsonObject
                        {
                            ["Env"] = new JsonArray(runtimeEnv.Select(e => JsonValue.Create(e)).ToArray())
                        }
                    }.ToJsonString();
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json")
                    });
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            })) { BaseAddress = new Uri("http://docker/") });

        var (result, events) = await RunAsync(OperationsWorkflows.SwarmServiceEnvSummary, new SwarmServiceInput("prbot_app"), host);
        var fullTrace = string.Join('\n', events.Select(e => e.Message));
        var fullFacts = result.Facts!.Value.GetRawText();

        foreach (var secret in new[] { secretPassword, secretToken, "InlineConnSecret99", "mysecretpass" })
        {
            Assert.DoesNotContain(secret, fullTrace);
            Assert.DoesNotContain(secret, fullFacts);
        }

        StringAssert.Contains(fullFacts, $"[redacted len={secretPassword.Length}]");
        StringAssert.Contains(fullFacts, $"[redacted len={secretToken.Length}]");
        StringAssert.Contains(fullFacts, "hr-HR");
        StringAssert.Contains(fullFacts, "\"LocalContainerInspected\":true");
        StringAssert.Contains(fullFacts, "\"LocalContainerInspected\":false");
    }

    [TestMethod]
    public async Task SwarmCliHelpExposesRollingRestartAndEnvSummary()
    {
        var cli = DmsCommandApp.Create();
        var restartHelp = await cli.TestRunAsync(["machine", "swarm", "service", "rolling-restart", "--help"]);
        Assert.AreEqual(0, restartHelp.ProgramReturn, restartHelp.StdErr);
        StringAssert.Contains(restartHelp.StdOut, "--allow-downtime");
        StringAssert.Contains(restartHelp.StdOut, "--timeout-seconds");

        var envHelp = await cli.TestRunAsync(["machine", "swarm", "service", "env-summary", "--help"]);
        Assert.AreEqual(0, envHelp.ProgramReturn, envHelp.StdErr);
        StringAssert.Contains(envHelp.StdOut, "redacted");
    }

    [TestMethod]
    public async Task RollingRestartSupportsGlobalModeAndWaitsForReplacementTask()
    {
        var inspectCount = 0;
        long? postedForceUpdate = null;
        string? postedUri = null;
        var pollCount = 0;

        var host = new OperationHost(
            native: (_, _) =>
            {
                inspectCount++;
                var json = inspectCount == 1
                    ? ServiceJson("svc-g1", "caddy_caddy", 20, 4, updateOrder: "start-first", global: true)
                    : ServiceJson("svc-g1", "caddy_caddy", 21, 5, updateOrder: "start-first",
                        updateState: pollCount == 0 ? "updating" : "completed", global: true);
                return Task.FromResult(new NativeResult(0, json, ""));
            },
            dockerHttp: () => new HttpClient(new StubHandler(async req =>
            {
                if (req.Method == HttpMethod.Post)
                {
                    postedUri = req.RequestUri!.PathAndQuery;
                    var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync())!;
                    postedForceUpdate = body["TaskTemplate"]!["ForceUpdate"]!.GetValue<long>();
                    Assert.IsNotNull(body["Mode"]!["Global"]);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
                }
                if (req.RequestUri!.AbsolutePath.EndsWith("/tasks", StringComparison.Ordinal))
                {
                    string tasks;
                    if (postedForceUpdate == null)
                    {
                        tasks = TasksJson(("global-old-1", "running", "running", 4, "cg1"));
                    }
                    else if (pollCount++ == 0)
                    {
                        tasks = TasksJson(("global-old-1", "running", "running", 4, "cg1"));
                    }
                    else
                    {
                        tasks = TasksJson(
                            ("global-old-1", "shutdown", "shutdown", 4, "cg1"),
                            ("global-new-2", "running", "running", 5, "cg2"));
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(tasks, Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            })) { BaseAddress = new Uri("http://docker/") });

        var (result, _) = await RunAsync(OperationsWorkflows.SwarmServiceRollingRestart,
            new SwarmRollingRestartInput("caddy_caddy", AllowDowntime: false, TimeoutSeconds: 30), host);

        Assert.AreEqual("/services/svc-g1/update?version=20", postedUri);
        Assert.AreEqual(5L, postedForceUpdate);
        Assert.IsTrue(result.Complete);
        Assert.AreEqual("global", result.Facts!.Value.GetProperty("ServiceMode").GetString());
        Assert.AreEqual(5L, result.Facts!.Value.GetProperty("TargetForceUpdate").GetInt64());
    }

    [TestMethod]
    public async Task RollingRestartGlobalModeRefusesStopFirstWithoutAllowDowntime()
    {
        var posted = false;
        var host = new OperationHost(
            native: (_, _) => Task.FromResult(new NativeResult(0,
                ServiceJson("svc-g2", "watchdog_app", 5, 0, updateOrder: "stop-first", global: true), "")),
            dockerHttp: () => new HttpClient(new StubHandler(req =>
            {
                if (req.Method == HttpMethod.Post) posted = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(TasksJson(("g-old", "running", "running", 0, null)), Encoding.UTF8, "application/json")
                });
            })) { BaseAddress = new Uri("http://docker/") });

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            RunAsync(OperationsWorkflows.SwarmServiceRollingRestart, new SwarmRollingRestartInput("watchdog_app"), host));
        StringAssert.Contains(ex.Message, "stop-first");
        Assert.IsFalse(posted);
    }

    [TestMethod]
    public async Task RollingRestartGlobalModeRefusesZeroActiveTasks()
    {
        var posted = false;
        var host = new OperationHost(
            native: (_, _) => Task.FromResult(new NativeResult(0,
                ServiceJson("svc-g3", "empty_global", 5, 0, updateOrder: "start-first", global: true), "")),
            dockerHttp: () => new HttpClient(new StubHandler(req =>
            {
                if (req.Method == HttpMethod.Post) posted = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(TasksJson(), Encoding.UTF8, "application/json")
                });
            })) { BaseAddress = new Uri("http://docker/") });

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            RunAsync(OperationsWorkflows.SwarmServiceRollingRestart, new SwarmRollingRestartInput("empty_global"), host));
        StringAssert.Contains(ex.Message, "no active desired tasks");
        Assert.IsFalse(posted);
    }

    [TestMethod]
    public async Task RollingRestartRejectsReplicatedJobMode()
    {
        var host = new OperationHost(
            native: (_, _) => Task.FromResult(new NativeResult(0,
                ServiceJson("svc-job", "batch_job", 5, 0, updateOrder: "start-first", customMode: "ReplicatedJob"), "")),
            dockerHttp: () => new HttpClient(new StubHandler(_ =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") })))
            { BaseAddress = new Uri("http://docker/") });

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            RunAsync(OperationsWorkflows.SwarmServiceRollingRestart, new SwarmRollingRestartInput("batch_job"), host));
        StringAssert.Contains(ex.Message, "replicated and global");
    }

    [TestMethod]
    public async Task RollingRestartIgnoresStalePreExistingPausedUpdateStatusUntilSwarmUpdates()
    {
        var inspectCount = 0;
        var pollCount = 0;

        var host = new OperationHost(
            native: (_, _) =>
            {
                inspectCount++;
                string json = inspectCount switch
                {
                    1 => ServiceJson("svc-p1", "employee_app", 10, 1, updateOrder: "start-first",
                        updateState: "paused", updateStartedAt: "2026-12-05T10:00:00Z", updateCompletedAt: "2026-12-05T10:01:00Z"),
                    2 => ServiceJson("svc-p1", "employee_app", 11, 2, updateOrder: "start-first",
                        updateState: "paused", updateStartedAt: "2026-12-05T10:00:00Z", updateCompletedAt: "2026-12-05T10:01:00Z"),
                    _ => ServiceJson("svc-p1", "employee_app", 11, 2, updateOrder: "start-first",
                        updateState: "completed", updateStartedAt: "2026-12-07T17:00:00Z", updateCompletedAt: "2026-12-07T17:00:05Z")
                };
                return Task.FromResult(new NativeResult(0, json, ""));
            },
            dockerHttp: () => new HttpClient(new StubHandler(req =>
            {
                if (req.Method == HttpMethod.Post)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
                string tasks = inspectCount <= 2
                    ? TasksJson(("old-1", "running", "running", 1, "c1"))
                    : TasksJson(("old-1", "shutdown", "shutdown", 1, "c1"), ("new-2", "running", "running", 2, "c2"));
                if (inspectCount >= 2) pollCount++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(tasks, Encoding.UTF8, "application/json")
                });
            })) { BaseAddress = new Uri("http://docker/") });

        var (result, _) = await RunAsync(OperationsWorkflows.SwarmServiceRollingRestart,
            new SwarmRollingRestartInput("employee_app", AllowDowntime: false, TimeoutSeconds: 30), host);

        Assert.IsTrue(result.Complete);
        Assert.IsTrue(pollCount >= 2);
        Assert.AreEqual(2L, result.Facts!.Value.GetProperty("TargetForceUpdate").GetInt64());
    }

    [TestMethod]
    public async Task RolloutStatusReportsConvergedForHealthyGlobalService()
    {
        var host = new OperationHost(
            native: (_, _) => Task.FromResult(new NativeResult(0,
                ServiceJson("svc-g4", "caddy_caddy", 12, 1, updateOrder: "start-first", updateState: "completed", global: true), "")),
            dockerHttp: () => new HttpClient(new StubHandler(_ =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(TasksJson(("g-1", "running", "running", 1, "c1")), Encoding.UTF8, "application/json")
                }))) { BaseAddress = new Uri("http://docker/") });

        var (result, _) = await RunAsync(OperationsWorkflows.SwarmServiceUpdateStatus,
            new SwarmServiceInput("caddy_caddy"), host);

        Assert.IsTrue(result.Complete);
        Assert.IsTrue(result.Facts!.Value.GetProperty("RolloutConverged").GetBoolean());
    }
}
