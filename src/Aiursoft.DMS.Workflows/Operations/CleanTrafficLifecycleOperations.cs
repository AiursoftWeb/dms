using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Workflows.Operations;

internal static partial class CleanTrafficOperations
{
    internal const string BundledReleaseCommit = "5c29ba65c22450bfce3e4be5f436c02cbac0886b";
    internal const string BundledAfterInitSha256 = "8b5f5e4f2bfc62b4edb77e42c5986fea74cfe90beae83d635f119f5b162cc2f9";
    internal const string BundledUpdateScriptSha256 = "9641fb08b15c728a4b1cf98b54c9dbc6b6cf55458e83fecf1739920393d7c27e";

    private const string AfterInitResourceName = "Aiursoft.DMS.Workflows.Assets.CleanTraffic.after.init";
    private const string UpdateScriptResourceName = "Aiursoft.DMS.Workflows.Assets.CleanTraffic.auto-blacklist-update";
    private const string AfterInitOrigPath = "/etc/ufw/after.init.orig";

    private static readonly string[] RequiredAptPackages = ["ufw", "ipset", "curl"];

    private static readonly IReadOnlyDictionary<string, string> NonInteractiveAptEnv = new Dictionary<string, string>
    {
        ["LC_ALL"] = "C",
        ["DEBIAN_FRONTEND"] = "noninteractive"
    };

    private static readonly IReadOnlyDictionary<string, string> CLocaleEnv = new Dictionary<string, string>
    {
        ["LC_ALL"] = "C"
    };

    internal static (byte[] AfterInit, byte[] UpdateScript) LoadVerifiedBundledScripts()
    {
        var afterInit = LoadEmbeddedAsset(AfterInitResourceName, BundledAfterInitSha256);
        var updateScript = LoadEmbeddedAsset(UpdateScriptResourceName, BundledUpdateScriptSha256);
        return (afterInit, updateScript);
    }

    internal static string ComputeSha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    internal static string? TryComputeFileSha256Hex(OperationHost host, string logicalPath)
    {
        var fullPath = host.FilePath(logicalPath);
        if (!File.Exists(fullPath))
            return null;
        return ComputeSha256Hex(File.ReadAllBytes(fullPath));
    }

    public static async Task<OperationResult> InstallAsync(
        MachineWorkflowContext context,
        CleanTrafficInstallInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        input.Validate();
        var host = OperationOutput.Host(agent);
        var (bundledAfterInit, bundledUpdateScript) = LoadVerifiedBundledScripts();

        var afterInitPath = host.FilePath(CleanTrafficValidation.AfterInitPath);
        var updateScriptPath = host.FilePath(CleanTrafficValidation.UpdateScriptPath);
        var afterInitOrigPath = host.FilePath(AfterInitOrigPath);

        EnsureRegularOrMissingPath(afterInitPath, CleanTrafficValidation.AfterInitPath);
        EnsureRegularOrMissingPath(updateScriptPath, CleanTrafficValidation.UpdateScriptPath);

        // 1. Install only missing dependencies so already-provisioned hosts skip apt-get completely.
        List<string> missingPackages = [];
        foreach (var package in RequiredAptPackages)
        {
            var dpkg = await host.RunAsync(
                new NativeCommand("dpkg-query", ["-W", "-f=${Status}", package], Environment: CLocaleEnv),
                token);
            if (dpkg.ExitCode != 0 || !dpkg.Output.Contains("install ok installed", StringComparison.OrdinalIgnoreCase))
                missingPackages.Add(package);
        }

        if (missingPackages.Count > 0)
        {
            var aptUpdate = await host.RunAsync(
                new NativeCommand("apt-get", ["update", "--error-on=any"], TimeoutSeconds: 600, Environment: NonInteractiveAptEnv),
                token);
            if (aptUpdate.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Failed to refresh APT indexes before installing Clean Traffic dependencies ({string.Join(", ", missingPackages)}): {SummarizeError(aptUpdate)}");
            }

            var aptInstall = await host.RunAsync(
                new NativeCommand(
                    "apt-get",
                    ["install", "-y", "--no-install-recommends", .. missingPackages],
                    TimeoutSeconds: 600,
                    Environment: NonInteractiveAptEnv),
                token);
            if (aptInstall.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Failed to install Clean Traffic dependencies ({string.Join(", ", missingPackages)}): {SummarizeError(aptInstall)}");
            }
        }

        // 2. Self-lockout guardrail: never blindly run 'ufw enable'.
        var ufwStatus = await host.RunAsync(new NativeCommand("ufw", ["status"], Environment: CLocaleEnv), token);
        if (ufwStatus.ExitCode != 0)
            throw new InvalidOperationException($"Failed to check UFW status: {SummarizeError(ufwStatus)}");
        if (!ufwStatus.Output.Contains("Status: active", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "UFW is not active on this machine. Clean Traffic relies on active UFW to execute /etc/ufw/after.init on reload and boot. Configure SSH allow rules and enable UFW first; DMS will not automatically run 'ufw enable'.");
        }

        // 3. Snapshot previous files & active manual ledger entries before mutation.
        var previousAfterInit = File.Exists(afterInitPath) ? await File.ReadAllBytesAsync(afterInitPath, token) : null;
        var previousUpdateScript = File.Exists(updateScriptPath) ? await File.ReadAllBytesAsync(updateScriptPath, token) : null;
        var previousAfterInitMode = previousAfterInit != null && OperatingSystem.IsLinux()
            ? File.GetUnixFileMode(afterInitPath)
            : (UnixFileMode?)null;
        var previousUpdateScriptMode = previousUpdateScript != null && OperatingSystem.IsLinux()
            ? File.GetUnixFileMode(updateScriptPath)
            : (UnixFileMode?)null;

        var afterInitBeforeSha256 = previousAfterInit != null ? ComputeSha256Hex(previousAfterInit) : null;
        var updateScriptBeforeSha256 = previousUpdateScript != null ? ComputeSha256Hex(previousUpdateScript) : null;
        var hadCleanTrafficAfterInit = previousAfterInit != null && IsCleanTrafficScript(previousAfterInit);
        var wasInstalled = hadCleanTrafficAfterInit && previousUpdateScript != null;
        var action = !wasInstalled
            ? "installed"
            : string.Equals(afterInitBeforeSha256, BundledAfterInitSha256, StringComparison.Ordinal) &&
              string.Equals(updateScriptBeforeSha256, BundledUpdateScriptSha256, StringComparison.Ordinal)
                ? "reinstalled"
                : "upgraded";

        var ledger = new CleanTrafficLedger(host);
        var activeManualBefore = ledger.ReadReadOnly().Entries
            .Where(e => e.State == CleanTrafficLedgerStates.ActiveManual)
            .ToArray();

        // 4. Deploy verified scripts atomically with rollback on failure.
        var afterInitWritten = false;
        var updateScriptWritten = false;
        var origBackupCreated = false;
        var ufwReloaded = false;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(afterInitPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(updateScriptPath)!);

            if (previousAfterInit != null && !hadCleanTrafficAfterInit && !File.Exists(afterInitOrigPath))
            {
                EnsureRegularOrMissingPath(afterInitOrigPath, AfterInitOrigPath);
                WriteScriptAtomically(afterInitOrigPath, previousAfterInit, previousAfterInitMode);
                origBackupCreated = true;
            }

            WriteScriptAtomically(
                afterInitPath,
                bundledAfterInit,
                OperatingSystem.IsLinux()
                    ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                      UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                    : null);
            afterInitWritten = true;

            WriteScriptAtomically(
                updateScriptPath,
                bundledUpdateScript,
                OperatingSystem.IsLinux()
                    ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                      UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                      UnixFileMode.OtherRead | UnixFileMode.OtherExecute
                    : null);
            updateScriptWritten = true;

            var reload = await host.RunAsync(
                new NativeCommand("ufw", ["reload"], TimeoutSeconds: 120, Environment: CLocaleEnv),
                token);
            if (reload.ExitCode != 0)
                throw new InvalidOperationException($"'ufw reload' failed after installing Clean Traffic hooks: {SummarizeError(reload)}");
            ufwReloaded = true;

            var cronCheck = await host.RunAsync(
                new NativeCommand("run-parts", ["--test", "/etc/cron.daily"], Environment: CLocaleEnv),
                token);
            var cronScheduled = cronCheck.ExitCode == 0 &&
                                cronCheck.Output.Contains("auto-blacklist-update", StringComparison.Ordinal);
            if (!cronScheduled)
            {
                await context.WarningAsync(
                    "Clean Traffic daily script was written to /etc/cron.daily/auto-blacklist-update, but 'run-parts --test /etc/cron.daily' did not list it.");
            }

            string? refreshOutput = null;
            if (!input.SkipInitialRefresh)
            {
                var refresh = await host.RunAsync(
                    new NativeCommand(CleanTrafficValidation.UpdateScriptPath, [], TimeoutSeconds: 600),
                    token);
                if (refresh.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"Initial Clean Traffic refresh '{CleanTrafficValidation.UpdateScriptPath}' failed with exit code {refresh.ExitCode}: {SummarizeError(refresh)}");
                }

                refreshOutput = refresh.Output;
            }

            // 5. Mandatory read-back verification.
            var snapshot = await CollectStatusSnapshotAsync(host, token);
            if (snapshot == null || !snapshot.Active)
            {
                throw new InvalidOperationException(
                    "Read-back verification failed: Clean Traffic ipsets or iptables/ip6tables hooks are not active after installation.");
            }

            var v4Count = snapshot.Sets.FirstOrDefault(s => s.Family == "v4")?.EntryCount ?? 0;
            var v6Count = snapshot.Sets.FirstOrDefault(s => s.Family == "v6")?.EntryCount ?? 0;
            if (!input.SkipInitialRefresh && v4Count + v6Count <= 0)
            {
                throw new InvalidOperationException(
                    "Read-back verification failed: Clean Traffic blocklist sets are empty after initial refresh.");
            }

            // 6. Reconcile any pre-existing manual ledger entries cleared by reload/refresh.
            var now = DateTimeOffset.UtcNow;
            List<CleanTrafficLedgerEntry> dropped = [];
            List<CleanTrafficLedgerEntry> promoted = [];
            if (activeManualBefore.Length > 0)
            {
                var survivingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in activeManualBefore)
                {
                    if (!CleanTrafficValidation.TryParseCidrToken(entry.Entry, out var parsed) || parsed == null)
                        continue;
                    var test = await host.RunAsync(new NativeCommand("ipset", ["test", parsed.SetName, parsed.RepresentativeIp]), token);
                    if (test.ExitCode == 0)
                        survivingKeys.Add($"{entry.Family}:{entry.Entry}");
                }

                await ledger.UpdateAsync(doc =>
                {
                    (dropped, promoted) = CleanTrafficLedger.RecordRefresh(doc, survivingKeys, context, now);
                }, token);

                if (dropped.Count > 0)
                {
                    var droppedList = string.Join(", ", dropped.Select(d => d.Entry));
                    await context.WarningAsync(
                        $"Clean Traffic {action} cleared {dropped.Count} manual ledger entry(ies) not present in upstream feeds: {droppedList}. Re-ban or merge into ShameList if permanent blocking is required.");
                }
            }
            else if (!input.SkipInitialRefresh && Directory.Exists(host.FilePath(CleanTrafficLedger.DirectoryPath)))
            {
                await ledger.UpdateAsync(doc => { doc.LastRefreshAtUtc = now; }, token);
            }

            if (input.SkipInitialRefresh && v4Count == 0 && v6Count == 0)
            {
                await context.WarningAsync(
                    "Clean Traffic ipsets are empty because ufw reload recreated in-memory sets and --skip-initial-refresh was specified. Run 'dms machine clean-traffic refresh' to populate upstream blocklists.");
            }

            return await OperationOutput.ReportAsync(
                context,
                $"Clean Traffic {action} (bundled commit {BundledReleaseCommit[..7]}) and verified active (v4: {v4Count.ToString(CultureInfo.InvariantCulture)}, v6: {v6Count.ToString(CultureInfo.InvariantCulture)}).",
                new
                {
                    Action = action,
                    BundledCommit = BundledReleaseCommit,
                    AfterInitSha256 = BundledAfterInitSha256,
                    UpdateScriptSha256 = BundledUpdateScriptSha256,
                    PreviousAfterInitSha256 = afterInitBeforeSha256,
                    PreviousUpdateScriptSha256 = updateScriptBeforeSha256,
                    OriginalAfterInitBackedUp = origBackupCreated,
                    InstalledPackages = missingPackages.ToArray(),
                    CronScheduled = cronScheduled,
                    input.SkipInitialRefresh,
                    Ipv4Count = v4Count,
                    Ipv6Count = v6Count,
                    snapshot.Attachments,
                    DroppedManualEntries = dropped.Select(d => new { d.Entry, d.Family, d.Reason, d.Incident }).ToArray(),
                    PromotedManualEntries = promoted.Select(p => new { p.Entry, p.Family, p.Reason, p.Incident }).ToArray(),
                    RefreshOutput = refreshOutput,
                    Verified = true,
                    Audit = new
                    {
                        LockboxId = context.Lockbox?.LockboxId.ToString(),
                        context.Lockbox?.RequesterId,
                        context.Lockbox?.RequesterName,
                        context.Lockbox?.Reason,
                        RecordedAtUtc = now
                    }
                });
        }
        catch
        {
            using var rollbackCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                if (afterInitWritten)
                    RestoreOrDeleteFile(afterInitPath, previousAfterInit, previousAfterInitMode);
                if (updateScriptWritten)
                    RestoreOrDeleteFile(updateScriptPath, previousUpdateScript, previousUpdateScriptMode);
                if (origBackupCreated && File.Exists(afterInitOrigPath))
                    File.Delete(afterInitOrigPath);
                if (ufwReloaded)
                    await host.RunAsync(new NativeCommand("ufw", ["reload"], TimeoutSeconds: 30, Environment: CLocaleEnv), rollbackCts.Token);
            }
            catch
            {
                await context.WarningAsync("Clean Traffic install rollback could not be fully confirmed; inspect /etc/ufw/after.init and /etc/cron.daily/auto-blacklist-update.");
            }

            throw;
        }
    }

    public static async Task<OperationResult> UninstallAsync(
        MachineWorkflowContext context,
        CleanTrafficUninstallInput input,
        AgentEnvironment agent,
        CancellationToken token)
    {
        input.Validate();
        var host = OperationOutput.Host(agent);

        var afterInitPath = host.FilePath(CleanTrafficValidation.AfterInitPath);
        var updateScriptPath = host.FilePath(CleanTrafficValidation.UpdateScriptPath);

        EnsureRegularOrMissingPath(afterInitPath, CleanTrafficValidation.AfterInitPath);
        EnsureRegularOrMissingPath(updateScriptPath, CleanTrafficValidation.UpdateScriptPath);

        var afterInitExists = File.Exists(afterInitPath);
        var updateScriptExists = File.Exists(updateScriptPath);

        if (afterInitExists)
        {
            var bytes = await File.ReadAllBytesAsync(afterInitPath, token);
            if (!IsCleanTrafficScript(bytes))
            {
                throw new InvalidOperationException(
                    $"Refusing to remove '{CleanTrafficValidation.AfterInitPath}' because it does not appear to be a Clean Traffic script (missing 'ufw-blocklist' marker).");
            }
        }

        if (updateScriptExists)
        {
            var bytes = await File.ReadAllBytesAsync(updateScriptPath, token);
            if (!IsCleanTrafficScript(bytes))
            {
                throw new InvalidOperationException(
                    $"Refusing to remove '{CleanTrafficValidation.UpdateScriptPath}' because it does not appear to be a Clean Traffic script (missing 'ufw-blocklist' marker).");
            }
        }

        if (!afterInitExists && !updateScriptExists)
        {
            var v4StillExists = (await host.RunAsync(new NativeCommand("ipset", ["list", CleanTrafficValidation.Ipv4SetName, "-terse"]), token)).ExitCode == 0;
            var v6StillExists = (await host.RunAsync(new NativeCommand("ipset", ["list", CleanTrafficValidation.Ipv6SetName, "-terse"]), token)).ExitCode == 0;
            if (!v4StillExists && !v6StillExists)
            {
                return await OperationOutput.ReportAsync(
                    context,
                    "Clean Traffic is already uninstalled on this machine.",
                    new
                    {
                        Action = "already-uninstalled",
                        RemovedFiles = Array.Empty<string>(),
                        ClearedManualEntries = Array.Empty<object>(),
                        Verified = true,
                        Note = "APT packages (ufw, ipset, curl) were preserved."
                    });
            }

            throw new InvalidOperationException(
                "Clean Traffic script files are missing, but Clean Traffic ipset(s) are still present in kernel memory. Reinstall first or clean up manually before uninstalling.");
        }

        string? stopOutput = null;
        if (afterInitExists)
        {
            var stop = await host.RunAsync(new NativeCommand(CleanTrafficValidation.AfterInitPath, ["stop"], TimeoutSeconds: 60), token);
            if (stop.ExitCode != 0)
                throw new InvalidOperationException($"Failed to stop Clean Traffic via '{CleanTrafficValidation.AfterInitPath} stop': {SummarizeError(stop)}");
            stopOutput = CombineOutput(stop);
        }

        List<string> removedFiles = [];
        if (afterInitExists)
        {
            File.Delete(afterInitPath);
            removedFiles.Add(CleanTrafficValidation.AfterInitPath);
        }

        if (updateScriptExists)
        {
            File.Delete(updateScriptPath);
            removedFiles.Add(CleanTrafficValidation.UpdateScriptPath);
        }

        var now = DateTimeOffset.UtcNow;
        List<CleanTrafficLedgerEntry> clearedManual = [];
        if (Directory.Exists(host.FilePath(CleanTrafficLedger.DirectoryPath)))
        {
            var ledger = new CleanTrafficLedger(host);
            await ledger.UpdateAsync(doc =>
            {
                clearedManual = CleanTrafficLedger.RecordUninstall(doc, context, now);
            }, token);
        }

        // Mandatory read-back verification: files removed, ipsets destroyed, firewall hooks detached.
        if (File.Exists(afterInitPath) || File.Exists(updateScriptPath))
            throw new InvalidOperationException("Read-back verification failed: Clean Traffic script files still exist after uninstall.");

        foreach (var setName in new[] { CleanTrafficValidation.Ipv4SetName, CleanTrafficValidation.Ipv6SetName })
        {
            var check = await host.RunAsync(new NativeCommand("ipset", ["list", setName, "-terse"]), token);
            if (check.ExitCode == 0)
                throw new InvalidOperationException($"Read-back verification failed: ipset '{setName}' still exists after uninstall.");
        }

        foreach (var (tool, set) in new[]
                 {
                     ("iptables", CleanTrafficValidation.Ipv4SetName),
                     ("ip6tables", CleanTrafficValidation.Ipv6SetName)
                 })
        {
            foreach (var (parent, target) in new[]
                     {
                         ("INPUT", "ufw-blocklist-input"),
                         ("FORWARD", "ufw-blocklist-forward")
                     })
            {
                var rules = await host.RunAsync(new NativeCommand(tool, ["--list-rules", parent]), token);
                var stillAttached = rules.ExitCode == 0 && rules.Output.Split('\n').Any(line =>
                    line.Contains("-j " + target, StringComparison.Ordinal) &&
                    line.Contains("--match-set " + set + " src", StringComparison.Ordinal));
                if (stillAttached)
                {
                    throw new InvalidOperationException(
                        $"Read-back verification failed: {tool} {parent} -> {target} hook is still attached after uninstall.");
                }
            }
        }

        return await OperationOutput.ReportAsync(
            context,
            "Clean Traffic uninstalled, ipsets destroyed, firewall hooks detached, and verified clean.",
            new
            {
                Action = "uninstalled",
                RemovedFiles = removedFiles.ToArray(),
                ClearedManualEntries = clearedManual.Select(e => new { e.Entry, e.Family, e.Reason, e.Incident }).ToArray(),
                StopOutput = stopOutput,
                Verified = true,
                Note = "APT packages (ufw, ipset, curl) were preserved.",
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

    private static byte[] LoadEmbeddedAsset(string resourceName, string expectedSha256)
    {
        using var stream = typeof(CleanTrafficOperations).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded Clean Traffic asset '{resourceName}' was not found in the Agent assembly.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        var actualSha256 = ComputeSha256Hex(bytes);
        if (!string.Equals(actualSha256, expectedSha256, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Embedded Clean Traffic asset '{resourceName}' failed SHA-256 verification (expected {expectedSha256}, got {actualSha256}).");
        }

        return bytes;
    }

    private static void EnsureRegularOrMissingPath(string fullPath, string logicalPath)
    {
        if (Directory.Exists(fullPath))
            throw new InvalidOperationException($"Path '{logicalPath}' is a directory; expected a regular file.");
        var info = new FileInfo(fullPath);
        if (info.LinkTarget != null)
            throw new InvalidOperationException($"Refusing to modify symbolic link '{logicalPath}'.");
    }

    private static bool IsCleanTrafficScript(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        return text.Contains("ufw-blocklist", StringComparison.Ordinal);
    }

    private static void WriteScriptAtomically(string targetPath, byte[] bytes, UnixFileMode? mode)
    {
        var directory = Path.GetDirectoryName(targetPath)!;
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(tempPath, bytes);
            if (OperatingSystem.IsLinux() && mode.HasValue)
                File.SetUnixFileMode(tempPath, mode.Value);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    private static void RestoreOrDeleteFile(string targetPath, byte[]? previousBytes, UnixFileMode? previousMode)
    {
        if (previousBytes == null)
        {
            if (File.Exists(targetPath))
                File.Delete(targetPath);
        }
        else
        {
            WriteScriptAtomically(targetPath, previousBytes, previousMode);
        }
    }
}
