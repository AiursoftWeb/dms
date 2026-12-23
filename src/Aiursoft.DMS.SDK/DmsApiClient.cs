using Aiursoft.AiurProtocol;
using Aiursoft.AiurProtocol.Services;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.SDK;

public sealed class DmsApiClient(AiurProtocolClient http, string endpoint, string key)
{
    public DmsArtifactClient Artifacts => new(endpoint, key);
    private AiurApiEndpoint Endpoint(string route, object? query = null) => new(endpoint.TrimEnd('/'), "/api/v1/dms/" + route, query ?? new { });
    private IDictionary<string, string> Headers => new Dictionary<string, string> { ["Authorization"] = "Bearer " + key };
    public Task<AgentReleasesResponse> AgentReleasesAsync() => http.Get<AgentReleasesResponse>(new AiurApiEndpoint(endpoint.TrimEnd('/'), "/agent/releases", new { }), autoRetry: false);
    public Task<DmsResponse> IssueJoinKeyAsync(JoinKeyInput input) => http.Post<DmsResponse>(Endpoint("access/join-keys"), new AiurApiPayload(input), BodyFormat.HttpJsonBody, autoRetry: false, headers: Headers);
    public Task<DmsResponse> JoinKeysAsync() => http.Get<DmsResponse>(Endpoint("access/join-keys"), autoRetry: false, headers: Headers);
    public Task<DmsResponse> RevokeJoinKeyAsync(Guid id) => http.Http<DmsResponse>(Endpoint($"access/join-keys/{id}"), new AiurApiPayload(new { }), HttpMethod.Delete, BodyFormat.HttpJsonBody, autoRetry: false, headers: Headers);
    public Task<DmsResponse> EnrollmentsAsync() => http.Get<DmsResponse>(Endpoint("access/enrollments"), autoRetry: false, headers: Headers);
    public Task<DmsResponse> CurrentUserAsync() => http.Get<DmsResponse>(Endpoint("access/identity"), headers: Headers);
    public Task<DmsResponse> AccessAsync() => http.Get<DmsResponse>(Endpoint("access"), headers: Headers);
    public Task<DmsResponse> IssueAgentKeyAsync(Guid id) => http.Post<DmsResponse>(Endpoint($"access/machines/{id}/key"), new AiurApiPayload(new { }), BodyFormat.HttpJsonBody, autoRetry: false, headers: Headers);
    public Task<DmsResponse> SubmitAsync(OperationRequest request) => http.Post<DmsResponse>(Endpoint("lockboxes"), new AiurApiPayload(request), BodyFormat.HttpJsonBody, autoRetry: false, headers: Headers);
    public Task<DmsResponse> SubmitAsync<TInput, TResult>(WorkflowDefinition<TInput, TResult> definition,
        TInput input, string reason, IEnumerable<Guid>? machines = null, bool allMachines = false,
        Guid? requestId = null) => SubmitAsync(definition.Request(input, reason, machines, allMachines, requestId));
    public Task<DmsResponse> SetBoxSecretAsync(BoxSecretSubmission submission)
    {
        RequireSecretHttps();
        return http.Post<DmsResponse>(Endpoint("box-secrets/set"), new AiurApiPayload(submission),
            BodyFormat.HttpJsonBody, autoRetry: false, headers: Headers);
    }

    public Task<DmsResponse> RevealBoxSecretAsync(LockboxId id)
    {
        RequireSecretHttps();
        return http.Post<DmsResponse>(Endpoint($"box-secrets/{id.Value:D}/reveal"), new AiurApiPayload(new { }),
            BodyFormat.HttpJsonBody, autoRetry: false, headers: Headers);
    }

    public Task<DmsResponse> SubmitDatabaseUpsertAsync(DatabaseUpsertSubmission submission)
    {
        RequireSecretHttps("Database secret transfer requires an HTTPS Controller.");
        return http.Post<DmsResponse>(Endpoint("database-secrets/upsert"), new AiurApiPayload(submission),
            BodyFormat.HttpJsonBody, autoRetry: false, headers: Headers);
    }

    public Task<DmsResponse> BoxSecretMetadataAsync(LockboxId id) =>
        http.Get<DmsResponse>(Endpoint($"lockboxes/{id}/box-secret-metadata"), autoRetry: false, headers: Headers);

    private void RequireSecretHttps(string message = "Box secret transfer requires an HTTPS Controller.")
    {
        if (new Uri(endpoint).Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException(message);
    }

    public Task<DmsResponse> ListLockboxesAsync(int page = 0, DecisionState? decision = null) => http.Get<DmsResponse>(Endpoint("lockboxes", new { page, decision }), headers: Headers);
    public Task<DmsResponse> GetLockboxAsync(LockboxId id) => http.Get<DmsResponse>(Endpoint($"lockboxes/{id}"), headers: Headers);
    public Task<DmsResponse> LockboxStatusAsync(LockboxId id) => http.Get<DmsResponse>(Endpoint($"lockboxes/{id}/status"), headers: Headers);
    public Task<DmsResponse> LockboxStatusAsync(LockboxId id, bool includeDefinition) =>
        includeDefinition
            ? http.Get<DmsResponse>(Endpoint($"lockboxes/{id}/status", new { includeDefinition }), headers: Headers)
            : LockboxStatusAsync(id);
    public Task<DmsResponse> WaitForOpenResultAsync(LockboxId id) =>
        http.Get<DmsResponse>(Endpoint($"lockboxes/{id}/result"), autoRetry: false, headers: Headers);
    public Task<DmsResponse> WaitForClickHouseResultAsync(LockboxId id) =>
        http.Get<DmsResponse>(Endpoint($"lockboxes/{id}/clickhouse-result"), autoRetry: false, headers: Headers);
    public Task<DmsResponse> WithdrawAsync(LockboxId id) => http.Post<DmsResponse>(Endpoint($"lockboxes/{id}/withdraw"), new AiurApiPayload(new { }), BodyFormat.HttpJsonBody, autoRetry: false, headers: Headers);
    public Task<DmsResponse> CreateSshStepUpChallengeAsync(LockboxId id, Guid? keyId = null, string? publicKey = null) =>
        http.Post<DmsResponse>(Endpoint($"lockboxes/{id}/step-up/ssh/challenge"),
            new AiurApiPayload(new { KeyId = keyId, PublicKey = publicKey }),
            BodyFormat.HttpJsonBody, autoRetry: false, headers: Headers);
    public Task<DmsResponse> DecideAsync(LockboxId id, bool approve, string reason) =>
        DecideAsync(id, approve, reason, stepUpChallengeId: null, stepUpSignature: null);
    public Task<DmsResponse> DecideAsync(LockboxId id, bool approve, string reason, Guid? stepUpChallengeId, string? stepUpSignature)
    {
        var payload = stepUpChallengeId.HasValue
            ? new AiurApiPayload(new { Approve = approve, Reason = reason, StepUpChallengeId = stepUpChallengeId, StepUpSignature = stepUpSignature })
            : new AiurApiPayload(new { Approve = approve, Reason = reason });
        return http.Post<DmsResponse>(Endpoint($"lockboxes/{id}/decision"), payload, BodyFormat.HttpJsonBody, autoRetry: false, headers: Headers);
    }
    public Task<DmsResponse> GetWorkflowAsync(Guid id) => http.Get<DmsResponse>(Endpoint($"operations/{id}"), headers: Headers);
    public Task<DmsResponse> FilesystemResultAsync(Guid id) => http.Get<DmsResponse>(Endpoint($"operations/{id}/result"), autoRetry: false, headers: Headers);
    public Task<DmsResponse> ListDefinitionsAsync() => http.Get<DmsResponse>(Endpoint("workflow-definitions"), headers: Headers);
    public Task<DmsResponse> AuditEventsAsync(WorkflowAuditQuery query) => http.Get<DmsResponse>(Endpoint("audit-events", query), autoRetry: false, headers: Headers);
    public Task<DmsResponse> LockboxHistoryAsync(HistoryQuery query) => http.Get<DmsResponse>(Endpoint("lockbox-history", query), autoRetry: false, headers: Headers);
    public Task<DmsResponse> WorkflowHistoryAsync(HistoryQuery query) => http.Get<DmsResponse>(Endpoint("workflow-history", query), autoRetry: false, headers: Headers);
    public Task<DmsResponse> CallstackAsync(Guid id) => http.Get<DmsResponse>(Endpoint($"operations/{id}/callstack"), headers: Headers);
    public Task<DmsResponse> TraceAsync(Guid id, int skip) => TraceAsync(id, skip, recursive: false);

    public Task<DmsResponse> TraceAsync(Guid id, int skip, bool recursive) =>
        http.Get<DmsResponse>(Endpoint($"operations/{id}/trace", new { skip, recursive }), autoRetry: false, headers: Headers);
}
