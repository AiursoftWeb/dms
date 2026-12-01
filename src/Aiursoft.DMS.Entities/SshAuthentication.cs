using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;
using Newtonsoft.Json;

namespace Aiursoft.DMS.Entities;

public sealed class SshAuthenticationChallenge
{
    [Key] public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid KeyId { get; init; }
    [ForeignKey(nameof(KeyId)), JsonIgnore, NotNull] public PersonalSshKey? Key { get; set; }
    [MaxLength(450)] public required string UserId { get; init; }
    [ForeignKey(nameof(UserId)), JsonIgnore, NotNull] public User? User { get; set; }
    [MaxLength(2048)] public required string Audience { get; init; }
    [MaxLength(128)] public required string Nonce { get; init; }
    public DateTime ExpiresAt { get; init; }
    /// <summary>
    /// 挑战成功兑换的 UTC 时间；null 表示尚未消费，不代表仍然有效。
    /// </summary>
    public DateTime? ConsumedAt { get; set; }
    [ConcurrencyCheck] public int Attempts { get; set; }
}

public sealed class SshAuthenticationSession
{
    [Key] public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid KeyId { get; init; }
    [ForeignKey(nameof(KeyId)), JsonIgnore, NotNull] public PersonalSshKey? Key { get; set; }
    [MaxLength(450)] public required string UserId { get; init; }
    [ForeignKey(nameof(UserId)), JsonIgnore, NotNull] public User? User { get; set; }
    [MaxLength(64)] public required string TokenHash { get; init; }
    [MaxLength(2048)] public required string Audience { get; init; }
    [MaxLength(256)] public required string SecurityStamp { get; init; }
    public DateTime ExpiresAt { get; init; }
    /// <summary>
    /// 会话显式撤销的 UTC 时间；null 表示未显式撤销，仍需检查到期、公钥和账号状态。
    /// </summary>
    public DateTime? RevokedAt { get; set; }
    public Guid AuthenticationEventId { get; init; }
    [MaxLength(100)] public required string KeyType { get; init; }
    /// <summary>
    /// 验签后的用户在场标志；null 表示该密钥类型不提供此证据，不能当作 false。
    /// </summary>
    public bool? UserPresent { get; init; }
    /// <summary>
    /// 验签后的用户验证标志；null 表示该密钥类型不提供此证据，不能当作 false。
    /// </summary>
    public bool? UserVerified { get; init; }
    /// <summary>
    /// 验签后的认证器计数器；null 表示该密钥类型不提供计数器，零是有效观测值。
    /// </summary>
    public long? Counter { get; init; }
}
