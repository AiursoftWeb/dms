using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Workflows.Operations;

public static class MailcowOperations
{
    private const string SieveValidationScript =
        "d=$(mktemp -d /tmp/dms-sieve.XXXXXX)\n" +
        "trap 'rm -rf \"$d\"' EXIT\n" +
        "cat > \"$d/candidate.sieve\"\n" +
        "sievec \"$d/candidate.sieve\" \"$d/candidate.svbin\"\n" +
        "recipient=$1\n" +
        "shift\n" +
        "for probe in \"$@\"; do\n" +
        "  printf '%s' \"$probe\" | base64 -d > \"$d/msg.eml\"\n" +
        "  printf '%s\\n' '===DMS_PROBE_BEGIN==='\n" +
        "  sieve-test -r \"$recipient\" \"$d/candidate.sieve\" \"$d/msg.eml\"\n" +
        "  printf '%s\\n' '===DMS_PROBE_END==='\n" +
        "done\n";

    private const string ProbeBeginMarker = "===DMS_PROBE_BEGIN===";
    private const string ProbeEndMarker = "===DMS_PROBE_END===";
    private const string ControlNonMatchSender = "dms-control-nonmatch@invalid.test";
    private const int MoveBatchSize = 50;

    private sealed record ContainerInfo(string Id, string Image, string Name);
    private sealed record SieveScriptState(bool Exists, string Content, string Sha256, string? ActiveScript, IReadOnlyList<string> Scripts);
    private sealed record MessageRef(string MailboxGuid, uint Uid);
    private sealed record SieveProbe(string Label, string RawMessage, string TargetFolder, bool ExpectStoreInTarget);
    private sealed record FetchedMessageMeta(
        string? Guid,
        string? Flags,
        string? DateReceived,
        long? SizePhysical,
        string RawHeaders);

    public static async Task<OperationResult> SieveGetAsync(
        MachineWorkflowContext context,
        MailcowSieveGetInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        input.Validate();
        var container = await ResolveDovecotContainerAsync(context, agent, input.Container, token);
        var folders = await ListFoldersAsync(context, agent, container.Id, input.Mailbox, token);
        var (scripts, activeScript) = await ListSieveScriptsAsync(context, agent, container.Id, input.Mailbox, token);
        var scriptName = input.Script ?? activeScript ?? MailcowValidation.DefaultSieveScript;
        var state = await ReadSieveScriptAsync(context, agent, container.Id, input.Mailbox, scriptName, scripts, activeScript, token);
        var rules = state.Exists ? MailcowSieveEditor.SummarizeSenderRules(state.Content) : [];

        if (state.Exists)
            await OperationOutput.TraceTextAsync(context, state.Content);

        var summary = state.Exists
            ? $"Read Mailcow Sieve script '{scriptName}' for {input.Mailbox} ({folders.Count} folders, {rules.Sum(r => r.SenderCount)} sender-rule entries)."
            : $"Mailcow Sieve script '{scriptName}' does not exist yet for {input.Mailbox} ({folders.Count} folders).";

        return await OperationOutput.ReportAsync(context, summary, new
        {
            Container = new { container.Id, container.Name, container.Image },
            input.Mailbox,
            ScriptName = scriptName,
            state.Exists,
            state.ActiveScript,
            AvailableScripts = state.Scripts,
            ScriptSha256 = state.Sha256,
            ScriptBytes = Encoding.UTF8.GetByteCount(state.Content),
            Folders = folders,
            SenderRules = rules.Select(r => new { r.Folder, r.SenderCount }).ToArray()
        });
    }

    public static async Task<OperationResult> InspectSenderAsync(
        MachineWorkflowContext context,
        MailcowInspectSenderInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        input.Validate();
        var container = await ResolveDovecotContainerAsync(context, agent, input.Container, token);
        var folderByGuid = await GetFolderGuidMapAsync(context, agent, container.Id, input.Mailbox, token);

        var query = new List<string>();
        if (input.Folder != null)
        {
            query.Add("mailbox");
            query.Add(input.Folder);
        }
        query.Add("FROM");
        query.Add(input.Sender);

        var matches = await SearchMessagesAsync(context, agent, container.Id, input.Mailbox, query, token);
        var folderCounts = matches
            .GroupBy(m => folderByGuid.GetValueOrDefault(m.MailboxGuid, m.MailboxGuid), StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var selected = matches
            .OrderByDescending(m => m.Uid)
            .Take(input.Limit)
            .ToArray();

        var inspected = new List<object>(selected.Length);
        foreach (var message in selected)
        {
            var meta = await FetchHeadersAsync(context, agent, container.Id, input.Mailbox, message.MailboxGuid, message.Uid, token);
            var headers = MailcowMimeInspector.ParseHeaders(meta.RawHeaders);
            IReadOnlyList<string> links = [];
            if (input.IncludeLinks)
            {
                var body = await FetchBodyAsync(context, agent, container.Id, input.Mailbox, message.MailboxGuid, message.Uid, token);
                links = MailcowMimeInspector.ExtractSanitizedLinks(body);
            }

            inspected.Add(new
            {
                Folder = folderByGuid.GetValueOrDefault(message.MailboxGuid, message.MailboxGuid),
                message.MailboxGuid,
                message.Uid,
                meta.Guid,
                meta.Flags,
                meta.DateReceived,
                meta.SizePhysical,
                headers.From,
                headers.FromAddresses,
                headers.ReplyTo,
                headers.ReturnPath,
                headers.To,
                headers.Subject,
                headers.Date,
                headers.MessageId,
                headers.ListUnsubscribe,
                headers.AuthenticationResults,
                headers.ArcAuthenticationResults,
                headers.ReceivedSpf,
                headers.DkimSummaries,
                headers.SpamdResult,
                SanitizedLinks = links
            });
        }

        var complete = matches.Count <= input.Limit;
        var summary = matches.Count == 0
            ? $"No messages matching sender '{input.Sender}' found in {input.Mailbox}."
            : $"Inspected {inspected.Count} of {matches.Count} message(s) matching '{input.Sender}' in {input.Mailbox} (links sanitized; raw body omitted).";

        return await OperationOutput.ReportAsync(context, summary, new
        {
            Container = new { container.Id, container.Name, container.Image },
            input.Mailbox,
            input.Sender,
            ScopeFolder = input.Folder ?? "ALL",
            TotalMatches = matches.Count,
            InspectedCount = inspected.Count,
            FolderCounts = folderCounts,
            Messages = inspected
        }, complete);
    }

    public static async Task<OperationResult> MarkAsJunkAsync(
        MachineWorkflowContext context,
        MailcowMarkAsJunkInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        input.Validate();
        var container = await ResolveDovecotContainerAsync(context, agent, input.Container, token);
        var folderCreated = await EnsureFolderAsync(context, agent, container.Id, input.Mailbox, input.Folder, input.CreateFolder, token);

        var (scripts, activeScript) = await ListSieveScriptsAsync(context, agent, container.Id, input.Mailbox, token);
        var before = await ReadSieveScriptAsync(context, agent, container.Id, input.Mailbox, input.Script, scripts, activeScript, token);
        AssertExpectedSha256(input.ExpectedSha256, before.Sha256);

        var edit = MailcowSieveEditor.AddSenders(before.Content, input.Folder, input.Senders);
        var afterSha256 = before.Sha256;
        var validationProbesRun = 0;

        if (edit.Changed)
        {
            var probes = new List<SieveProbe>();
            foreach (var sender in edit.AddedSenders)
            {
                probes.Add(new SieveProbe(
                    $"added:{sender}",
                    BuildProbeMessage(sender, input.Mailbox, "DMS Mailcow Sieve verification probe"),
                    input.Folder,
                    ExpectStoreInTarget: true));
            }
            probes.Add(new SieveProbe(
                "control:non-match",
                BuildProbeMessage(ControlNonMatchSender, input.Mailbox, "DMS Mailcow Sieve control probe"),
                input.Folder,
                ExpectStoreInTarget: false));

            await ValidateCandidateSieveAsync(context, agent, container.Id, input.Mailbox, edit.Script, probes, token);
            validationProbesRun = probes.Count;

            afterSha256 = await ActivateAndVerifySieveAsync(
                context, agent, container.Id, input.Mailbox, input.Script, before.Sha256, edit.Script, token);
        }

        var movedUids = new List<uint>();
        if (input.MoveExisting)
        {
            var targetSenders = new HashSet<string>(
                input.Senders.Select(s => s.Trim().ToLowerInvariant()),
                StringComparer.OrdinalIgnoreCase);
            var matchedToMove = await FindExactSenderMessagesAsync(
                context, agent, container.Id, input.Mailbox, input.SourceFolder, targetSenders, token);
            if (matchedToMove.Count > 0)
            {
                await MoveMessagesAsync(context, agent, container.Id, input.Mailbox, input.Folder, matchedToMove, token);
                movedUids.AddRange(matchedToMove.Select(m => m.Uid));
                await VerifyMessagesLeftFolderAsync(context, agent, container.Id, input.Mailbox, input.SourceFolder, matchedToMove, token);
            }
        }

        var summary = $"Updated Mailcow sender filter for {input.Mailbox} -> '{input.Folder}': " +
                      $"added {edit.AddedSenders.Count} sender(s) ({edit.AlreadyPresentSenders.Count} already present, total {edit.TotalSendersInRule}), " +
                      $"moved {movedUids.Count} existing message(s) from '{input.SourceFolder}'.";

        return await OperationOutput.ReportAsync(context, summary, new
        {
            Container = new { container.Id, container.Name, container.Image },
            input.Mailbox,
            ScriptName = input.Script,
            TargetFolder = input.Folder,
            input.SourceFolder,
            FolderCreated = folderCreated,
            SieveChanged = edit.Changed,
            BeforeSha256 = before.Sha256,
            AfterSha256 = afterSha256,
            edit.AddedSenders,
            edit.AlreadyPresentSenders,
            edit.TotalSendersInRule,
            ValidationProbesPassed = validationProbesRun,
            MovedMessageCount = movedUids.Count,
            MovedUids = movedUids
        });
    }

    public static async Task<OperationResult> UnmarkJunkAsync(
        MachineWorkflowContext context,
        MailcowUnmarkJunkInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        input.Validate();
        var container = await ResolveDovecotContainerAsync(context, agent, input.Container, token);
        var (scripts, activeScript) = await ListSieveScriptsAsync(context, agent, container.Id, input.Mailbox, token);
        var before = await ReadSieveScriptAsync(context, agent, container.Id, input.Mailbox, input.Script, scripts, activeScript, token);
        AssertExpectedSha256(input.ExpectedSha256, before.Sha256);

        var edit = MailcowSieveEditor.RemoveSenders(before.Content, input.Folder, input.Senders);
        var afterSha256 = before.Sha256;
        var validationProbesRun = 0;

        if (edit.Changed)
        {
            var probes = new List<SieveProbe>();
            foreach (var sender in edit.RemovedSenders)
            {
                probes.Add(new SieveProbe(
                    $"removed:{sender}",
                    BuildProbeMessage(sender, input.Mailbox, "DMS Mailcow Sieve removal probe"),
                    input.Folder,
                    ExpectStoreInTarget: false));
            }

            var remainingSample = MailcowSieveEditor.SummarizeSenderRules(edit.Script)
                .FirstOrDefault(r => string.Equals(r.Folder, input.Folder, StringComparison.Ordinal))
                ?.Senders.FirstOrDefault();
            if (remainingSample != null)
            {
                probes.Add(new SieveProbe(
                    $"retained:{remainingSample}",
                    BuildProbeMessage(remainingSample, input.Mailbox, "DMS Mailcow Sieve retention probe"),
                    input.Folder,
                    ExpectStoreInTarget: true));
            }

            await ValidateCandidateSieveAsync(context, agent, container.Id, input.Mailbox, edit.Script, probes, token);
            validationProbesRun = probes.Count;

            afterSha256 = await ActivateAndVerifySieveAsync(
                context, agent, container.Id, input.Mailbox, input.Script, before.Sha256, edit.Script, token);
        }

        var movedBackUids = new List<uint>();
        if (input.MoveBack)
        {
            await EnsureFolderAsync(context, agent, container.Id, input.Mailbox, input.RestoreFolder, createIfMissing: false, token);
            var targetSenders = new HashSet<string>(
                input.Senders.Select(s => s.Trim().ToLowerInvariant()),
                StringComparer.OrdinalIgnoreCase);
            var matchedToMove = await FindExactSenderMessagesAsync(
                context, agent, container.Id, input.Mailbox, input.Folder, targetSenders, token);
            if (matchedToMove.Count > 0)
            {
                await MoveMessagesAsync(context, agent, container.Id, input.Mailbox, input.RestoreFolder, matchedToMove, token);
                movedBackUids.AddRange(matchedToMove.Select(m => m.Uid));
                await VerifyMessagesLeftFolderAsync(context, agent, container.Id, input.Mailbox, input.Folder, matchedToMove, token);
            }
        }

        var summary = $"Removed {edit.RemovedSenders.Count} sender(s) from Mailcow rule '{input.Folder}' for {input.Mailbox} " +
                      $"({edit.NotFoundSenders.Count} not found, {edit.RemainingSendersInRule} remaining), " +
                      $"moved {movedBackUids.Count} message(s) back to '{input.RestoreFolder}'.";

        return await OperationOutput.ReportAsync(context, summary, new
        {
            Container = new { container.Id, container.Name, container.Image },
            input.Mailbox,
            ScriptName = input.Script,
            TargetFolder = input.Folder,
            input.RestoreFolder,
            SieveChanged = edit.Changed,
            BeforeSha256 = before.Sha256,
            AfterSha256 = afterSha256,
            edit.RemovedSenders,
            edit.NotFoundSenders,
            edit.RemainingSendersInRule,
            ValidationProbesPassed = validationProbesRun,
            MovedBackCount = movedBackUids.Count,
            MovedBackUids = movedBackUids
        });
    }

    public static async Task<OperationResult> FolderRuleAsync(
        MachineWorkflowContext context,
        MailcowFolderRuleInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        input.Validate();
        var container = await ResolveDovecotContainerAsync(context, agent, input.Container, token);
        var folderCreated = await EnsureFolderAsync(context, agent, container.Id, input.Mailbox, input.Folder, input.CreateFolder, token);

        var (scripts, activeScript) = await ListSieveScriptsAsync(context, agent, container.Id, input.Mailbox, token);
        var before = await ReadSieveScriptAsync(context, agent, container.Id, input.Mailbox, input.Script, scripts, activeScript, token);
        AssertExpectedSha256(input.ExpectedSha256, before.Sha256);

        var edit = MailcowSieveEditor.UpsertFolderRule(before.Content, input.Folder, input.From, input.SubjectContains);
        var afterSha256 = before.Sha256;
        var validationProbesRun = 0;

        if (edit.Changed)
        {
            var probes = BuildFolderRuleProbes(input);
            await ValidateCandidateSieveAsync(context, agent, container.Id, input.Mailbox, edit.Script, probes, token);
            validationProbesRun = probes.Count;

            afterSha256 = await ActivateAndVerifySieveAsync(
                context, agent, container.Id, input.Mailbox, input.Script, before.Sha256, edit.Script, token);
        }

        var movedUids = new List<uint>();
        if (input.MoveExisting)
        {
            var matched = await FindFolderRuleMessagesAsync(context, agent, container.Id, input, token);
            if (matched.Count > 0)
            {
                await MoveMessagesAsync(context, agent, container.Id, input.Mailbox, input.Folder, matched, token);
                movedUids.AddRange(matched.Select(m => m.Uid));
                await VerifyMessagesLeftFolderAsync(context, agent, container.Id, input.Mailbox, input.SourceFolder, matched, token);
            }
        }

        var summary = $"Upserted Mailcow folder rule for {input.Mailbox} -> '{input.Folder}' " +
                      $"(folderCreated={folderCreated}, sieveChanged={edit.Changed}, moved={movedUids.Count} from '{input.SourceFolder}').";

        return await OperationOutput.ReportAsync(context, summary, new
        {
            Container = new { container.Id, container.Name, container.Image },
            input.Mailbox,
            ScriptName = input.Script,
            TargetFolder = input.Folder,
            input.SourceFolder,
            FolderCreated = folderCreated,
            SieveChanged = edit.Changed,
            edit.ReplacedExisting,
            BeforeSha256 = before.Sha256,
            AfterSha256 = afterSha256,
            FromFilters = input.From ?? [],
            SubjectContainsFilters = input.SubjectContains ?? [],
            ValidationProbesPassed = validationProbesRun,
            MovedMessageCount = movedUids.Count,
            MovedUids = movedUids
        });
    }

    private static List<SieveProbe> BuildFolderRuleProbes(MailcowFolderRuleInput input)
    {
        var probes = new List<SieveProbe>();
        var sampleFrom = input.From is { Length: > 0 } ? input.From[0].Trim().ToLowerInvariant() : "sender@example.test";

        if (input.SubjectContains is { Length: > 0 })
        {
            foreach (var subjectToken in input.SubjectContains)
            {
                var foldedSubject = $"Prefix {subjectToken}\r\n continued folded line for Pigeonhole test";
                probes.Add(new SieveProbe(
                    $"match:{subjectToken}",
                    BuildProbeMessage(sampleFrom, input.Mailbox, foldedSubject),
                    input.Folder,
                    ExpectStoreInTarget: true));
            }
        }
        else if (input.From is { Length: > 0 })
        {
            foreach (var from in input.From.Select(f => f.Trim().ToLowerInvariant()).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                probes.Add(new SieveProbe(
                    $"match:{from}",
                    BuildProbeMessage(from, input.Mailbox, "DMS Mailcow folder rule probe"),
                    input.Folder,
                    ExpectStoreInTarget: true));
            }
        }

        probes.Add(new SieveProbe(
            "control:non-match",
            BuildProbeMessage(ControlNonMatchSender, input.Mailbox, "Unrelated control subject 9f8e7d"),
            input.Folder,
            ExpectStoreInTarget: false));

        return probes;
    }

    private static async Task<ContainerInfo> ResolveDovecotContainerAsync(
        MachineWorkflowContext context,
        AgentEnvironment agent,
        string? explicitContainerId,
        CancellationToken token)
    {
        var listed = await OperationOutput.CommandAsync(
            context,
            agent,
            "docker",
            DockerOperations.Arguments("ps", "--no-trunc", "--filter", "status=running", "--format", "{{.ID}}\t{{.Image}}\t{{.Names}}"),
            token,
            traceOutput: false,
            seconds: 15);

        var running = new List<ContainerInfo>();
        foreach (var line in listed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.TrimEnd('\r').Split('\t');
            if (fields.Length != 3)
                throw new InvalidDataException("Docker returned invalid container metadata.");
            new DockerContainerInput(fields[0]).Validate();
            running.Add(new ContainerInfo(fields[0], fields[1], fields[2]));
        }

        if (explicitContainerId != null)
        {
            var exact = running.FirstOrDefault(c => string.Equals(c.Id, explicitContainerId, StringComparison.Ordinal));
            return exact ?? throw new InvalidOperationException(
                $"The specified Mailcow Dovecot container '{explicitContainerId}' is not running on the target machine.");
        }

        var candidates = running.Where(IsMailcowDovecotContainer).ToList();
        if (candidates.Count == 1) return candidates[0];
        if (candidates.Count == 0)
            throw new InvalidOperationException("No running Mailcow Dovecot container was found on the target machine.");

        var matches = string.Join(", ", candidates.Take(8).Select(c => $"{c.Name} ({c.Id[..12]})"));
        throw new InvalidOperationException(
            $"Found {candidates.Count} running Mailcow Dovecot containers. Pass --container to select one. Matches: {matches}.");
    }

    private static bool IsMailcowDovecotContainer(ContainerInfo container)
    {
        var repo = container.Image.Split('@')[0].Split(':')[0];
        var shortImage = repo[(repo.LastIndexOf('/') + 1)..];
        var imageMatches = (string.Equals(shortImage, "dovecot", StringComparison.OrdinalIgnoreCase) &&
                            repo.Contains("mailcow", StringComparison.OrdinalIgnoreCase)) ||
                           string.Equals(shortImage, "dovecot-mailcow", StringComparison.OrdinalIgnoreCase);
        var nameMatches = container.Name.Contains("dovecot-mailcow", StringComparison.OrdinalIgnoreCase);
        return imageMatches || nameMatches;
    }

    private static async Task<List<string>> ListFoldersAsync(
        MachineWorkflowContext context,
        AgentEnvironment agent,
        string containerId,
        string mailbox,
        CancellationToken token)
    {
        var result = await OperationOutput.CommandAsync(
            context,
            agent,
            "docker",
            DockerOperations.Arguments("exec", containerId, "doveadm", "mailbox", "list", "-u", mailbox),
            token,
            traceOutput: false,
            seconds: 30);

        return result.Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r'))
            .Where(line => !string.IsNullOrEmpty(line))
            .ToList();
    }

    private static async Task<bool> EnsureFolderAsync(
        MachineWorkflowContext context,
        AgentEnvironment agent,
        string containerId,
        string mailbox,
        string folder,
        bool createIfMissing,
        CancellationToken token)
    {
        var folders = await ListFoldersAsync(context, agent, containerId, mailbox, token);
        if (folders.Any(f => string.Equals(f, folder, StringComparison.Ordinal))) return false;

        if (!createIfMissing)
            throw new InvalidOperationException(
                $"Folder '{folder}' does not exist in mailbox '{mailbox}'. Pass --create-folder to create and subscribe it.");

        await OperationOutput.CommandAsync(
            context,
            agent,
            "docker",
            DockerOperations.Arguments("exec", containerId, "doveadm", "mailbox", "create", "-u", mailbox, "-s", folder),
            token,
            change: true,
            seconds: 30);

        var updatedFolders = await ListFoldersAsync(context, agent, containerId, mailbox, token);
        if (!updatedFolders.Any(f => string.Equals(f, folder, StringComparison.Ordinal)))
            throw new InvalidOperationException($"Created folder '{folder}' for '{mailbox}' could not be verified on read-back.");

        return true;
    }

    private static async Task<(List<string> Scripts, string? ActiveScript)> ListSieveScriptsAsync(
        MachineWorkflowContext context,
        AgentEnvironment agent,
        string containerId,
        string mailbox,
        CancellationToken token)
    {
        var result = await OperationOutput.CommandAsync(
            context,
            agent,
            "docker",
            DockerOperations.Arguments("exec", containerId, "doveadm", "sieve", "list", "-u", mailbox),
            token,
            traceOutput: false,
            seconds: 30);

        var scripts = new List<string>();
        string? active = null;
        foreach (var rawLine in result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            scripts.Add(parts[0]);
            if (parts.Length >= 2 && string.Equals(parts[1], "ACTIVE", StringComparison.OrdinalIgnoreCase))
                active = parts[0];
        }
        return (scripts, active);
    }

    private static async Task<SieveScriptState> ReadSieveScriptAsync(
        MachineWorkflowContext context,
        AgentEnvironment agent,
        string containerId,
        string mailbox,
        string scriptName,
        IReadOnlyList<string> scripts,
        string? activeScript,
        CancellationToken token)
    {
        if (!scripts.Any(s => string.Equals(s, scriptName, StringComparison.Ordinal)))
            return new SieveScriptState(false, string.Empty, Sha256Hex(string.Empty), activeScript, scripts);

        var result = await OperationOutput.CommandAsync(
            context,
            agent,
            "docker",
            DockerOperations.Arguments("exec", containerId, "doveadm", "sieve", "get", "-u", mailbox, scriptName),
            token,
            traceOutput: false,
            seconds: 30);

        var parsed = ParseSieveGetOutput(result.Output);
        return new SieveScriptState(true, parsed, Sha256Hex(parsed), activeScript, scripts);
    }

    public static string ParseSieveGetOutput(string rawOutput)
    {
        var normalized = rawOutput.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (normalized.StartsWith("sieve script:\n", StringComparison.Ordinal))
            normalized = normalized["sieve script:\n".Length..];
        else if (normalized.StartsWith("sieve script: ", StringComparison.Ordinal))
            normalized = normalized["sieve script: ".Length..];
        else if (string.Equals(normalized, "sieve script:", StringComparison.Ordinal))
            normalized = string.Empty;

        if (normalized.EndsWith("\f\n", StringComparison.Ordinal))
            normalized = normalized[..^2];
        else if (normalized.EndsWith('\f'))
            normalized = normalized[..^1];

        return normalized;
    }

    private static async Task ValidateCandidateSieveAsync(
        MachineWorkflowContext context,
        AgentEnvironment agent,
        string containerId,
        string mailbox,
        string candidateScript,
        IReadOnlyList<SieveProbe> probes,
        CancellationToken token)
    {
        var args = new List<string>
        {
            "exec", "-i", "-u", "vmail", containerId,
            "sh", "-eu", "-c", SieveValidationScript, "--", mailbox
        };
        foreach (var probe in probes)
            args.Add(Convert.ToBase64String(Encoding.UTF8.GetBytes(probe.RawMessage)));

        await context.TraceAsync($"Validating candidate Sieve script with sievec and {probes.Count} sieve-test dry-run probe(s).");
        var result = await OperationOutput.CommandAsync(
            context,
            agent,
            "docker",
            DockerOperations.Arguments([.. args]),
            token,
            change: false,
            seconds: 60,
            stdin: candidateScript,
            traceOutput: true);

        var blocks = ExtractProbeBlocks(result.Output);
        if (blocks.Count != probes.Count)
            throw new InvalidOperationException(
                $"Sieve dry-run verification returned {blocks.Count} probe result(s), expected {probes.Count}.");

        for (var i = 0; i < probes.Count; i++)
        {
            var probe = probes[i];
            var performedSection = ExtractPerformedActionsSection(blocks[i]);
            var expectedAction = $"store message in folder: {probe.TargetFolder}";
            var matched = performedSection.Contains(expectedAction, StringComparison.Ordinal);
            if (probe.ExpectStoreInTarget && !matched)
                throw new InvalidOperationException(
                    $"Sieve dry-run verification failed for probe '{probe.Label}': expected '{expectedAction}'.");
            if (!probe.ExpectStoreInTarget && matched)
                throw new InvalidOperationException(
                    $"Sieve dry-run verification failed for probe '{probe.Label}': unexpectedly matched '{expectedAction}'.");
        }
    }

    private static async Task<string> ActivateAndVerifySieveAsync(
        MachineWorkflowContext context,
        AgentEnvironment agent,
        string containerId,
        string mailbox,
        string scriptName,
        string beforeSha256,
        string candidateScript,
        CancellationToken token)
    {
        // Re-check immediately before mutation to prevent clobbering concurrent Sieve edits.
        var (currentScripts, currentActive) = await ListSieveScriptsAsync(context, agent, containerId, mailbox, token);
        var currentState = await ReadSieveScriptAsync(context, agent, containerId, mailbox, scriptName, currentScripts, currentActive, token);
        if (!string.Equals(currentState.Sha256, beforeSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Concurrent modification detected on Sieve script '{scriptName}' for '{mailbox}' before activation (expected {beforeSha256}, observed {currentState.Sha256}). Aborted without writing.");

        await OperationOutput.CommandAsync(
            context,
            agent,
            "docker",
            DockerOperations.Arguments("exec", "-i", containerId, "doveadm", "sieve", "put", "-u", mailbox, "-a", scriptName),
            token,
            change: true,
            seconds: 30,
            stdin: candidateScript,
            traceOutput: false);

        var (afterScripts, afterActive) = await ListSieveScriptsAsync(context, agent, containerId, mailbox, token);
        var afterState = await ReadSieveScriptAsync(context, agent, containerId, mailbox, scriptName, afterScripts, afterActive, token);
        var expectedAfterSha = Sha256Hex(candidateScript);

        if (!afterState.Exists || !string.Equals(afterState.Sha256, expectedAfterSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Post-write read-back mismatch on Sieve script '{scriptName}' (expected {expectedAfterSha}, observed {afterState.Sha256}).");
        if (!string.Equals(afterActive, scriptName, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Sieve script '{scriptName}' was written but is not active (active script: '{afterActive ?? "<none>"}').");

        return afterState.Sha256;
    }

    private static async Task<Dictionary<string, string>> GetFolderGuidMapAsync(
        MachineWorkflowContext context,
        AgentEnvironment agent,
        string containerId,
        string mailbox,
        CancellationToken token)
    {
        var result = await OperationOutput.CommandAsync(
            context,
            agent,
            "docker",
            DockerOperations.Arguments("exec", containerId, "doveadm", "mailbox", "status", "-u", mailbox, "guid", "*"),
            token,
            traceOutput: false,
            seconds: 30);

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.TrimEnd('\r');
            var marker = line.LastIndexOf(" guid=", StringComparison.Ordinal);
            if (marker <= 0) continue;
            var folder = line[..marker];
            var guid = line[(marker + 6)..].Trim();
            if (!string.IsNullOrEmpty(guid)) map[guid] = folder;
        }
        return map;
    }

    private static async Task<List<MessageRef>> SearchMessagesAsync(
        MachineWorkflowContext context,
        AgentEnvironment agent,
        string containerId,
        string mailbox,
        IReadOnlyList<string> queryArguments,
        CancellationToken token)
    {
        var args = new List<string> { "exec", containerId, "doveadm", "search", "-u", mailbox };
        args.AddRange(queryArguments);

        var result = await OperationOutput.CommandAsync(
            context,
            agent,
            "docker",
            DockerOperations.Arguments([.. args]),
            token,
            traceOutput: false,
            seconds: 30);

        var matches = new List<MessageRef>();
        foreach (var rawLine in result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = rawLine.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var uid))
                matches.Add(new MessageRef(parts[0], uid));
        }
        return matches;
    }

    private static async Task<List<MessageRef>> FindExactSenderMessagesAsync(
        MachineWorkflowContext context,
        AgentEnvironment agent,
        string containerId,
        string mailbox,
        string sourceFolder,
        HashSet<string> exactSenders,
        CancellationToken token)
    {
        var candidates = new Dictionary<(string MailboxGuid, uint Uid), MessageRef>();
        foreach (var sender in exactSenders)
        {
            var found = await SearchMessagesAsync(
                context, agent, containerId, mailbox, ["mailbox", sourceFolder, "FROM", sender], token);
            foreach (var item in found)
                candidates[(item.MailboxGuid, item.Uid)] = item;
        }

        var verified = new List<MessageRef>();
        foreach (var candidate in candidates.Values.OrderBy(c => c.Uid))
        {
            var meta = await FetchHeadersAsync(context, agent, containerId, mailbox, candidate.MailboxGuid, candidate.Uid, token);
            var headers = MailcowMimeInspector.ParseHeaders(meta.RawHeaders);
            if (headers.FromAddresses.Any(addr => exactSenders.Contains(addr)))
                verified.Add(candidate);
        }

        return verified;
    }

    private static async Task<List<MessageRef>> FindFolderRuleMessagesAsync(
        MachineWorkflowContext context,
        AgentEnvironment agent,
        string containerId,
        MailcowFolderRuleInput input,
        CancellationToken token)
    {
        var fromSet = input.From is { Length: > 0 }
            ? new HashSet<string>(input.From.Select(f => f.Trim().ToLowerInvariant()), StringComparer.OrdinalIgnoreCase)
            : null;
        var subjectFilters = input.SubjectContains is { Length: > 0 } ? input.SubjectContains : null;

        var candidates = new Dictionary<(string MailboxGuid, uint Uid), MessageRef>();
        if (fromSet != null)
        {
            foreach (var sender in fromSet)
            {
                var found = await SearchMessagesAsync(
                    context, agent, containerId, input.Mailbox, ["mailbox", input.SourceFolder, "FROM", sender], token);
                foreach (var item in found)
                    candidates[(item.MailboxGuid, item.Uid)] = item;
            }
        }
        else if (subjectFilters != null)
        {
            foreach (var subject in subjectFilters)
            {
                var found = await SearchMessagesAsync(
                    context, agent, containerId, input.Mailbox, ["mailbox", input.SourceFolder, "SUBJECT", subject], token);
                foreach (var item in found)
                    candidates[(item.MailboxGuid, item.Uid)] = item;
            }
        }

        var verified = new List<MessageRef>();
        foreach (var candidate in candidates.Values.OrderBy(c => c.Uid))
        {
            var meta = await FetchHeadersAsync(context, agent, containerId, input.Mailbox, candidate.MailboxGuid, candidate.Uid, token);
            var headers = MailcowMimeInspector.ParseHeaders(meta.RawHeaders);

            var fromOk = fromSet == null || headers.FromAddresses.Any(addr => fromSet.Contains(addr));
            var subjectOk = subjectFilters == null ||
                            (headers.Subject != null &&
                             subjectFilters.Any(filter => headers.Subject.Contains(filter, StringComparison.OrdinalIgnoreCase)));
            if (fromOk && subjectOk)
                verified.Add(candidate);
        }

        return verified;
    }

    private static async Task<FetchedMessageMeta> FetchHeadersAsync(
        MachineWorkflowContext context,
        AgentEnvironment agent,
        string containerId,
        string mailbox,
        string mailboxGuid,
        uint uid,
        CancellationToken token)
    {
        var result = await OperationOutput.CommandAsync(
            context,
            agent,
            "docker",
            DockerOperations.Arguments(
                "exec", containerId, "doveadm", "fetch", "-u", mailbox,
                "uid guid flags date.received size.physical hdr",
                "mailbox-guid", mailboxGuid,
                "uid", uid.ToString(CultureInfo.InvariantCulture)),
            token,
            traceOutput: false,
            seconds: 30);

        return ParseFetchedMessageMeta(result.Output);
    }

    private static async Task<string> FetchBodyAsync(
        MachineWorkflowContext context,
        AgentEnvironment agent,
        string containerId,
        string mailbox,
        string mailboxGuid,
        uint uid,
        CancellationToken token)
    {
        var result = await OperationOutput.CommandAsync(
            context,
            agent,
            "docker",
            DockerOperations.Arguments(
                "exec", containerId, "doveadm", "fetch", "-u", mailbox,
                "body",
                "mailbox-guid", mailboxGuid,
                "uid", uid.ToString(CultureInfo.InvariantCulture)),
            token,
            traceOutput: false,
            seconds: 30);

        var output = result.Output.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var marker = output.IndexOf("body:", StringComparison.Ordinal);
        if (marker < 0) return string.Empty;
        var body = output[(marker + 5)..].TrimStart('\n');
        var formFeed = body.LastIndexOf('\f');
        if (formFeed >= 0) body = body[..formFeed];
        return body;
    }

    private static async Task MoveMessagesAsync(
        MachineWorkflowContext context,
        AgentEnvironment agent,
        string containerId,
        string mailbox,
        string targetFolder,
        IReadOnlyList<MessageRef> messages,
        CancellationToken token)
    {
        foreach (var group in messages.GroupBy(m => m.MailboxGuid, StringComparer.Ordinal))
        {
            var uids = group.Select(m => m.Uid).OrderBy(u => u).ToArray();
            for (var offset = 0; offset < uids.Length; offset += MoveBatchSize)
            {
                var batch = uids.Skip(offset).Take(MoveBatchSize);
                var uidSet = string.Join(',', batch.Select(u => u.ToString(CultureInfo.InvariantCulture)));
                await OperationOutput.CommandAsync(
                    context,
                    agent,
                    "docker",
                    DockerOperations.Arguments(
                        "exec", containerId, "doveadm", "move", "-u", mailbox, targetFolder,
                        "mailbox-guid", group.Key, "uid", uidSet),
                    token,
                    change: true,
                    seconds: 60);
            }
        }
    }

    private static async Task VerifyMessagesLeftFolderAsync(
        MachineWorkflowContext context,
        AgentEnvironment agent,
        string containerId,
        string mailbox,
        string sourceFolder,
        IReadOnlyList<MessageRef> moved,
        CancellationToken token)
    {
        foreach (var group in moved.GroupBy(m => m.MailboxGuid, StringComparer.Ordinal))
        {
            var uidSet = string.Join(',', group.Select(m => m.Uid.ToString(CultureInfo.InvariantCulture)));
            var remaining = await SearchMessagesAsync(
                context, agent, containerId, mailbox,
                ["mailbox", sourceFolder, "mailbox-guid", group.Key, "uid", uidSet],
                token);
            if (remaining.Count > 0)
                throw new InvalidOperationException(
                    $"Move verification failed: {remaining.Count} message(s) remain in '{sourceFolder}'.");
        }
    }

    private static FetchedMessageMeta ParseFetchedMessageMeta(string output)
    {
        var normalized = output.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var formFeed = normalized.LastIndexOf('\f');
        if (formFeed >= 0) normalized = normalized[..formFeed];
        string? guid = null;
        string? flags = null;
        string? dateReceived = null;
        long? sizePhysical = null;
        var rawHeaders = string.Empty;

        var lines = normalized.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith("hdr:", StringComparison.Ordinal))
            {
                var rest = line[4..].TrimStart();
                var headerLines = new List<string>();
                if (!string.IsNullOrEmpty(rest)) headerLines.Add(rest);
                for (var j = i + 1; j < lines.Length; j++) headerLines.Add(lines[j]);
                rawHeaders = string.Join('\n', headerLines);
                break;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (string.Equals(key, "guid", StringComparison.OrdinalIgnoreCase))
                guid = value;
            else if (string.Equals(key, "flags", StringComparison.OrdinalIgnoreCase))
                flags = value;
            else if (string.Equals(key, "date.received", StringComparison.OrdinalIgnoreCase))
                dateReceived = value;
            else if (string.Equals(key, "size.physical", StringComparison.OrdinalIgnoreCase) &&
                     long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedSize))
                sizePhysical = parsedSize;
        }

        return new FetchedMessageMeta(guid, flags, dateReceived, sizePhysical, rawHeaders);
    }

    private static List<string> ExtractProbeBlocks(string output)
    {
        var normalized = output.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var blocks = new List<string>();
        var cursor = 0;
        while (cursor < normalized.Length)
        {
            var start = normalized.IndexOf(ProbeBeginMarker, cursor, StringComparison.Ordinal);
            if (start < 0) break;
            start += ProbeBeginMarker.Length;
            var end = normalized.IndexOf(ProbeEndMarker, start, StringComparison.Ordinal);
            if (end < 0) break;
            blocks.Add(normalized[start..end].Trim());
            cursor = end + ProbeEndMarker.Length;
        }
        return blocks;
    }

    private static string ExtractPerformedActionsSection(string sieveTestOutput)
    {
        var implicitKeep = sieveTestOutput.IndexOf("Implicit keep:", StringComparison.OrdinalIgnoreCase);
        return implicitKeep >= 0 ? sieveTestOutput[..implicitKeep] : sieveTestOutput;
    }

    private static string BuildProbeMessage(string from, string to, string subject) =>
        $"From: <{from}>\r\nTo: <{to}>\r\nSubject: {subject}\r\nDate: Tue, 08 Dec 2026 00:00:00 +0000\r\nMessage-ID: <dms-probe-{Guid.NewGuid():N}@invalid.test>\r\n\r\nDMS Sieve dry-run verification probe.\r\n";

    private static void AssertExpectedSha256(string? expected, string actual)
    {
        if (expected != null && !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Sieve script SHA-256 mismatch before mutation (expected {expected}, observed {actual}).");
    }

    private static string Sha256Hex(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
}
