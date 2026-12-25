using System.Text;
using System.Text.RegularExpressions;

namespace Aiursoft.DMS.Workflows.Operations;

public sealed record RedactedSystemdUnit(
    string[] Files,
    string Content,
    int TotalLines,
    bool Truncated,
    int RedactedCount);

public static partial class SystemdUnitRedactor
{
    public const string RedactionPolicy =
        "Sensitive Environment= entries, SetCredential= values, and credential-like Exec* arguments/URIs are replaced with [redacted]; EnvironmentFile= paths are shown without reading external files.";

    private static readonly string[] ExecDirectives =
    [
        "ExecStart", "ExecStartPre", "ExecStartPost",
        "ExecReload", "ExecStop", "ExecStopPost", "ExecCondition"
    ];

    public static RedactedSystemdUnit Redact(string rawOutput, int maxLines)
    {
        var rawLines = rawOutput.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n');
        // Drop a single trailing empty line caused by trailing newline in stdout.
        var totalLines = rawLines.Length > 0 && rawLines[^1].Length == 0
            ? rawLines.Length - 1
            : rawLines.Length;

        List<string> files = [];
        List<string> outputLines = [];
        var redactedCount = 0;
        var inEnvironmentContinuation = false;
        var inExecContinuation = false;

        for (var i = 0; i < totalLines; i++)
        {
            var line = rawLines[i];
            var trimmed = line.TrimStart();

            if (trimmed.StartsWith("# /", StringComparison.Ordinal))
            {
                var path = trimmed[2..].Trim();
                if (path.Length > 0 && !files.Any(f => string.Equals(f, path, StringComparison.Ordinal)))
                    files.Add(path);
                inEnvironmentContinuation = false;
                inExecContinuation = false;
                if (outputLines.Count < maxLines) outputLines.Add(line);
                continue;
            }

            string processed;
            var endsWithContinuation = line.TrimEnd().EndsWith('\\');

            if (inEnvironmentContinuation)
            {
                (processed, var count) = RedactEnvironmentValueSegment(line);
                redactedCount += count;
                inEnvironmentContinuation = endsWithContinuation;
            }
            else if (inExecContinuation)
            {
                (processed, var count) = RedactExecSegment(line);
                redactedCount += count;
                inExecContinuation = endsWithContinuation;
            }
            else if (TrySplitDirective(line, out var directive, out var prefix, out var value))
            {
                if (directive.Equals("Environment", StringComparison.OrdinalIgnoreCase))
                {
                    var (redactedVal, count) = RedactEnvironmentValueSegment(value);
                    processed = prefix + redactedVal;
                    redactedCount += count;
                    inEnvironmentContinuation = endsWithContinuation;
                }
                else if (directive.Equals("SetCredential", StringComparison.OrdinalIgnoreCase) ||
                         directive.Equals("SetCredentialEncrypted", StringComparison.OrdinalIgnoreCase))
                {
                    var (redactedVal, count) = RedactSetCredentialValue(value);
                    processed = prefix + redactedVal;
                    redactedCount += count;
                }
                else if (ExecDirectives.Any(d => directive.Equals(d, StringComparison.OrdinalIgnoreCase)))
                {
                    var (redactedVal, count) = RedactExecSegment(value);
                    processed = prefix + redactedVal;
                    redactedCount += count;
                    inExecContinuation = endsWithContinuation;
                }
                else
                {
                    processed = line;
                }
            }
            else
            {
                processed = line;
            }

            if (outputLines.Count < maxLines) outputLines.Add(processed);
        }

        var truncated = totalLines > maxLines;
        return new RedactedSystemdUnit(
            files.ToArray(),
            string.Join('\n', outputLines),
            totalLines,
            truncated,
            redactedCount);
    }

    private static bool TrySplitDirective(string line, out string directive, out string prefix, out string value)
    {
        directive = string.Empty;
        prefix = string.Empty;
        value = string.Empty;

        var trimmed = line.TrimStart();
        if (trimmed.Length == 0 || trimmed[0] is '#' or ';' or '[')
            return false;

        var eq = line.IndexOf('=');
        if (eq <= 0)
            return false;

        directive = line[..eq].Trim();
        if (directive.Length == 0 || directive.Any(char.IsWhiteSpace))
            return false;

        prefix = line[..(eq + 1)];
        value = line[(eq + 1)..];
        return true;
    }

    private static (string Result, int RedactedCount) RedactSetCredentialValue(string value)
    {
        var colon = value.IndexOf(':');
        if (colon < 0)
        {
            var trimmed = value.Trim();
            if (trimmed.Length == 0) return (value, 0);
            return ($"[redacted len={trimmed.Length}]", 1);
        }

        var name = value[..colon];
        var secret = value[(colon + 1)..];
        return ($"{name}:[redacted len={secret.Length}]", 1);
    }

    private static (string Result, int RedactedCount) RedactEnvironmentValueSegment(string value)
    {
        var sb = new StringBuilder(value.Length);
        var count = 0;
        var i = 0;

        while (i < value.Length)
        {
            if (char.IsWhiteSpace(value[i]))
            {
                sb.Append(value[i]);
                i++;
                continue;
            }

            if (value[i] == '\\' && i == value.Length - 1)
            {
                sb.Append('\\');
                break;
            }

            if (value[i] is '"' or '\'')
            {
                var quote = value[i];
                var start = i + 1;
                var j = start;
                while (j < value.Length)
                {
                    if (value[j] == '\\' && j + 1 < value.Length)
                    {
                        j += 2;
                        continue;
                    }

                    if (value[j] == quote) break;
                    j++;
                }

                var inner = value[start..Math.Min(j, value.Length)];
                var summary = SwarmOperations.RedactEnvironmentEntry(inner);
                if (summary.Redacted)
                {
                    count++;
                    sb.Append(quote).Append(summary.Key).Append('=').Append(summary.Value).Append(quote);
                }
                else
                {
                    sb.Append(value[i..Math.Min(j + 1, value.Length)]);
                }

                i = j < value.Length ? j + 1 : value.Length;
            }
            else
            {
                var start = i;
                while (i < value.Length && !char.IsWhiteSpace(value[i])) i++;
                var token = value[start..i];
                var summary = SwarmOperations.RedactEnvironmentEntry(token);
                if (summary.Redacted)
                {
                    count++;
                    sb.Append(summary.Key).Append('=').Append(summary.Value);
                }
                else
                {
                    sb.Append(token);
                }
            }
        }

        return (sb.ToString(), count);
    }

    private static (string Result, int RedactedCount) RedactExecSegment(string value)
    {
        var count = 0;
        var current = SensitiveFlagEqualsRegex().Replace(value, m =>
        {
            count++;
            return m.Groups[1].Value + "[redacted]";
        });
        current = SensitiveFlagSpaceRegex().Replace(current, m =>
        {
            count++;
            return m.Groups[1].Value + "[redacted]";
        });
        current = EmbeddedCredentialUriRegex().Replace(current, m =>
        {
            count++;
            return m.Groups[1].Value + "[redacted]@";
        });
        current = KnownSecretTokenRegex().Replace(current, _ =>
        {
            count++;
            return "[redacted]";
        });
        return (current, count);
    }

    [GeneratedRegex(@"(--(?:[\w-]*?(?:token|password|passwd|secret|api-?key|auth|bearer|credential|private-?key)[\w-]*)=)(?:""[^""]*""|'[^']*'|\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex SensitiveFlagEqualsRegex();

    [GeneratedRegex(@"(--(?:[\w-]*?(?:token|password|passwd|secret|api-?key|auth|bearer|credential|private-?key)[\w-]*)\s+)(?:""[^""]*""|'[^']*'|\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex SensitiveFlagSpaceRegex();

    [GeneratedRegex(@"([a-zA-Z][a-zA-Z0-9+.-]*://)([^/\s:@]+:[^/\s@]+)@")]
    private static partial Regex EmbeddedCredentialUriRegex();

    [GeneratedRegex(@"\b(?:glpat-|dmsu_|ghp_|gho_|github_pat_|sk-proj-|sk-ant-|xoxb-|xoxp-|AIza)[A-Za-z0-9_\-\.]{8,}")]
    private static partial Regex KnownSecretTokenRegex();
}
