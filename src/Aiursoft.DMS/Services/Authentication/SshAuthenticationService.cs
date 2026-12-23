using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Aiursoft.DMS.Configuration;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.Services.Dms;
using EFCoreSecondLevelCacheInterceptor;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Aiursoft.DMS.Services.Authentication;

public sealed record SshChallengeReply(Guid ChallengeId, string Message, string Namespace, DateTime ExpiresAt);
public sealed record SshSessionReply(string AccessToken, DateTime ExpiresAt, string TokenType = "Bearer");

public sealed class SshAuthenticationService(TemplateDbContext db, IOptionsMonitor<SshAuthenticationOptions> options,
    ControllerGate gate, IOptionsMonitor<StepUpOptions>? stepUpOptions = null)
{
    public const string Scheme = "SshSignature";
    public const string TokenPrefix = "dmss_";
    public const string SignatureNamespace = "aiursoft-dms-auth-v1";
    public const string SessionIdProperty = "DmsSshSessionId";
    public const string SessionClaim = "DmsSshSession";
    private const int MaximumAttempts = 3;

    private bool EnforceCounter => stepUpOptions?.CurrentValue.EnforceCounter ?? true;

    public static (bool Valid, long? NextCounter) ValidateAndAdvanceCounter(
        long? previousCounter, uint? observedCounter, bool enforceCounter)
    {
        if (observedCounter == null) return (true, previousCounter);
        long observed = observedCounter.Value;
        if (observed == 0)
        {
            if (previousCounter is null or 0) return (true, 0);
            return (!enforceCounter, previousCounter);
        }
        if (enforceCounter && previousCounter is > 0 && observed <= previousCounter.Value)
            return (false, previousCounter);
        return (true, Math.Max(previousCounter ?? -1, observed));
    }

    internal static async Task<bool> AdvanceKeyCounterAsync(
        TemplateDbContext db, PersonalSshKey key, uint? observedCounter, bool enforceCounter, CancellationToken token)
    {
        var (valid, nextCounter) = ValidateAndAdvanceCounter(key.LastCounter, observedCounter, enforceCounter);
        if (!valid) return false;
        if (nextCounter == key.LastCounter) return true;
        if (db.Database.IsRelational())
        {
            var updated = await db.PersonalSshKeys
                .Where(k => k.Id == key.Id && k.Slot > 0 && k.VerifiedAt != null && k.RevokedAt == null &&
                            (!enforceCounter || k.LastCounter == null || k.LastCounter == 0 || k.LastCounter < nextCounter))
                .ExecuteUpdateAsync(s => s.SetProperty(k => k.LastCounter, nextCounter), token);
            return updated == 1;
        }
        var tracked = await db.PersonalSshKeys.SingleOrDefaultAsync(k =>
            k.Id == key.Id && k.Slot > 0 && k.VerifiedAt != null && k.RevokedAt == null, token);
        if (tracked == null || !ValidateAndAdvanceCounter(tracked.LastCounter, observedCounter, enforceCounter).Valid)
            return false;
        tracked.LastCounter = nextCounter;
        return true;
    }

    private SshAuthenticationOptions Settings()
    {
        var settings = options.CurrentValue;
        if (!settings.Enabled) throw new DmsException(404, "SSH authentication is disabled.");
        if (!settings.IsValid()) throw new DmsException(503, "SSH authentication is not configured.");
        return settings;
    }

    private async Task<PersonalSshKey?> AvailableKeyAsync(Guid id, CancellationToken token) =>
        await db.PersonalSshKeys.AsNoTracking().NotCacheable().SingleOrDefaultAsync(k =>
            k.Id == id && k.Slot > 0 && k.VerifiedAt != null && k.RevokedAt == null, token);

    private async Task<User?> AvailableUserAsync(string id, CancellationToken token)
    {
        var user = await db.Users.AsNoTracking().NotCacheable().SingleOrDefaultAsync(u => u.Id == id, token);
        return user == null || (user.LockoutEnabled && user.LockoutEnd > DateTimeOffset.UtcNow) ? null : user;
    }

    public Task<SshChallengeReply> ChallengeAsync(Guid keyId, CancellationToken token) => ChallengeAsync(keyId, null, token);

    public Task<SshChallengeReply> ChallengeAsync(Guid? keyId, string? publicKey, CancellationToken token) => gate.RunAsync(async () =>
    {
        var settings = Settings();
        string? canonical = null;
        string? fingerprint = null;
        if (publicKey != null)
        {
            try { (canonical, fingerprint) = Contracts.SshPublicKey.Parse(publicKey); }
            catch (ArgumentException) { throw new DmsException(400, "Invalid SSH public key."); }
        }
        if (keyId == null)
        {
            if (canonical == null) throw new DmsException(400, "An SSH public key or registration ID is required.");
            var matches = await db.PersonalSshKeys.AsNoTracking().NotCacheable().Where(k =>
                k.Fingerprint == fingerprint && k.PublicKey == canonical && k.Slot > 0 && k.VerifiedAt != null && k.RevokedAt == null)
                .Select(k => k.Id).Take(2).ToListAsync(token);
            if (matches.Count > 1)
                throw new DmsException(409, "This public key has multiple verified registrations. Specify --ssh-key-id to select yours.");
            keyId = matches.Count == 1 ? matches[0] : null;
        }
        var key = keyId is { } id ? await AvailableKeyAsync(id, token) : null;
        if (canonical != null && key?.PublicKey != canonical) key = null;
        if (key == null || await AvailableUserAsync(key.UserId, token) == null)
            throw new DmsException(401, "SSH authentication is unavailable for this key.");
        var now = DateTime.UtcNow;
        if (await db.SshAuthenticationChallenges.NotCacheable().CountAsync(c => c.KeyId == key.Id && c.ExpiresAt > now, token) >= 5)
            throw new DmsException(429, "Too many SSH authentication challenges. Retry later.");
        var challenge = new SshAuthenticationChallenge
        {
            KeyId = key.Id, UserId = key.UserId, Audience = settings.Audience,
            Nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            ExpiresAt = now.AddSeconds(settings.ChallengeSeconds)
        };
        db.SshAuthenticationChallenges.Add(challenge);
        await db.SaveChangesAsync(token);
        return new SshChallengeReply(challenge.Id, Message(challenge), SignatureNamespace, challenge.ExpiresAt);
    });

    public static string Message(SshAuthenticationChallenge challenge) =>
        $"dms-auth-v1\naudience:{challenge.Audience}\nchallenge:{challenge.Id:D}\nkey:{challenge.KeyId:D}\nuser:{challenge.UserId}\nexpires:{challenge.ExpiresAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)}\nnonce:{challenge.Nonce}";

    public async Task<SshSessionReply> ExchangeAsync(Guid challengeId, string signature, CancellationToken token)
    {
        var settings = Settings();
        if (string.IsNullOrWhiteSpace(signature) || signature.Length > 16384) throw Rejected();
        var now = DateTime.UtcNow;
        // 在启动昂贵的验签进程前，原子占用一次有限尝试。
        var challenge = await gate.RunAsync(async () =>
        {
            var query = db.SshAuthenticationChallenges.Where(c => c.Id == challengeId && c.ConsumedAt == null &&
                c.ExpiresAt > now && c.Attempts < MaximumAttempts && c.Audience == settings.Audience);
            if (db.Database.IsRelational())
            {
                if (await query.ExecuteUpdateAsync(s => s.SetProperty(c => c.Attempts, c => c.Attempts + 1), token) != 1)
                    throw Rejected();
            }
            else
            {
                var row = await query.SingleOrDefaultAsync(token) ?? throw Rejected();
                row.Attempts++;
                await db.SaveChangesAsync(token);
            }
            return await db.SshAuthenticationChallenges.AsNoTracking().NotCacheable().SingleAsync(c => c.Id == challengeId, token);
        });
        var key = await AvailableKeyAsync(challenge.KeyId, token);
        var user = await AvailableUserAsync(challenge.UserId, token);
        var evidence = key?.UserId == challenge.UserId && user != null
            ? await SshSigVerifier.VerifyAsync(key.PublicKey, signature, Message(challenge), SignatureNamespace, true, token)
            : null;
        if (evidence == null)
        {
            db.AuditEvents.Add(new AuditEvent { ActorId = challenge.UserId, Action = "ssh-auth.failed", ResourceId = challenge.Id,
                Detail = "Signature or account validation failed." });
            await db.SaveChangesAsync(token);
            throw Rejected();
        }
        if (key != null && !ValidateAndAdvanceCounter(key.LastCounter, evidence.Counter, EnforceCounter).Valid)
        {
            db.AuditEvents.Add(new AuditEvent { ActorId = challenge.UserId, Action = "ssh-auth.failed", ResourceId = challenge.Id,
                Detail = "Security key signature counter did not advance." });
            await db.SaveChangesAsync(token);
            throw Rejected();
        }

        return await gate.RunAsync(() => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            var current = Settings();
            if (current.Audience != challenge.Audience) throw Rejected();
            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(token) : null;
            var consumedAt = DateTime.UtcNow;
            var query = db.SshAuthenticationChallenges.Where(c => c.Id == challenge.Id && c.ConsumedAt == null && c.ExpiresAt > consumedAt);
            if (db.Database.IsRelational())
            {
                if (await query.ExecuteUpdateAsync(s => s.SetProperty(c => c.ConsumedAt, consumedAt), token) != 1) throw Rejected();
            }
            else
            {
                var row = await query.SingleOrDefaultAsync(token) ?? throw Rejected();
                row.ConsumedAt = consumedAt;
            }
            // 获得挑战写锁后，在同一事务内重查公钥和账号状态，并原子推进硬件计数器。
            key = await AvailableKeyAsync(challenge.KeyId, token);
            user = await AvailableUserAsync(challenge.UserId, token);
            if (key?.UserId != challenge.UserId || user == null) throw Rejected();
            if (!await AdvanceKeyCounterAsync(db, key, evidence.Counter, EnforceCounter, token)) throw Rejected();
            var raw = TokenPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var auditId = Guid.NewGuid();
            var session = new SshAuthenticationSession
            {
                KeyId = key.Id, UserId = user.Id, TokenHash = DmsKeyAuthenticationHandler.Hash(raw),
                Audience = current.Audience, SecurityStamp = user.SecurityStamp ?? string.Empty,
                ExpiresAt = consumedAt.AddMinutes(current.SessionMinutes), AuthenticationEventId = auditId,
                KeyType = evidence.KeyType, UserPresent = evidence.UserPresent, UserVerified = evidence.UserVerified,
                Counter = evidence.Counter
            };
            db.SshAuthenticationSessions.Add(session);
            db.AuditEvents.Add(new AuditEvent
            {
                Id = auditId, ActorId = user.Id, Action = "ssh-auth.succeeded", ResourceId = challenge.Id,
                Detail = JsonSerializer.Serialize(new { Method = Scheme, KeyId = key.Id, key.Fingerprint,
                    SessionId = session.Id, evidence.KeyType, evidence.UserPresent, evidence.UserVerified, evidence.Counter })
            });
            try
            {
                await db.SaveChangesAsync(token);
                if (transaction != null) await transaction.CommitAsync(token);
                return new SshSessionReply(raw, session.ExpiresAt);
            }
            finally
            {
                // 重试时不能把上次事务的会话或审计实体再次提交。
                db.Entry(session).State = EntityState.Detached;
                var trackedAudit = db.ChangeTracker.Entries<AuditEvent>().SingleOrDefault(entry => entry.Entity.Id == auditId);
                if (trackedAudit != null) trackedAudit.State = EntityState.Detached;
            }
        }));
    }

    public async Task<SshAuthenticationSession?> ReadSessionAsync(string raw, CancellationToken token)
    {
        if (!options.CurrentValue.Enabled || !options.CurrentValue.IsValid() ||
            raw.Length != 69 || !raw.StartsWith(TokenPrefix, StringComparison.Ordinal) || !raw[5..].All(char.IsAsciiHexDigit)) return null;
        var hash = DmsKeyAuthenticationHandler.Hash(raw);
        var session = await db.SshAuthenticationSessions.AsNoTracking().NotCacheable().SingleOrDefaultAsync(s => s.TokenHash == hash, token);
        return session != null && await IsSessionValidAsync(session.Id, session.UserId, token) ? session : null;
    }

    public async Task<bool> IsSessionValidAsync(Guid id, string userId, CancellationToken token)
    {
        var settings = options.CurrentValue;
        if (!settings.Enabled || !settings.IsValid()) return false;
        var now = DateTime.UtcNow;
        var session = await db.SshAuthenticationSessions.AsNoTracking().NotCacheable().SingleOrDefaultAsync(s =>
            s.Id == id && s.UserId == userId && s.RevokedAt == null && s.ExpiresAt > now && s.Audience == settings.Audience, token);
        if (session == null) return false;
        var key = await AvailableKeyAsync(session.KeyId, token);
        var user = await AvailableUserAsync(userId, token);
        return key?.UserId == userId && user != null && session.SecurityStamp == (user.SecurityStamp ?? string.Empty);
    }

    public Task<int> CleanupAsync(CancellationToken token = default) => gate.RunAsync(async () =>
    {
        var before = DateTime.UtcNow.AddDays(-1);
        db.SshAuthenticationChallenges.RemoveRange(await db.SshAuthenticationChallenges.Where(c => c.ExpiresAt < before).ToListAsync(token));
        db.SshAuthenticationSessions.RemoveRange(await db.SshAuthenticationSessions.Where(s => s.ExpiresAt < before).ToListAsync(token));
        return await db.SaveChangesAsync(token);
    });

    private static DmsException Rejected() => new(401, "SSH authentication failed. Request a new challenge.");
}
