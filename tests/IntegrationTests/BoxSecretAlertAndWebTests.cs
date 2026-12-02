using System.Globalization;
using System.Net;
using System.Text.Json;
using Aiursoft.AlertCenter.SDK.Models;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.Services.Dms;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DMS.Tests.IntegrationTests;

[TestClass]
public sealed class BoxSecretAlertAndWebTests : TestBase
{
    [TestMethod]
    [DataRow(31, BoxSecretUrgency.HealthyDated, null)]
    [DataRow(30, BoxSecretUrgency.WarningSev4, "sev4")]
    [DataRow(8, BoxSecretUrgency.WarningSev4, "sev4")]
    [DataRow(7, BoxSecretUrgency.UrgentSev3, "sev3")]
    [DataRow(4, BoxSecretUrgency.UrgentSev3, "sev3")]
    [DataRow(3, BoxSecretUrgency.CriticalSev2, "sev2")]
    [DataRow(0, BoxSecretUrgency.CriticalSev2, "sev2")]
    [DataRow(-6, BoxSecretUrgency.CriticalSev2, "sev2")]
    [DataRow(-7, BoxSecretUrgency.ExpiredSev1, "sev1")]
    [DataRow(-30, BoxSecretUrgency.ExpiredSev1, "sev1")]
    public void SeverityLadderMatchesExactBoundaries(int daysRemaining, BoxSecretUrgency expectedUrgency, string? expectedSeverity)
    {
        var policy = new BoxSecretAlertOptions();
        var (urgency, severity) = BoxSecretAuditOverview.ClassifyDated(daysRemaining, policy);
        Assert.AreEqual(expectedUrgency, urgency);
        Assert.AreEqual(expectedSeverity, severity);
    }

    [TestMethod]
    public async Task AlertSynchronizerCreatesEscalatesAndMitigatesWithoutResolving()
    {
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var overview = scope.ServiceProvider.GetRequiredService<BoxSecretAuditOverview>();

        var boxMachine = new Machine { Name = "box-global", KeyHash = "hash-global" };
        var disabledMachine = new Machine { Name = "box-old", KeyHash = "hash-old", Disabled = true };
        var unauditedMachine = new Machine { Name = "box-unaudited", KeyHash = "hash-unaudited" };
        db.Machines.AddRange(boxMachine, disabledMachine, unauditedMachine);

        var initialAudit = new BoxSecretAuditResult(
            HasBoxEnv: true,
            RepositoryName: "BoxForGlobal",
            ObservedAtUtc: new DateTimeOffset(2026, 12, 2, 1, 0, 0, TimeSpan.Zero),
            TotalKeys: 6,
            ConfiguredKeys: 6,
            NeverExpiresCount: 1,
            DatedCount: 3,
            UnannotatedCount: 1,
            InvalidCount: 1,
            DatedKeys:
            [
                new BoxSecretAuditItem("KEY_SOON", true, "2026-12-10", "2026-09-01", "Renew at https://example.com"),
                new BoxSecretAuditItem("KEY_EXPIRED_LONG", true, "2026-11-25", "2026-01-01"),
                new BoxSecretAuditItem("KEY_HEALTHY", true, "2027-06-01", "2026-12-01")
            ],
            UnannotatedKeys: ["KEY_LEGACY"],
            InvalidKeys: ["KEY_MALFORMED"]);

        db.WorkflowRuns.Add(new WorkflowRun
        {
            MachineId = boxMachine.Id,
            RootId = Guid.NewGuid(),
            IsMachineTask = true,
            Definition = WorkflowNames.BoxAuditSecretExpiry,
            Version = "1",
            State = RunState.Succeeded,
            CreatedAt = new DateTime(2026, 12, 2, 1, 0, 0, DateTimeKind.Utc),
            FinishedAt = new DateTime(2026, 12, 2, 1, 0, 2, DateTimeKind.Utc),
            Result = JsonSerializer.Serialize(initialAudit)
        });
        await db.SaveChangesAsync();

        var fakeClient = new FakeAlertCenterClient();
        // Pre-seed an active incident on the disabled machine (should be mitigated) and on unaudited machine (must NOT be mitigated).
        fakeClient.Seed(new IncidentDetails
        {
            IncidentId = Guid.NewGuid(),
            ReportId = Guid.NewGuid(),
            Title = "Old machine secret",
            Level = "sev3",
            Status = "new",
            Version = Guid.NewGuid(),
            ReceivedAtUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            Metadata = new JObject
            {
                ["source"] = BoxSecretAlertSynchronizer.Source,
                ["dedupKey"] = $"{disabledMachine.Id:D}:expiry:OLD_KEY",
                ["cycleKey"] = "2026-12-05",
                ["machineId"] = disabledMachine.Id.ToString("D")
            }
        });
        var unauditedIncidentId = Guid.NewGuid();
        fakeClient.Seed(new IncidentDetails
        {
            IncidentId = unauditedIncidentId,
            ReportId = Guid.NewGuid(),
            Title = "Unaudited machine secret",
            Level = "sev3",
            Status = "new",
            Version = Guid.NewGuid(),
            ReceivedAtUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            Metadata = new JObject
            {
                ["source"] = BoxSecretAlertSynchronizer.Source,
                ["dedupKey"] = $"{unauditedMachine.Id:D}:expiry:PENDING_KEY",
                ["cycleKey"] = "2026-12-05",
                ["machineId"] = unauditedMachine.Id.ToString("D")
            }
        });

        var policy = new BoxSecretAlertOptions
        {
            Enabled = true,
            Endpoint = "https://alert.example.test",
            ApiKey = "test-api-key",
            PublicOrigin = "https://dms.example.test",
            AlertOnUnannotated = false
        };
        var sync = new BoxSecretAlertSynchronizer(
            overview, fakeClient, Options.Create(policy), new BoxSecretAlertSyncGate(), NullLogger<BoxSecretAlertSynchronizer>.Instance);

        // Pass 1 (2026-12-02):
        // - KEY_SOON (8d left) -> sev4
        // - KEY_EXPIRED_LONG (-7d) -> sev1
        // - KEY_MALFORMED -> sev3
        // - KEY_HEALTHY -> no incident
        // - KEY_LEGACY -> no incident (AlertOnUnannotated=false)
        // - disabledMachine -> mitigated
        // - unauditedMachine -> untouched (still new)
        await sync.SyncAsync(new DateTime(2026, 12, 2, 1, 5, 0, DateTimeKind.Utc), policy, CancellationToken.None);

        var activeByKey = fakeClient.Incidents
            .Where(i => i.Status == "new")
            .ToDictionary(i => i.Metadata.Value<string>("dedupKey")!);
        Assert.AreEqual("sev4", activeByKey[$"{boxMachine.Id:D}:expiry:KEY_SOON"].Level);
        Assert.AreEqual("sev1", activeByKey[$"{boxMachine.Id:D}:expiry:KEY_EXPIRED_LONG"].Level);
        Assert.AreEqual("sev3", activeByKey[$"{boxMachine.Id:D}:invalid:KEY_MALFORMED"].Level);
        Assert.IsFalse(activeByKey.ContainsKey($"{boxMachine.Id:D}:expiry:KEY_HEALTHY"));
        Assert.IsFalse(activeByKey.ContainsKey($"{boxMachine.Id:D}:unannotated"));
        Assert.IsFalse(activeByKey.ContainsKey($"{disabledMachine.Id:D}:expiry:OLD_KEY"));
        Assert.IsTrue(activeByKey.ContainsKey($"{unauditedMachine.Id:D}:expiry:PENDING_KEY"));
        Assert.AreEqual("mitigated", fakeClient.Incidents.Single(i => i.Metadata.Value<string>("dedupKey") == $"{disabledMachine.Id:D}:expiry:OLD_KEY").Status);

        // Pass 2 (same day): idempotent, zero additional API writes.
        var writesBefore = fakeClient.WriteCount;
        await sync.SyncAsync(new DateTime(2026, 12, 2, 2, 0, 0, DateTimeKind.Utc), policy, CancellationToken.None);
        Assert.AreEqual(writesBefore, fakeClient.WriteCount);

        // Pass 3 (next day, 2026-12-03): KEY_SOON now has 7 days remaining -> escalates sev4 -> sev3 without creating duplicate.
        await sync.SyncAsync(new DateTime(2026, 12, 3, 1, 0, 0, DateTimeKind.Utc), policy, CancellationToken.None);
        var soonIncidents = fakeClient.Incidents.Where(i => i.Metadata.Value<string>("dedupKey") == $"{boxMachine.Id:D}:expiry:KEY_SOON").ToList();
        Assert.HasCount(1, soonIncidents);
        Assert.AreEqual("sev3", soonIncidents[0].Level);

        // Pass 4 (2026-12-07): KEY_SOON has 3 days remaining -> escalates sev3 -> sev2.
        await sync.SyncAsync(new DateTime(2026, 12, 7, 1, 0, 0, DateTimeKind.Utc), policy, CancellationToken.None);
        Assert.AreEqual("sev2", soonIncidents[0].Level);

        // Pass 5 (2026-12-17): KEY_SOON expired 7 days ago -> escalates sev2 -> sev1.
        await sync.SyncAsync(new DateTime(2026, 12, 17, 1, 0, 0, DateTimeKind.Utc), policy, CancellationToken.None);
        Assert.AreEqual("sev1", soonIncidents[0].Level);

        // Pass 6: Enable AlertOnUnannotated -> creates 1 aggregated sev4 incident.
        policy.AlertOnUnannotated = true;
        await sync.SyncAsync(new DateTime(2026, 12, 17, 1, 10, 0, DateTimeKind.Utc), policy, CancellationToken.None);
        var unannotatedIncident = fakeClient.Incidents.Single(i => i.Metadata.Value<string>("dedupKey") == $"{boxMachine.Id:D}:unannotated");
        Assert.AreEqual("sev4", unannotatedIncident.Level);
        Assert.AreEqual("new", unannotatedIncident.Status);

        // Pass 7: Secret renewed & malformed fixed -> new audit run lands -> all resolved keys auto-mitigated!
        var renewedAudit = new BoxSecretAuditResult(
            HasBoxEnv: true,
            RepositoryName: "BoxForGlobal",
            ObservedAtUtc: new DateTimeOffset(2026, 12, 17, 2, 0, 0, TimeSpan.Zero),
            TotalKeys: 6,
            ConfiguredKeys: 6,
            NeverExpiresCount: 3,
            DatedCount: 3,
            UnannotatedCount: 0,
            InvalidCount: 0,
            DatedKeys:
            [
                new BoxSecretAuditItem("KEY_SOON", true, "2027-06-17", "2026-12-17", "Renewed"),
                new BoxSecretAuditItem("KEY_EXPIRED_LONG", true, "2027-06-17", "2026-12-17"),
                new BoxSecretAuditItem("KEY_HEALTHY", true, "2027-06-01", "2026-12-01")
            ],
            UnannotatedKeys: [],
            InvalidKeys: []);

        db.WorkflowRuns.Add(new WorkflowRun
        {
            MachineId = boxMachine.Id,
            RootId = Guid.NewGuid(),
            IsMachineTask = true,
            Definition = WorkflowNames.BoxAuditSecretExpiry,
            Version = "1",
            State = RunState.Succeeded,
            CreatedAt = new DateTime(2026, 12, 17, 2, 0, 0, DateTimeKind.Utc),
            FinishedAt = new DateTime(2026, 12, 17, 2, 0, 2, DateTimeKind.Utc),
            Result = JsonSerializer.Serialize(renewedAudit)
        });
        await db.SaveChangesAsync();

        await sync.SyncAsync(new DateTime(2026, 12, 17, 2, 1, 0, DateTimeKind.Utc), policy, CancellationToken.None);
        foreach (var incident in fakeClient.Incidents.Where(i => i.IncidentId != unauditedIncidentId))
            Assert.AreEqual("mitigated", incident.Status, $"Expected {incident.Title} to be mitigated.");

        // Pass 8: Next renewal cycle (2027-06-01 -> 16 days before 2027-06-17) creates a fresh sev4 incident for KEY_SOON even while old mitigated incident exists.
        await sync.SyncAsync(new DateTime(2027, 6, 1, 1, 0, 0, DateTimeKind.Utc), policy, CancellationToken.None);
        var nextCycleIncidents = fakeClient.Incidents
            .Where(i => i.Metadata.Value<string>("dedupKey") == $"{boxMachine.Id:D}:expiry:KEY_SOON")
            .ToList();
        Assert.HasCount(2, nextCycleIncidents);
        Assert.IsTrue(nextCycleIncidents.Any(i => i.Status == "new" && i.Level == "sev4" && i.Metadata.Value<string>("cycleKey") == "2027-06-17"));
    }

    [TestMethod]
    public async Task WebOverviewRequiresPermissionAndDisplaysSecretsOrderedByUrgency()
    {
        Assert.AreEqual(HttpStatusCode.Found, (await Http.GetAsync("/Dms/BoxSecrets")).StatusCode);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var machine = new Machine { Name = "BoxWebTarget", KeyHash = "hash-web-target" };
            db.Machines.Add(machine);

            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var audit = new BoxSecretAuditResult(
                HasBoxEnv: true,
                RepositoryName: "BoxForProart",
                ObservedAtUtc: DateTimeOffset.UtcNow,
                TotalKeys: 4,
                ConfiguredKeys: 4,
                NeverExpiresCount: 1,
                DatedCount: 2,
                UnannotatedCount: 1,
                InvalidCount: 0,
                DatedKeys:
                [
                    new BoxSecretAuditItem("OK_LATER_KEY", true, today.AddDays(90).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "Plenty of time"),
                    new BoxSecretAuditItem("URGENT_EXPIRED_KEY", true, today.AddDays(-10).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), today.AddDays(-100).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "Renew immediately")
                ],
                UnannotatedKeys: ["LEGACY_UNANNOTATED_KEY"],
                InvalidKeys: []);

            db.WorkflowRuns.Add(new WorkflowRun
            {
                MachineId = machine.Id,
                RootId = Guid.NewGuid(),
                IsMachineTask = true,
                Definition = WorkflowNames.BoxAuditSecretExpiry,
                Version = "1",
                State = RunState.Succeeded,
                CreatedAt = DateTime.UtcNow,
                FinishedAt = DateTime.UtcNow,
                Result = JsonSerializer.Serialize(audit)
            });
            await db.SaveChangesAsync();
        }

        await LoginAsAdmin();
        var response = await Http.GetAsync("/Dms/BoxSecrets");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        StringAssert.Contains(html, "BoxWebTarget");
        StringAssert.Contains(html, "BoxForProart");
        StringAssert.Contains(html, "URGENT_EXPIRED_KEY");
        StringAssert.Contains(html, "OK_LATER_KEY");
        StringAssert.Contains(html, "LEGACY_UNANNOTATED_KEY");
        StringAssert.Contains(html, "Sev1 Expired");
        Assert.IsLessThan(
            html.IndexOf("OK_LATER_KEY", StringComparison.Ordinal),
            html.IndexOf("URGENT_EXPIRED_KEY", StringComparison.Ordinal),
            "Sev1 expired key must appear before healthy key.");

        var attentionOnly = await Http.GetStringAsync("/Dms/BoxSecrets?filter=attention");
        StringAssert.Contains(attentionOnly, "URGENT_EXPIRED_KEY");
        Assert.DoesNotContain("OK_LATER_KEY", attentionOnly);

        var badFilter = await Http.GetAsync("/Dms/BoxSecrets?filter=bogus");
        Assert.AreEqual(HttpStatusCode.BadRequest, badFilter.StatusCode);

        await RegisterAndLoginAsync();
        Assert.AreEqual(HttpStatusCode.Found, (await Http.GetAsync("/Dms/BoxSecrets")).StatusCode);
    }

    private sealed class FakeAlertCenterClient : IBoxSecretAlertClient
    {
        public List<IncidentDetails> Incidents { get; } = [];
        public int WriteCount { get; private set; }

        public void Seed(IncidentDetails incident) => Incidents.Add(incident);

        public Task<QueryIncidentsResponse> QueryAsync(QueryIncidentsRequest request, CancellationToken token)
        {
            var filtered = Incidents.Where(item =>
                (!request.ActiveOnly || item.Status is "new" or "mitigated") &&
                (string.IsNullOrEmpty(request.MetadataKey) ||
                 string.Equals(item.Metadata.Value<string>(request.MetadataKey), request.MetadataValue, StringComparison.Ordinal)))
                .ToList();
            var skip = (request.Page - 1) * request.PageSize;
            var pageItems = filtered.Skip(skip).Take(request.PageSize).ToList();
            return Task.FromResult(new QueryIncidentsResponse
            {
                TotalCount = filtered.Count,
                Page = request.Page,
                PageSize = request.PageSize,
                Items = pageItems
            });
        }

        public Task<CreateIncidentResponse> CreateAsync(CreateIncidentRequest request, CancellationToken token)
        {
            WriteCount++;
            var id = Guid.NewGuid();
            Incidents.Add(new IncidentDetails
            {
                IncidentId = id,
                ReportId = request.ReportId,
                Title = request.Title,
                Level = request.Level,
                Status = "new",
                Version = Guid.NewGuid(),
                Content = request.Content,
                OccurredAtUtc = request.OccurredAtUtc,
                ReceivedAtUtc = DateTime.UtcNow,
                Metadata = request.Metadata != null ? (JObject)request.Metadata.DeepClone() : new JObject()
            });
            return Task.FromResult(new CreateIncidentResponse { IncidentId = id });
        }

        public Task<ChangeIncidentSeverityResponse> ChangeSeverityAsync(Guid id, ChangeIncidentSeverityRequest request, CancellationToken token)
        {
            WriteCount++;
            var item = Incidents.Single(x => x.IncidentId == id);
            Assert.AreEqual(item.Version, request.Version);
            item.Level = request.Level;
            item.Version = Guid.NewGuid();
            return Task.FromResult(new ChangeIncidentSeverityResponse { IncidentId = id, Version = item.Version });
        }

        public Task<MitigateIncidentResponse> MitigateAsync(Guid id, MitigateIncidentRequest request, CancellationToken token)
        {
            WriteCount++;
            var item = Incidents.Single(x => x.IncidentId == id);
            Assert.AreEqual(item.Version, request.Version);
            item.Status = "mitigated";
            item.Version = Guid.NewGuid();
            return Task.FromResult(new MitigateIncidentResponse { IncidentId = id, Version = item.Version });
        }
    }
}
