using System.Diagnostics;
using System.Globalization;
using System.Text;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Workflows;

public interface IBoxSecretTransport
{
    string Fingerprint(string name, string value);
    Task<string> TakeSetValueAsync(Guid workflowId, CancellationToken token);
    Task PublishRawValueAsync(Guid workflowId, string value, CancellationToken token);
}

internal sealed class BoxSecretWorkflow<TInput, TResult>(
    MachineWorkflowDefinition<TInput, TResult> definition, TInput input, IBoxSecretTransport? transport,
    Func<BoxSecretFile, Guid, CancellationToken, Task<TResult>> execute,
    bool auditAfterWrite = false,
    string root = "/swarm-vol", string git = "/usr/bin/git")
    : MachineWorkflow<TInput, TResult>(definition, input)
{
    public override async Task<TResult> ExecuteAsync(MachineWorkflowContext context, TInput value, CancellationToken token)
    {
        TResult result;
        await using (BoxRepository.AcquireLock(root))
        {
            var repository = BoxRepository.FindRepository(root);
            await context.CallAsync(new ProcessWorkflow("/bin/bash",
                ["-c", BoxRepository.Preflight, "dms-box-secret-preflight", repository, git, BoxRepository.OfficialOriginPattern],
                captureOutput: true), token);
            await context.CallAsync(new ProcessWorkflow("/bin/bash",
                ["-c", """test ! -L "$1" && { test ! -e "$1" || test -f "$1"; }""",
                    "dms-box-secret-file", Path.Combine(repository, ".env.prod")]), token);
            result = await execute(new BoxSecretFile(repository, transport), context.Id, token);
        }

        if (auditAfterWrite)
        {
            try
            {
                await context.CallAsync(new BoxAuditSecretExpiryWorkflow(root), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                await context.TraceAsync($"Post-write secret expiry audit did not complete ({error.GetType().Name}); scheduled audit will refresh it.");
            }
        }

        return result;
    }
}

internal sealed class BoxAuditSecretExpiryWorkflow(
    string root = "/swarm-vol",
    Func<DateTimeOffset>? utcNow = null)
    : MachineWorkflow<EmptyInput, BoxSecretAuditResult>(MachineWorkflows.BoxAuditSecretExpiry, new EmptyInput())
{
    public override async Task<BoxSecretAuditResult> ExecuteAsync(MachineWorkflowContext context, EmptyInput value, CancellationToken token)
    {
        var now = (utcNow ?? (() => DateTimeOffset.UtcNow))();
        var repository = BoxRepository.TryFindRepository(root);
        if (repository == null)
        {
            await context.TraceAsync("No Box repository found on this machine; skipping secret expiry audit.");
            return EmptyAudit(repositoryName: null, now);
        }

        await using var guard = BoxRepository.AcquireLock(root);
        repository = BoxRepository.TryFindRepository(root);
        if (repository == null)
            return EmptyAudit(repositoryName: null, now);

        var repositoryName = Path.GetFileName(repository);
        var envPath = Path.Combine(repository, ".env.prod");
        var envInfo = new FileInfo(envPath);
        if (envInfo.LinkTarget != null || Directory.Exists(envPath))
            throw new InvalidOperationException(".env.prod must be a regular file.");
        if (!envInfo.Exists)
        {
            await context.TraceAsync($"Box repository '{repositoryName}' has no .env.prod file yet.");
            return EmptyAudit(repositoryName, now);
        }

        var result = new BoxSecretFile(repository, transport: null).Audit(repositoryName, now);
        await context.TraceAsync(
            $"Audited {result.TotalKeys} keys in {repositoryName}: {result.DatedCount} dated, {result.NeverExpiresCount} never-expiring, {result.UnannotatedCount} unannotated, {result.InvalidCount} invalid.");
        return result;
    }

    private static BoxSecretAuditResult EmptyAudit(string? repositoryName, DateTimeOffset now) =>
        new(false, repositoryName, now, 0, 0, 0, 0, 0, 0, [], [], []);
}

internal sealed class BoxSecretFile(string repository, IBoxSecretTransport? transport, Func<DateOnly>? todayUtc = null)
{
    private const int MaxFileBytes = 128 * 1024;
    private const string MetadataPrefix = "# @dms";
    private const UnixFileMode PrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly UTF8Encoding Encoding = new(false, true);
    private readonly string _path = Path.Combine(repository, ".env.prod");

    private IBoxSecretTransport Transport => transport ?? throw new InvalidOperationException("Box secret transfer is not available.");
    private DateOnly TodayUtc() => (todayUtc ?? (() => DateOnly.FromDateTime(DateTime.UtcNow)))();

    internal sealed record ParsedMetadata(
        BoxSecretMetadataState State,
        string? ExpiresAt,
        string? UpdatedAt,
        string? Note);

    private sealed record SecretRecord(
        int Line,
        string Value,
        int? MetadataLine,
        ParsedMetadata Metadata);

    public BoxSecretsResult List()
    {
        var (_, values) = Read();
        return new BoxSecretsResult(values.OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => new BoxSecretEntry(
                x.Key,
                x.Value.Value.Length != 0,
                x.Value.Metadata.State,
                x.Value.Metadata.ExpiresAt,
                x.Value.Metadata.UpdatedAt,
                x.Value.Metadata.Note))
            .ToArray());
    }

    public BoxSecretSummary Summary(string name)
    {
        var (_, values) = Read();
        if (!values.TryGetValue(name, out var entry))
            return new BoxSecretSummary(name, false, null);
        return new BoxSecretSummary(
            name,
            entry.Value.Length != 0,
            entry.Value.Length == 0 ? null : Transport.Fingerprint(name, entry.Value),
            entry.Metadata.State,
            entry.Metadata.ExpiresAt,
            entry.Metadata.UpdatedAt,
            entry.Metadata.Note);
    }

    public BoxSecretAuditResult Audit(string repositoryName, DateTimeOffset observedAtUtc)
    {
        var (_, values) = Read();
        var dated = new List<BoxSecretAuditItem>();
        var unannotated = new List<string>();
        var invalid = new List<string>();
        var configured = 0;
        var neverCount = 0;

        foreach (var (name, record) in values.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var isConfigured = record.Value.Length != 0;
            if (isConfigured) configured++;

            switch (record.Metadata.State)
            {
                case BoxSecretMetadataState.Never:
                    neverCount++;
                    break;
                case BoxSecretMetadataState.Dated:
                    dated.Add(new BoxSecretAuditItem(
                        name,
                        isConfigured,
                        record.Metadata.ExpiresAt!,
                        record.Metadata.UpdatedAt,
                        record.Metadata.Note));
                    break;
                case BoxSecretMetadataState.Invalid:
                    invalid.Add(name);
                    break;
                default:
                    unannotated.Add(name);
                    break;
            }
        }

        return new BoxSecretAuditResult(
            HasBoxEnv: true,
            RepositoryName: repositoryName,
            ObservedAtUtc: observedAtUtc,
            TotalKeys: values.Count,
            ConfiguredKeys: configured,
            NeverExpiresCount: neverCount,
            DatedCount: dated.Count,
            UnannotatedCount: unannotated.Count,
            InvalidCount: invalid.Count,
            DatedKeys: dated,
            UnannotatedKeys: unannotated,
            InvalidKeys: invalid);
    }

    public async Task<BoxSecretResult> SetAsync(BoxSetSecretInput input, Guid workflow, CancellationToken token)
    {
        input.Validate();
        var (lines, entries) = Read();
        if (!File.Exists(_path))
            throw new InvalidOperationException("Prepare the Box .env.prod file before setting a secret.");
        var value = await Transport.TakeSetValueAsync(workflow, token);
        new BoxSecretValue(value).Validate();
        var today = TodayUtc();

        if (entries.TryGetValue(input.Name, out var entry))
        {
            var note = input.Note ?? (entry.Metadata.State is BoxSecretMetadataState.Dated or BoxSecretMetadataState.Never
                ? entry.Metadata.Note
                : null);
            var metadataLine = FormatMetadataLine(input.ExpiresAt, today, note);
            lines[entry.Line] = input.Name + "=" + value;
            if (entry.MetadataLine is { } existingMetaLine)
                lines[existingMetaLine] = metadataLine;
            else
                lines.Insert(entry.Line, metadataLine);
        }
        else
        {
            lines.Add(FormatMetadataLine(input.ExpiresAt, today, input.Note));
            lines.Add(input.Name + "=" + value);
        }

        await WriteAsync(lines, token);
        return new BoxSecretResult(input.Name);
    }

    public async Task<BoxSetSecretMetadataResult> SetMetadataAsync(BoxSetSecretMetadataInput input, CancellationToken token)
    {
        input.Validate();
        var (lines, entries) = Read();
        if (!File.Exists(_path))
            throw new InvalidOperationException("Prepare the Box .env.prod file before setting secret metadata.");

        var targets = new List<(SecretRecord Entry, BoxSecretMetadataUpdate Update)>(input.Updates.Count);
        foreach (var update in input.Updates)
        {
            if (!entries.TryGetValue(update.Name, out var entry))
                throw new InvalidOperationException($"Box secret '{update.Name}' does not exist in .env.prod.");
            targets.Add((entry, update));
        }

        var today = TodayUtc();
        // Process from bottom to top so insertions never shift earlier entry indices.
        foreach (var (entry, update) in targets.OrderByDescending(item => item.Entry.Line))
        {
            var note = update.Note ?? (entry.Metadata.State is BoxSecretMetadataState.Dated or BoxSecretMetadataState.Never
                ? entry.Metadata.Note
                : null);
            var metadataLine = FormatMetadataLine(update.ExpiresAt, today, note);
            if (entry.MetadataLine is { } existingMetaLine)
                lines[existingMetaLine] = metadataLine;
            else
                lines.Insert(entry.Line, metadataLine);
        }

        await WriteAsync(lines, token);
        return new BoxSetSecretMetadataResult(
            input.Updates.Select(u => u.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
    }

    public async Task<BoxSecretResult> PublishAsync(string name, Guid workflow, CancellationToken token)
    {
        var (_, entries) = Read();
        if (!entries.TryGetValue(name, out var entry) || entry.Value.Length == 0)
            throw new InvalidOperationException("This Box secret is not configured.");
        new BoxSecretValue(entry.Value).Validate();
        await Transport.PublishRawValueAsync(workflow, entry.Value, token);
        return new BoxSecretResult(name);
    }

    internal static string FormatMetadataLine(string expiresAt, DateOnly updatedUtc, string? note)
    {
        var updated = updatedUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return string.IsNullOrEmpty(note)
            ? $"{MetadataPrefix} expires={expiresAt} updated={updated}"
            : $"{MetadataPrefix} expires={expiresAt} updated={updated} note={note}";
    }

    internal static bool IsDmsMetadataLine(string line)
    {
        var trimmed = line.TrimStart();
        return trimmed.StartsWith(MetadataPrefix, StringComparison.Ordinal) &&
               (trimmed.Length == MetadataPrefix.Length || char.IsWhiteSpace(trimmed[MetadataPrefix.Length]));
    }

    internal static ParsedMetadata ParseMetadataLine(string line)
    {
        var trimmed = line.TrimStart();
        if (!IsDmsMetadataLine(trimmed))
            return new ParsedMetadata(BoxSecretMetadataState.Unannotated, null, null, null);

        var body = trimmed[MetadataPrefix.Length..].Trim();
        if (body.Length == 0)
            return new ParsedMetadata(BoxSecretMetadataState.Invalid, null, null, null);

        string? expires = null;
        string? updated = null;
        string? note = null;

        var index = 0;
        while (index < body.Length)
        {
            while (index < body.Length && char.IsWhiteSpace(body[index]))
                index++;
            if (index >= body.Length)
                break;

            if (body.AsSpan(index).StartsWith("note=", StringComparison.Ordinal))
            {
                if (note != null)
                    return new ParsedMetadata(BoxSecretMetadataState.Invalid, null, null, null);
                var rawNote = body[(index + 5)..];
                try
                {
                    var normalizedNote = BoxSecretMetadataPolicy.NormalizeNote(rawNote);
                    if (normalizedNote == null)
                        return new ParsedMetadata(BoxSecretMetadataState.Invalid, null, null, null);
                    note = normalizedNote;
                }
                catch (ArgumentException)
                {
                    return new ParsedMetadata(BoxSecretMetadataState.Invalid, null, null, null);
                }
                break;
            }

            var end = index;
            while (end < body.Length && !char.IsWhiteSpace(body[end]))
                end++;
            var token = body[index..end];
            index = end;

            if (token.StartsWith("expires=", StringComparison.Ordinal))
            {
                if (expires != null)
                    return new ParsedMetadata(BoxSecretMetadataState.Invalid, null, null, null);
                var rawExpires = token[8..];
                if (string.Equals(rawExpires, BoxSecretMetadataPolicy.Never, StringComparison.Ordinal))
                    expires = BoxSecretMetadataPolicy.Never;
                else if (BoxSecretMetadataPolicy.TryParseDate(rawExpires, out var date))
                    expires = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                else
                    return new ParsedMetadata(BoxSecretMetadataState.Invalid, null, null, null);
            }
            else if (token.StartsWith("updated=", StringComparison.Ordinal))
            {
                if (updated != null)
                    return new ParsedMetadata(BoxSecretMetadataState.Invalid, null, null, null);
                var rawUpdated = token[8..];
                if (!BoxSecretMetadataPolicy.TryParseDate(rawUpdated, out var date))
                    return new ParsedMetadata(BoxSecretMetadataState.Invalid, null, null, null);
                updated = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            else
            {
                return new ParsedMetadata(BoxSecretMetadataState.Invalid, null, null, null);
            }
        }

        if (expires == null)
            return new ParsedMetadata(BoxSecretMetadataState.Invalid, null, null, null);

        var state = expires == BoxSecretMetadataPolicy.Never
            ? BoxSecretMetadataState.Never
            : BoxSecretMetadataState.Dated;
        return new ParsedMetadata(state, expires, updated, note);
    }

    private (List<string> Lines, Dictionary<string, SecretRecord> Values) Read()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Box secrets require Linux.");
        var file = new FileInfo(_path);
        if (file.LinkTarget != null || Directory.Exists(_path))
            throw new InvalidOperationException(".env.prod must be a regular file.");
        if (!file.Exists) return ([], new(StringComparer.Ordinal));
        if ((File.GetUnixFileMode(_path) & ~PrivateMode) != 0 || file.Length > MaxFileBytes)
            throw new InvalidOperationException(".env.prod must be owner-only and at most 128 KiB.");
        List<string> lines;
        try { lines = File.ReadAllLines(_path, Encoding).ToList(); }
        catch (DecoderFallbackException) { throw new InvalidDataException(".env.prod must be valid UTF-8."); }

        Dictionary<string, SecretRecord> entries = new(StringComparer.Ordinal);
        int? pendingDmsLine = null;
        var pendingDmsCount = 0;

        for (var line = 0; line < lines.Count; line++)
        {
            var text = lines[line].TrimStart();
            if (text.Length == 0)
            {
                pendingDmsLine = null;
                pendingDmsCount = 0;
                continue;
            }
            if (IsDmsMetadataLine(text))
            {
                pendingDmsLine = line;
                pendingDmsCount++;
                continue;
            }
            if (text.StartsWith('#'))
            {
                pendingDmsLine = null;
                pendingDmsCount = 0;
                continue;
            }

            var delimiter = text.IndexOf('=');
            if (delimiter < 1) throw new InvalidDataException(".env.prod contains a malformed setting.");
            var name = text[..delimiter].TrimEnd();
            new BoxSecretInput(name).Validate();

            var metadata = pendingDmsLine is { } metaIdx
                ? (pendingDmsCount > 1
                    ? new ParsedMetadata(BoxSecretMetadataState.Invalid, null, null, null)
                    : ParseMetadataLine(lines[metaIdx]))
                : new ParsedMetadata(BoxSecretMetadataState.Unannotated, null, null, null);

            if (!entries.TryAdd(name, new SecretRecord(line, text[(delimiter + 1)..], pendingDmsLine, metadata)))
                throw new InvalidDataException(".env.prod contains duplicate keys.");

            pendingDmsLine = null;
            pendingDmsCount = 0;
        }
        return (lines, entries);
    }

    private async Task WriteAsync(List<string> lines, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Box secrets require Linux.");
        var data = Encoding.GetBytes(string.Join('\n', lines) + "\n");
        if (data.Length > MaxFileBytes) throw new InvalidOperationException(".env.prod exceeds 128 KiB.");
        var temporary = Path.Combine(repository, ".git", $".dms-env-prod-{Guid.NewGuid():N}");
        try
        {
            await using (var stream = new FileStream(temporary, new FileStreamOptions
                   { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = PrivateMode }))
            {
                File.SetUnixFileMode(temporary, PrivateMode);
                await stream.WriteAsync(data, token);
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(_path))
            {
                var start = new ProcessStartInfo("/usr/bin/chown") { RedirectStandardError = true, RedirectStandardOutput = true };
                start.ArgumentList.Add("--reference=" + _path);
                start.ArgumentList.Add("--");
                start.ArgumentList.Add(temporary);
                using var process = Process.Start(start) ?? throw new IOException("Cannot preserve the .env.prod owner.");
                await process.WaitForExitAsync(CancellationToken.None);
                if (process.ExitCode != 0) throw new IOException("Cannot preserve the .env.prod owner.");
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, _path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
