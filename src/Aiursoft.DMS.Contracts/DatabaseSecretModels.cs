using System.Text;
using System.Text.Json;
using Newtonsoft.Json;

namespace Aiursoft.DMS.Contracts;

public sealed record DatabaseUpsertInput(
    string? Connection,
    string Database,
    string Table,
    string[] MatchColumns,
    Dictionary<string, JsonElement> Values,
    string[]? SecretColumns = null,
    int TimeoutSeconds = 30,
    string? Container = null) : IOperationInput
{
    public void Validate()
    {
        OperationValidation.DatabaseTarget(Connection, Container);
        OperationValidation.Identifier(Database);
        OperationValidation.Identifier(Table);
        ArgumentNullException.ThrowIfNull(MatchColumns);
        ArgumentNullException.ThrowIfNull(Values);

        if (MatchColumns.Length is < 1 or > 20 ||
            MatchColumns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != MatchColumns.Length)
            throw new ArgumentException("Specify 1 to 20 unique match columns.");
        foreach (var col in MatchColumns) OperationValidation.Identifier(col);

        if (Values.Count is < 1 or > 100)
            throw new ArgumentException("Specify 1 to 100 non-secret column values.");

        var valueKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (col, val) in Values)
        {
            OperationValidation.Identifier(col);
            if (!valueKeys.Add(col))
                throw new ArgumentException($"Duplicate column '{col}' in Values.");
            if (val.ValueKind is not (JsonValueKind.Null or JsonValueKind.String or JsonValueKind.Number
                    or JsonValueKind.True or JsonValueKind.False) ||
                val.GetRawText().Length > 65536)
                throw new ArgumentException($"Column '{col}' value must be a bounded scalar JSON value (max 64 KiB).");
        }

        foreach (var matchCol in MatchColumns)
        {
            if (!valueKeys.Contains(matchCol))
                throw new ArgumentException($"Match column '{matchCol}' must be included in Values.");
        }

        if (SecretColumns != null)
        {
            if (SecretColumns.Length > 20 ||
                SecretColumns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != SecretColumns.Length)
                throw new ArgumentException("Specify at most 20 unique secret columns.");
            foreach (var secretCol in SecretColumns)
            {
                OperationValidation.Identifier(secretCol);
                if (valueKeys.Contains(secretCol))
                    throw new ArgumentException($"Secret column '{secretCol}' must not also appear in Values.");
            }
        }

        if (TimeoutSeconds is < 1 or > 300)
            throw new ArgumentException("Timeout must be 1 to 300 seconds.");
    }
}

public sealed record DatabaseUpsertSubmission(
    Guid MachineId,
    string Reason,
    string UpsertInputJson,
    [property: JsonConverter(typeof(VerbatimStringDictionaryConverter))]
    Dictionary<string, string> Secrets)
{
    public override string ToString() => nameof(DatabaseUpsertSubmission);
}

public sealed record DatabaseUpsertSecretsPayload(
    [property: JsonConverter(typeof(VerbatimStringDictionaryConverter))]
    Dictionary<string, string> Secrets)
{
    public override string ToString() => nameof(DatabaseUpsertSecretsPayload);

    public void Validate(IReadOnlyCollection<string> expectedColumns)
    {
        ArgumentNullException.ThrowIfNull(Secrets);
        if (Secrets.Count != expectedColumns.Count)
            throw new ArgumentException("Secret values must match the declared SecretColumns exactly.");
        foreach (var column in expectedColumns)
        {
            if (!Secrets.TryGetValue(column, out var value))
                throw new ArgumentException($"Secret value for column '{column}' must be nonempty UTF-8 text without NUL (max 16 KiB).");
            ValidateSecretValue(column, value);
        }
    }

    public Dictionary<string, string> CanonicalizeAndValidate(IReadOnlyCollection<string> expectedColumns)
    {
        ArgumentNullException.ThrowIfNull(Secrets);
        if (Secrets.Count != expectedColumns.Count)
            throw new ArgumentException("Secret values must match the declared SecretColumns exactly.");

        var caseInsensitive = new Dictionary<string, string>(Secrets.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in Secrets)
        {
            if (!caseInsensitive.TryAdd(key, value))
                throw new ArgumentException($"Duplicate secret column '{key}' in secret values.");
        }

        var canonical = new Dictionary<string, string>(expectedColumns.Count, StringComparer.Ordinal);
        foreach (var column in expectedColumns)
        {
            if (!Secrets.TryGetValue(column, out var value) && !caseInsensitive.TryGetValue(column, out value))
                throw new ArgumentException($"Secret value for column '{column}' must be nonempty UTF-8 text without NUL (max 16 KiB).");
            ValidateSecretValue(column, value);
            canonical[column] = value;
        }

        return canonical;
    }

    private static void ValidateSecretValue(string column, string? value)
    {
        if (string.IsNullOrEmpty(value) ||
            value.Contains('\0') ||
            Encoding.UTF8.GetByteCount(value) > 16384)
            throw new ArgumentException($"Secret value for column '{column}' must be nonempty UTF-8 text without NUL (max 16 KiB).");
    }
}

internal sealed class VerbatimStringDictionaryConverter : JsonConverter<Dictionary<string, string>>
{
    public override void WriteJson(JsonWriter writer, Dictionary<string, string>? value, Newtonsoft.Json.JsonSerializer serializer)
    {
        if (value == null)
        {
            writer.WriteNull();
            return;
        }

        writer.WriteStartObject();
        foreach (var (key, item) in value)
        {
            writer.WritePropertyName(key);
            writer.WriteValue(item);
        }

        writer.WriteEndObject();
    }

    public override Dictionary<string, string>? ReadJson(
        JsonReader reader,
        Type objectType,
        Dictionary<string, string>? existingValue,
        bool hasExistingValue,
        Newtonsoft.Json.JsonSerializer serializer)
    {
        if (reader.TokenType == JsonToken.Null)
            return null;
        if (reader.TokenType != JsonToken.StartObject)
            throw new JsonSerializationException("Expected JSON object for secret column map.");

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.TokenType == JsonToken.EndObject)
                return result;
            if (reader.TokenType != JsonToken.PropertyName)
                throw new JsonSerializationException("Expected property name in secret column map.");

            var key = (string)reader.Value!;
            if (!reader.Read())
                throw new JsonSerializationException("Unexpected end of JSON while reading secret column map.");
            if (reader.TokenType != JsonToken.String)
                throw new JsonSerializationException($"Secret value for column '{key}' must be a JSON string.");

            if (!result.TryAdd(key, (string)reader.Value!))
                throw new JsonSerializationException($"Duplicate secret column '{key}' in secret column map.");
        }

        throw new JsonSerializationException("Unexpected end of JSON while reading secret column map.");
    }
}
