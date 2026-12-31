using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aiursoft.DbTools;
using Aiursoft.DMS.Authorization;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.Services.Authentication;
using Aiursoft.DMS.Services.Dms;
using Aiursoft.WebTools.Abstractions.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using static Aiursoft.WebTools.Extends;

namespace Aiursoft.DMS.Tests.IntegrationTests;

[TestClass]
public sealed class PrivilegedOutputIsolationTests
{
    private const string SecretMarker = "TOP_SECRET_SHADOW_MARKER_9F2A1C";
    private const string TestPassword = "Test-Password-123!";

    private IHost? _server;
    private string? _storagePath;
    private Uri _baseAddress = null!;
    private InMemoryTraceReader _traceReader = null!;

    private sealed class InMemoryTraceReader : ITraceReader
    {
        private readonly List<TraceEntry> _entries = [];
        private int _readCalls;

        public bool Enabled { get; set; } = true;
        public int ReadCalls => Volatile.Read(ref _readCalls);

        public void ResetReadCalls() => Interlocked.Exchange(ref _readCalls, 0);

        public void AddEntry(Guid workflowId, string message, string source = "stdout")
        {
            lock (_entries)
            {
                _entries.Add(new TraceEntry
                {
                    EventId = $"{workflowId:N}:{_entries.Count:D20}",
                    WorkflowId = workflowId.ToString(),
                    Time = DateTime.UtcNow,
                    Source = source,
                    Message = message,
                    Origin = WorkflowOrigin.Manual,
                    Trigger = WorkflowTrigger.ManualRequest
                });
            }
        }

        public Task EnsureTraceInitializedAsync(CancellationToken token = default) => Task.CompletedTask;

        public Task<IReadOnlyList<TraceEntry>> ReadAsync(string[] workflowIds, int skip, int limit = TraceDatabase.PageSize)
        {
            Interlocked.Increment(ref _readCalls);
            var set = workflowIds.ToHashSet(StringComparer.Ordinal);
            lock (_entries)
            {
                IReadOnlyList<TraceEntry> result = _entries
                    .Where(e => set.Contains(e.WorkflowId))
                    .Skip(skip)
                    .Take(limit)
                    .ToList();
                return Task.FromResult(result);
            }
        }
    }

    private sealed class InMemoryTraceStartup : IWebStartup
    {
        private readonly Startup _inner = new();

        public void ConfigureServices(IConfiguration configuration, IWebHostEnvironment environment, IServiceCollection services)
        {
            _inner.ConfigureServices(configuration, environment, services);
            services.AddSingleton<InMemoryTraceReader>();
            services.AddScoped<ITraceReader>(sp => sp.GetRequiredService<InMemoryTraceReader>());
        }

        public void Configure(WebApplication app) => _inner.Configure(app);
    }

    [TestInitialize]
    public async Task CreateServer()
    {
        using var reservation = new TestPortReservation();
        _baseAddress = new Uri($"http://localhost:{reservation.Port}");
        _storagePath = Directory.CreateTempSubdirectory("AiursoftPrivIsoTests-").FullName;
        try
        {
            _server = await AppAsync<InMemoryTraceStartup>(
                [$"Storage:Path={_storagePath}", $"Dms:StatePath={_storagePath}/dms-state"],
                port: reservation.Port);
            reservation.ConfigureServer(_server);
            await _server.UpdateDbAsync<TemplateDbContext>();
            await _server.SeedAsync();
            await _server.StartAsync();
            _traceReader = _server.Services.GetRequiredService<InMemoryTraceReader>();
        }
        catch
        {
            _server?.Dispose();
            _server = null;
            if (Directory.Exists(_storagePath))
                Directory.Delete(_storagePath, recursive: true);
            throw;
        }
    }

    [TestCleanup]
    public async Task CleanServer()
    {
        try
        {
            if (_server != null)
                await _server.StopAsync();
        }
        finally
        {
            _server?.Dispose();
            _server = null;
            if (_storagePath != null && Directory.Exists(_storagePath))
                Directory.Delete(_storagePath, recursive: true);
        }
    }

    private HttpClient CreateClient(string? bearerKey = null)
    {
        var client = new HttpClient(new HttpClientHandler
        {
            CookieContainer = new CookieContainer(),
            AllowAutoRedirect = false
        })
        {
            BaseAddress = _baseAddress
        };
        if (bearerKey != null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerKey);
        return client;
    }

    private async Task LoginWebAsync(HttpClient client, string userName)
    {
        var page = await client.GetAsync("/Account/Login");
        page.EnsureSuccessStatusCode();
        var html = await page.Content.ReadAsStringAsync();
        var match = Regex.Match(html, @"<input name=""__RequestVerificationToken"" type=""hidden"" value=""([^""]+)"" />");
        Assert.IsTrue(match.Success, "Could not locate anti-CSRF token on login page.");

        var response = await client.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = match.Groups[1].Value,
            ["EmailOrUserName"] = userName,
            ["Password"] = TestPassword
        }));
        Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
    }

    private async Task<(string UserId, string UserName, string ApiKey, string RoleId)> CreateUserAsync(params string[] permissions)
    {
        using var scope = _server!.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();

        var name = "priv" + Guid.NewGuid().ToString("N")[..12];
        var user = new User { UserName = name, Email = name + "@example.test", DisplayName = name };
        Assert.IsTrue((await users.CreateAsync(user, TestPassword)).Succeeded);

        var role = new IdentityRole("role-" + name);
        Assert.IsTrue((await roles.CreateAsync(role)).Succeeded);
        foreach (var permission in permissions)
            Assert.IsTrue((await roles.AddClaimAsync(role, new Claim(AppPermissions.Type, permission))).Succeeded);
        Assert.IsTrue((await users.AddToRoleAsync(user, role.Name!)).Succeeded);

        var apiKey = DmsKeyAuthenticationHandler.CreateKey(false);
        db.PersonalApiKeys.Add(new PersonalApiKey
        {
            UserId = user.Id,
            Name = "test-key",
            KeyHash = DmsKeyAuthenticationHandler.Hash(apiKey),
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        });
        await db.SaveChangesAsync();
        return (user.Id, name, apiKey, role.Id);
    }

    private async Task SetRolePermissionAsync(string roleId, string permission, bool enabled)
    {
        using var scope = _server!.Services.CreateScope();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        var role = (await roles.FindByIdAsync(roleId))!;
        var claim = new Claim(AppPermissions.Type, permission);
        Assert.IsTrue((enabled ? await roles.AddClaimAsync(role, claim) : await roles.RemoveClaimAsync(role, claim)).Succeeded);
    }

    private async Task<(Guid LockboxId, Guid RootId, Guid ChildId, Guid MachineId)> SeedBatchRunAsync(
        string definition,
        RiskLevel risk,
        string? lockboxRequesterId,
        string? launchRequesterId,
        string? rootRequesterId,
        string? childRequesterId,
        string childResult = "{\"Summary\":\"Completed\"}",
        string? traceSecret = SecretMarker,
        bool includeLaunch = true,
        bool includeLockbox = true)
    {
        using var scope = _server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();

        var machine = new Machine { Name = "node-" + Guid.NewGuid().ToString("N")[..8] };
        db.Machines.Add(machine);

        var lockboxId = Guid.NewGuid();
        var rootId = Guid.NewGuid();
        var childId = Guid.NewGuid();

        if (includeLockbox)
        {
            db.Lockboxes.Add(new LockboxRequest
            {
                Id = lockboxId,
                ClientRequestId = Guid.NewGuid(),
                RequesterId = lockboxRequesterId ?? string.Empty,
                Definition = definition,
                Risk = risk,
                Decision = DecisionState.Approved,
                WorkflowId = rootId,
                Parameters = JsonSerializer.Serialize(new OperationRequest()),
                TargetMachines = JsonSerializer.Serialize(new[] { machine.Id })
            });
        }

        if (includeLaunch)
        {
            db.WorkflowLaunches.Add(new WorkflowLaunch
            {
                RootId = rootId,
                Definition = definition,
                Version = "1",
                Parameters = JsonSerializer.Serialize(new OperationRequest()),
                TargetMachines = JsonSerializer.Serialize(new[] { machine.Id }),
                RequesterId = launchRequesterId ?? string.Empty,
                Risk = risk
            });
        }

        db.WorkflowRuns.AddRange(
            new WorkflowRun
            {
                Id = rootId,
                RootId = rootId,
                ParentId = null,
                LockboxId = includeLockbox ? lockboxId : null,
                RequesterId = rootRequesterId,
                Definition = WorkflowNames.Batch,
                State = RunState.Succeeded,
                Result = "{}"
            },
            new WorkflowRun
            {
                Id = childId,
                RootId = rootId,
                ParentId = rootId,
                LockboxId = includeLockbox ? lockboxId : null,
                RequesterId = childRequesterId,
                MachineId = machine.Id,
                Definition = definition,
                State = RunState.Succeeded,
                IsMachineTask = true,
                Result = childResult
            });
        await db.SaveChangesAsync();

        if (traceSecret != null)
        {
            _traceReader.AddEntry(rootId, $"root-secret:{traceSecret}");
            _traceReader.AddEntry(childId, $"child-secret:{traceSecret}");
        }

        return (lockboxId, rootId, childId, machine.Id);
    }

    private async Task<List<AuditEvent>> ReadAuditEventsAsync(string actorId, string action, Guid resourceId)
    {
        using var scope = _server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        return await db.AuditEvents.AsNoTracking()
            .Where(e => e.ActorId == actorId && e.Action == action && e.ResourceId == resourceId)
            .ToListAsync();
    }

    // T1: cat-as-root & tail-as-root metadata stays 200 without secrets; trace returns 403 + operation.trace.denied for observer B & High-only approver C
    [TestMethod]
    public async Task T1_PrivilegedFileReadersBlockObserverAndHighOnlyApproverOnTraceWhileKeepingMetadataReadable()
    {
        var requesterA = await CreateUserAsync(AppPermissionNames.CanReadDmsOperations, AppPermissionNames.CanRequestVeryHighRiskWorkflow);
        var observerB = await CreateUserAsync(AppPermissionNames.CanReadDmsOperations);
        var highApproverC = await CreateUserAsync(AppPermissionNames.CanReadDmsOperations, AppPermissionNames.CanApproveHighRiskWorkflow);

        foreach (var definition in new[] { OperationsWorkflows.FilesystemCatAsRoot.Name, OperationsWorkflows.FilesystemTailAsRoot.Name })
        {
            var seeded = await SeedBatchRunAsync(definition, RiskLevel.VeryHigh, requesterA.UserId, requesterA.UserId, requesterA.UserId, requesterA.UserId);

            foreach (var denied in new[] { observerB, highApproverC })
            {
                using var client = CreateClient(denied.ApiKey);

                // Metadata endpoints remain 200 OK and contain no secret body
                foreach (var metaUrl in new[]
                {
                    $"/api/v1/dms/lockboxes/lb/{seeded.LockboxId}/status",
                    $"/api/v1/dms/operations/{seeded.RootId}",
                    $"/api/v1/dms/operations/{seeded.ChildId}",
                    $"/api/v1/dms/operations/{seeded.RootId}/callstack",
                    $"/api/v1/dms/operations/{seeded.ChildId}/callstack"
                })
                {
                    using var metaResp = await client.GetAsync(metaUrl);
                    Assert.AreEqual(HttpStatusCode.OK, metaResp.StatusCode, $"Expected 200 for {metaUrl}");
                    var body = await metaResp.Content.ReadAsStringAsync();
                    Assert.IsFalse(body.Contains(SecretMarker, StringComparison.Ordinal), $"Secret leaked in {metaUrl}");
                }

                // Child /trace, Root /trace?recursive=true, Root /trace?recursive=false ALL return 403 + operation.trace.denied
                foreach (var (traceUrl, targetId) in new[]
                {
                    ($"/api/v1/dms/operations/{seeded.ChildId}/trace", seeded.ChildId),
                    ($"/api/v1/dms/operations/{seeded.RootId}/trace?recursive=true", seeded.RootId),
                    ($"/api/v1/dms/operations/{seeded.RootId}/trace?recursive=false", seeded.RootId)
                })
                {
                    using var traceResp = await client.GetAsync(traceUrl);
                    Assert.AreEqual(HttpStatusCode.Forbidden, traceResp.StatusCode, $"Expected 403 for {traceUrl}");
                    var body = await traceResp.Content.ReadAsStringAsync();
                    Assert.IsFalse(body.Contains(SecretMarker, StringComparison.Ordinal), $"Secret leaked on 403 for {traceUrl}");
                    var audits = await ReadAuditEventsAsync(denied.UserId, "operation.trace.denied", targetId);
                    Assert.IsTrue(audits.Count >= 1, $"Expected operation.trace.denied audit event for {traceUrl}");
                }
            }
        }
    }

    // T2: Web /Dms/Operation/{childId} and {rootId} return 200 for observer B with restricted notice, 0-byte leak, and 0 ITraceReader.ReadAsync calls
    [TestMethod]
    public async Task T2_WebOperationPageShowsMetadataAndRestrictedNoticeWithoutCallingTraceReader()
    {
        var requesterA = await CreateUserAsync(AppPermissionNames.CanReadDmsOperations, AppPermissionNames.CanRequestVeryHighRiskWorkflow);
        var observerB = await CreateUserAsync(AppPermissionNames.CanReadDmsOperations);
        var seeded = await SeedBatchRunAsync(OperationsWorkflows.FilesystemCatAsRoot.Name, RiskLevel.VeryHigh,
            requesterA.UserId, requesterA.UserId, requesterA.UserId, requesterA.UserId);

        using var webClient = CreateClient();
        await LoginWebAsync(webClient, observerB.UserName);
        _traceReader.ResetReadCalls();

        foreach (var targetId in new[] { seeded.ChildId, seeded.RootId })
        {
            using var resp = await webClient.GetAsync($"/Dms/Operation/{targetId}");
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
            var html = await resp.Content.ReadAsStringAsync();
            Assert.IsFalse(html.Contains(SecretMarker, StringComparison.Ordinal), $"Secret leaked in Web Operation HTML for {targetId}");
            StringAssert.Contains(html, "Privileged workflow output is restricted to the requester and authorized approvers.");
            var audits = await ReadAuditEventsAsync(observerB.UserId, "operation.trace.denied", targetId);
            Assert.IsTrue(audits.Count >= 1, $"Expected operation.trace.denied audit for Web Operation {targetId}");
        }

        Assert.AreEqual(0, _traceReader.ReadCalls, "ITraceReader.ReadAsync must not be invoked when trace is restricted.");
    }

    // T3: Legitimate requester A and VeryHigh approver D get full trace via both REST and Web
    [TestMethod]
    public async Task T3_RequesterAndAuthorizedApproverCanReadFullTraceViaRestAndWeb()
    {
        var requesterA = await CreateUserAsync(AppPermissionNames.CanReadDmsOperations, AppPermissionNames.CanRequestVeryHighRiskWorkflow);
        var approverD = await CreateUserAsync(AppPermissionNames.CanReadDmsOperations, AppPermissionNames.CanApproveVeryHighRiskWorkflow);
        var seeded = await SeedBatchRunAsync(OperationsWorkflows.FilesystemCatAsRoot.Name, RiskLevel.VeryHigh,
            requesterA.UserId, requesterA.UserId, requesterA.UserId, requesterA.UserId);

        foreach (var allowed in new[] { requesterA, approverD })
        {
            using var apiClient = CreateClient(allowed.ApiKey);
            using var restResp = await apiClient.GetAsync($"/api/v1/dms/operations/{seeded.ChildId}/trace");
            Assert.AreEqual(HttpStatusCode.OK, restResp.StatusCode);
            var restBody = await restResp.Content.ReadAsStringAsync();
            StringAssert.Contains(restBody, SecretMarker);

            using var webClient = CreateClient();
            await LoginWebAsync(webClient, allowed.UserName);
            using var webResp = await webClient.GetAsync($"/Dms/Operation/{seeded.ChildId}");
            Assert.AreEqual(HttpStatusCode.OK, webResp.StatusCode);
            var webBody = await webResp.Content.ReadAsStringAsync();
            StringAssert.Contains(webBody, SecretMarker);
        }
    }

    // T4: Real-time revocation of approver D -> immediate 403; legacy run with null run.RequesterId but Lockbox.RequesterId == A; 4-level all-null orphan fails closed
    [TestMethod]
    public async Task T4_RevocationIsImmediateLegacyFallbackWorksAndOrphanFailsClosed()
    {
        var requesterA = await CreateUserAsync(AppPermissionNames.CanReadDmsOperations);
        var observerB = await CreateUserAsync(AppPermissionNames.CanReadDmsOperations);
        var approverD = await CreateUserAsync(AppPermissionNames.CanReadDmsOperations, AppPermissionNames.CanApproveVeryHighRiskWorkflow);

        // 4a. Real-time revocation
        var normal = await SeedBatchRunAsync(OperationsWorkflows.FilesystemCatAsRoot.Name, RiskLevel.VeryHigh,
            requesterA.UserId, requesterA.UserId, requesterA.UserId, requesterA.UserId);
        using (var dClient = CreateClient(approverD.ApiKey))
        {
            using var before = await dClient.GetAsync($"/api/v1/dms/operations/{normal.ChildId}/trace");
            Assert.AreEqual(HttpStatusCode.OK, before.StatusCode);

            await SetRolePermissionAsync(approverD.RoleId, AppPermissionNames.CanApproveVeryHighRiskWorkflow, enabled: false);

            using var after = await dClient.GetAsync($"/api/v1/dms/operations/{normal.ChildId}/trace");
            Assert.AreEqual(HttpStatusCode.Forbidden, after.StatusCode);
        }

        // Re-grant VeryHigh approval to D for orphan test below
        await SetRolePermissionAsync(approverD.RoleId, AppPermissionNames.CanApproveVeryHighRiskWorkflow, enabled: true);

        // 4b. Legacy run: run.RequesterId == null, root.RequesterId == null, no launch, Lockbox.RequesterId == A
        var legacy = await SeedBatchRunAsync(OperationsWorkflows.FilesystemCatAsRoot.Name, RiskLevel.VeryHigh,
            lockboxRequesterId: requesterA.UserId,
            launchRequesterId: null,
            rootRequesterId: null,
            childRequesterId: null,
            includeLaunch: false,
            includeLockbox: true);
        using (var aClient = CreateClient(requesterA.ApiKey))
        using (var bClient = CreateClient(observerB.ApiKey))
        {
            using var aResp = await aClient.GetAsync($"/api/v1/dms/operations/{legacy.ChildId}/trace");
            Assert.AreEqual(HttpStatusCode.OK, aResp.StatusCode);
            StringAssert.Contains(await aResp.Content.ReadAsStringAsync(), SecretMarker);

            using var bResp = await bClient.GetAsync($"/api/v1/dms/operations/{legacy.ChildId}/trace");
            Assert.AreEqual(HttpStatusCode.Forbidden, bResp.StatusCode);
        }

        // 4c. Orphan run: all 4 requester levels null -> Fail-Closed (observer B and requester A get 403; VeryHigh approver D gets 200)
        var orphan = await SeedBatchRunAsync(OperationsWorkflows.FilesystemCatAsRoot.Name, RiskLevel.VeryHigh,
            lockboxRequesterId: null,
            launchRequesterId: null,
            rootRequesterId: null,
            childRequesterId: null,
            includeLaunch: false,
            includeLockbox: false);
        using (var aClient = CreateClient(requesterA.ApiKey))
        using (var bClient = CreateClient(observerB.ApiKey))
        using (var dClient = CreateClient(approverD.ApiKey))
        {
            using var aResp = await aClient.GetAsync($"/api/v1/dms/operations/{orphan.ChildId}/trace");
            Assert.AreEqual(HttpStatusCode.Forbidden, aResp.StatusCode);

            using var bResp = await bClient.GetAsync($"/api/v1/dms/operations/{orphan.ChildId}/trace");
            Assert.AreEqual(HttpStatusCode.Forbidden, bResp.StatusCode);

            using var dResp = await dClient.GetAsync($"/api/v1/dms/operations/{orphan.ChildId}/trace");
            Assert.AreEqual(HttpStatusCode.OK, dResp.StatusCode);
            StringAssert.Contains(await dResp.Content.ReadAsStringAsync(), SecretMarker);
        }
    }

    // T5: download-as-root artifact 403 for observer B; Tier-2 database.query-sql / system.execute-script / docker.exec trace 403 + docker.exec ProcessResult sanitized keeping ExitCode
    [TestMethod]
    public async Task T5_DownloadAsRootArtifactAndTier2SensitiveOutputsAreIsolatedAndDockerExecResultSanitized()
    {
        var requesterA = await CreateUserAsync(AppPermissionNames.CanReadDmsOperations);
        var observerB = await CreateUserAsync(AppPermissionNames.CanReadDmsOperations);
        var highApprover = await CreateUserAsync(AppPermissionNames.CanReadDmsOperations, AppPermissionNames.CanApproveHighRiskWorkflow);

        // 5a. download-as-root artifact belongs to requester A -> observer B gets 403
        Guid artifactId;
        using (var scope = _server!.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<DmsArtifactStore>();
            var payload = Encoding.UTF8.GetBytes(SecretMarker);
            var reference = new ArtifactReference(
                Id: Guid.NewGuid(),
                Sha256: Convert.ToHexStringLower(SHA256.HashData(payload)),
                Length: payload.Length,
                Kind: "file",
                Name: "shadow-export.txt");
            await store.BeginUploadAsync(reference, requesterA.UserId, null, CancellationToken.None);
            await using var ms = new MemoryStream(payload);
            await store.AppendUploadAsync(reference.Id, 0, ms, CancellationToken.None);
            await store.CompleteUploadAsync(reference.Id, CancellationToken.None);
            artifactId = reference.Id;
        }
        using (var bClient = CreateClient(observerB.ApiKey))
        {
            using var artResp = await bClient.GetAsync($"/api/v1/dms/artifacts/{artifactId}/content");
            Assert.AreEqual(HttpStatusCode.Forbidden, artResp.StatusCode);
        }

        // 5b. Tier-2 database.query-sql & system.execute-script -> trace 403 for observer B
        foreach (var (def, risk) in new[]
        {
            (OperationsWorkflows.DatabaseQuerySql.Name, RiskLevel.Low),
            (OperationsWorkflows.SystemExecuteScript.Name, RiskLevel.High)
        })
        {
            var seeded = await SeedBatchRunAsync(def, risk, requesterA.UserId, requesterA.UserId, requesterA.UserId, requesterA.UserId);
            using var bClient = CreateClient(observerB.ApiKey);
            using var traceResp = await bClient.GetAsync($"/api/v1/dms/operations/{seeded.ChildId}/trace");
            Assert.AreEqual(HttpStatusCode.Forbidden, traceResp.StatusCode, $"Expected 403 for {def}");
        }

        // 5c. docker.exec + child WorkflowNames.Process -> trace 403, ProcessResult sanitized keeping ExitCode=42
        var dockerSeeded = await SeedBatchRunAsync(
            MachineWorkflows.DockerExec.Name,
            RiskLevel.High,
            requesterA.UserId, requesterA.UserId, requesterA.UserId, requesterA.UserId,
            childResult: JsonSerializer.Serialize(new ProcessResult(42, $"stdout-{SecretMarker}", $"stderr-{SecretMarker}")));

        Guid processChildId;
        using (var scope = _server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            processChildId = Guid.NewGuid();
            db.WorkflowRuns.Add(new WorkflowRun
            {
                Id = processChildId,
                RootId = dockerSeeded.RootId,
                ParentId = dockerSeeded.ChildId,
                LockboxId = dockerSeeded.LockboxId,
                RequesterId = requesterA.UserId,
                MachineId = dockerSeeded.MachineId,
                Definition = WorkflowNames.Process,
                State = RunState.Succeeded,
                IsMachineTask = true,
                Result = JsonSerializer.Serialize(new ProcessResult(42, $"proc-out-{SecretMarker}", $"proc-err-{SecretMarker}"))
            });
            await db.SaveChangesAsync();
            _traceReader.AddEntry(processChildId, $"proc-trace-{SecretMarker}");
        }

        using (var bClient = CreateClient(observerB.ApiKey))
        {
            using var traceResp = await bClient.GetAsync($"/api/v1/dms/operations/{dockerSeeded.ChildId}/trace");
            Assert.AreEqual(HttpStatusCode.Forbidden, traceResp.StatusCode);

            using var procTraceResp = await bClient.GetAsync($"/api/v1/dms/operations/{processChildId}/trace");
            Assert.AreEqual(HttpStatusCode.Forbidden, procTraceResp.StatusCode);

            using var getProc = await bClient.GetAsync($"/api/v1/dms/operations/{processChildId}");
            Assert.AreEqual(HttpStatusCode.OK, getProc.StatusCode);
            var getProcBody = await getProc.Content.ReadAsStringAsync();
            Assert.IsFalse(getProcBody.Contains(SecretMarker, StringComparison.Ordinal), "ProcessResult stdout/stderr leaked in GetWorkflow!");
            var procResultJson = JObject.Parse(getProcBody)["Data"]!["Result"]!.Value<string>()!;
            var parsed = JsonSerializer.Deserialize<ProcessResult>(procResultJson)!;
            Assert.AreEqual(42, parsed.ExitCode);
            Assert.AreEqual(string.Empty, parsed.Output);
            Assert.AreEqual(string.Empty, parsed.ErrorOutput);

            using var callstack = await bClient.GetAsync($"/api/v1/dms/operations/{dockerSeeded.RootId}/callstack");
            Assert.AreEqual(HttpStatusCode.OK, callstack.StatusCode);
            var csBody = await callstack.Content.ReadAsStringAsync();
            Assert.IsFalse(csBody.Contains(SecretMarker, StringComparison.Ordinal), "ProcessResult stdout/stderr leaked in Callstack!");
        }

        // High approver can still read full docker.exec result & trace
        using (var hClient = CreateClient(highApprover.ApiKey))
        {
            using var getProc = await hClient.GetAsync($"/api/v1/dms/operations/{processChildId}");
            Assert.AreEqual(HttpStatusCode.OK, getProc.StatusCode);
            StringAssert.Contains(await getProc.Content.ReadAsStringAsync(), SecretMarker);
        }
    }

    // T6: Normal non-sensitive workflows (cat / service.status) remain readable by observer B
    [TestMethod]
    public async Task T6_OrdinaryWorkflowsRemainReadableByObserverOnRestAndWeb()
    {
        var requesterA = await CreateUserAsync(AppPermissionNames.CanReadDmsOperations);
        var observerB = await CreateUserAsync(AppPermissionNames.CanReadDmsOperations);

        foreach (var (def, risk) in new[]
        {
            (OperationsWorkflows.FilesystemCat.Name, RiskLevel.Low),
            (OperationsWorkflows.SecurityFail2banStatus.Name, RiskLevel.Safe),
            (MachineWorkflows.AgentStatus.Name, RiskLevel.Safe)
        })
        {
            var seeded = await SeedBatchRunAsync(def, risk, requesterA.UserId, requesterA.UserId, requesterA.UserId, requesterA.UserId,
                traceSecret: "NORMAL_TRACE_CONTENT_OK");

            using var apiClient = CreateClient(observerB.ApiKey);
            using var restResp = await apiClient.GetAsync($"/api/v1/dms/operations/{seeded.ChildId}/trace");
            Assert.AreEqual(HttpStatusCode.OK, restResp.StatusCode, $"Observer should read trace for {def}");
            StringAssert.Contains(await restResp.Content.ReadAsStringAsync(), "NORMAL_TRACE_CONTENT_OK");

            using var webClient = CreateClient();
            await LoginWebAsync(webClient, observerB.UserName);
            using var webResp = await webClient.GetAsync($"/Dms/Operation/{seeded.ChildId}");
            Assert.AreEqual(HttpStatusCode.OK, webResp.StatusCode, $"Observer should read Web Operation for {def}");
            var html = await webResp.Content.ReadAsStringAsync();
            StringAssert.Contains(html, "NORMAL_TRACE_CONTENT_OK");
            Assert.IsFalse(html.Contains("Privileged workflow output is restricted", StringComparison.Ordinal));
        }
    }
}
