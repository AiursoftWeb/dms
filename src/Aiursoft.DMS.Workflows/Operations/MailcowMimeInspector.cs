using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Aiursoft.DMS.Workflows.Operations;

public static partial class MailcowMimeInspector
{
    public sealed record ParsedHeaders(
        string? From,
        IReadOnlyList<string> FromAddresses,
        string? ReplyTo,
        string? ReturnPath,
        string? To,
        string? Subject,
        string? Date,
        string? MessageId,
        string? ListUnsubscribe,
        IReadOnlyList<string> AuthenticationResults,
        IReadOnlyList<string> ArcAuthenticationResults,
        IReadOnlyList<string> ReceivedSpf,
        IReadOnlyList<string> DkimSummaries,
        string? SpamdResult);

    public static ParsedHeaders ParseHeaders(string rawHeaders)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var normalized = rawHeaders.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        string? currentName = null;
        var currentValue = new StringBuilder();

        void Flush()
        {
            if (currentName == null) return;
            if (!map.TryGetValue(currentName, out var list))
            {
                list = [];
                map[currentName] = list;
            }
            list.Add(currentValue.ToString().Trim());
        }

        foreach (var line in normalized.Split('\n'))
        {
            if (line.Length == 0) break;
            if (line[0] is ' ' or '\t')
            {
                if (currentName != null)
                    currentValue.Append(' ').Append(line.Trim());
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            Flush();
            currentName = line[..colon].Trim();
            currentValue.Clear();
            currentValue.Append(line[(colon + 1)..].Trim());
        }
        Flush();

        string? First(string key) => map.TryGetValue(key, out var list) && list.Count > 0
            ? DecodeHeaderValue(list[0])
            : null;

        IReadOnlyList<string> All(string key) => map.TryGetValue(key, out var list)
            ? list.Select(DecodeHeaderValue).ToArray()
            : [];

        var from = First("From");
        var dkimRaw = map.TryGetValue("DKIM-Signature", out var dkimList) ? dkimList : [];
        return new ParsedHeaders(
            From: from,
            FromAddresses: ExtractEmailAddresses(from),
            ReplyTo: First("Reply-To"),
            ReturnPath: First("Return-Path"),
            To: First("To"),
            Subject: First("Subject"),
            Date: First("Date"),
            MessageId: First("Message-ID"),
            ListUnsubscribe: First("List-Unsubscribe"),
            AuthenticationResults: All("Authentication-Results"),
            ArcAuthenticationResults: All("ARC-Authentication-Results"),
            ReceivedSpf: All("Received-SPF"),
            DkimSummaries: ExtractDkimSummaries(dkimRaw),
            SpamdResult: First("X-Spamd-Result"));
    }

    public static IReadOnlyList<string> ExtractEmailAddresses(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue)) return [];
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match angle in AngleBracketAddress().Matches(headerValue))
        {
            var address = angle.Groups[1].Value.Trim().ToLowerInvariant();
            if (seen.Add(address)) results.Add(address);
        }

        if (results.Count > 0) return results;

        foreach (Match bare in BareEmailAddress().Matches(headerValue))
        {
            var address = bare.Value.Trim().ToLowerInvariant();
            if (seen.Add(address)) results.Add(address);
        }

        return results;
    }

    public static IReadOnlyList<string> ExtractDkimSummaries(IReadOnlyList<string> dkimHeaders)
    {
        var summaries = new List<string>();
        foreach (var header in dkimHeaders)
        {
            var domain = DkimTagDomain().Match(header).Groups[1].Value;
            var selector = DkimTagSelector().Match(header).Groups[1].Value;
            var algo = DkimTagAlgorithm().Match(header).Groups[1].Value;
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(domain)) parts.Add($"d={domain}");
            if (!string.IsNullOrEmpty(selector)) parts.Add($"s={selector}");
            if (!string.IsNullOrEmpty(algo)) parts.Add($"a={algo}");
            if (parts.Count > 0) summaries.Add(string.Join("; ", parts));
        }
        return summaries;
    }

    public static IReadOnlyList<string> ExtractSanitizedLinks(string rawBody, int maxLinks = 50)
    {
        if (string.IsNullOrWhiteSpace(rawBody)) return [];
        var normalized = rawBody.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var texts = new List<string>();
        if (normalized.Contains("=3D", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("=\n", StringComparison.Ordinal))
        {
            texts.Add(DecodeQuotedPrintable(normalized));
        }
        else
        {
            texts.Add(normalized);
        }

        foreach (Match b64 in Base64MimeBlock().Matches(normalized))
        {
            var compact = Whitespace().Replace(b64.Groups[1].Value, string.Empty);
            if (compact.Length is < 16 or > 262144) continue;
            try
            {
                var bytes = Convert.FromBase64String(compact);
                texts.Add(Encoding.UTF8.GetString(bytes));
            }
            catch (FormatException)
            {
            }
        }

        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string rawUrl)
        {
            if (results.Count >= maxLinks) return;
            var decoded = WebUtility.HtmlDecode(rawUrl.Trim()).TrimEnd('.', ',', ';', ')', ']', '>', '"', '\'');
            var sanitized = SanitizeUrl(decoded);
            if (sanitized != null && seen.Add(sanitized))
                results.Add(sanitized);
        }

        foreach (var text in texts)
        {
            foreach (Match href in HtmlHrefAttribute().Matches(text))
            {
                var val = href.Groups[1].Success ? href.Groups[1].Value : href.Groups[2].Value;
                AddCandidate(val);
            }

            foreach (Match bare in BareHttpUrl().Matches(text))
                AddCandidate(bare.Value);

            foreach (Match mailto in BareMailtoUrl().Matches(text))
                AddCandidate(mailto.Value);
        }

        return results;
    }

    public static string? SanitizeUrl(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return null;
        if (candidate.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            var addrPart = candidate[7..];
            var qIndex = addrPart.IndexOf('?');
            if (qIndex >= 0) addrPart = addrPart[..qIndex];
            addrPart = addrPart.Trim();
            return addrPart.Length is > 2 and <= 254 ? $"mailto:{addrPart}" : null;
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)) return null;
        if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            return null;
        if (string.IsNullOrWhiteSpace(uri.Host)) return null;

        var builder = new StringBuilder();
        builder.Append(uri.Scheme.ToLowerInvariant()).Append("://").Append(uri.Host.ToLowerInvariant());
        if (!uri.IsDefaultPort) builder.Append(':').Append(uri.Port.ToString(CultureInfo.InvariantCulture));

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            builder.Append('/');
            builder.Append(IsOpaqueTokenSegment(segment) ? "<redacted>" : segment);
        }
        if (segments.Length == 0) builder.Append('/');

        if (!string.IsNullOrEmpty(uri.Query))
        {
            var keys = uri.Query.TrimStart('?')
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(pair =>
                {
                    var eq = pair.IndexOf('=');
                    var key = eq >= 0 ? pair[..eq] : pair;
                    return key.Length > 40 ? key[..40] : key;
                })
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(10)
                .ToArray();
            if (keys.Length > 0)
            {
                builder.Append('?');
                builder.Append(string.Join('&', keys.Select(k => $"{k}=<redacted>")));
            }
        }

        return builder.ToString();
    }

    public static string DecodeHeaderValue(string value)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains("=?", StringComparison.Ordinal))
            return value;

        var collapsed = EncodedWordSeparator().Replace(value, string.Empty);
        return EncodedWord().Replace(collapsed, match =>
        {
            var charset = match.Groups[1].Value;
            var encoding = match.Groups[2].Value;
            var payload = match.Groups[3].Value;
            try
            {
                var enc = string.Equals(charset, "utf-8", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(charset, "utf8", StringComparison.OrdinalIgnoreCase)
                    ? Encoding.UTF8
                    : Encoding.GetEncoding(charset);
                if (string.Equals(encoding, "B", StringComparison.OrdinalIgnoreCase))
                    return enc.GetString(Convert.FromBase64String(payload));
                if (string.Equals(encoding, "Q", StringComparison.OrdinalIgnoreCase))
                    return enc.GetString(DecodeQEncoding(payload));
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or DecoderFallbackException)
            {
                return match.Value;
            }
            return match.Value;
        });
    }

    private static bool IsOpaqueTokenSegment(string segment)
    {
        if (segment.Length >= 24 && OpaqueToken().IsMatch(segment)) return true;
        if (segment.Length >= 16 && HexToken().IsMatch(segment)) return true;
        return false;
    }

    private static string DecodeQuotedPrintable(string input)
    {
        var withoutSoftBreaks = input.Replace("=\n", string.Empty, StringComparison.Ordinal);
        return QuotedPrintableHex().Replace(withoutSoftBreaks, match =>
        {
            var byteValue = Convert.ToByte(match.Groups[1].Value, 16);
            return byteValue is >= 32 and <= 126 ? ((char)byteValue).ToString() : " ";
        });
    }

    private static byte[] DecodeQEncoding(string payload)
    {
        var bytes = new List<byte>(payload.Length);
        for (var i = 0; i < payload.Length; i++)
        {
            if (payload[i] == '_')
            {
                bytes.Add((byte)' ');
            }
            else if (payload[i] == '=' && i + 2 < payload.Length &&
                     byte.TryParse(payload.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            {
                bytes.Add(b);
                i += 2;
            }
            else
            {
                bytes.Add((byte)payload[i]);
            }
        }
        return [.. bytes];
    }

    [GeneratedRegex(@"<\s*([a-zA-Z0-9.!#$%&'*+/=?^_`{|}~-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,})\s*>")]
    private static partial Regex AngleBracketAddress();

    [GeneratedRegex(@"[a-zA-Z0-9.!#$%&'*+/=?^_`{|}~-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}")]
    private static partial Regex BareEmailAddress();

    [GeneratedRegex(@"(?:^|[\s;])d=([^\s;]+)", RegexOptions.IgnoreCase)]
    private static partial Regex DkimTagDomain();

    [GeneratedRegex(@"(?:^|[\s;])s=([^\s;]+)", RegexOptions.IgnoreCase)]
    private static partial Regex DkimTagSelector();

    [GeneratedRegex(@"(?:^|[\s;])a=([^\s;]+)", RegexOptions.IgnoreCase)]
    private static partial Regex DkimTagAlgorithm();

    [GeneratedRegex(@"Content-Transfer-Encoding:\s*base64[^\n]*\n(?:[^\n]+\n)*?\n([A-Za-z0-9+/=\s]{16,})(?=\n--|\z)", RegexOptions.IgnoreCase)]
    private static partial Regex Base64MimeBlock();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"href\s*=\s*(?:""([^""]+)""|'([^']+)')", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlHrefAttribute();

    [GeneratedRegex(@"https?://[^\s<>""'\)]+", RegexOptions.IgnoreCase)]
    private static partial Regex BareHttpUrl();

    [GeneratedRegex(@"mailto:[^\s<>""'\)]+", RegexOptions.IgnoreCase)]
    private static partial Regex BareMailtoUrl();

    [GeneratedRegex(@"\A[A-Za-z0-9_~.-]+\z")]
    private static partial Regex OpaqueToken();

    [GeneratedRegex(@"\A[0-9a-fA-F]+\z")]
    private static partial Regex HexToken();

    [GeneratedRegex(@"=([0-9A-Fa-f]{2})")]
    private static partial Regex QuotedPrintableHex();

    [GeneratedRegex(@"(?<=\?=)\s+(?==\?)")]
    private static partial Regex EncodedWordSeparator();

    [GeneratedRegex(@"=\?([^?]+)\?([BQ])\?([^?]*)\?=", RegexOptions.IgnoreCase)]
    private static partial Regex EncodedWord();
}
