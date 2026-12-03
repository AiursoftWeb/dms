using System.Globalization;
using System.Text;
using Aiursoft.AiurProtocol.Services;
using Aiursoft.AlertCenter.SDK;
using Aiursoft.AlertCenter.SDK.Models;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DMS.Services.Dms;

public sealed class BoxSecretAlertSyncSignal
{
    private TaskCompletionSource _change = NewSignal();

    public Task Snapshot() => Volatile.Read(ref _change).Task;

    internal void Pulse() => Interlocked.Exchange(ref _change, NewSignal()).TrySetResult();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public interface IBoxSecretAlertClient
{
    Task<QueryIncidentsResponse> QueryAsync(QueryIncidentsRequest request, CancellationToken token);
    Task<CreateIncidentResponse> CreateAsync(CreateIncidentRequest request, CancellationToken token);
    Task<ChangeIncidentSeverityResponse> ChangeSeverityAsync(Guid id, ChangeIncidentSeverityRequest request, CancellationToken token);
    Task<MitigateIncidentResponse> MitigateAsync(Guid id, MitigateIncidentRequest request, CancellationToken token);
}

public sealed class AlertCenterBoxSecretClient(
    AiurProtocolClient http,
    IOptions<BoxSecretAlertOptions> options,
    ILogger<AlertCenterApiClient> logger) : IBoxSecretAlertClient
{
    private AlertCenterApiClient CreateClient()
    {
        var config = options.Value;
        if (!config.Enabled || !config.IsValid())
            throw new InvalidOperationException("Box secret AlertCenter sync is not enabled or configured.");
        return new AlertCenterApiClient(
            http,
            Options.Create(new AlertCenterApiOptions { Endpoint = config.Endpoint.TrimEnd('/') }),
            new StaticKeyProvider(config.ApiKey),
            logger);
    }

    public Task<QueryIncidentsResponse> QueryAsync(QueryIncidentsRequest request, CancellationToken token) =>
        CreateClient().QueryIncidentsAsync(request);

    public Task<CreateIncidentResponse> CreateAsync(CreateIncidentRequest request, CancellationToken token) =>
        CreateClient().CreateIncidentAsync(request);

    public Task<ChangeIncidentSeverityResponse> ChangeSeverityAsync(Guid id, ChangeIncidentSeverityRequest request, CancellationToken token) =>
        CreateClient().ChangeIncidentSeverityAsync(id, request);

    public Task<MitigateIncidentResponse> MitigateAsync(Guid id, MitigateIncidentRequest request, CancellationToken token) =>
        CreateClient().MitigateIncidentAsync(id, request);

    private sealed class StaticKeyProvider(string apiKey) : IAlertCenterApiKeyProvider
    {
        public ValueTask<string> GetApiKeyAsync() => ValueTask.FromResult(apiKey);
    }
}

public sealed class BoxSecretAlertSyncGate
{
    public SemaphoreSlim Gate { get; } = new(1, 1);
}

public sealed class BoxSecretAlertSynchronizer(
    BoxSecretAuditOverview overview,
    IBoxSecretAlertClient client,
    IOptions<BoxSecretAlertOptions> options,
    BoxSecretAlertSyncGate syncGate,
    ILogger<BoxSecretAlertSynchronizer> logger)
{
    public const string Source = "DMS.BoxSecretExpiry";

    private sealed record DesiredIncident(
        string DedupKey,
        string CycleKey,
        string Level,
        string Title,
        string Content,
        DateTime OccurredAtUtc,
        JObject Metadata);

    public Task SyncAsync(DateTime utcNow, CancellationToken token) =>
        SyncAsync(utcNow, options.Value, token);

    public async Task SyncAsync(DateTime utcNow, BoxSecretAlertOptions policy, CancellationToken token)
    {
        if (!policy.Enabled || !policy.IsValid())
            return;

        await syncGate.Gate.WaitAsync(token);
        try
        {
            var todayUtc = DateOnly.FromDateTime(utcNow);
            var snapshot = await overview.ReadAsync(todayUtc, policy, token);
            var desired = BuildDesiredIncidents(snapshot, policy);
            var auditedMachines = snapshot.AuditedMachines.Select(m => m.MachineId).ToHashSet();

            var incidents = await LoadIncidentsAsync(token);
            var owned = incidents
                .Where(item => string.Equals(item.Metadata.Value<string>("source"), Source, StringComparison.Ordinal))
                .ToList();

            var byDedupKey = owned.ToLookup(
                item => item.Metadata.Value<string>("dedupKey") ?? "",
                StringComparer.Ordinal);

            foreach (var target in desired.Values)
            {
                try
                {
                    var matching = byDedupKey[target.DedupKey]
                        .OrderBy(item => item.ReceivedAtUtc)
                        .ThenBy(item => item.IncidentId)
                        .ToList();
                    var active = matching.Where(item => string.Equals(item.Status, "new", StringComparison.Ordinal)).ToList();

                    if (active.Count == 0)
                    {
                        var alreadyMitigatedForSameCycle = matching.Any(item =>
                            string.Equals(item.Status, "mitigated", StringComparison.Ordinal) &&
                            string.Equals(item.Metadata.Value<string>("cycleKey"), target.CycleKey, StringComparison.Ordinal));
                        if (alreadyMitigatedForSameCycle)
                            continue;

                        await client.CreateAsync(new CreateIncidentRequest
                        {
                            ReportId = Guid.NewGuid(),
                            Title = target.Title,
                            Level = target.Level,
                            OccurredAtUtc = target.OccurredAtUtc,
                            Content = target.Content,
                            ReferenceUrl = "https://worknote.aiursoft.com/AlertRunbooks/DmsBoxSecretExpiration.html",
                            Metadata = target.Metadata
                        }, token);
                    }
                    else
                    {
                        var primary = active[0];
                        if (!string.Equals(primary.Level, target.Level, StringComparison.Ordinal))
                        {
                            await client.ChangeSeverityAsync(primary.IncidentId, new ChangeIncidentSeverityRequest
                            {
                                Version = primary.Version,
                                Level = target.Level,
                                Reason = target.Content
                            }, token);
                        }

                        foreach (var duplicate in active.Skip(1))
                        {
                            await client.MitigateAsync(duplicate.IncidentId, new MitigateIncidentRequest
                            {
                                Version = duplicate.Version,
                                Reason = $"Duplicate Box secret expiry incident; continuing in {primary.IncidentId}."
                            }, token);
                        }
                    }
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    logger.LogWarning("Box secret incident sync failed for {DedupKey} ({ErrorType}); will retry.", target.DedupKey, error.GetType().Name);
                }
            }

            foreach (var incident in owned)
            {
                if (!string.Equals(incident.Status, "new", StringComparison.Ordinal))
                    continue;
                var dedupKey = incident.Metadata.Value<string>("dedupKey");
                if (string.IsNullOrEmpty(dedupKey) || desired.ContainsKey(dedupKey))
                    continue;

                var hasMachineId = Guid.TryParse(incident.Metadata.Value<string>("machineId"), out var machineId);
                if (hasMachineId && snapshot.ActiveMachineIds.Contains(machineId) && !auditedMachines.Contains(machineId))
                    continue;

                try
                {
                    var reason = hasMachineId && !snapshot.ActiveMachineIds.Contains(machineId)
                        ? "The target machine is disabled or removed in DMS. Automatically mitigated; final resolution remains manual."
                        : $"Confirmed clear by the latest Box secret expiration audit (UTC {utcNow:O}). Automatically mitigated; final resolution remains manual.";
                    await client.MitigateAsync(incident.IncidentId, new MitigateIncidentRequest
                    {
                        Version = incident.Version,
                        Reason = reason
                    }, token);
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    logger.LogWarning("Box secret incident mitigation failed for {IncidentId} ({ErrorType}); will retry.", incident.IncidentId, error.GetType().Name);
                }
            }
        }
        finally
        {
            syncGate.Gate.Release();
        }
    }

    private static Dictionary<string, DesiredIncident> BuildDesiredIncidents(
        BoxSecretAuditSnapshot snapshot,
        BoxSecretAlertOptions policy)
    {
        var desired = new Dictionary<string, DesiredIncident>(StringComparer.Ordinal);
        var overviewUrl = string.IsNullOrWhiteSpace(policy.PublicOrigin)
            ? null
            : policy.PublicOrigin.TrimEnd('/') + "/Dms/BoxSecrets";

        foreach (var item in snapshot.Items)
        {
            if (item.Urgency is BoxSecretUrgency.ExpiredSev1 or BoxSecretUrgency.CriticalSev2
                or BoxSecretUrgency.UrgentSev3 or BoxSecretUrgency.WarningSev4)
            {
                var dedupKey = $"{item.MachineId:D}:expiry:{item.KeyName}";
                var days = item.DaysRemaining ?? 0;
                var timing = days switch
                {
                    < 0 => $"expired {-days} day{(-days == 1 ? "" : "s")} ago",
                    0 => "expires today",
                    1 => "expires in 1 day",
                    _ => $"expires in {days} days"
                };
                var rawTitle = $"[{item.RepositoryName}] {item.KeyName} {timing} ({item.ExpiresAt})";
                var content = BuildExpiryContent(item, timing, policy, overviewUrl);
                var metadata = new JObject
                {
                    ["source"] = Source,
                    ["dedupKey"] = dedupKey,
                    ["cycleKey"] = item.ExpiresAt ?? "",
                    ["kind"] = "expiry",
                    ["machineId"] = item.MachineId.ToString("D"),
                    ["machineName"] = item.MachineName,
                    ["repository"] = item.RepositoryName,
                    ["keyName"] = item.KeyName,
                    ["expiresAt"] = item.ExpiresAt ?? ""
                };
                desired[dedupKey] = new DesiredIncident(
                    dedupKey,
                    item.ExpiresAt ?? "",
                    item.AlertSeverity!,
                    Truncate(rawTitle, 200),
                    Truncate(content, 4000),
                    item.ObservedAtUtc.UtcDateTime,
                    metadata);
            }
            else if (item.Urgency == BoxSecretUrgency.InvalidMetadataSev3)
            {
                var dedupKey = $"{item.MachineId:D}:invalid:{item.KeyName}";
                var rawTitle = $"[{item.RepositoryName}] {item.KeyName} has invalid # @dms expiration metadata";
                var content = BuildInvalidContent(item, overviewUrl);
                var metadata = new JObject
                {
                    ["source"] = Source,
                    ["dedupKey"] = dedupKey,
                    ["cycleKey"] = "invalid",
                    ["kind"] = "invalid",
                    ["machineId"] = item.MachineId.ToString("D"),
                    ["machineName"] = item.MachineName,
                    ["repository"] = item.RepositoryName,
                    ["keyName"] = item.KeyName
                };
                desired[dedupKey] = new DesiredIncident(
                    dedupKey,
                    "invalid",
                    "sev3",
                    Truncate(rawTitle, 200),
                    Truncate(content, 4000),
                    item.ObservedAtUtc.UtcDateTime,
                    metadata);
            }
        }

        if (policy.AlertOnUnannotated)
        {
            foreach (var machine in snapshot.BoxMachines.Where(m => m.UnannotatedCount > 0))
            {
                var repoName = machine.RepositoryName ?? "Box";
                var dedupKey = $"{machine.MachineId:D}:unannotated";
                var rawTitle = $"[{repoName}] {machine.UnannotatedCount} Box secret{(machine.UnannotatedCount == 1 ? "" : "s")} missing expiration metadata";
                var content = BuildUnannotatedContent(machine, repoName, overviewUrl);
                var metadata = new JObject
                {
                    ["source"] = Source,
                    ["dedupKey"] = dedupKey,
                    ["cycleKey"] = "unannotated",
                    ["kind"] = "unannotated",
                    ["machineId"] = machine.MachineId.ToString("D"),
                    ["machineName"] = machine.MachineName,
                    ["repository"] = repoName
                };
                desired[dedupKey] = new DesiredIncident(
                    dedupKey,
                    "unannotated",
                    "sev4",
                    Truncate(rawTitle, 200),
                    Truncate(content, 4000),
                    machine.ObservedAtUtc.UtcDateTime,
                    metadata);
            }
        }

        return desired;
    }

    private static string BuildExpiryContent(
        BoxSecretOverviewItem item,
        string timing,
        BoxSecretAlertOptions policy,
        string? overviewUrl)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Machine: {item.MachineName} ({item.MachineId:D})");
        sb.AppendLine($"Repository: {item.RepositoryName}");
        sb.AppendLine($"Secret key: {item.KeyName} (Configured: {(item.Configured ? "Yes" : "No")})");
        sb.AppendLine($"Expires at (UTC): {item.ExpiresAt} ({timing})");
        if (!string.IsNullOrEmpty(item.UpdatedAt))
            sb.AppendLine($"Last metadata update (UTC): {item.UpdatedAt}");
        if (!string.IsNullOrEmpty(item.Note))
            sb.AppendLine($"Note: {item.Note}");
        sb.AppendLine($"Observed at (UTC): {item.ObservedAtUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}");
        sb.AppendLine();
        sb.AppendLine($"Severity policy: <= {policy.WarningDays}d sev4, <= {policy.UrgentDays}d sev3, <= {policy.CriticalDays}d sev2, expired >= {policy.ExpiredSev1Days}d sev1.");
        sb.AppendLine("Next steps: Renew the credential at its upstream provider and update it via DMS:");
        sb.AppendLine($"  dms machine box set-secret --machine-id {item.MachineId:D} --name {item.KeyName} --expires-at <YYYY-MM-DD> --reason \"Rotate {item.KeyName}\"");
        sb.AppendLine("Do not paste secret values into incident comments. After updating, DMS automatically re-audits and mitigates this incident; final resolution remains manual.");
        if (overviewUrl != null)
            sb.AppendLine($"Overview: {overviewUrl}");
        return sb.ToString().TrimEnd();
    }

    private static string BuildInvalidContent(BoxSecretOverviewItem item, string? overviewUrl)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Machine: {item.MachineName} ({item.MachineId:D})");
        sb.AppendLine($"Repository: {item.RepositoryName}");
        sb.AppendLine($"Secret key: {item.KeyName}");
        sb.AppendLine($"Observed at (UTC): {item.ObservedAtUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}");
        sb.AppendLine();
        sb.AppendLine("The # @dms metadata comment above this key in .env.prod could not be parsed, so expiration monitoring is blind for this key.");
        sb.AppendLine("Next steps: Repair the metadata comment without touching the secret value:");
        sb.AppendLine($"  dms machine box set-secret-meta --machine-id {item.MachineId:D} --name {item.KeyName} --expires-at <YYYY-MM-DD|never> --reason \"Fix metadata for {item.KeyName}\"");
        if (overviewUrl != null)
            sb.AppendLine($"Overview: {overviewUrl}");
        return sb.ToString().TrimEnd();
    }

    private static string BuildUnannotatedContent(BoxSecretMachineOverview machine, string repoName, string? overviewUrl)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Machine: {machine.MachineName} ({machine.MachineId:D})");
        sb.AppendLine($"Repository: {repoName}");
        sb.AppendLine($"Unannotated keys: {machine.UnannotatedCount} of {machine.TotalKeys}");
        sb.AppendLine($"Observed at (UTC): {machine.ObservedAtUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}");
        sb.AppendLine();
        var sample = machine.UnannotatedKeys.Take(30).ToArray();
        if (sample.Length > 0)
        {
            sb.AppendLine("Keys missing # @dms metadata:");
            foreach (var key in sample)
                sb.AppendLine($"  - {key}");
            if (machine.UnannotatedKeys.Count > sample.Length)
                sb.AppendLine($"  ... and {machine.UnannotatedKeys.Count - sample.Length} more.");
            sb.AppendLine();
        }
        sb.AppendLine("Next steps: Annotate these keys with expiration dates (or 'never' for non-expiring credentials):");
        sb.AppendLine($"  dms machine box set-secret-meta --machine-id {machine.MachineId:D} --file updates.json --reason \"Backfill Box secret expiration metadata\"");
        if (overviewUrl != null)
            sb.AppendLine($"Overview: {overviewUrl}");
        return sb.ToString().TrimEnd();
    }

    private async Task<List<IncidentDetails>> LoadIncidentsAsync(CancellationToken token)
    {
        var results = new List<IncidentDetails>();
        int? total = null;
        for (var page = 1; ; page++)
        {
            var response = await client.QueryAsync(new QueryIncidentsRequest
            {
                ActiveOnly = true,
                MetadataKey = "source",
                MetadataValue = Source,
                Page = page,
                PageSize = 100
            }, token);
            total ??= response.TotalCount;
            if (response.TotalCount != total || response.Page != page || response.PageSize != 100)
                throw new InvalidOperationException("AlertCenter incident pagination changed; will retry from a fresh snapshot.");
            results.AddRange(response.Items);
            if (results.Count >= total)
            {
                if (results.Count != total || results.Select(item => item.IncidentId).Distinct().Count() != results.Count)
                    throw new InvalidOperationException("AlertCenter incident pages overlap or have inconsistent totals.");
                return results;
            }
            if (response.Items.Count == 0)
                throw new InvalidOperationException("AlertCenter incident listing is incomplete.");
        }
    }

    private static string Truncate(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength];
}

public sealed class BoxSecretAlertSyncService(
    IServiceScopeFactory scopes,
    BoxSecretAlertSyncSignal signal,
    IOptions<BoxSecretAlertOptions> options,
    ILogger<BoxSecretAlertSyncService> logger) : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan CoalesceDelay = TimeSpan.FromMilliseconds(500);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
            return;

        while (!stoppingToken.IsCancellationRequested)
        {
            var wakeup = signal.Snapshot();
            try
            {
                using var scope = scopes.CreateScope();
                var synchronizer = scope.ServiceProvider.GetRequiredService<BoxSecretAlertSynchronizer>();
                await synchronizer.SyncAsync(DateTime.UtcNow, stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Box secret AlertCenter sync pass failed ({ErrorType}); will retry.", error.GetType().Name);
            }

            try
            {
                var delay = Task.Delay(SweepInterval, stoppingToken);
                var completed = await Task.WhenAny(wakeup, delay);
                if (completed == wakeup && !stoppingToken.IsCancellationRequested)
                    await Task.Delay(CoalesceDelay, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
