using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.Models.DmsAccessViewModels;
using Aiursoft.DMS.Services.Authentication;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.DMS.Tests.IntegrationTests;

[TestClass]
public class DmsApiKeysTests : TestBase
{
    private static readonly Regex RawPersonalKeyPattern = new(@"dmsu_[A-Za-z0-9_-]{32,}", RegexOptions.Compiled);

    [TestMethod]
    public async Task FullPersonalApiKeyLifecycleTelemetryEditAndRevocation()
    {
        await RegisterAndLoginAsync();

        // 1. Empty index renders unified KPI cards and Create CTA
        var emptyIndexHtml = await Http.GetStringAsync("/DmsAccess/Keys");
        StringAssert.Contains(emptyIndexHtml, "Active Keys");
        StringAssert.Contains(emptyIndexHtml, "Expiring Soon");
        StringAssert.Contains(emptyIndexHtml, "Expired Keys");
        StringAssert.Contains(emptyIndexHtml, "Total Calls");
        StringAssert.Contains(emptyIndexHtml, "/DmsAccess/CreateKey");

        // 2. CreateKey enforces 1..36500 day expiration cap
        var zeroDaysResponse = await PostForm("/DmsAccess/CreateKey", new Dictionary<string, string>
        {
            ["Name"] = "Invalid Zero",
            ["ExpirationDays"] = "0"
        });
        Assert.AreEqual(HttpStatusCode.OK, zeroDaysResponse.StatusCode);

        var over100YearsResponse = await PostForm("/DmsAccess/CreateKey", new Dictionary<string, string>
        {
            ["Name"] = "Invalid Too Long",
            ["ExpirationDays"] = (CreateKeyViewModel.MaxExpirationDays + 1).ToString(CultureInfo.InvariantCulture)
        });
        Assert.AreEqual(HttpStatusCode.OK, over100YearsResponse.StatusCode);

        // 3. CreateKey with 36500 days (100 years) succeeds and redirects to KeyUsage
        var beforeCreate = DateTime.UtcNow;
        var createResponse = await PostForm("/DmsAccess/CreateKey", new Dictionary<string, string>
        {
            ["Name"] = "  CI Automation Key  ",
            ["ExpirationDays"] = CreateKeyViewModel.MaxExpirationDays.ToString(CultureInfo.InvariantCulture)
        });
        AssertRedirect(createResponse, "/DmsAccess/KeyUsage/", exact: false);
        var usagePath = createResponse.Headers.Location!.OriginalString;
        var keyId = Guid.Parse(usagePath.Split('/').Last());

        // 4. First visit to KeyUsage displays raw secret once; reload hides secret
        var firstUsageHtml = await Http.GetStringAsync(usagePath);
        var rawKeyMatch = RawPersonalKeyPattern.Match(firstUsageHtml);
        Assert.IsTrue(rawKeyMatch.Success, "Expected newly created raw dmsu_ API key on first KeyUsage render.");
        var rawKey = rawKeyMatch.Value;
        StringAssert.Contains(firstUsageHtml, "CI Automation Key");
        StringAssert.Contains(firstUsageHtml, "/api/v1/dms/access/identity");
        StringAssert.Contains(firstUsageHtml, "dms login");

        var reloadUsageHtml = await Http.GetStringAsync(usagePath);
        Assert.IsFalse(reloadUsageHtml.Contains(rawKey, StringComparison.Ordinal), "Raw API key must not reappear after reload.");
        StringAssert.Contains(reloadUsageHtml, rawKey[..15]);

        // Verify persisted metadata & audit event
        string originalHash;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var created = await db.PersonalApiKeys.AsNoTracking().SingleAsync(k => k.Id == keyId);
            Assert.AreEqual("CI Automation Key", created.Name);
            Assert.AreEqual(rawKey[..15], created.Prefix);
            Assert.IsNotNull(created.CreatedAt);
            Assert.IsTrue(created.CreatedAt.Value >= beforeCreate.AddSeconds(-5));
            Assert.IsTrue(created.ExpiresAt >= beforeCreate.AddDays(CreateKeyViewModel.MaxExpirationDays - 1));
            Assert.IsNull(created.LastUsedAt);
            Assert.AreEqual(0L, created.TotalUses);
            originalHash = created.KeyHash;
            Assert.IsTrue(await db.AuditEvents.AnyAsync(a => a.Action == "key.personal.create" && a.ResourceId == keyId));
        }

        // 5. Real Bearer authentication increments TotalUses and updates LastUsedAt
        using (var apiClient = new HttpClient())
        {
            apiClient.BaseAddress = Http.BaseAddress;
            apiClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", rawKey);
            var firstCall = await apiClient.GetAsync("/api/v1/dms/access/identity");
            Assert.AreEqual(HttpStatusCode.OK, firstCall.StatusCode);
            var secondCall = await apiClient.GetAsync("/api/v1/dms/access/identity");
            Assert.AreEqual(HttpStatusCode.OK, secondCall.StatusCode);
        }

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var used = await db.PersonalApiKeys.AsNoTracking().SingleAsync(k => k.Id == keyId);
            Assert.AreEqual(2L, used.TotalUses);
            Assert.IsNotNull(used.LastUsedAt);
        }

        // 6. Populated index lists the key with prefix, filters, search, sort, and pagination metadata
        var populatedIndexHtml = await Http.GetStringAsync("/DmsAccess/Keys");
        StringAssert.Contains(populatedIndexHtml, "CI Automation Key");
        StringAssert.Contains(populatedIndexHtml, rawKey[..15]);
        StringAssert.Contains(populatedIndexHtml, "api-keys-search");
        StringAssert.Contains(populatedIndexHtml, "api-keys-sort");
        StringAssert.Contains(populatedIndexHtml, "api-keys-pagination");
        StringAssert.Contains(populatedIndexHtml, "data-page-size=\"50\"");
        StringAssert.Contains(populatedIndexHtml, "data-sort-key=\"calls\"");

        // 7. Non-rotating EditKey rejects > 100 years, accepts valid UTC <= 100 years, preserves KeyHash & Prefix
        var editGetHtml = await Http.GetStringAsync($"/DmsAccess/EditKey/{keyId}");
        StringAssert.Contains(editGetHtml, "CI Automation Key");
        StringAssert.Contains(editGetHtml, rawKey[..15]);

        var invalidEdit = await PostForm($"/DmsAccess/EditKey/{keyId}", new Dictionary<string, string>
        {
            ["Name"] = "Too Far Future",
            ["ExpirationTime"] = DateTime.UtcNow.AddDays(CreateKeyViewModel.MaxExpirationDays + 10)
                .ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
        });
        Assert.AreEqual(HttpStatusCode.OK, invalidEdit.StatusCode);

        var updatedExpiry = DateTime.UtcNow.AddDays(45);
        var validEdit = await PostForm($"/DmsAccess/EditKey/{keyId}", new Dictionary<string, string>
        {
            ["Name"] = "Renamed CI Key",
            ["ExpirationTime"] = updatedExpiry.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
        });
        AssertRedirect(validEdit, "/DmsAccess/Keys");

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var edited = await db.PersonalApiKeys.AsNoTracking().SingleAsync(k => k.Id == keyId);
            Assert.AreEqual("Renamed CI Key", edited.Name);
            Assert.AreEqual(originalHash, edited.KeyHash);
            Assert.AreEqual(rawKey[..15], edited.Prefix);
            Assert.IsTrue(Math.Abs((edited.ExpiresAt - updatedExpiry).TotalSeconds) < 5);
            Assert.IsTrue(await db.AuditEvents.AnyAsync(a => a.Action == "key.personal.update" && a.ResourceId == keyId));
        }

        // Existing Bearer secret still works after non-rotating Edit and increments TotalUses to 3
        using (var apiClient = new HttpClient())
        {
            apiClient.BaseAddress = Http.BaseAddress;
            apiClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", rawKey);
            var afterEditCall = await apiClient.GetAsync("/api/v1/dms/access/identity");
            Assert.AreEqual(HttpStatusCode.OK, afterEditCall.StatusCode);
        }

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var usedAgain = await db.PersonalApiKeys.AsNoTracking().SingleAsync(k => k.Id == keyId);
            Assert.AreEqual(3L, usedAgain.TotalUses);
        }

        // 8. Dedicated DeleteKey GET + POST revokes immediately and audits revocation
        var deleteGetHtml = await Http.GetStringAsync($"/DmsAccess/DeleteKey/{keyId}");
        StringAssert.Contains(deleteGetHtml, "Renamed CI Key");
        StringAssert.Contains(deleteGetHtml, rawKey[..15]);

        var deletePost = await PostForm($"/DmsAccess/DeleteKey/{keyId}", new Dictionary<string, string>());
        AssertRedirect(deletePost, "/DmsAccess/Keys");

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            Assert.IsFalse(await db.PersonalApiKeys.AnyAsync(k => k.Id == keyId));
            Assert.IsTrue(await db.AuditEvents.AnyAsync(a => a.Action == "key.personal.revoke" && a.ResourceId == keyId));
        }

        using (var apiClient = new HttpClient())
        {
            apiClient.BaseAddress = Http.BaseAddress;
            apiClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", rawKey);
            var revokedCall = await apiClient.GetAsync("/api/v1/dms/access/identity");
            Assert.AreEqual(HttpStatusCode.Unauthorized, revokedCall.StatusCode);
        }
    }

    [TestMethod]
    public async Task BackwardsCompatibleRevokeKeyAndCrossUserIsolationAndLegacyKeyRendering()
    {
        var (ownerEmail, _) = await RegisterAndLoginAsync();

        // Create key via CreateKey
        var createResponse = await PostForm("/DmsAccess/CreateKey", new Dictionary<string, string>
        {
            ["Name"] = "Owner Primary Key",
            ["ExpirationDays"] = "30"
        });
        AssertRedirect(createResponse, "/DmsAccess/KeyUsage/", exact: false);
        var ownerKeyId = Guid.Parse(createResponse.Headers.Location!.OriginalString.Split('/').Last());

        // Seed a legacy key (empty Prefix, null CreatedAt) for the same user
        Guid legacyKeyId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var owner = await db.Users.SingleAsync(u => u.Email == ownerEmail);
            var legacy = new PersonalApiKey
            {
                UserId = owner.Id,
                Name = "Pre-Migration Legacy Key",
                KeyHash = DmsKeyAuthenticationHandler.Hash(DmsKeyAuthenticationHandler.CreateKey(false)),
                Prefix = string.Empty,
                CreatedAt = null,
                ExpiresAt = DateTime.UtcNow.AddDays(10)
            };
            db.PersonalApiKeys.Add(legacy);
            await db.SaveChangesAsync();
            legacyKeyId = legacy.Id;
        }

        // Legacy key renders cleanly across all views
        foreach (var path in new[]
        {
            "/DmsAccess/Keys",
            $"/DmsAccess/KeyUsage/{legacyKeyId}",
            $"/DmsAccess/EditKey/{legacyKeyId}",
            $"/DmsAccess/DeleteKey/{legacyKeyId}"
        })
        {
            var html = await Http.GetStringAsync(path);
            StringAssert.Contains(html, "Pre-Migration Legacy Key");
        }

        // Legacy POST /DmsAccess/RevokeKey still revokes owned keys
        var revokeResponse = await PostForm("/DmsAccess/RevokeKey", new Dictionary<string, string>
        {
            ["id"] = legacyKeyId.ToString()
        }, tokenUrl: "/DmsAccess/CreateKey");
        AssertRedirect(revokeResponse, "/DmsAccess/Keys");

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            Assert.IsFalse(await db.PersonalApiKeys.AnyAsync(k => k.Id == legacyKeyId));
        }

        // Log out and register a second user; verify 404 isolation on owner's key
        await PostForm("/Account/LogOff", new Dictionary<string, string>(), tokenUrl: "/DmsAccess/CreateKey");
        await RegisterAndLoginAsync();

        Assert.AreEqual(HttpStatusCode.NotFound, (await Http.GetAsync($"/DmsAccess/KeyUsage/{ownerKeyId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Http.GetAsync($"/DmsAccess/EditKey/{ownerKeyId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Http.GetAsync($"/DmsAccess/DeleteKey/{ownerKeyId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await PostForm($"/DmsAccess/EditKey/{ownerKeyId}", new Dictionary<string, string>
        {
            ["Name"] = "Hijacked",
            ["ExpirationTime"] = DateTime.UtcNow.AddDays(5).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
        }, tokenUrl: "/DmsAccess/CreateKey")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await PostForm($"/DmsAccess/DeleteKey/{ownerKeyId}", new Dictionary<string, string>(), tokenUrl: "/DmsAccess/CreateKey")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await PostForm("/DmsAccess/RevokeKey", new Dictionary<string, string>
        {
            ["id"] = ownerKeyId.ToString()
        }, tokenUrl: "/DmsAccess/CreateKey")).StatusCode);
    }
}
