using System.Security.Claims;
using Aiursoft.DMS.Authorization;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using EFCoreSecondLevelCacheInterceptor;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;

namespace Aiursoft.DMS.Services.Dms;

public sealed class AccessService(
    TemplateDbContext db,
    UserManager<User> users,
    IUserClaimsPrincipalFactory<User> principalFactory,
    ReadAuditBuffer readAuditBuffer,
    EligibleApproversCache approversCache,
    IHttpContextAccessor http)
{
    private readonly Dictionary<string, ClaimsPrincipal> _principals = new(StringComparer.Ordinal);

    internal void SeedPrincipal(string userId, ClaimsPrincipal principal) => _principals[userId] = principal;

    // Resolve Identity claims for every decision, including enrollment delegated by a join-key issuer.
    public async Task<ClaimsPrincipal> PrincipalAsync(string user)
    {
        if (_principals.TryGetValue(user, out var cached)) return cached;
        var actor = await users.FindByIdAsync(user);
        if (actor == null || await users.IsLockedOutAsync(actor)) throw new DmsException(403, "User is unavailable.");
        return await principalFactory.CreateAsync(actor);
    }

    public async Task<ClaimsPrincipal> RequireViewAsync(string user)
    {
        var principal = await PrincipalAsync(user);
        if (!principal.HasClaim(AppPermissions.Type, AppPermissionNames.CanReadDmsOperations))
            throw new DmsException(403, "Read DMS operations permission is required.");
        return principal;
    }

    public async Task<IReadOnlyList<string>> EligibleApproversAsync(RiskLevel risk, string requesterId)
    {
        if (risk == RiskLevel.Open) return [];
        var candidates = await approversCache.GetOrLoadAsync(risk, () => LoadApproverCandidatesAsync(risk));
        var now = DateTimeOffset.UtcNow;
        return candidates
            .Where(candidate => (!candidate.LockoutEnabled || candidate.LockoutEnd == null || candidate.LockoutEnd <= now) &&
                                (candidate.UserId != requesterId || candidate.CanApproveSelf))
            .Select(candidate => PersonName(candidate.DisplayName, candidate.UserName))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<IReadOnlyList<EligibleApproversCache.ApproverCandidate>> LoadApproverCandidatesAsync(RiskLevel risk)
    {
        var approval = DmsPermissions.Approve(risk);
        const string selfApproval = AppPermissionNames.CanApproveOwnWorkflow;
        var direct = db.UserClaims.Select(claim => new { claim.UserId, claim.ClaimType, claim.ClaimValue });
        var viaRole = from membership in db.UserRoles
                      join claim in db.RoleClaims on membership.RoleId equals claim.RoleId
                      select new { membership.UserId, claim.ClaimType, claim.ClaimValue };
        var grants = direct.Concat(viaRole).Where(claim => claim.ClaimValue == approval || claim.ClaimValue == selfApproval);
        var rows = await (from user in db.Users.AsNoTracking()
                          join claim in grants on user.Id equals claim.UserId
                          select new { user.Id, user.DisplayName, user.UserName, user.LockoutEnabled, user.LockoutEnd, claim.ClaimType, claim.ClaimValue })
            .NotCacheable().ToListAsync();

        return rows
            .Where(candidate => string.Equals(candidate.ClaimType, AppPermissions.Type, StringComparison.OrdinalIgnoreCase))
            .GroupBy(candidate => candidate.Id)
            .Where(person => person.Any(candidate => candidate.ClaimValue == approval))
            .Select(person =>
            {
                var first = person.First();
                return new EligibleApproversCache.ApproverCandidate(
                    first.Id,
                    first.DisplayName,
                    first.UserName,
                    first.LockoutEnabled,
                    first.LockoutEnd,
                    person.Any(candidate => candidate.ClaimValue == selfApproval));
            })
            .ToList();
    }

    internal static string PersonName(string displayName, string? userName) =>
        string.IsNullOrWhiteSpace(displayName) ? userName ?? "Unknown user" :
        string.IsNullOrWhiteSpace(userName) || string.Equals(displayName, userName, StringComparison.OrdinalIgnoreCase)
            ? displayName : $"{displayName} (@{userName})";

    private AuditEvent CreateAuditEvent(string actor, string action, Guid? id, string detail)
    {
        var evidence = http.HttpContext?.User.Identities.FirstOrDefault(identity =>
            identity.AuthenticationType == Authentication.SshAuthenticationService.Scheme);
        if (evidence != null)
            detail = System.Text.Json.JsonSerializer.Serialize(new
            {
                Detail = detail, AuthenticationMethod = Authentication.SshAuthenticationService.Scheme,
                SessionId = evidence.FindFirst(Authentication.SshAuthenticationService.SessionClaim)?.Value,
                KeyId = evidence.FindFirst("DmsSshKey")?.Value,
                AuthenticationEventId = evidence.FindFirst("DmsSshAuthenticationEvent")?.Value
            });
        return new AuditEvent { ActorId = actor, Action = action, ResourceId = id, Detail = detail };
    }

    public void Audit(string actor, string action, Guid? id = null, string detail = "") =>
        db.AuditEvents.Add(CreateAuditEvent(actor, action, id, detail));

    public Task AuditReadAsync(string actor, string action, Guid? id = null, string detail = "", CancellationToken token = default)
    {
        var entry = CreateAuditEvent(actor, action, id, detail);
        if (readAuditBuffer.IsBuffered)
        {
            readAuditBuffer.Enqueue(entry);
            return Task.CompletedTask;
        }
        db.AuditEvents.Add(entry);
        return db.SaveChangesAsync(token);
    }
}
