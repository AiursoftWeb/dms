using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;
using Newtonsoft.Json;

namespace Aiursoft.DMS.Entities;

public sealed class StepUpChallenge
{
    [Key] public Guid Id { get; init; } = Guid.NewGuid();
    [MaxLength(450)] public required string UserId { get; init; }
    [ForeignKey(nameof(UserId)), JsonIgnore, NotNull] public User? User { get; set; }
    /// <summary>
    /// Target Lockbox request ID; null when the challenge is used for a non-Lockbox flow such as WebAuthn key registration.
    /// </summary>
    public Guid? LockboxId { get; init; }
    [MaxLength(32)] public required string Channel { get; init; }
    /// <summary>
    /// Registered PersonalSshKey ID when Channel is SshSig; null for WebAuthn challenges.
    /// </summary>
    public Guid? KeyId { get; init; }
    [ForeignKey(nameof(KeyId)), JsonIgnore] public PersonalSshKey? Key { get; set; }
    [MaxLength(128)] public required string PayloadHash { get; init; }
    [MaxLength(2048)] public required string Audience { get; init; }
    [MaxLength(128)] public required string Nonce { get; init; }
    public DateTime ExpiresAt { get; init; }
    /// <summary>
    /// UTC timestamp when the challenge was consumed; null means not yet consumed and does not imply it is still valid.
    /// </summary>
    public DateTime? ConsumedAt { get; set; }
    [ConcurrencyCheck] public int Attempts { get; set; }
}
