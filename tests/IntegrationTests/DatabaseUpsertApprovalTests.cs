using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Aiursoft.AiurProtocol;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.Services.Authentication;
using Aiursoft.DMS.Services.Dms;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.DMS.Tests.IntegrationTests;

[TestClass]
public sealed class DatabaseUpsertApprovalTests : TestBase
{
    [TestMethod]
    public async Task DatabaseUpsertWithSecretColumnsKeepsSecretsOutOfPersistenceAndConsumesOnce()
    {
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var workflows = scope.ServiceProvider.GetRequiredService<WorkflowService>();
        var user = new User { UserName = "db-upsert-requester", DisplayName = "DB Upsert Requester" };
        db.Users.Add(user);
        DmsTestPermissions.Risk(db, user.Id, RiskLevel.High, request: true, automatic: true);
        var human = PersonalKey(db, user);
        var agent = DmsKeyAuthenticationHandler.CreateKey(machine: true);
        var otherAgent = DmsKeyAuthenticationHandler.CreateKey(machine: true);
        var target = new Machine { Name = "DB Upsert Target", KeyHash = DmsKeyAuthenticationHandler.Hash(agent) };
        db.Machines.AddRange(
            target,
            new Machine { Name = "Foreign Agent", KeyHash = DmsKeyAuthenticationHandler.Hash(otherAgent) });
        await db.SaveChangesAsync();

        var containerId = new string('a', 64);
        var upsert = new DatabaseUpsertInput(
            null,
            "appdb",
            "Settings",
            ["CfgKey"],
            new Dictionary<string, JsonElement>
            {
                ["CfgKey"] = JsonSerializer.SerializeToElement("TranslationApi"),
                ["Enabled"] = JsonSerializer.SerializeToElement(true)
            },
            SecretColumns: ["ApiKey"],
            Container: containerId);

        const string secretValue = "sk-live-secret-upsert-value-42";

        // Submitting SecretColumns through the regular Lockbox endpoint must be rejected.
        var genericReject = await Assert.ThrowsAsync<DmsException>(() =>
            workflows.SubmitAsync(user.Id, OperationsWorkflows.DatabaseUpsert.Request(upsert, "Bypass attempt", [target.Id])));
        Assert.AreEqual(400, genericReject.StatusCode);

        const string endpoint = "/api/v1/dms/database-secrets/upsert";

        // Non-HTTPS request is rejected.
        using var insecure = await PostAsync(endpoint, human,
            new DatabaseUpsertSubmission(target.Id, "Insecure test", OperationsWorkflows.DatabaseUpsert.Serialize(upsert), new Dictionary<string, string> { ["ApiKey"] = secretValue }),
            secure: false);
        Assert.AreEqual(HttpStatusCode.Forbidden, insecure.StatusCode);

        // Missing secret column value is rejected.
        using var invalid = await PostAsync(endpoint, human,
            new DatabaseUpsertSubmission(target.Id, "Missing secret", OperationsWorkflows.DatabaseUpsert.Serialize(upsert), new Dictionary<string, string>()));
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);

        // Valid HTTPS submission succeeds and never persists the secret.
        using var accepted = await PostAsync(endpoint, human,
            new DatabaseUpsertSubmission(target.Id, "Update translation API key", OperationsWorkflows.DatabaseUpsert.Serialize(upsert), new Dictionary<string, string> { ["ApiKey"] = secretValue }));
        Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);

        var box = await db.Lockboxes.SingleAsync(b => b.Definition == OperationsWorkflows.DatabaseUpsert.Name);
        Assert.AreEqual(DecisionState.Approved, box.Decision);
        Assert.IsFalse(box.Parameters.Contains(secretValue, StringComparison.Ordinal));
        var launch = await db.WorkflowLaunches.SingleAsync(x => x.RootId == box.WorkflowId);
        Assert.IsFalse(launch.Parameters.Contains(secretValue, StringComparison.Ordinal));

        var task = new WorkflowRun
        {
            ParentId = box.WorkflowId,
            RootId = box.WorkflowId!.Value,
            LockboxId = box.Id,
            MachineId = target.Id,
            IsMachineTask = true,
            Definition = box.Definition,
            Version = box.Version,
            State = RunState.Running,
            Input = JsonSerializer.Deserialize<OperationRequest>(box.Parameters)!.Input
        };
        db.WorkflowRuns.Add(task);
        await db.SaveChangesAsync();

        var takeUrl = $"/api/agent/database-secrets/{task.Id:D}/take";

        // Foreign agent cannot steal the secret.
        using var foreign = await PostAsync(takeUrl, otherAgent);
        Assert.AreEqual(HttpStatusCode.Forbidden, foreign.StatusCode);

        // Target agent consumes it once over HTTPS.
        using var first = await PostAsync(takeUrl, agent);
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        var payload = await first.Content.ReadFromJsonAsync<DatabaseUpsertSecretsPayload>();
        Assert.IsNotNull(payload);
        Assert.AreEqual(secretValue, payload.Secrets["ApiKey"]);

        // Replay returns 410 Gone.
        using var again = await PostAsync(takeUrl, agent);
        Assert.AreEqual(HttpStatusCode.Gone, again.StatusCode);
    }

    [TestMethod]
    public async Task DatabaseUpsertPreservesPascalCaseSecretColumnsThroughAiurProtocolAndCanonicalizesLegacyCamelCase()
    {
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var user = new User { UserName = "db-upsert-casing-user", DisplayName = "DB Upsert Casing User" };
        db.Users.Add(user);
        DmsTestPermissions.Risk(db, user.Id, RiskLevel.High, request: true, automatic: true);
        var human = PersonalKey(db, user);
        var agent = DmsKeyAuthenticationHandler.CreateKey(machine: true);
        var target = new Machine { Name = "DB Upsert Casing Target", KeyHash = DmsKeyAuthenticationHandler.Hash(agent) };
        db.Machines.Add(target);
        await db.SaveChangesAsync();

        var containerId = new string('b', 64);
        var upsert = new DatabaseUpsertInput(
            null,
            "ollama_gateway",
            "OllamaProviders",
            ["Id"],
            new Dictionary<string, JsonElement>
            {
                ["Id"] = JsonSerializer.SerializeToElement(25),
                ["Name"] = JsonSerializer.SerializeToElement("aiursoft-agy")
            },
            SecretColumns: ["BearerToken", "APIKey"],
            Container: containerId);
        var upsertJson = OperationsWorkflows.DatabaseUpsert.Serialize(upsert);

        const string endpoint = "/api/v1/dms/database-secrets/upsert";
        const string bearerSecret = "cpa-secret-bearer-token-value";
        const string apiKeySecret = "cpa-secret-api-key-value";

        // 1. AiurProtocolClient (Newtonsoft CamelCasePropertyNamesContractResolver) must preserve exact dictionary key casing.
        var submission = new DatabaseUpsertSubmission(
            target.Id,
            "Add aiursoft-agy provider",
            upsertJson,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["BearerToken"] = bearerSecret,
                ["APIKey"] = apiKeySecret
            });
        var aiurWireJson = Newtonsoft.Json.JsonConvert.SerializeObject(
            submission,
            ProtocolSettings.JsonSettings);
        using var aiurAccepted = await PostRawJsonAsync(endpoint, human, aiurWireJson);
        Assert.AreEqual(HttpStatusCode.OK, aiurAccepted.StatusCode);

        var firstBox = await db.Lockboxes
            .Where(b => b.RequesterId == user.Id && b.Definition == OperationsWorkflows.DatabaseUpsert.Name)
            .OrderByDescending(b => b.CreatedAt)
            .FirstAsync();
        var firstTask = new WorkflowRun
        {
            ParentId = firstBox.WorkflowId,
            RootId = firstBox.WorkflowId!.Value,
            LockboxId = firstBox.Id,
            MachineId = target.Id,
            IsMachineTask = true,
            Definition = firstBox.Definition,
            Version = firstBox.Version,
            State = RunState.Running,
            Input = JsonSerializer.Deserialize<OperationRequest>(firstBox.Parameters)!.Input
        };
        db.WorkflowRuns.Add(firstTask);
        await db.SaveChangesAsync();

        using var firstTake = await PostAsync($"/api/agent/database-secrets/{firstTask.Id:D}/take", agent);
        Assert.AreEqual(HttpStatusCode.OK, firstTake.StatusCode);
        var firstPayload = await firstTake.Content.ReadFromJsonAsync<DatabaseUpsertSecretsPayload>();
        Assert.IsNotNull(firstPayload);
        Assert.AreEqual(bearerSecret, firstPayload.Secrets["BearerToken"]);
        Assert.AreEqual(apiKeySecret, firstPayload.Secrets["APIKey"]);

        // 2. Legacy CLIs that camelCased dictionary keys on the wire still work and are canonicalized to declared column casing.
        var legacyWireJson = JsonSerializer.Serialize(new
        {
            machineId = target.Id,
            reason = "Legacy CLI camelCase payload",
            upsertInputJson = upsertJson,
            secrets = new Dictionary<string, string>
            {
                ["bearerToken"] = bearerSecret + "-legacy",
                ["apiKey"] = apiKeySecret + "-legacy"
            }
        });
        using var legacyAccepted = await PostRawJsonAsync(endpoint, human, legacyWireJson);
        Assert.AreEqual(HttpStatusCode.OK, legacyAccepted.StatusCode);

        var secondBox = await db.Lockboxes
            .Where(b => b.RequesterId == user.Id && b.Id != firstBox.Id)
            .SingleAsync();
        var secondTask = new WorkflowRun
        {
            ParentId = secondBox.WorkflowId,
            RootId = secondBox.WorkflowId!.Value,
            LockboxId = secondBox.Id,
            MachineId = target.Id,
            IsMachineTask = true,
            Definition = secondBox.Definition,
            Version = secondBox.Version,
            State = RunState.Running,
            Input = JsonSerializer.Deserialize<OperationRequest>(secondBox.Parameters)!.Input
        };
        db.WorkflowRuns.Add(secondTask);
        await db.SaveChangesAsync();

        using var secondTake = await PostAsync($"/api/agent/database-secrets/{secondTask.Id:D}/take", agent);
        Assert.AreEqual(HttpStatusCode.OK, secondTake.StatusCode);
        var secondPayload = await secondTake.Content.ReadFromJsonAsync<DatabaseUpsertSecretsPayload>();
        Assert.IsNotNull(secondPayload);
        Assert.AreEqual(bearerSecret + "-legacy", secondPayload.Secrets["BearerToken"]);
        Assert.AreEqual(apiKeySecret + "-legacy", secondPayload.Secrets["APIKey"]);

        // 3. Duplicate case-insensitive keys in legacy or malformed payloads must be rejected.
        var duplicateWireJson = JsonSerializer.Serialize(new
        {
            machineId = target.Id,
            reason = "Duplicate case-insensitive keys",
            upsertInputJson = upsertJson,
            secrets = new Dictionary<string, string>
            {
                ["BearerToken"] = bearerSecret,
                ["bearerToken"] = apiKeySecret
            }
        });
        using var duplicateRejected = await PostRawJsonAsync(endpoint, human, duplicateWireJson);
        Assert.AreEqual(HttpStatusCode.BadRequest, duplicateRejected.StatusCode);
    }

    private static string PersonalKey(TemplateDbContext db, User user)
    {
        var key = DmsKeyAuthenticationHandler.CreateKey(machine: false);
        db.PersonalApiKeys.Add(new PersonalApiKey
        {
            UserId = user.Id, Name = "Fixture", KeyHash = DmsKeyAuthenticationHandler.Hash(key),
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        });
        return key;
    }

    private async Task<HttpResponseMessage> PostAsync(string path, string key, object? value = null, bool secure = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (secure) request.Headers.Add("X-Forwarded-Proto", "https");
        if (value != null) request.Content = JsonContent.Create(value);
        return await Http.SendAsync(request);
    }

    private async Task<HttpResponseMessage> PostRawJsonAsync(string path, string key, string json, bool secure = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (secure) request.Headers.Add("X-Forwarded-Proto", "https");
        request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        return await Http.SendAsync(request);
    }
}
