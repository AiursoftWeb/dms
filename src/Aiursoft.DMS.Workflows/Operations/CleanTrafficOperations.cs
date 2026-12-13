using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Workflows.Operations;

internal sealed record CleanTrafficSetSnapshot(string Name, string Family, int ExitCode, string Metadata, int? EntryCount);
internal sealed record CleanTrafficStatusSnapshot(
    string[] Sources,
    CleanTrafficSetSnapshot[] Sets,
    object[] Counters,
    object[] Attachments,
    string[] RecentLoggedBlocks,
    int RecentLoggedBlockCount,
    bool Active,
    DateTime UpdateScriptModifiedAt);

internal static partial class CleanTrafficOperations
{
    private const int MaxIpsetListCharacters = 16 * 1024 * 1024;
    private const int MaxLedgerDriftChecks = 200;
    private const int MaxRecentLoggedBlocks = 10;
    private const int MaxRecentLoggedBlockLineLength = 240;

    internal const string PersistenceWarning =
        "Temporary in-memory ipset entry; daily /etc/cron.daily/auto-blacklist-update, ufw reload, or reboot will clear it. Submit a ShameList GitLab MR for permanent blocking.";

    internal static async Task<CleanTrafficStatusSnapshot?> CollectStatusSnapshotAsync(OperationHost host, CancellationToken token)
    {
        var installed = host.Exists(CleanTrafficValidation.AfterInitPath) &&
                        host.Exists(CleanTrafficValidation.UpdateScriptPath);
        if (!installed)
            return null;

        var script = await host.ReadAsync(CleanTrafficValidation.UpdateScriptPath, token, 262144);
        var sources = SourceUrl().Matches(script).Select(m => m.Value).Distinct(StringComparer.Ordinal).Take(50).ToArray();

        List<CleanTrafficSetSnapshot> sets = [];
        var active = true;
        foreach (var (family, name) in new[] { ("v4", CleanTrafficValidation.Ipv4SetName), ("v6", CleanTrafficValidation.Ipv6SetName) })
        {
            var result = await host.RunAsync(new NativeCommand("ipset", ["list", name, "-terse"]), token);
            var count = result.ExitCode == 0 ? ParseEntryCount(result.Output) : null;
            sets.Add(new CleanTrafficSetSnapshot(name, family, result.ExitCode, result.Output, count));
            active &= result.ExitCode == 0;
        }

        List<object> counters = [];
        foreach (var tool in new[] { "iptables", "ip6tables" })
            foreach (var chain in new[] { "ufw-blocklist-input", "ufw-blocklist-forward" })
            {
                var result = await host.RunAsync(new NativeCommand(tool, ["--list", chain, "--numeric", "--verbose", "--exact"]), token);
                active &= result.ExitCode == 0;
                counters.Add(new { Tool = tool, Chain = chain, result.ExitCode, Counters = result.Output });
            }

        List<object> attachments = [];
        foreach (var (tool, set) in new[]
                 {
                     ("iptables", CleanTrafficValidation.Ipv4SetName),
                     ("ip6tables", CleanTrafficValidation.Ipv6SetName)
                 })
            foreach (var (parent, target) in new[]
                     {
                         ("INPUT", "ufw-blocklist-input"),
                         ("FORWARD", "ufw-blocklist-forward")
                     })
            {
                var result = await host.RunAsync(new NativeCommand(tool, ["--list-rules", parent]), token);
                var attached = result.ExitCode == 0 && result.Output.Split('\n').Any(line =>
                    line.Contains("-j " + target, StringComparison.Ordinal) &&
                    line.Contains("--match-set " + set + " src", StringComparison.Ordinal));
                active &= attached;
                attachments.Add(new { Tool = tool, Parent = parent, Target = target, Attached = attached });
            }

        var args = SystemOperations.JournalArguments(null, null, 200);
        args.Add("--dmesg");
        var events = await host.RunAsync(new NativeCommand("journalctl", args), token);
        var matchedBlocks = events.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.Contains("UFW BLOCKLIST", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var recentBlocks = matchedBlocks
            .TakeLast(MaxRecentLoggedBlocks)
            .Select(FormatRecentBlockedLogLine)
            .ToArray();

        return new CleanTrafficStatusSnapshot(
            sources,
            sets.ToArray(),
            counters.ToArray(),
            attachments.ToArray(),
            recentBlocks,
            matchedBlocks.Length,
            active,
            File.GetLastWriteTimeUtc(host.FilePath(CleanTrafficValidation.UpdateScriptPath)));
    }

    internal static string FormatRecentBlockedLogLine(string rawLine)
    {
        var trimmed = rawLine.Trim();
        var text = trimmed;
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var message = doc.RootElement.TryGetProperty("MESSAGE", out var msgEl) &&
                                  msgEl.ValueKind == JsonValueKind.String
                        ? msgEl.GetString()?.Trim()
                        : null;
                    if (!string.IsNullOrWhiteSpace(message))
                    {
                        string? ts = null;
                        if (doc.RootElement.TryGetProperty("__REALTIME_TIMESTAMP", out var tsEl))
                        {
                            var rawTs = tsEl.ValueKind == JsonValueKind.String
                                ? tsEl.GetString()
                                : tsEl.ValueKind == JsonValueKind.Number
                                    ? tsEl.GetRawText()
                                    : null;
                            if (long.TryParse(rawTs, NumberStyles.Integer, CultureInfo.InvariantCulture, out var micros) &&
                                micros > 0)
                            {
                                ts = DateTimeOffset.FromUnixTimeMilliseconds(micros / 1000)
                                    .ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
                            }
                        }

                        text = ts != null ? $"{ts} {message}" : message;
                    }
                }
            }
            catch (JsonException)
            {
                // Fall back to raw text if the journal line is not valid JSON.
            }
        }

        text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length <= MaxRecentLoggedBlockLineLength
            ? text
            : text[..(MaxRecentLoggedBlockLineLength - 3)] + "...";
    }

    public static async Task<OperationResult> StatusAsync(
        MachineWorkflowContext context,
        EmptyInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        var host = OperationOutput.Host(agent);
        var snapshot = await CollectStatusSnapshotAsync(host, token);
        if (snapshot == null)
        {
            return await OperationOutput.ReportAsync(
                context,
                "Clean Traffic is not installed on this machine.",
                new
                {
                    Installed = false,
                    Running = false,
                    ExpectedFiles = new[] { CleanTrafficValidation.AfterInitPath, CleanTrafficValidation.UpdateScriptPath }
                },
                complete: false);
        }

        var ledger = new CleanTrafficLedger(host).ReadReadOnly();
        var activeManual = ledger.Entries
            .Where(e => e.State == CleanTrafficLedgerStates.ActiveManual)
            .ToArray();

        List<object> driftedManual = [];
        foreach (var entry in activeManual.Take(MaxLedgerDriftChecks))
        {
            if (!CleanTrafficValidation.TryParseCidrToken(entry.Entry, out var parsed) || parsed == null)
                continue;
            var test = await host.RunAsync(new NativeCommand("ipset", ["test", parsed.SetName, parsed.RepresentativeIp]), token);
            if (test.ExitCode != 0)
            {
                driftedManual.Add(new
                {
                    entry.Entry,
                    entry.Family,
                    entry.AddedAtUtc,
                    entry.AddedByName,
                    entry.Reason,
                    entry.Incident
                });
            }
        }

        if (driftedManual.Count > 0)
        {
            await context.WarningAsync(
                $"{driftedManual.Count} active manual Clean Traffic ledger entry(ies) are no longer present in live ipset (likely cleared by daily refresh, ufw reload, or reboot).");
        }

        var ipv4Set = snapshot.Sets.FirstOrDefault(s => s.Family == "v4");
        var ipv6Set = snapshot.Sets.FirstOrDefault(s => s.Family == "v6");
        var afterInitSha256 = TryComputeFileSha256Hex(host, CleanTrafficValidation.AfterInitPath);
        var updateScriptSha256 = TryComputeFileSha256Hex(host, CleanTrafficValidation.UpdateScriptPath);
        var scriptsMatchBundledRelease =
            string.Equals(afterInitSha256, BundledAfterInitSha256, StringComparison.Ordinal) &&
            string.Equals(updateScriptSha256, BundledUpdateScriptSha256, StringComparison.Ordinal);

        return await OperationOutput.ReportAsync(
            context,
            snapshot.Active
                ? "Clean Traffic is installed and active."
                : "Clean Traffic is installed, but one or more ipsets or firewall hooks are inactive.",
            new
            {
                Installed = true,
                Running = snapshot.Active,
                Ipv4Set = new { Name = CleanTrafficValidation.Ipv4SetName, Entries = ipv4Set?.EntryCount, Active = ipv4Set?.ExitCode == 0 },
                Ipv6Set = new { Name = CleanTrafficValidation.Ipv6SetName, Entries = ipv6Set?.EntryCount, Active = ipv6Set?.ExitCode == 0 },
                snapshot.Sources,
                Sets = snapshot.Sets.Select(s => new { s.Name, s.Family, s.ExitCode, s.EntryCount, s.Metadata }).ToArray(),
                snapshot.Counters,
                snapshot.Attachments,
                snapshot.RecentLoggedBlockCount,
                snapshot.RecentLoggedBlocks,
                snapshot.UpdateScriptModifiedAt,
                BundledCommit = BundledReleaseCommit,
                AfterInitSha256 = afterInitSha256,
                UpdateScriptSha256 = updateScriptSha256,
                ScriptsMatchBundledRelease = scriptsMatchBundledRelease,
                Ledger = new
                {
                    Path = CleanTrafficLedger.FilePath,
                    ledger.UpdatedAtUtc,
                    ledger.LastRefreshAtUtc,
                    ActiveManualEntries = activeManual.Length,
                    DriftedManualEntries = driftedManual
                }
            },
            complete: snapshot.Active);
    }

    public static async Task<OperationResult> ListAsync(
        MachineWorkflowContext context,
        CleanTrafficListInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        input.Validate();
        var host = OperationOutput.Host(agent);
        EnsureInstalled(host);

        var family = CleanTrafficValidation.NormalizeFamily(input.Family, allowAll: true);
        var sourceFilter = CleanTrafficValidation.NormalizeSource(input.Source);
        var containsIp = input.Contains != null
            ? CleanTrafficValidation.ParseSingleIp(input.Contains).Address
            : null;

        var ledger = new CleanTrafficLedger(host).ReadReadOnly();
        var ledgerByKey = ledger.Entries
            .GroupBy(e => $"{e.Family}:{e.Entry}", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(e => e.UpdatedAtUtc).First(),
                StringComparer.OrdinalIgnoreCase);

        var targets = family switch
        {
            "v4" => new[] { ("v4", CleanTrafficValidation.Ipv4SetName) },
            "v6" => new[] { ("v6", CleanTrafficValidation.Ipv6SetName) },
            _ => new[] { ("v4", CleanTrafficValidation.Ipv4SetName), ("v6", CleanTrafficValidation.Ipv6SetName) }
        };

        List<object> returned = [];
        var liveKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var totalInSets = 0;
        var totalMatched = 0;

        foreach (var (targetFamily, setName) in targets)
        {
            var listed = await host.RunAsync(
                new NativeCommand("ipset", ["list", setName], MaxCharacters: MaxIpsetListCharacters),
                token);
            if (listed.ExitCode != 0)
                throw new InvalidOperationException($"Failed to list ipset '{setName}': {SummarizeError(listed)}");
            if (listed.OutputTruncated)
                await context.WarningAsync($"Output from 'ipset list {setName}' exceeded buffer limit and was truncated.");

            foreach (var rawMember in ParseMembers(listed.Output))
            {
                totalInSets++;
                var member = CleanTrafficValidation.TryParseCidrToken(rawMember, out var parsed) && parsed != null
                    ? parsed.CanonicalEntry
                    : rawMember;
                var key = $"{targetFamily}:{member}";
                liveKeys.Add(key);

                ledgerByKey.TryGetValue(key, out var ledgerEntry);
                var isManual = ledgerEntry?.State == CleanTrafficLedgerStates.ActiveManual;
                var source = isManual ? "manual" : "upstream";

                if (sourceFilter != "all" && !string.Equals(source, sourceFilter, StringComparison.Ordinal))
                    continue;

                if (containsIp != null)
                {
                    if (parsed == null || !parsed.Contains(containsIp))
                        continue;
                }

                totalMatched++;
                if (returned.Count < input.Limit)
                {
                    returned.Add(new
                    {
                        Entry = member,
                        Family = targetFamily,
                        SetName = setName,
                        Source = source,
                        LedgerState = ledgerEntry?.State,
                        ledgerEntry?.AddedById,
                        ledgerEntry?.AddedByName,
                        ledgerEntry?.AddedAtUtc,
                        ledgerEntry?.Reason,
                        ledgerEntry?.Incident,
                        ledgerEntry?.LockboxId
                    });
                }
            }
        }

        var driftedManual = ledger.Entries
            .Where(e => e.State == CleanTrafficLedgerStates.ActiveManual &&
                        (family == "all" || string.Equals(e.Family, family, StringComparison.Ordinal)) &&
                        !liveKeys.Contains($"{e.Family}:{e.Entry}"))
            .Select(e => new
            {
                e.Entry,
                e.Family,
                e.AddedAtUtc,
                e.AddedByName,
                e.Reason,
                e.Incident,
                e.LockboxId
            })
            .ToArray();

        if (driftedManual.Length > 0)
        {
            await context.WarningAsync(
                $"{driftedManual.Length} active manual ledger entry(ies) are absent from live ipset.");
        }

        return await OperationOutput.ReportAsync(
            context,
            $"Matched {totalMatched} Clean Traffic member(s) (returning {returned.Count} of {totalInSets} total).",
            new
            {
                Family = family,
                input.Contains,
                SourceFilter = sourceFilter,
                input.Limit,
                TotalEntriesInSets = totalInSets,
                TotalMatched = totalMatched,
                ReturnedCount = returned.Count,
                Truncated = totalMatched > returned.Count,
                Entries = returned,
                DriftedManualEntries = driftedManual
            });
    }

    public static async Task<OperationResult> TestAsync(
        MachineWorkflowContext context,
        CleanTrafficTestInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        input.Validate();
        var host = OperationOutput.Host(agent);
        EnsureInstalled(host);

        var (address, canonicalIp, family, setName) = CleanTrafficValidation.ParseSingleIp(input.Ip);
        await EnsureSetExistsAsync(host, setName, token);

        var test = await host.RunAsync(new NativeCommand("ipset", ["test", setName, canonicalIp]), token);
        bool blocked;
        if (test.ExitCode == 0)
        {
            blocked = true;
        }
        else if (IsNotInSetResult(test))
        {
            blocked = false;
        }
        else
        {
            throw new InvalidOperationException($"Failed to test '{canonicalIp}' in ipset '{setName}': {SummarizeError(test)}");
        }

        var ledger = new CleanTrafficLedger(host).ReadReadOnly();
        var matchingLedger = ledger.Entries
            .Where(e => string.Equals(e.Family, family, StringComparison.Ordinal) &&
                        CleanTrafficValidation.TryParseCidrToken(e.Entry, out var parsed) &&
                        parsed != null &&
                        parsed.Contains(address))
            .OrderByDescending(e => e.UpdatedAtUtc)
            .Select(e => new
            {
                e.Entry,
                e.State,
                e.AddedAtUtc,
                e.AddedByName,
                e.Reason,
                e.Incident,
                e.LockboxId
            })
            .ToArray();

        return await OperationOutput.ReportAsync(
            context,
            blocked
                ? $"{canonicalIp} is currently blocked in {setName}."
                : $"{canonicalIp} is NOT in {setName}.",
            new
            {
                Ip = canonicalIp,
                Family = family,
                SetName = setName,
                Blocked = blocked,
                RawOutput = CombineOutput(test),
                MatchingLedgerEntries = matchingLedger
            });
    }

    public static async Task<OperationResult> BanAsync(
        MachineWorkflowContext context,
        CleanTrafficBanInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        input.Validate();
        var host = OperationOutput.Host(agent);
        EnsureInstalled(host);

        var target = CleanTrafficValidation.ParseCidr(input.Cidr, enforceBanGuardrails: true);
        var incident = CleanTrafficValidation.ValidateIncident(input.Incident);
        await EnsureSetExistsAndAttachedAsync(host, target, token);

        var add = await host.RunAsync(new NativeCommand("ipset", ["add", target.SetName, target.CanonicalEntry]), token);
        bool alreadyPresent;
        if (add.ExitCode == 0)
        {
            alreadyPresent = false;
        }
        else if (IsAlreadyAddedResult(add))
        {
            alreadyPresent = true;
        }
        else
        {
            throw new InvalidOperationException(
                $"Failed to add '{target.CanonicalEntry}' to ipset '{target.SetName}': {SummarizeError(add)}");
        }

        var now = DateTimeOffset.UtcNow;
        var ledger = new CleanTrafficLedger(host);
        await ledger.UpdateAsync(doc => CleanTrafficLedger.RecordBan(doc, target, incident, context, now), token);

        // Mandatory read-back verification.
        var verify = await host.RunAsync(new NativeCommand("ipset", ["test", target.SetName, target.RepresentativeIp]), token);
        if (verify.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Read-back verification failed: '{target.RepresentativeIp}' was not matched in '{target.SetName}' after add ({SummarizeError(verify)}).");
        }

        var postCount = await ReadEntryCountAsync(host, target.SetName, token);
        var counters = await ReadFamilyCountersAsync(host, target.Family, token);

        var ssFamilyFlag = target.Family == "v4" ? "-4" : "-6";
        var socketsBefore = await CountEstablishedSocketsAsync(host, ssFamilyFlag, target.CanonicalCidr, token);
        int? socketsAfter = socketsBefore;
        var killExecuted = false;
        string? killOutput = null;

        if (input.KillExisting && socketsBefore > 0)
        {
            var kill = await host.RunAsync(
                new NativeCommand("ss", [ssFamilyFlag, "-tnH", "-K", "state", "established", "dst", target.CanonicalCidr]),
                token);
            if (kill.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Added '{target.CanonicalEntry}' to '{target.SetName}', but failed to terminate existing sockets with ss -K: {SummarizeError(kill)}");
            }

            killExecuted = true;
            killOutput = CombineOutput(kill);
            socketsAfter = await CountEstablishedSocketsAsync(host, ssFamilyFlag, target.CanonicalCidr, token);
            if (socketsAfter > 0)
            {
                await context.WarningAsync(
                    $"ss -K ran for {target.CanonicalCidr}, but {socketsAfter} established TCP socket(s) remain visible.");
            }
        }
        else if (!input.KillExisting && socketsBefore > 0)
        {
            await context.WarningAsync(
                $"Clean Traffic matches ctstate NEW only; {socketsBefore} established TCP connection(s) from {target.CanonicalCidr} remain open. Re-run with --kill-existing to terminate active sockets.");
        }

        await context.TraceAsync(PersistenceWarning, "persistence");

        var summary = alreadyPresent
            ? $"{target.CanonicalEntry} was already present in {target.SetName}; ledger updated and read-back verified."
            : $"Banned {target.CanonicalEntry} in {target.SetName} and verified via read-back.";

        return await OperationOutput.ReportAsync(
            context,
            summary,
            new
            {
                Entry = target.CanonicalEntry,
                Cidr = target.CanonicalCidr,
                target.Family,
                target.SetName,
                AlreadyPresent = alreadyPresent,
                VerifiedBlocked = true,
                VerifiedRepresentativeIp = target.RepresentativeIp,
                SetEntryCount = postCount,
                CounterBaseline = counters,
                EstablishedConnections = new
                {
                    Before = socketsBefore,
                    KillRequested = input.KillExisting,
                    KillExecuted = killExecuted,
                    After = socketsAfter,
                    KillOutput = killOutput
                },
                Audit = new
                {
                    LockboxId = context.Lockbox?.LockboxId.ToString(),
                    context.Lockbox?.RequesterId,
                    context.Lockbox?.RequesterName,
                    context.Lockbox?.Reason,
                    Incident = incident,
                    LedgerPath = CleanTrafficLedger.FilePath,
                    RecordedAtUtc = now
                },
                PersistenceWarning
            });
    }

    public static async Task<OperationResult> UnbanAsync(
        MachineWorkflowContext context,
        CleanTrafficUnbanInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        input.Validate();
        var host = OperationOutput.Host(agent);
        EnsureInstalled(host);

        var target = CleanTrafficValidation.ParseCidr(input.Cidr, enforceBanGuardrails: false);
        await EnsureSetExistsAsync(host, target.SetName, token);

        var del = await host.RunAsync(new NativeCommand("ipset", ["del", target.SetName, target.CanonicalEntry]), token);
        bool wasPresent;
        if (del.ExitCode == 0)
        {
            wasPresent = true;
        }
        else if (IsNotInSetResult(del))
        {
            wasPresent = false;
        }
        else
        {
            throw new InvalidOperationException(
                $"Failed to remove '{target.CanonicalEntry}' from ipset '{target.SetName}': {SummarizeError(del)}");
        }

        var now = DateTimeOffset.UtcNow;
        var ledger = new CleanTrafficLedger(host);
        await ledger.UpdateAsync(doc => CleanTrafficLedger.RecordUnban(doc, target, context, now), token);

        // Mandatory read-back verification.
        var verify = await host.RunAsync(new NativeCommand("ipset", ["test", target.SetName, target.RepresentativeIp]), token);
        var stillCoveredByOverlap = verify.ExitCode == 0;
        if (!stillCoveredByOverlap && !IsNotInSetResult(verify))
        {
            throw new InvalidOperationException(
                $"Read-back verification failed after removing '{target.CanonicalEntry}' from '{target.SetName}': {SummarizeError(verify)}");
        }

        if (stillCoveredByOverlap)
        {
            await context.WarningAsync(
                $"Removed exact entry '{target.CanonicalEntry}', but '{target.RepresentativeIp}' is still matched by another overlapping CIDR in '{target.SetName}'.");
        }

        var postCount = await ReadEntryCountAsync(host, target.SetName, token);

        var summary = wasPresent
            ? $"Removed {target.CanonicalEntry} from {target.SetName} and verified via read-back."
            : $"{target.CanonicalEntry} was not present in {target.SetName}; ledger updated and verified.";

        return await OperationOutput.ReportAsync(
            context,
            summary,
            new
            {
                Entry = target.CanonicalEntry,
                Cidr = target.CanonicalCidr,
                target.Family,
                target.SetName,
                WasPresent = wasPresent,
                StillBlockedByOverlappingRule = stillCoveredByOverlap,
                SetEntryCount = postCount,
                Audit = new
                {
                    LockboxId = context.Lockbox?.LockboxId.ToString(),
                    context.Lockbox?.RequesterId,
                    context.Lockbox?.RequesterName,
                    context.Lockbox?.Reason,
                    LedgerPath = CleanTrafficLedger.FilePath,
                    RecordedAtUtc = now
                }
            });
    }

    public static async Task<OperationResult> RefreshAsync(
        MachineWorkflowContext context,
        EmptyInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        var host = OperationOutput.Host(agent);
        EnsureInstalled(host);

        var beforeV4 = await TryReadEntryCountAsync(host, CleanTrafficValidation.Ipv4SetName, token);
        var beforeV6 = await TryReadEntryCountAsync(host, CleanTrafficValidation.Ipv6SetName, token);

        var ledger = new CleanTrafficLedger(host);
        var preLedger = ledger.ReadReadOnly();
        var activeManualBefore = preLedger.Entries
            .Where(e => e.State == CleanTrafficLedgerStates.ActiveManual)
            .ToArray();

        var refresh = await host.RunAsync(
            new NativeCommand(CleanTrafficValidation.UpdateScriptPath, [], TimeoutSeconds: 600),
            token);
        if (refresh.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Clean Traffic refresh script '{CleanTrafficValidation.UpdateScriptPath}' failed with exit code {refresh.ExitCode}: {SummarizeError(refresh)}");
        }

        var afterV4 = await ReadEntryCountAsync(host, CleanTrafficValidation.Ipv4SetName, token);
        var afterV6 = await ReadEntryCountAsync(host, CleanTrafficValidation.Ipv6SetName, token);

        var survivingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in activeManualBefore)
        {
            if (!CleanTrafficValidation.TryParseCidrToken(entry.Entry, out var parsed) || parsed == null)
                continue;
            var test = await host.RunAsync(new NativeCommand("ipset", ["test", parsed.SetName, parsed.RepresentativeIp]), token);
            if (test.ExitCode == 0)
                survivingKeys.Add($"{entry.Family}:{entry.Entry}");
        }

        var now = DateTimeOffset.UtcNow;
        List<CleanTrafficLedgerEntry> dropped = [];
        List<CleanTrafficLedgerEntry> promoted = [];
        await ledger.UpdateAsync(doc =>
        {
            (dropped, promoted) = CleanTrafficLedger.RecordRefresh(doc, survivingKeys, context, now);
        }, token);

        if (dropped.Count > 0)
        {
            var droppedList = string.Join(", ", dropped.Select(d => d.Entry));
            await context.WarningAsync(
                $"Daily refresh cleared {dropped.Count} manual Clean Traffic entry(ies) not yet present in upstream feeds: {droppedList}. Re-ban or merge into ShameList if permanent blocking is required.");
        }

        return await OperationOutput.ReportAsync(
            context,
            dropped.Count > 0
                ? $"Clean Traffic refreshed (v4: {beforeV4?.ToString(CultureInfo.InvariantCulture) ?? "?"}->{afterV4}, v6: {beforeV6?.ToString(CultureInfo.InvariantCulture) ?? "?"}->{afterV6}); {dropped.Count} manual entry(ies) were cleared."
                : $"Clean Traffic refreshed (v4: {beforeV4?.ToString(CultureInfo.InvariantCulture) ?? "?"}->{afterV4}, v6: {beforeV6?.ToString(CultureInfo.InvariantCulture) ?? "?"}->{afterV6}).",
            new
            {
                RefreshedAtUtc = now,
                Ipv4 = new { SetName = CleanTrafficValidation.Ipv4SetName, Before = beforeV4, After = afterV4 },
                Ipv6 = new { SetName = CleanTrafficValidation.Ipv6SetName, Before = beforeV6, After = afterV6 },
                DroppedManualEntries = dropped.Select(d => new
                {
                    d.Entry,
                    d.Family,
                    d.AddedAtUtc,
                    d.AddedByName,
                    d.Reason,
                    d.Incident,
                    d.LockboxId
                }).ToArray(),
                PromotedManualEntries = promoted.Select(p => new
                {
                    p.Entry,
                    p.Family,
                    p.AddedAtUtc,
                    p.AddedByName,
                    p.Reason,
                    p.Incident,
                    p.LockboxId
                }).ToArray(),
                ScriptOutput = refresh.Output
            });
    }

    public static async Task<OperationResult> FlushAsync(
        MachineWorkflowContext context,
        CleanTrafficFlushInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        input.Validate();
        var host = OperationOutput.Host(agent);
        EnsureInstalled(host);

        var set = CleanTrafficValidation.NormalizeFamily(input.Set, allowAll: true);
        var targets = set switch
        {
            "v4" => new[] { ("v4", CleanTrafficValidation.Ipv4SetName) },
            "v6" => new[] { ("v6", CleanTrafficValidation.Ipv6SetName) },
            _ => new[] { ("v4", CleanTrafficValidation.Ipv4SetName), ("v6", CleanTrafficValidation.Ipv6SetName) }
        };

        var beforeCounts = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (var (_, setName) in targets)
            beforeCounts[setName] = await TryReadEntryCountAsync(host, setName, token);

        NativeResult flushResult;
        if (set == "all")
        {
            flushResult = await host.RunAsync(new NativeCommand(CleanTrafficValidation.AfterInitPath, ["flush-all"]), token);
        }
        else
        {
            var targetSetName = set == "v4" ? CleanTrafficValidation.Ipv4SetName : CleanTrafficValidation.Ipv6SetName;
            await EnsureSetExistsAsync(host, targetSetName, token);
            flushResult = await host.RunAsync(new NativeCommand("ipset", ["flush", targetSetName]), token);
        }

        if (flushResult.ExitCode != 0)
            throw new InvalidOperationException($"Failed to flush Clean Traffic set '{set}': {SummarizeError(flushResult)}");

        var now = DateTimeOffset.UtcNow;
        List<CleanTrafficLedgerEntry> clearedManual = [];
        var ledger = new CleanTrafficLedger(host);
        await ledger.UpdateAsync(doc =>
        {
            clearedManual = CleanTrafficLedger.RecordFlush(doc, set, context, now);
        }, token);

        // Mandatory read-back verification.
        List<object> verifiedSets = [];
        foreach (var (family, setName) in targets)
        {
            var afterCount = await ReadEntryCountAsync(host, setName, token);
            if (afterCount != 0)
            {
                throw new InvalidOperationException(
                    $"Read-back verification failed: ipset '{setName}' still reports {afterCount} entries after flush.");
            }

            verifiedSets.Add(new
            {
                Family = family,
                SetName = setName,
                Before = beforeCounts[setName],
                After = afterCount
            });
        }

        return await OperationOutput.ReportAsync(
            context,
            $"Flushed Clean Traffic set '{set}' and verified 0 remaining entries.",
            new
            {
                Set = set,
                VerifiedSets = verifiedSets,
                ClearedManualEntries = clearedManual.Select(e => new { e.Entry, e.Family, e.Reason, e.Incident }).ToArray(),
                CommandOutput = CombineOutput(flushResult),
                Audit = new
                {
                    LockboxId = context.Lockbox?.LockboxId.ToString(),
                    context.Lockbox?.RequesterId,
                    context.Lockbox?.RequesterName,
                    context.Lockbox?.Reason,
                    LedgerPath = CleanTrafficLedger.FilePath,
                    RecordedAtUtc = now
                }
            });
    }

    private static void EnsureInstalled(OperationHost host)
    {
        if (!host.Exists(CleanTrafficValidation.AfterInitPath) ||
            !host.Exists(CleanTrafficValidation.UpdateScriptPath))
        {
            throw new InvalidOperationException(
                $"Clean Traffic is not installed on this machine (expected '{CleanTrafficValidation.AfterInitPath}' and '{CleanTrafficValidation.UpdateScriptPath}').");
        }
    }

    private static async Task EnsureSetExistsAsync(OperationHost host, string setName, CancellationToken token)
    {
        var check = await host.RunAsync(new NativeCommand("ipset", ["list", setName, "-terse"]), token);
        if (check.ExitCode != 0)
            throw new InvalidOperationException($"Clean Traffic ipset '{setName}' is not active: {SummarizeError(check)}");
    }

    private static async Task EnsureSetExistsAndAttachedAsync(OperationHost host, CleanTrafficCidr target, CancellationToken token)
    {
        await EnsureSetExistsAsync(host, target.SetName, token);
        var tool = target.Family == "v4" ? "iptables" : "ip6tables";
        foreach (var (parent, chain) in new[] { ("INPUT", "ufw-blocklist-input"), ("FORWARD", "ufw-blocklist-forward") })
        {
            var rules = await host.RunAsync(new NativeCommand(tool, ["--list-rules", parent]), token);
            var attached = rules.ExitCode == 0 && rules.Output.Split('\n').Any(line =>
                line.Contains("-j " + chain, StringComparison.Ordinal) &&
                line.Contains("--match-set " + target.SetName + " src", StringComparison.Ordinal));
            if (!attached)
            {
                throw new InvalidOperationException(
                    $"Clean Traffic firewall hook is not attached ({tool} {parent} -> {chain} for {target.SetName}); run '/etc/ufw/after.init start' before banning.");
            }
        }
    }

    private static async Task<int> ReadEntryCountAsync(OperationHost host, string setName, CancellationToken token)
    {
        var result = await host.RunAsync(new NativeCommand("ipset", ["list", setName, "-terse"]), token);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"Failed to read ipset '{setName}' status: {SummarizeError(result)}");
        return ParseEntryCount(result.Output)
            ?? throw new InvalidOperationException($"Could not parse 'Number of entries' from 'ipset list {setName} -terse'.");
    }

    private static async Task<int?> TryReadEntryCountAsync(OperationHost host, string setName, CancellationToken token)
    {
        var result = await host.RunAsync(new NativeCommand("ipset", ["list", setName, "-terse"]), token);
        return result.ExitCode == 0 ? ParseEntryCount(result.Output) : null;
    }

    private static async Task<object[]> ReadFamilyCountersAsync(OperationHost host, string family, CancellationToken token)
    {
        var tool = family == "v4" ? "iptables" : "ip6tables";
        List<object> results = [];
        foreach (var chain in new[] { "ufw-blocklist-input", "ufw-blocklist-forward" })
        {
            var output = await host.RunAsync(new NativeCommand(tool, ["--list", chain, "--numeric", "--verbose", "--exact"]), token);
            results.Add(new { Tool = tool, Chain = chain, output.ExitCode, Counters = output.Output });
        }

        return results.ToArray();
    }

    private static async Task<int> CountEstablishedSocketsAsync(
        OperationHost host,
        string familyFlag,
        string canonicalCidr,
        CancellationToken token)
    {
        var result = await host.RunAsync(
            new NativeCommand("ss", [familyFlag, "-tnH", "state", "established", "dst", canonicalCidr]),
            token);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"Failed to inspect established TCP sockets via ss: {SummarizeError(result)}");

        return result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
    }

    internal static int? ParseEntryCount(string terseOutput)
    {
        var match = EntryCountPattern().Match(terseOutput);
        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            ? count
            : null;
    }

    internal static IEnumerable<string> ParseMembers(string listOutput)
    {
        var inMembers = false;
        foreach (var rawLine in listOutput.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!inMembers)
            {
                if (string.Equals(line, "Members:", StringComparison.Ordinal))
                    inMembers = true;
                continue;
            }

            if (line.Length == 0)
                continue;

            var space = line.IndexOfAny([' ', '\t']);
            yield return space > 0 ? line[..space] : line;
        }
    }

    private static bool IsAlreadyAddedResult(NativeResult result)
    {
        var text = CombineOutput(result);
        return text.Contains("already added", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("already in set", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNotInSetResult(NativeResult result)
    {
        var text = CombineOutput(result);
        return text.Contains("NOT in set", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("not added", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("not in set", StringComparison.OrdinalIgnoreCase);
    }

    private static string CombineOutput(NativeResult result) =>
        string.Join('\n', new[] { result.Output.Trim(), result.Error.Trim() }.Where(s => s.Length > 0));

    private static string SummarizeError(NativeResult result)
    {
        var combined = CombineOutput(result);
        return combined.Length > 0 ? combined : $"exit code {result.ExitCode}";
    }

    [GeneratedRegex("https?://[^\\s\"'<>]+", RegexOptions.CultureInvariant)]
    private static partial Regex SourceUrl();

    [GeneratedRegex(@"^Number of entries:\s*(\d+)\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex EntryCountPattern();
}
