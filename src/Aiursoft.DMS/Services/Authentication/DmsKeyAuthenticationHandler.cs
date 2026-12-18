using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Aiursoft.DMS.Configuration;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.Services.Dms;
using EFCoreSecondLevelCacheInterceptor;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Aiursoft.DMS.Services.Authentication;

public sealed class DmsKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    TemplateDbContext db, UserManager<User> users, IUserClaimsPrincipalFactory<User> principalFactory,
    AccessService access, PersonalApiKeyUsageTracker usageTracker,
    IOptionsMonitor<PersonalApiKeyOptions> personalKeyOptions)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "DmsKey";
    internal const string PersonalKeyIdProperty = "DmsPersonalKeyId";
    public static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    public static string CreateKey(bool machine) => (machine ? "dmsa_" : "dmsu_") + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    internal static bool IsDmsKeyPrefix(string raw) =>
        raw.StartsWith("dmsu_", StringComparison.Ordinal) ||
        raw.StartsWith("dmsa_", StringComparison.Ordinal) ||
        raw.StartsWith("dmsj_", StringComparison.Ordinal) ||
        raw.StartsWith("dmsr_", StringComparison.Ordinal);

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return AuthenticateResult.NoResult();
        var raw = header[7..].Trim();
        if (!IsDmsKeyPrefix(raw)) return AuthenticateResult.NoResult();
        if (raw.Length != 69 || !raw[5..].All(char.IsAsciiHexDigit)) return AuthenticateResult.Fail("Invalid API Key.");
        var now = DateTime.UtcNow;
        var hash = Hash(raw);
        if (raw.StartsWith("dmsj_", StringComparison.Ordinal))
        {
            var join = await db.JoinKeys.AsNoTracking().NotCacheable().SingleOrDefaultAsync(k => k.KeyHash == hash && !k.Revoked && k.ExpiresAt > now);
            if (join == null) return AuthenticateResult.Fail("Invalid or expired join key.");
            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new Claim("DmsJoinKey", join.Id.ToString())], SchemeName)), SchemeName));
        }
        if (raw.StartsWith("dmsr_", StringComparison.Ordinal))
        {
            var enrollment = await db.AgentEnrollments.AsNoTracking().NotCacheable().SingleOrDefaultAsync(e => e.ReceiptHash == hash);
            if (enrollment == null) return AuthenticateResult.Fail("Invalid enrollment receipt.");
            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new Claim("DmsEnrollment", enrollment.Id.ToString())], SchemeName)), SchemeName));
        }
        if (raw.StartsWith("dmsa_", StringComparison.Ordinal))
        {
            var machine = await db.Machines.AsNoTracking().NotCacheable().SingleOrDefaultAsync(m => m.KeyHash == hash && !m.Disabled);
            if (machine == null) return AuthenticateResult.Fail("Invalid Agent Key.");
            var identity = new ClaimsIdentity([new Claim("DmsMachine", machine.Id.ToString())], SchemeName);
            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
        }
        var personalKeyPolicy = personalKeyOptions.CurrentValue;
        if (personalKeyPolicy.Disabled) return AuthenticateResult.Fail("Personal API keys are disabled on this server.");
        var key = await db.PersonalApiKeys.AsNoTracking().NotCacheable().SingleOrDefaultAsync(k => k.KeyHash == hash && k.ExpiresAt > now, Context.RequestAborted);
        if (key == null) return AuthenticateResult.Fail("Invalid or expired API Key.");
        var user = await users.FindByIdAsync(key.UserId);
        if (user == null || await users.IsLockedOutAsync(user)) return AuthenticateResult.Fail("Key owner unavailable.");
        var principal = await principalFactory.CreateAsync(user);
        if (personalKeyPolicy.IsDisabledForPrincipal(principal))
            return AuthenticateResult.Fail("Personal API keys are disabled for your role.");
        access.SeedPrincipal(user.Id, principal);
        if (usageTracker.IsBuffered)
            usageTracker.Record(key.Id, now);
        else
            await RecordPersonalKeyUsageAsync(key.Id, now, Context.RequestAborted);
        var properties = new AuthenticationProperties();
        properties.Items[PersonalKeyIdProperty] = key.Id.ToString("D");
        return AuthenticateResult.Success(new AuthenticationTicket(principal, properties, SchemeName));
    }

    private async Task RecordPersonalKeyUsageAsync(Guid keyId, DateTime now, CancellationToken cancellationToken)
    {
        if (db.Database.IsRelational())
        {
            await db.PersonalApiKeys
                .Where(k => k.Id == keyId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(k => k.LastUsedAt, now)
                    .SetProperty(k => k.TotalUses, k => k.TotalUses + 1), cancellationToken);
            return;
        }

        var tracked = await db.PersonalApiKeys.SingleOrDefaultAsync(k => k.Id == keyId, cancellationToken);
        if (tracked != null)
        {
            tracked.LastUsedAt = now;
            tracked.TotalUses += 1;
            await db.SaveChangesAsync(cancellationToken);
        }
    }
}
