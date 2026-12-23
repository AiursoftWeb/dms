using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Aiursoft.DMS.Authorization;
using Aiursoft.DMS.Configuration;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.Services.Dms;
using EFCoreSecondLevelCacheInterceptor;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Aiursoft.DMS.Services.Authentication;

public sealed class StepUpChallengeReply
{
    public required Guid ChallengeId { get; init; }
    public required string Message { get; init; }
    public required string Namespace { get; init; }
    public required string PayloadHash { get; init; }
    public required DateTime ExpiresAt { get; init; }
}

public sealed record StepUpProof(string Channel, Guid ChallengeId, string Signature);

public sealed class StepUpEvidence
{
    public required string Channel { get; init; }
    public Guid? KeyId { get; init; }
    public string? Fingerprint { get; init; }
    public required string PayloadHash { get; init; }
    public required string KeyType { get; init; }
    public bool? UserPresent { get; init; }
    public bool? UserVerified { get; init; }
    public long? Counter { get; init; }
}

public sealed record VerifiedStepUp(
    Guid ChallengeId,
    Guid KeyId,
    string PayloadHash,
    SshSigEvidence SigEvidence,
    StepUpEvidence Evidence);

public sealed class StepUpService(
    TemplateDbContext db,
    AccessService access,
    ControllerGate gate,
    IOptionsMonitor<StepUpOptions> stepUpOptions,
    IOptionsMonitor<SshAuthenticationOptions> sshOptions)
{
    public const string SshChannel = "SshSig";
    public const string SshSignatureNamespace = "aiursoft-dms-stepup-v1";
    public const int StepUpRequiredStatusCode = StatusCodes.Status428PreconditionRequired;
    public const string StepUpRequiredMessage =
        "Hardware key step-up confirmation is required to approve this high-risk Lockbox.";

    private const int MaximumAttempts = 3;

    internal Func<string, string, string, string, bool, CancellationToken, Task<SshSigEvidence?>> SshVerifier { get; init; } =
        SshSigVerifier.VerifyAsync;

    public bool RequiresStepUp(RiskLevel risk) => stepUpOptions.CurrentValue.RequiresStepUp(risk);
    public bool RequiresStepUp(LockboxRequest item) => RequiresStepUp(item.Risk);

    private (StepUpOptions Settings, string Audience) RequireConfigured()
    {
        var settings = stepUpOptions.CurrentValue;
        if (!settings.Enabled) throw new DmsException(404, "Step-up confirmation is disabled.");
        if (!settings.IsValid(sshOptions.CurrentValue)) throw new DmsException(503, "Step-up confirmation is not configured.");
        return (settings, settings.ResolveAudience(sshOptions.CurrentValue));
    }

    public static string ComputePayloadHash(LockboxRequest item)
    {
        var canonical =
            $"dms-lockbox-approve-v1\nlockbox:{item.Id:D}\ndefinition:{item.Definition}\nversion:{item.Version}\nrisk:{item.Risk}\nrequester:{item.RequesterId}\ntargets:{item.TargetMachines}\nparameters:{item.Parameters}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    public static string Message(StepUpChallenge challenge) =>
        $"dms-stepup-v1\naudience:{challenge.Audience}\nchallenge:{challenge.Id:D}\nlockbox:{challenge.LockboxId!.Value:D}\npayload:{challenge.PayloadHash}\nkey:{challenge.KeyId!.Value:D}\nuser:{challenge.UserId}\nexpires:{challenge.ExpiresAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)}\nnonce:{challenge.Nonce}";

    public Task<StepUpChallengeReply> CreateSshChallengeAsync(
        string actor, Guid lockboxId, Guid? keyId, string? publicKey, CancellationToken token) => gate.RunAsync(async () =>
    {
        var (settings, audience) = RequireConfigured();
        var item = await db.Lockboxes.AsNoTracking().NotCacheable().SingleOrDefaultAsync(l => l.Id == lockboxId, token)
            ?? throw new DmsException(404, "Lockbox not found.");
        var principal = await access.PrincipalAsync(actor);
        if (BoxSecretTransfers.RequiresIndependentApproval(item.Definition) && item.RequesterId == actor)
            throw new DmsException(403, "Privileged as-root requests and raw Box secret requests require approval from another user.");
        if (!DmsPermissions.CanDecide(principal, item.Risk, item.RequesterId == actor))
            throw new DmsException(403, "Approval permission for this risk level is required; your own Lockbox requests also require self-approval permission.");
        if (item.Decision != DecisionState.Pending || LockboxExpiry.IsDue(item))
            throw new DmsException(409, "This Lockbox request is no longer pending approval.");
        if (!RequiresStepUp(item))
            throw new DmsException(400, "Step-up confirmation is not required for this Lockbox.");

        var key = await ResolveActorKeyAsync(actor, keyId, publicKey, settings.RequireHardwareTouch, token);
        if (settings.RequireHardwareTouch && !PersonalSshKeys.IsSecurityKey(key.PublicKey))
            throw new DmsException(403, "A FIDO2/YubiKey hardware SSH key (sk-*) is required to approve this high-risk Lockbox.");

        var now = DateTime.UtcNow;
        if (await db.StepUpChallenges.NotCacheable().CountAsync(c => c.UserId == actor && c.ExpiresAt > now, token) >= 5)
            throw new DmsException(429, "Too many step-up challenges. Retry later.");

        var challenge = new StepUpChallenge
        {
            UserId = actor,
            LockboxId = item.Id,
            Channel = SshChannel,
            KeyId = key.Id,
            PayloadHash = ComputePayloadHash(item),
            Audience = audience,
            Nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            ExpiresAt = now.AddSeconds(settings.ChallengeSeconds)
        };
        db.StepUpChallenges.Add(challenge);
        await db.SaveChangesAsync(token);
        return new StepUpChallengeReply
        {
            ChallengeId = challenge.Id,
            Message = Message(challenge),
            Namespace = SshSignatureNamespace,
            PayloadHash = challenge.PayloadHash,
            ExpiresAt = challenge.ExpiresAt
        };
    });

    public async Task<VerifiedStepUp> VerifyProofOutsideGateAsync(
        string actor, Guid lockboxId, StepUpProof proof, CancellationToken token)
    {
        var (settings, audience) = RequireConfigured();
        if (proof.Channel != SshChannel || proof.ChallengeId == Guid.Empty ||
            string.IsNullOrWhiteSpace(proof.Signature) || proof.Signature.Length > 16384)
            throw Rejected();

        var now = DateTime.UtcNow;
        var challenge = await gate.RunAsync(async () =>
        {
            var query = db.StepUpChallenges.Where(c =>
                c.Id == proof.ChallengeId &&
                c.UserId == actor &&
                c.LockboxId == lockboxId &&
                c.Channel == SshChannel &&
                c.KeyId != null &&
                c.ConsumedAt == null &&
                c.ExpiresAt > now &&
                c.Attempts < MaximumAttempts &&
                c.Audience == audience);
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
            return await db.StepUpChallenges.AsNoTracking().NotCacheable().SingleAsync(c => c.Id == proof.ChallengeId, token);
        });

        var key = await db.PersonalSshKeys.AsNoTracking().NotCacheable().SingleOrDefaultAsync(k =>
            k.Id == challenge.KeyId!.Value && k.UserId == actor && k.Slot > 0 && k.VerifiedAt != null && k.RevokedAt == null, token);
        if (key == null)
        {
            await RecordFailureAsync(actor, challenge.Id, "SSH key is unavailable or revoked.", token);
            throw Rejected();
        }
        if (settings.RequireHardwareTouch && !PersonalSshKeys.IsSecurityKey(key.PublicKey))
        {
            await RecordFailureAsync(actor, challenge.Id, "Software SSH keys cannot satisfy hardware touch step-up.", token);
            throw new DmsException(403, "A FIDO2/YubiKey hardware SSH key (sk-*) is required to approve this high-risk Lockbox.");
        }

        var sigEvidence = await SshVerifier(
            key.PublicKey, proof.Signature, Message(challenge), SshSignatureNamespace, true, token);
        if (sigEvidence == null)
        {
            await RecordFailureAsync(actor, challenge.Id, "SSH step-up signature verification failed.", token);
            throw Rejected();
        }
        if (settings.RequireHardwareTouch &&
            (!sigEvidence.KeyType.StartsWith("sk-", StringComparison.Ordinal) || sigEvidence.UserPresent != true))
        {
            await RecordFailureAsync(actor, challenge.Id, "Hardware touch (UP=1) evidence missing from step-up signature.", token);
            throw Rejected();
        }
        if (settings.RequireUserVerification && sigEvidence.UserVerified != true)
        {
            await RecordFailureAsync(actor, challenge.Id, "User verification (UV=1) evidence missing from step-up signature.", token);
            throw Rejected();
        }
        if (!SshAuthenticationService.ValidateAndAdvanceCounter(key.LastCounter, sigEvidence.Counter, settings.EnforceCounter).Valid)
        {
            await RecordFailureAsync(actor, challenge.Id, "Security key signature counter did not advance.", token);
            throw Rejected();
        }

        var evidence = new StepUpEvidence
        {
            Channel = SshChannel,
            KeyId = key.Id,
            Fingerprint = key.Fingerprint,
            PayloadHash = challenge.PayloadHash,
            KeyType = sigEvidence.KeyType,
            UserPresent = sigEvidence.UserPresent,
            UserVerified = sigEvidence.UserVerified,
            Counter = sigEvidence.Counter
        };
        return new VerifiedStepUp(challenge.Id, key.Id, challenge.PayloadHash, sigEvidence, evidence);
    }

    // Must be called while holding ControllerGate inside the approval transaction/SaveChanges boundary.
    internal async Task<StepUpEvidence> ConsumeVerifiedProofInsideGateAsync(
        string actor, LockboxRequest item, VerifiedStepUp verified, CancellationToken token)
    {
        var (settings, audience) = RequireConfigured();
        var expectedHash = ComputePayloadHash(item);
        if (!string.Equals(verified.PayloadHash, expectedHash, StringComparison.Ordinal))
            throw Rejected();

        var consumedAt = DateTime.UtcNow;
        var query = db.StepUpChallenges.Where(c =>
            c.Id == verified.ChallengeId &&
            c.UserId == actor &&
            c.LockboxId == item.Id &&
            c.Channel == SshChannel &&
            c.KeyId == verified.KeyId &&
            c.PayloadHash == expectedHash &&
            c.Audience == audience &&
            c.ConsumedAt == null &&
            c.ExpiresAt > consumedAt);
        if (db.Database.IsRelational())
        {
            if (await query.ExecuteUpdateAsync(s => s.SetProperty(c => c.ConsumedAt, consumedAt), token) != 1)
                throw Rejected();
        }
        else
        {
            var row = await query.SingleOrDefaultAsync(token) ?? throw Rejected();
            row.ConsumedAt = consumedAt;
        }

        var key = await db.PersonalSshKeys.AsNoTracking().NotCacheable().SingleOrDefaultAsync(k =>
            k.Id == verified.KeyId && k.UserId == actor && k.Slot > 0 && k.VerifiedAt != null && k.RevokedAt == null, token);
        if (key == null || (settings.RequireHardwareTouch && !PersonalSshKeys.IsSecurityKey(key.PublicKey)))
            throw Rejected();
        if (!await SshAuthenticationService.AdvanceKeyCounterAsync(db, key, verified.SigEvidence.Counter, settings.EnforceCounter, token))
            throw Rejected();

        return verified.Evidence;
    }

    public Task<int> CleanupAsync(CancellationToken token = default) => gate.RunAsync(async () =>
    {
        var before = DateTime.UtcNow.AddDays(-1);
        db.StepUpChallenges.RemoveRange(await db.StepUpChallenges.Where(c => c.ExpiresAt < before).ToListAsync(token));
        return await db.SaveChangesAsync(token);
    });

    private async Task<PersonalSshKey> ResolveActorKeyAsync(
        string actor, Guid? keyId, string? publicKey, bool requireHardwareTouch, CancellationToken token)
    {
        string? canonical = null;
        string? fingerprint = null;
        if (!string.IsNullOrWhiteSpace(publicKey))
        {
            try { (canonical, fingerprint) = SshPublicKey.Parse(publicKey); }
            catch (ArgumentException) { throw new DmsException(400, "Invalid SSH public key."); }
        }

        if (keyId is { } explicitId)
        {
            if (explicitId == Guid.Empty) throw new DmsException(400, "Invalid SSH key registration ID.");
            var explicitKey = await db.PersonalSshKeys.AsNoTracking().NotCacheable().SingleOrDefaultAsync(k =>
                k.Id == explicitId && k.UserId == actor && k.Slot > 0 && k.VerifiedAt != null && k.RevokedAt == null, token);
            if (explicitKey == null || (canonical != null && explicitKey.PublicKey != canonical))
                throw new DmsException(401, "No matching verified SSH key is registered for your account.");
            return explicitKey;
        }

        if (canonical != null)
        {
            var matched = await db.PersonalSshKeys.AsNoTracking().NotCacheable().SingleOrDefaultAsync(k =>
                k.UserId == actor && k.Fingerprint == fingerprint && k.PublicKey == canonical &&
                k.Slot > 0 && k.VerifiedAt != null && k.RevokedAt == null, token);
            return matched ?? throw new DmsException(401, "No matching verified SSH key is registered for your account.");
        }

        var keys = await db.PersonalSshKeys.AsNoTracking().NotCacheable()
            .Where(k => k.UserId == actor && k.Slot > 0 && k.VerifiedAt != null && k.RevokedAt == null)
            .OrderBy(k => k.Slot)
            .ToListAsync(token);
        if (keys.Count == 0)
            throw new DmsException(401, "No verified SSH key is registered for your account.");
        if (requireHardwareTouch)
        {
            var hardwareKeys = keys.Where(k => PersonalSshKeys.IsSecurityKey(k.PublicKey)).ToList();
            if (hardwareKeys.Count == 1) return hardwareKeys[0];
            if (hardwareKeys.Count == 0)
                throw new DmsException(403, "A FIDO2/YubiKey hardware SSH key (sk-*) is required to approve this high-risk Lockbox.");
            throw new DmsException(409, "Multiple hardware SSH keys are registered for your account. Specify --identity or --ssh-key-id.");
        }
        if (keys.Count == 1) return keys[0];
        throw new DmsException(409, "Multiple verified SSH keys are registered for your account. Specify --identity or --ssh-key-id.");
    }

    private async Task RecordFailureAsync(string actor, Guid challengeId, string detail, CancellationToken token)
    {
        db.AuditEvents.Add(new AuditEvent
        {
            ActorId = actor,
            Action = "step-up.failed",
            ResourceId = challengeId,
            Detail = detail
        });
        await db.SaveChangesAsync(token);
    }

    private static DmsException Rejected() => new(401, "Step-up verification failed. Request a new confirmation challenge.");
}
