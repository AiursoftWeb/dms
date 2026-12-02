using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Aiursoft.DMS.Contracts;

public enum BoxSecretMetadataState
{
    Unannotated = 0,
    Never = 1,
    Dated = 2,
    Invalid = 3
}

public static partial class BoxSecretMetadataPolicy
{
    public const string Never = "never";
    public const int MaxNoteBytes = 120;
    public const int MaxMetadataBatchSize = 200;

    public static string NormalizeExpiresAt(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Specify an expiration date as YYYY-MM-DD or never.");
        var trimmed = value.Trim();
        if (string.Equals(trimmed, Never, StringComparison.OrdinalIgnoreCase))
            return Never;
        if (TryParseDate(trimmed, out var date))
            return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        throw new ArgumentException("Specify an expiration date as YYYY-MM-DD (between 2000-01-01 and 2100-12-31) or never.");
    }

    public static string NormalizeExpiresAtWithRelative(string? value, DateOnly todayUtc)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Specify an expiration date as YYYY-MM-DD, +Nd (for example +90d), or never.");
        var trimmed = value.Trim();
        var relative = RelativeDays().Match(trimmed);
        if (relative.Success)
        {
            var days = int.Parse(relative.Groups[1].Value, CultureInfo.InvariantCulture);
            if (days is < 1 or > 3650)
                throw new ArgumentException("Relative expiration days must be between +1d and +3650d.");
            var target = todayUtc.AddDays(days);
            if (target.Year is < 2000 or > 2100)
                throw new ArgumentException("Computed expiration date must be between 2000-01-01 and 2100-12-31.");
            return target.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        return NormalizeExpiresAt(trimmed);
    }

    public static bool TryParseDate(string? value, out DateOnly date)
    {
        if (!string.IsNullOrEmpty(value) &&
            DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date) &&
            date.Year is >= 2000 and <= 2100)
            return true;
        date = default;
        return false;
    }

    public static string? NormalizeNote(string? note)
    {
        if (string.IsNullOrWhiteSpace(note))
            return null;
        if (note.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new ArgumentException("Secret note must be a single line without control characters.");
        var trimmed = note.Trim();
        if (trimmed.Any(char.IsControl))
            throw new ArgumentException("Secret note cannot contain control characters.");
        if (Encoding.UTF8.GetByteCount(trimmed) > MaxNoteBytes)
            throw new ArgumentException($"Secret note must be at most {MaxNoteBytes} UTF-8 bytes.");
        return trimmed;
    }

    public static void ValidateCanonicalExpiresAt(string? value)
    {
        var normalized = NormalizeExpiresAt(value);
        if (!string.Equals(value, normalized, StringComparison.Ordinal))
            throw new ArgumentException("Expiration date must be normalized to YYYY-MM-DD or lowercase never.");
    }

    public static void ValidateCanonicalNote(string? note)
    {
        if (note == null) return;
        var normalized = NormalizeNote(note);
        if (normalized == null || !string.Equals(note, normalized, StringComparison.Ordinal))
            throw new ArgumentException("Secret note must be null or a trimmed single-line string.");
    }

    [GeneratedRegex(@"\A\+(\d{1,4})[dD]\z")]
    private static partial Regex RelativeDays();
}

public sealed partial record BoxSecretInput(string Name)
{
    public void Validate()
    {
        if (string.IsNullOrEmpty(Name) || !KeyName().IsMatch(Name))
            throw new ArgumentException("Specify a valid .env.prod key name.");
    }

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]{0,127}\z")]
    private static partial Regex KeyName();
}

public sealed record BoxSetSecretInput(
    string Name,
    string ExpiresAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null)
{
    public void Validate()
    {
        new BoxSecretInput(Name).Validate();
        BoxSecretMetadataPolicy.ValidateCanonicalExpiresAt(ExpiresAt);
        BoxSecretMetadataPolicy.ValidateCanonicalNote(Note);
    }

    public static BoxSetSecretInput Create(string name, string expiresAt, string? note = null)
    {
        var input = new BoxSetSecretInput(
            name,
            BoxSecretMetadataPolicy.NormalizeExpiresAt(expiresAt),
            BoxSecretMetadataPolicy.NormalizeNote(note));
        input.Validate();
        return input;
    }
}

public sealed record BoxSecretMetadataUpdate(
    string Name,
    string ExpiresAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null)
{
    public void Validate()
    {
        new BoxSecretInput(Name).Validate();
        BoxSecretMetadataPolicy.ValidateCanonicalExpiresAt(ExpiresAt);
        BoxSecretMetadataPolicy.ValidateCanonicalNote(Note);
    }

    public static BoxSecretMetadataUpdate Create(string name, string expiresAt, string? note = null)
    {
        var update = new BoxSecretMetadataUpdate(
            name,
            BoxSecretMetadataPolicy.NormalizeExpiresAt(expiresAt),
            BoxSecretMetadataPolicy.NormalizeNote(note));
        update.Validate();
        return update;
    }
}

public sealed record BoxSetSecretMetadataInput(IReadOnlyList<BoxSecretMetadataUpdate> Updates)
{
    public void Validate()
    {
        if (Updates == null || Updates.Count == 0)
            throw new ArgumentException("Specify at least one Box secret metadata update.");
        if (Updates.Count > BoxSecretMetadataPolicy.MaxMetadataBatchSize)
            throw new ArgumentException($"At most {BoxSecretMetadataPolicy.MaxMetadataBatchSize} Box secret metadata updates can be submitted together.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var update in Updates)
        {
            if (update == null)
                throw new ArgumentException("Box secret metadata update cannot be null.");
            update.Validate();
            if (!seen.Add(update.Name))
                throw new ArgumentException($"Duplicate Box secret key '{update.Name}' in metadata updates.");
        }
    }
}

public sealed record BoxSetSecretMetadataResult(IReadOnlyList<string> UpdatedKeys);

// ReSharper disable NotAccessedPositionalProperty.Global
public sealed record BoxSecretEntry(
    string Name,
    bool Configured,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BoxSecretMetadataState? MetadataState = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExpiresAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UpdatedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null);

public sealed record BoxSecretsResult(IReadOnlyList<BoxSecretEntry> Keys);

public sealed record BoxSecretSummary(
    string Name,
    bool Configured,
    string? Fingerprint,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BoxSecretMetadataState? MetadataState = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExpiresAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UpdatedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null);

public sealed record BoxSecretResult(string Name);

public sealed record BoxSecretAuditItem(
    string Name,
    bool Configured,
    string ExpiresAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UpdatedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null);

public sealed record BoxSecretAuditResult(
    bool HasBoxEnv,
    string? RepositoryName,
    DateTimeOffset ObservedAtUtc,
    int TotalKeys,
    int ConfiguredKeys,
    int NeverExpiresCount,
    int DatedCount,
    int UnannotatedCount,
    int InvalidCount,
    IReadOnlyList<BoxSecretAuditItem> DatedKeys,
    IReadOnlyList<string> UnannotatedKeys,
    IReadOnlyList<string> InvalidKeys)
{
    [JsonConstructor]
    public BoxSecretAuditResult(
        bool hasBoxEnv,
        DateTimeOffset observedAtUtc,
        int totalKeys,
        int configuredKeys,
        int neverExpiresCount,
        int datedCount,
        int unannotatedCount,
        int invalidCount,
        IReadOnlyList<BoxSecretAuditItem> datedKeys,
        IReadOnlyList<string> unannotatedKeys,
        IReadOnlyList<string> invalidKeys,
        string? repositoryName = null)
        : this(
            hasBoxEnv,
            repositoryName,
            observedAtUtc,
            totalKeys,
            configuredKeys,
            neverExpiresCount,
            datedCount,
            unannotatedCount,
            invalidCount,
            datedKeys,
            unannotatedKeys,
            invalidKeys)
    {
    }
}

public sealed record BoxSecretSubmission(Guid MachineId, string Reason, BoxSetSecretInput Key, string Value)
{
    public override string ToString() => nameof(BoxSecretSubmission);
}

public sealed record BoxSecretValue(string Value)
{
    public override string ToString() => nameof(BoxSecretValue);

    public void Validate()
    {
        if (string.IsNullOrEmpty(Value) || Value.IndexOfAny(['\r', '\n', '\0']) >= 0 ||
            Encoding.UTF8.GetByteCount(Value) > 4096)
            throw new ArgumentException("Enter one nonempty secret value of at most 4096 UTF-8 bytes.");
    }
}
