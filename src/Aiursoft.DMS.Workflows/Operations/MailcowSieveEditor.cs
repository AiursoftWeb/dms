using System.Text;

namespace Aiursoft.DMS.Workflows.Operations;

public static class MailcowSieveEditor
{
    public sealed record SenderRuleSummary(string Folder, int SenderCount, IReadOnlyList<string> Senders);

    public sealed record AddSendersResult(
        string Script,
        IReadOnlyList<string> AddedSenders,
        IReadOnlyList<string> AlreadyPresentSenders,
        int TotalSendersInRule,
        bool Changed);

    public sealed record RemoveSendersResult(
        string Script,
        IReadOnlyList<string> RemovedSenders,
        IReadOnlyList<string> NotFoundSenders,
        int RemainingSendersInRule,
        bool Changed);

    public sealed record UpsertFolderRuleResult(
        string Script,
        bool Changed,
        bool ReplacedExisting);

    private enum TokenKind { Identifier, Tag, String, Symbol }

    private sealed record Token(TokenKind Kind, string Value, int Start, int End);

    private enum SenderRuleForm { AddressList, AnyOfAddresses }

    private sealed record SenderRuleMatch(
        string Folder,
        SenderRuleForm Form,
        int StatementStart,
        int StatementEnd,
        int ConditionTargetStart,
        int ConditionTargetEnd,
        IReadOnlyList<string> Senders);

    public static IReadOnlyList<SenderRuleSummary> SummarizeSenderRules(string script)
    {
        var normalized = NormalizeLineEndings(script);
        var tokens = Tokenize(normalized);
        var matches = FindSenderRules(tokens);
        return matches
            .GroupBy(m => m.Folder, StringComparer.Ordinal)
            .Select(group =>
            {
                var senders = group
                    .SelectMany(m => m.Senders)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                return new SenderRuleSummary(group.Key, senders.Length, senders);
            })
            .ToArray();
    }

    public static AddSendersResult AddSenders(string script, string targetFolder, IReadOnlyList<string> senders)
    {
        var normalized = NormalizeLineEndings(script);
        var requested = DeduplicateSenders(senders);
        var tokens = Tokenize(normalized);
        var existingRules = FindSenderRules(tokens)
            .Where(r => string.Equals(r.Folder, targetFolder, StringComparison.Ordinal))
            .ToArray();

        if (existingRules.Length > 0)
        {
            var existingSet = new HashSet<string>(
                existingRules.SelectMany(r => r.Senders),
                StringComparer.OrdinalIgnoreCase);

            var added = requested.Where(s => !existingSet.Contains(s)).ToArray();
            var alreadyPresent = requested.Where(s => existingSet.Contains(s)).ToArray();
            if (added.Length == 0)
                return new AddSendersResult(normalized, added, alreadyPresent, existingSet.Count, false);

            var withRequire = EnsureRequireFileinto(normalized);
            var updatedTokens = Tokenize(withRequire);
            var targetRule = FindSenderRules(updatedTokens)
                .Last(r => string.Equals(r.Folder, targetFolder, StringComparison.Ordinal));

            var merged = targetRule.Senders.Concat(added).ToArray();
            string replacement;
            if (targetRule.Form == SenderRuleForm.AddressList)
            {
                var originalSegment = withRequire[targetRule.ConditionTargetStart..targetRule.ConditionTargetEnd];
                var indent = DetectListItemIndent(withRequire, targetRule.ConditionTargetStart, originalSegment);
                replacement = FormatStringList(merged, indent);
            }
            else
            {
                replacement = FormatAnyOfAddresses(merged);
            }

            var updated = string.Concat(
                withRequire[..targetRule.ConditionTargetStart],
                replacement,
                withRequire[targetRule.ConditionTargetEnd..]);

            var totalCount = existingSet.Count + added.Length;
            return new AddSendersResult(EnsureTrailingNewline(updated), added, alreadyPresent, totalCount, true);
        }

        var baseScript = EnsureRequireFileinto(normalized).TrimEnd();
        var block = BuildAddressRuleBlock(targetFolder, requested);
        var combined = string.IsNullOrEmpty(baseScript)
            ? block
            : $"{baseScript}\n\n{block}";
        return new AddSendersResult(EnsureTrailingNewline(combined), requested, [], requested.Count, true);
    }

    public static RemoveSendersResult RemoveSenders(string script, string targetFolder, IReadOnlyList<string> senders)
    {
        var normalized = NormalizeLineEndings(script);
        var requested = DeduplicateSenders(senders);
        var requestedSet = new HashSet<string>(requested, StringComparer.OrdinalIgnoreCase);
        var tokens = Tokenize(normalized);
        var rules = FindSenderRules(tokens)
            .Where(r => string.Equals(r.Folder, targetFolder, StringComparison.Ordinal))
            .ToArray();

        if (rules.Length == 0)
            return new RemoveSendersResult(normalized, [], requested, 0, false);

        var existingSet = new HashSet<string>(
            rules.SelectMany(r => r.Senders),
            StringComparer.OrdinalIgnoreCase);

        var removed = requested.Where(s => existingSet.Contains(s)).ToArray();
        var notFound = requested.Where(s => !existingSet.Contains(s)).ToArray();
        if (removed.Length == 0)
            return new RemoveSendersResult(normalized, removed, notFound, existingSet.Count, false);

        var current = normalized;
        foreach (var rule in rules.OrderByDescending(r => r.StatementStart))
        {
            var remaining = rule.Senders.Where(s => !requestedSet.Contains(s)).ToArray();
            if (remaining.Length == rule.Senders.Count) continue;

            if (remaining.Length == 0)
            {
                current = RemoveStatementSpan(current, rule.StatementStart, rule.StatementEnd);
            }
            else
            {
                string replacement;
                if (rule.Form == SenderRuleForm.AddressList)
                {
                    var originalSegment = current[rule.ConditionTargetStart..rule.ConditionTargetEnd];
                    var indent = DetectListItemIndent(current, rule.ConditionTargetStart, originalSegment);
                    replacement = FormatStringList(remaining, indent);
                }
                else
                {
                    replacement = FormatAnyOfAddresses(remaining);
                }

                current = string.Concat(
                    current[..rule.ConditionTargetStart],
                    replacement,
                    current[rule.ConditionTargetEnd..]);
            }
        }

        var remainingTotal = existingSet.Count - removed.Length;
        var finalScript = string.IsNullOrWhiteSpace(current) ? string.Empty : EnsureTrailingNewline(current);
        return new RemoveSendersResult(finalScript, removed, notFound, remainingTotal, true);
    }

    public static UpsertFolderRuleResult UpsertFolderRule(
        string script,
        string targetFolder,
        IReadOnlyList<string>? fromAddresses,
        IReadOnlyList<string>? subjectContains)
    {
        var normalized = NormalizeLineEndings(script);
        var from = fromAddresses is { Count: > 0 } ? DeduplicateSenders(fromAddresses) : [];
        var subjects = subjectContains is { Count: > 0 }
            ? subjectContains.Distinct(StringComparer.Ordinal).ToArray()
            : [];
        if (from.Count == 0 && subjects.Length == 0)
            throw new ArgumentException("At least one from address or subject filter is required.");

        var withRequire = EnsureRequireFileinto(normalized);
        var startMarker = $"# dms-mailcow-folder-rule:start {targetFolder}";
        var endMarker = $"# dms-mailcow-folder-rule:end {targetFolder}";
        var block = BuildManagedFolderRuleBlock(targetFolder, from, subjects, startMarker, endMarker);

        var startIndex = FindMarkerLineIndex(withRequire, startMarker);
        if (startIndex >= 0)
        {
            var endIndex = FindMarkerLineIndex(withRequire, endMarker, startIndex + startMarker.Length);
            if (endIndex < 0)
                throw new InvalidDataException($"Found unterminated managed folder rule marker for '{targetFolder}'.");
            var endLineEnd = endIndex + endMarker.Length;
            while (endLineEnd < withRequire.Length && withRequire[endLineEnd] == '\n') endLineEnd++;

            var replaced = string.Concat(withRequire[..startIndex], block, "\n", withRequire[endLineEnd..]);
            var finalReplaced = EnsureTrailingNewline(replaced.TrimEnd('\n'));
            var changed = !string.Equals(finalReplaced, EnsureTrailingNewline(normalized), StringComparison.Ordinal);
            return new UpsertFolderRuleResult(finalReplaced, changed, true);
        }

        var trimmed = withRequire.TrimEnd();
        var appended = string.IsNullOrEmpty(trimmed) ? block : $"{trimmed}\n\n{block}";
        return new UpsertFolderRuleResult(EnsureTrailingNewline(appended), true, false);
    }

    public static string EscapeSieveString(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private static string EnsureRequireFileinto(string script)
    {
        var tokens = Tokenize(script);
        var index = 0;
        var firstRequireIndex = -1;
        var firstRequireSingleString = -1;
        var firstRequireListClose = -1;

        while (index < tokens.Count)
        {
            if (tokens[index].Kind == TokenKind.Identifier &&
                string.Equals(tokens[index].Value, "require", StringComparison.OrdinalIgnoreCase))
            {
                if (firstRequireIndex < 0) firstRequireIndex = index;
                var next = index + 1;
                if (next < tokens.Count && tokens[next].Kind == TokenKind.String)
                {
                    if (string.Equals(tokens[next].Value, "fileinto", StringComparison.OrdinalIgnoreCase))
                        return script;
                    if (firstRequireSingleString < 0 && firstRequireListClose < 0)
                        firstRequireSingleString = next;
                    index = SkipStatement(tokens, index);
                    continue;
                }

                if (next < tokens.Count && IsSymbol(tokens[next], "["))
                {
                    var close = FindMatchingBracket(tokens, next, "[", "]");
                    if (close > next)
                    {
                        for (var i = next + 1; i < close; i++)
                        {
                            if (tokens[i].Kind == TokenKind.String &&
                                string.Equals(tokens[i].Value, "fileinto", StringComparison.OrdinalIgnoreCase))
                                return script;
                        }
                        if (firstRequireSingleString < 0 && firstRequireListClose < 0)
                            firstRequireListClose = close;
                    }
                }
            }

            index = SkipStatement(tokens, index);
        }

        if (firstRequireListClose >= 0)
        {
            var closeToken = tokens[firstRequireListClose];
            return string.Concat(script[..closeToken.Start], ", \"fileinto\"", script[closeToken.Start..]);
        }

        if (firstRequireSingleString >= 0)
        {
            var stringToken = tokens[firstRequireSingleString];
            var existing = EscapeSieveString(stringToken.Value);
            return string.Concat(script[..stringToken.Start], $"[\"{existing}\", \"fileinto\"]", script[stringToken.End..]);
        }

        return string.IsNullOrWhiteSpace(script)
            ? "require [\"fileinto\"];\n"
            : $"require [\"fileinto\"];\n\n{script}";
    }

    private static List<SenderRuleMatch> FindSenderRules(IReadOnlyList<Token> tokens)
    {
        var results = new List<SenderRuleMatch>();
        var index = 0;
        while (index < tokens.Count)
        {
            if (tokens[index].Kind == TokenKind.Identifier &&
                string.Equals(tokens[index].Value, "if", StringComparison.OrdinalIgnoreCase))
            {
                var braceOpen = FindNextTopLevelSymbol(tokens, index + 1, "{");
                if (braceOpen > index + 1)
                {
                    var braceClose = FindMatchingBracket(tokens, braceOpen, "{", "}");
                    if (braceClose > braceOpen)
                    {
                        var hasBranch = braceClose + 1 < tokens.Count &&
                            tokens[braceClose + 1].Kind == TokenKind.Identifier &&
                            (string.Equals(tokens[braceClose + 1].Value, "elsif", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(tokens[braceClose + 1].Value, "else", StringComparison.OrdinalIgnoreCase));

                        if (!hasBranch && TryParseSimpleFileintoBody(tokens, braceOpen + 1, braceClose, out var folder))
                        {
                            if (TryParseAddressFromCondition(tokens, index + 1, braceOpen, out var form, out var targetStart, out var targetEnd, out var senders))
                            {
                                results.Add(new SenderRuleMatch(
                                    folder,
                                    form,
                                    tokens[index].Start,
                                    tokens[braceClose].End,
                                    targetStart,
                                    targetEnd,
                                    senders));
                            }
                        }

                        index = braceClose + 1;
                        continue;
                    }
                }
            }

            index = SkipStatement(tokens, index);
        }

        return results;
    }

    private static bool TryParseSimpleFileintoBody(IReadOnlyList<Token> tokens, int start, int end, out string folder)
    {
        folder = string.Empty;
        var pos = start;
        if (pos + 2 >= end) return false;
        if (tokens[pos].Kind != TokenKind.Identifier ||
            !string.Equals(tokens[pos].Value, "fileinto", StringComparison.OrdinalIgnoreCase))
            return false;
        if (tokens[pos + 1].Kind != TokenKind.String) return false;
        if (!IsSymbol(tokens[pos + 2], ";")) return false;

        folder = tokens[pos + 1].Value;
        pos += 3;
        if (pos == end) return true;
        if (pos + 1 < end &&
            tokens[pos].Kind == TokenKind.Identifier &&
            string.Equals(tokens[pos].Value, "stop", StringComparison.OrdinalIgnoreCase) &&
            IsSymbol(tokens[pos + 1], ";") &&
            pos + 2 == end)
            return true;

        return false;
    }

    private static bool TryParseAddressFromCondition(
        IReadOnlyList<Token> tokens,
        int start,
        int end,
        out SenderRuleForm form,
        out int targetStart,
        out int targetEnd,
        out List<string> senders)
    {
        form = SenderRuleForm.AddressList;
        targetStart = 0;
        targetEnd = 0;
        senders = [];

        if (TryParseSingleAddressFromTest(tokens, start, end, out var listStart, out var listEnd, out var directSenders))
        {
            form = SenderRuleForm.AddressList;
            targetStart = listStart;
            targetEnd = listEnd;
            senders = directSenders;
            return true;
        }

        if (start + 2 < end &&
            tokens[start].Kind == TokenKind.Identifier &&
            string.Equals(tokens[start].Value, "anyof", StringComparison.OrdinalIgnoreCase) &&
            IsSymbol(tokens[start + 1], "("))
        {
            var close = FindMatchingBracket(tokens, start + 1, "(", ")");
            if (close == end - 1 && close > start + 2)
            {
                var parsed = new List<string>();
                var cursor = start + 2;
                while (cursor < close)
                {
                    var itemEnd = FindNextTopLevelCommaOrEnd(tokens, cursor, close);
                    if (!TryParseSingleAddressFromTest(tokens, cursor, itemEnd, out _, out _, out var itemSenders))
                        return false;
                    parsed.AddRange(itemSenders);
                    cursor = itemEnd < close ? itemEnd + 1 : close;
                }

                if (parsed.Count > 0)
                {
                    form = SenderRuleForm.AnyOfAddresses;
                    targetStart = tokens[start + 1].Start;
                    targetEnd = tokens[close].End;
                    senders = parsed;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryParseSingleAddressFromTest(
        IReadOnlyList<Token> tokens,
        int start,
        int end,
        out int targetStart,
        out int targetEnd,
        out List<string> senders)
    {
        targetStart = 0;
        targetEnd = 0;
        senders = [];

        if (start >= end || tokens[start].Kind != TokenKind.Identifier ||
            !string.Equals(tokens[start].Value, "address", StringComparison.OrdinalIgnoreCase))
            return false;

        var pos = start + 1;
        while (pos < end && tokens[pos].Kind == TokenKind.Tag)
        {
            var tag = tokens[pos].Value;
            if (string.Equals(tag, ":is", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tag, ":all", StringComparison.OrdinalIgnoreCase))
            {
                pos++;
                continue;
            }

            if (string.Equals(tag, ":comparator", StringComparison.OrdinalIgnoreCase) &&
                pos + 1 < end && tokens[pos + 1].Kind == TokenKind.String)
            {
                pos += 2;
                continue;
            }

            return false;
        }

        if (pos >= end) return false;
        if (tokens[pos].Kind == TokenKind.String)
        {
            if (!string.Equals(tokens[pos].Value, "from", StringComparison.OrdinalIgnoreCase))
                return false;
            pos++;
        }
        else if (IsSymbol(tokens[pos], "["))
        {
            var headerClose = FindMatchingBracket(tokens, pos, "[", "]");
            if (headerClose != pos + 2 || tokens[pos + 1].Kind != TokenKind.String ||
                !string.Equals(tokens[pos + 1].Value, "from", StringComparison.OrdinalIgnoreCase))
                return false;
            pos = headerClose + 1;
        }
        else
        {
            return false;
        }

        if (pos >= end) return false;
        if (tokens[pos].Kind == TokenKind.String && pos + 1 == end)
        {
            targetStart = tokens[pos].Start;
            targetEnd = tokens[pos].End;
            senders.Add(tokens[pos].Value);
            return true;
        }

        if (IsSymbol(tokens[pos], "["))
        {
            var close = FindMatchingBracket(tokens, pos, "[", "]");
            if (close != end - 1) return false;
            var items = new List<string>();
            var cursor = pos + 1;
            while (cursor < close)
            {
                if (tokens[cursor].Kind != TokenKind.String) return false;
                items.Add(tokens[cursor].Value);
                cursor++;
                if (cursor < close)
                {
                    if (!IsSymbol(tokens[cursor], ",")) return false;
                    cursor++;
                }
            }

            if (items.Count == 0) return false;
            targetStart = tokens[pos].Start;
            targetEnd = tokens[close].End;
            senders = items;
            return true;
        }

        return false;
    }

    private static List<Token> Tokenize(string script)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < script.Length)
        {
            var c = script[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '#')
            {
                while (i < script.Length && script[i] != '\n') i++;
                continue;
            }

            if (c == '/' && i + 1 < script.Length && script[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < script.Length && !(script[i] == '*' && script[i + 1] == '/')) i++;
                if (i + 1 >= script.Length)
                    throw new InvalidDataException("Unterminated Sieve block comment.");
                i += 2;
                continue;
            }

            if (c is '[' or ']' or '(' or ')' or '{' or '}' or ',' or ';')
            {
                tokens.Add(new Token(TokenKind.Symbol, c.ToString(), i, i + 1));
                i++;
                continue;
            }

            if (c == '"')
            {
                var start = i;
                i++;
                var builder = new StringBuilder();
                var closed = false;
                while (i < script.Length)
                {
                    if (script[i] == '\\' && i + 1 < script.Length)
                    {
                        builder.Append(script[i + 1]);
                        i += 2;
                        continue;
                    }

                    if (script[i] == '"')
                    {
                        i++;
                        closed = true;
                        break;
                    }

                    builder.Append(script[i]);
                    i++;
                }

                if (!closed) throw new InvalidDataException("Unterminated Sieve quoted string.");
                tokens.Add(new Token(TokenKind.String, builder.ToString(), start, i));
                continue;
            }

            if (c == ':')
            {
                var start = i;
                i++;
                while (i < script.Length && IsIdentifierChar(script[i])) i++;
                tokens.Add(new Token(TokenKind.Tag, script[start..i], start, i));
                continue;
            }

            if (IsIdentifierChar(c))
            {
                var start = i;
                while (i < script.Length && IsIdentifierChar(script[i])) i++;
                var word = script[start..i];
                if (string.Equals(word, "text", StringComparison.OrdinalIgnoreCase) &&
                    i < script.Length && script[i] == ':')
                {
                    i++;
                    while (i < script.Length && script[i] is ' ' or '\t') i++;
                    if (i < script.Length && script[i] == '#')
                        while (i < script.Length && script[i] != '\n') i++;
                    if (i < script.Length && script[i] == '\n') i++;
                    var body = new StringBuilder();
                    var foundEnd = false;
                    while (i < script.Length)
                    {
                        var lineStart = i;
                        var lineEnd = script.IndexOf('\n', i);
                        var line = lineEnd < 0 ? script[lineStart..] : script[lineStart..lineEnd];
                        i = lineEnd < 0 ? script.Length : lineEnd + 1;
                        if (line == ".")
                        {
                            foundEnd = true;
                            break;
                        }
                        if (line.StartsWith("..", StringComparison.Ordinal)) line = line[1..];
                        body.Append(line).Append('\n');
                    }
                    if (!foundEnd) throw new InvalidDataException("Unterminated Sieve multi-line text literal.");
                    tokens.Add(new Token(TokenKind.String, body.ToString(), start, i));
                    continue;
                }

                tokens.Add(new Token(TokenKind.Identifier, word, start, i));
                continue;
            }

            i++;
        }

        return tokens;
    }

    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_';
    private static bool IsSymbol(Token token, string symbol) => token.Kind == TokenKind.Symbol && token.Value == symbol;

    private static int FindMatchingBracket(IReadOnlyList<Token> tokens, int openIndex, string open, string close)
    {
        var depth = 0;
        for (var i = openIndex; i < tokens.Count; i++)
        {
            if (IsSymbol(tokens[i], open)) depth++;
            else if (IsSymbol(tokens[i], close))
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static int FindNextTopLevelSymbol(IReadOnlyList<Token> tokens, int start, string symbol)
    {
        var paren = 0;
        var bracket = 0;
        for (var i = start; i < tokens.Count; i++)
        {
            if (IsSymbol(tokens[i], "(")) paren++;
            else if (IsSymbol(tokens[i], ")")) paren--;
            else if (IsSymbol(tokens[i], "[")) bracket++;
            else if (IsSymbol(tokens[i], "]")) bracket--;
            else if (paren == 0 && bracket == 0 && IsSymbol(tokens[i], symbol)) return i;
            else if (paren == 0 && bracket == 0 && IsSymbol(tokens[i], ";")) return -1;
        }
        return -1;
    }

    private static int FindNextTopLevelCommaOrEnd(IReadOnlyList<Token> tokens, int start, int end)
    {
        var paren = 0;
        var bracket = 0;
        for (var i = start; i < end; i++)
        {
            if (IsSymbol(tokens[i], "(")) paren++;
            else if (IsSymbol(tokens[i], ")")) paren--;
            else if (IsSymbol(tokens[i], "[")) bracket++;
            else if (IsSymbol(tokens[i], "]")) bracket--;
            else if (paren == 0 && bracket == 0 && IsSymbol(tokens[i], ",")) return i;
        }
        return end;
    }

    private static int SkipStatement(IReadOnlyList<Token> tokens, int start)
    {
        var i = start;
        var braceDepth = 0;
        while (i < tokens.Count)
        {
            if (IsSymbol(tokens[i], "{")) braceDepth++;
            else if (IsSymbol(tokens[i], "}"))
            {
                braceDepth--;
                if (braceDepth <= 0) return i + 1;
            }
            else if (braceDepth == 0 && IsSymbol(tokens[i], ";"))
            {
                return i + 1;
            }
            i++;
        }
        return tokens.Count;
    }

    private static List<string> DeduplicateSenders(IReadOnlyList<string> senders)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sender in senders)
        {
            var normalized = sender.Trim().ToLowerInvariant();
            if (seen.Add(normalized)) result.Add(normalized);
        }
        return result;
    }

    private static string DetectListItemIndent(string script, int listStart, string originalSegment)
    {
        var newline = originalSegment.IndexOf('\n');
        if (newline >= 0)
        {
            var idx = newline + 1;
            var indentStart = idx;
            while (idx < originalSegment.Length && originalSegment[idx] is ' ' or '\t') idx++;
            if (idx > indentStart && idx < originalSegment.Length && originalSegment[idx] == '"')
                return originalSegment[indentStart..idx];
        }

        var lineStart = script.LastIndexOf('\n', Math.Max(0, listStart - 1)) + 1;
        var baseIndent = 0;
        while (lineStart + baseIndent < script.Length && script[lineStart + baseIndent] == ' ') baseIndent++;
        return new string(' ', baseIndent + 4);
    }

    private static string FormatStringList(IReadOnlyList<string> values, string itemIndent)
    {
        var closeIndent = itemIndent.Length >= 4 ? itemIndent[..^4] : string.Empty;
        var lines = values.Select(v => $"{itemIndent}\"{EscapeSieveString(v)}\"");
        return $"[\n{string.Join(",\n", lines)}\n{closeIndent}]";
    }

    private static string FormatAnyOfAddresses(IReadOnlyList<string> values)
    {
        var items = values.Select(v => $"    address :is \"from\" \"{EscapeSieveString(v)}\"");
        return $"(\n{string.Join(",\n", items)}\n)";
    }

    private static string BuildAddressRuleBlock(string targetFolder, IReadOnlyList<string> senders) =>
        $"if address :is \"from\" {FormatStringList(senders, "    ")} {{\n" +
        $"    fileinto \"{EscapeSieveString(targetFolder)}\";\n" +
        "    stop;\n" +
        "}";

    private static string BuildManagedFolderRuleBlock(
        string targetFolder,
        IReadOnlyList<string> from,
        IReadOnlyList<string> subjects,
        string startMarker,
        string endMarker)
    {
        string condition;
        if (from.Count > 0 && subjects.Count > 0)
        {
            condition =
                "allof (\n" +
                $"    address :is \"from\" {FormatStringList(from, "        ")},\n" +
                $"    header :contains \"subject\" {FormatStringList(subjects, "        ")}\n" +
                ")";
        }
        else if (from.Count > 0)
        {
            condition = $"address :is \"from\" {FormatStringList(from, "    ")}";
        }
        else
        {
            condition = $"header :contains \"subject\" {FormatStringList(subjects, "    ")}";
        }

        return $"{startMarker}\n" +
               $"if {condition} {{\n" +
               $"    fileinto \"{EscapeSieveString(targetFolder)}\";\n" +
               "    stop;\n" +
               "}\n" +
               endMarker;
    }

    private static string RemoveStatementSpan(string script, int start, int end)
    {
        var removeStart = start;
        while (removeStart > 0 && script[removeStart - 1] is ' ' or '\t') removeStart--;
        var removeEnd = end;
        while (removeEnd < script.Length && script[removeEnd] is ' ' or '\t') removeEnd++;
        if (removeEnd < script.Length && script[removeEnd] == '\n') removeEnd++;
        while (removeStart > 1 && script[removeStart - 1] == '\n' && script[removeStart - 2] == '\n')
            removeStart--;

        return string.Concat(script[..removeStart], script[removeEnd..]).Trim('\n');
    }

    private static int FindMarkerLineIndex(string script, string marker, int startFrom = 0)
    {
        var index = startFrom;
        while (index < script.Length)
        {
            var found = script.IndexOf(marker, index, StringComparison.Ordinal);
            if (found < 0) return -1;
            var atLineStart = found == 0 || script[found - 1] == '\n';
            var after = found + marker.Length;
            var atLineEnd = after == script.Length || script[after] == '\n';
            if (atLineStart && atLineEnd) return found;
            index = found + 1;
        }
        return -1;
    }

    private static string NormalizeLineEndings(string value) =>
        value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static string EnsureTrailingNewline(string value) =>
        string.IsNullOrEmpty(value) || value.EndsWith('\n') ? value : value + "\n";
}
