using Aiursoft.AiurProtocol.Services;
using Aiursoft.AlertCenter.SDK;
using Aiursoft.AlertCenter.SDK.Models;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DMS.Services.Dms;

public sealed class AuthentikSecurityDriftAlertSyncSignal
{
    private TaskCompletionSource _change = NewSignal();

    public Task Snapshot() => Volatile.Read(ref _change).Task;

    internal void Pulse() => Interlocked.Exchange(ref _change, NewSignal()).TrySetResult();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public interface IAuthentikDriftAlertClient
{
    Task<QueryIncidentsResponse> QueryAsync(QueryIncidentsRequest request, CancellationToken token);
    Task<CreateIncidentResponse> CreateAsync(CreateIncidentRequest request, CancellationToken token);
    Task<ChangeIncidentSeverityResponse> ChangeSeverityAsync(Guid id, ChangeIncidentSeverityRequest request, CancellationToken token);
    Task<MitigateIncidentResponse> MitigateAsync(Guid id, MitigateIncidentRequest request, CancellationToken token);
}

public sealed class AlertCenterAuthentikDriftClient(
    AiurProtocolClient http,
    IOptions<AuthentikSecurityDriftOptions> options,
    ILogger<AlertCenterApiClient> logger) : IAuthentikDriftAlertClient
{
    private AlertCenterApiClient CreateClient()
    {
        var config = options.Value;
        if (!config.Enabled || !config.IsValid())
            throw new InvalidOperationException("Authentik security drift AlertCenter sync is not enabled or configured.");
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

public sealed class AuthentikSecurityDriftAlertSyncGate
{
    public SemaphoreSlim Gate { get; } = new(1, 1);
}

public sealed class AuthentikSecurityDriftAlertSynchronizer(
    AuthentikSecurityDriftOverview overview,
    IAuthentikDriftAlertClient client,
    IOptions<AuthentikSecurityDriftOptions> options,
    AuthentikSecurityDriftAlertSyncGate syncGate,
    ILogger<AuthentikSecurityDriftAlertSynchronizer> logger)
{
    public const string Source = "DMS.AuthentikSecurityDrift";

    public Task SyncAsync(DateTime utcNow, CancellationToken token) =>
        SyncAsync(utcNow, options.Value, token);

    public async Task SyncAsync(DateTime utcNow, AuthentikSecurityDriftOptions policy, CancellationToken token)
    {
        if (!policy.Enabled || !policy.IsValid())
            return;

        await syncGate.Gate.WaitAsync(token);
        try
        {
            var snapshot = await overview.ReadAsync(utcNow, policy, token);
            if (policy.HasTargetMachineAllowlist && snapshot.TargetedMachineIds.Count == 0)
            {
                logger.LogWarning("Authentik security drift target allowlist matched 0 active DMS machines; skipping out-of-scope auto-mitigation (Fail-Closed).");
            }

            var desired = new Dictionary<string, (Guid MachineId, string MachineName, DateTimeOffset ObservedAtUtc, AuthentikDriftFinding Finding)>(StringComparer.Ordinal);
            var healthyAuthentikMachines = new HashSet<Guid>();

            foreach (var machine in snapshot.Machines)
            {
                if (!machine.HasAuthentikDatabase)
                    continue;

                if (machine.AuditHealthy)
                    healthyAuthentikMachines.Add(machine.MachineId);

                foreach (var finding in machine.Findings)
                {
                    desired[finding.DedupKey] = (
                        machine.MachineId,
                        machine.MachineName,
                        machine.ObservedAtUtc ?? new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc)),
                        finding);
                }
            }

            var incidents = await LoadIncidentsAsync(token);
            var owned = incidents
                .Where(item => string.Equals(item.Metadata.Value<string>("source"), Source, StringComparison.Ordinal))
                .ToList();

            var byDedupKey = owned.ToLookup(
                item => item.Metadata.Value<string>("dedupKey") ?? "",
                StringComparer.Ordinal);

            // 1. Create or maintain active incidents for every current drift violation.
            foreach (var (dedupKey, target) in desired)
            {
                try
                {
                    var matching = byDedupKey[dedupKey]
                        .OrderBy(item => item.ReceivedAtUtc)
                        .ThenBy(item => item.IncidentId)
                        .ToList();
                    var active = matching.Where(item => string.Equals(item.Status, "new", StringComparison.Ordinal)).ToList();

                    if (active.Count == 0)
                    {
                        var metadata = new JObject
                        {
                            ["source"] = Source,
                            ["dedupKey"] = dedupKey,
                            ["machineId"] = target.MachineId.ToString("D"),
                            ["machineName"] = target.MachineName,
                            ["authentikHost"] = policy.AuthentikHostLabel(),
                            ["violationCount"] = target.Finding.Violations.Count
                        };

                        await client.CreateAsync(new CreateIncidentRequest
                        {
                            ReportId = Guid.NewGuid(),
                            Title = target.Finding.Title,
                            Level = target.Finding.Severity,
                            OccurredAtUtc = target.ObservedAtUtc.UtcDateTime,
                            Content = target.Finding.Summary,
                            InvestigateUrl = target.Finding.InvestigateUrl,
                            ReferenceUrl = target.Finding.ReferenceUrl,
                            Metadata = metadata
                        }, token);
                    }
                    else
                    {
                        var primary = active[0];
                        if (!string.Equals(primary.Level, target.Finding.Severity, StringComparison.Ordinal))
                        {
                            await client.ChangeSeverityAsync(primary.IncidentId, new ChangeIncidentSeverityRequest
                            {
                                Version = primary.Version,
                                Level = target.Finding.Severity,
                                Reason = target.Finding.Summary
                            }, token);
                        }

                        foreach (var duplicate in active.Skip(1))
                        {
                            await client.MitigateAsync(duplicate.IncidentId, new MitigateIncidentRequest
                            {
                                Version = duplicate.Version,
                                Reason = $"Duplicate Authentik security drift incident; continuing in {primary.IncidentId}."
                            }, token);
                        }
                    }
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    logger.LogWarning("Authentik drift incident sync failed for {DedupKey} ({ErrorType}); will retry.", dedupKey, error.GetType().Name);
                }
            }

            // 2. Fail-Closed Auto-Mitigate: ONLY mitigate when latest audit positively confirmed healthy & clear.
            foreach (var incident in owned)
            {
                if (!string.Equals(incident.Status, "new", StringComparison.Ordinal))
                    continue;

                var dedupKey = incident.Metadata.Value<string>("dedupKey");
                if (string.IsNullOrEmpty(dedupKey) || desired.ContainsKey(dedupKey))
                    continue;

                if (!Guid.TryParse(incident.Metadata.Value<string>("machineId"), out var machineId))
                    continue;

                // Strict Fail-Closed: if the machine is still active and in scope, require a fresh Succeeded audit with HasAuthentikDatabase=true.
                // If an explicit allowlist is configured and matches at least one active machine (typo guard),
                // active incidents for machines outside the allowlist are safely auto-mitigated.
                var machineRemoved = !snapshot.ActiveMachineIds.Contains(machineId);
                var machineExcludedByAllowlist = !machineRemoved
                    && policy.HasTargetMachineAllowlist
                    && snapshot.TargetedMachineIds.Count > 0
                    && !snapshot.TargetedMachineIds.Contains(machineId);
                if (!machineRemoved && !machineExcludedByAllowlist && !healthyAuthentikMachines.Contains(machineId))
                    continue;

                try
                {
                    var reason = machineRemoved
                        ? "The target machine is disabled or removed in DMS. Automatically mitigated; final resolution remains manual."
                        : machineExcludedByAllowlist
                            ? "The target machine is excluded by the configured AuthentikSecurityDriftAlerts target allowlist. Automatically mitigated; final resolution remains manual."
                            : $"Confirmed compliant by the latest Authentik security drift baseline audit (UTC {utcNow:O}). Automatically mitigated; final resolution remains manual.";
                    await client.MitigateAsync(incident.IncidentId, new MitigateIncidentRequest
                    {
                        Version = incident.Version,
                        Reason = reason
                    }, token);
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    logger.LogWarning("Authentik drift incident mitigation failed for {IncidentId} ({ErrorType}); will retry.", incident.IncidentId, error.GetType().Name);
                }
            }
        }
        finally
        {
            syncGate.Gate.Release();
        }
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
}

public sealed class AuthentikSecurityDriftAlertSyncService(
    IServiceScopeFactory scopes,
    AuthentikSecurityDriftAlertSyncSignal signal,
    IOptions<AuthentikSecurityDriftOptions> options,
    ILogger<AuthentikSecurityDriftAlertSyncService> logger) : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(15);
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
                var synchronizer = scope.ServiceProvider.GetRequiredService<AuthentikSecurityDriftAlertSynchronizer>();
                await synchronizer.SyncAsync(DateTime.UtcNow, stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Authentik security drift AlertCenter sync pass failed ({ErrorType}); will retry.", error.GetType().Name);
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
