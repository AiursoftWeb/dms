using System.Text.Json;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows.Operations;

namespace Aiursoft.DMS.Workflows;

public sealed class DisableSshWorkflow(EmptyInput input, AgentEnvironment environment)
    : MachineWorkflow<EmptyInput, OperationResult>(OperationsWorkflows.SshDisable, input)
{
    private static readonly string[] SshUnits = ["ssh.socket", "ssh.service"];
    private static readonly string[] ListeningSockets = ["-Hltnp"];
    private static readonly string[] EstablishedSockets = ["-Htnp", "state", "established"];
    private static readonly HashSet<string> EphemeralUserSessionFuseTypes = new(StringComparer.Ordinal)
    {
        "fuse.gvfsd-fuse",
        "fuse.portal"
    };

    public override Task<OperationResult> ExecuteAsync(MachineWorkflowContext context, EmptyInput value, CancellationToken token) =>
        RevokeAsync(context, environment, null, token);

    internal static async Task<OperationResult> RevokeAsync(MachineWorkflowContext context, AgentEnvironment environment,
        Guid? expectedLeaseId, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        token = deadline.Token;
        var host = OperationOutput.Host(environment);
        await RequireRootAsync(host, token);

        var store = new SshLeaseStore(host);
        await using var guard = await store.LockAsync(token);
        var previous = store.ReadRevocation(context.Id);
        if (previous is { Complete: true })
            return await ReportAsync(context, previous, replayed: true);
        if (previous != null)
            throw new WorkflowNeedsVerificationException(context.Id);

        var state = store.ReadState();
        var lease = state?.Lease;
        lease?.Validate();
        if (expectedLeaseId != null && (lease?.Id != expectedLeaseId ||
            !await SshLeaseStore.ShouldRecoverAsync(host, state!, lease, token)))
        {
            await context.TraceAsync($"SSH recovery skipped. Lease {expectedLeaseId} is no longer due for recovery.");
            return new OperationResult("The expected SSH lease no longer requires recovery.");
        }
        return await RevokeLockedAsync(context, host, store, state, token);
    }

    internal static async Task<SshLeaseCheckResult> CheckLeaseAsync(MachineWorkflowContext context, AgentEnvironment environment,
        SshLeaseCheckInput input, CancellationToken token)
    {
        var host = OperationOutput.Host(environment);
        var store = new SshLeaseStore(host);
        if (!input.CloseSshWhenNoLease && store.ReadState()?.Lease == null)
        {
            var observation = input.ReportStatus ? await SshHostStatus.ObserveAsync(host, store, alreadyLocked: false, token) : null;
            return new SshLeaseCheckResult("No SSH lease needs recovery.", SshClosed: null) { Observation = observation };
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        token = deadline.Token;
        await RequireRootAsync(host, token);
        await using var guard = await store.LockAsync(token);

        var state = store.ReadState();
        if (state?.Lease is { } lease)
        {
            lease.Validate();
            if (!await SshLeaseStore.ShouldRecoverAsync(host, state, lease, token))
            {
                await context.TraceAsync($"Preserving SSH lease {lease.Id} until {lease.ExpiresAtUtc:u}.");
                return new SshLeaseCheckResult("The SSH lease remains active.", SshClosed: false)
                {
                    Observation = input.ReportStatus ? await SshHostStatus.ObserveAsync(host, store, alreadyLocked: true, token) : null
                };
            }
            await context.TraceAsync($"Reconciling SSH lease {lease.Id}. Healthy={state.Healthy}, expires_at={lease.ExpiresAtUtc:u}.");
        }
        else if (!input.CloseSshWhenNoLease)
        {
            return new SshLeaseCheckResult("No SSH lease needs recovery.", SshClosed: null)
            {
                Observation = input.ReportStatus ? await SshHostStatus.ObserveAsync(host, store, alreadyLocked: true, token) : null
            };
        }
        else if (state is { Healthy: true } && await UnitsMaskedAndStoppedAsync(host, token) &&
                 !await HasOpenSshConnectionsAsync(host, token))
        {
            return new SshLeaseCheckResult("SSH is already closed.", SshClosed: true)
            {
                Observation = input.ReportStatus ? SshHostStatus.Closed() : null
            };
        }

        var previous = store.ReadRevocation(context.Id);
        if (previous is { Complete: true })
            return new SshLeaseCheckResult("The recorded SSH closure no longer matches the current state.", SshClosed: null);
        if (previous != null)
            throw new WorkflowNeedsVerificationException(context.Id);

        var result = await RevokeLockedAsync(context, host, store, state, token);
        return new SshLeaseCheckResult(result.Summary, SshClosed: true)
        {
            Observation = input.ReportStatus ? SshHostStatus.Closed() : null
        };
    }

    private static async Task<OperationResult> RevokeLockedAsync(MachineWorkflowContext context, OperationHost host, SshLeaseStore store,
        SshLeaseState? state, CancellationToken token)
    {
        var lease = state?.Lease;
        var revocation = new SshRevocation(lease?.Id, Complete: false);
        store.SaveRevocation(context.Id, revocation);
        store.SaveState(new SshLeaseState(lease, Healthy: false));

        var step = "stop SSH service and socket";
        try
        {
            await context.TraceAsync($"Disabling SSH. LeaseId={lease?.Id}, workflow_id={context.Id}, previous_baseline_healthy={state?.Healthy}.");
            if (lease?.BootId != null)
            {
                step = "stop the temporary SSH service";
                await StopLeaseUnitAsync(host, lease, token);
            }
            step = "stop SSH service and socket";
            await RunAsync(host, "systemctl", ["mask", "--now", ..SshUnits], token);
            await VerifyUnitsAsync(host, token);

            if (lease != null)
            {
                step = "verify the lease owns its temporary account";
                var accountExists = await VerifyAccountAsync(host, lease, token);
                step = "terminate lease sessions and processes";
                await TerminateSessionsAsync(host, lease, accountExists, token);
                step = "remove lease firewall rules";
                if (lease.Ipv4Rule) await RemoveFirewallRuleAsync(host, "iptables", lease, token);
                if (lease.Ipv6Rule) await RemoveFirewallRuleAsync(host, "ip6tables", lease, token);
                step = "remove lease sudo authorization, account and home";
                await RemoveAccountAsync(context, host, lease, accountExists, token);
                if (lease.BootId != null)
                {
                    step = "remove the temporary SSH configuration and public key";
                    File.Delete(host.FilePath(lease.ConfigPath));
                    File.Delete(host.FilePath(lease.AuthorizedKeyPath));
                }
            }

            step = "verify SSH listeners and established connections";
            await VerifyUnitsAsync(host, token);
            await VerifyClosureAsync(context, host, token);
            token.ThrowIfCancellationRequested();
            step = "persist the verified state";
            store.SaveState(new SshLeaseState(null, Healthy: true));
            revocation = revocation with { Complete = true };
            store.SaveRevocation(context.Id, revocation);
        }
        catch (Exception exception) when (exception is not WorkflowNeedsVerificationException)
        {
            var summary = $"Could not {step}. The SSH baseline requires verification. {exception.Message}";
            await context.TraceAsync(summary, "error");
            throw new WorkflowNeedsVerificationException(context.Id)
            {
                Result = JsonSerializer.Serialize(new OperationResult(summary, Complete: false))
            };
        }

        return await ReportAsync(context, revocation, replayed: false);
    }

    private static Task<OperationResult> ReportAsync(MachineWorkflowContext context, SshRevocation revocation, bool replayed) =>
        OperationOutput.ReportAsync(context, replayed
            ? "Returning the recorded SSH disable result."
            : "SSH service and socket are disabled, and lease resources have been removed.",
            new { revocation.LeaseId, Replayed = replayed, SshObservation = replayed ? null : SshHostStatus.Closed() });

    internal static async Task RequireRootAsync(OperationHost host, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux() || (await RunAsync(host, "id", ["-u"], token)).Output.Trim() != "0")
            throw new NotSupportedException("SSH lease management requires a Linux Agent running as root.");
    }

    internal static async Task StopLeaseUnitAsync(OperationHost host, SshLease lease, CancellationToken token)
    {
        var state = await RunAsync(host, "systemctl", ["show", "--property=LoadState,ActiveState", lease.Unit], token, allowNoMatches: true);
        var properties = state.Output.Split('\n', StringSplitOptions.TrimEntries);
        if (properties.Contains("LoadState=not-found") && properties.Contains("ActiveState=inactive")) return;
        await RunAsync(host, "systemctl", ["stop", lease.Unit], token);
    }

    internal static async Task VerifyUnitsAsync(OperationHost host, CancellationToken token)
    {
        if (!await UnitsMaskedAndStoppedAsync(host, token))
            throw new IOException("The SSH service and socket are not both masked and stopped.");
    }

    internal static async Task<bool> UnitsMaskedAndStoppedAsync(OperationHost host, CancellationToken token)
    {
        foreach (var unit in SshUnits)
        {
            var state = await RunAsync(host, "systemctl",
                ["show", "--property=LoadState,ActiveState", unit], token);
            var properties = state.Output.Split('\n', StringSplitOptions.TrimEntries);
            if (!properties.Contains("LoadState=masked") ||
                (!properties.Contains("ActiveState=inactive") && !properties.Contains("ActiveState=failed")))
                return false;
        }
        return true;
    }

    internal static async Task VerifyConnectionsAsync(OperationHost host, CancellationToken token)
    {
        if (await HasOpenSshConnectionsAsync(host, token))
            throw new IOException("An OpenSSH listener or established connection remains.");
    }

    internal static async Task<bool> HasOpenSshConnectionsAsync(OperationHost host, CancellationToken token) =>
        (await ReadSshSocketsAsync(host, ListeningSockets, token)).Length > 0 ||
        (await ReadSshSocketsAsync(host, EstablishedSockets, token)).Length > 0;

    private static async Task VerifyClosureAsync(MachineWorkflowContext context, OperationHost host, CancellationToken token)
    {
        var listeners = await ReadSshSocketsAsync(host, ListeningSockets, token);
        var connections = await ReadSshSocketsAsync(host, EstablishedSockets, token);
        if (listeners.Length == 0 && connections.Length == 0) return;

        var listenerStatus = listeners.Length == 0 ? "No OpenSSH listener was found." : "OpenSSH is still listening.";
        var connectionStatus = connections.Length == 0 ? "No established OpenSSH connection was found."
            : "Previously established OpenSSH connections remain.";
        var summary = $"SSH service and socket are masked and stopped. {listenerStatus} {connectionStatus}";
        var check = new SshClosureCheck(DateTimeOffset.UtcNow, listeners.Length, connections.Length,
            SocketSamples(listeners), SocketSamples(connections));

        await context.TraceAsync(summary, "error");
        foreach (var line in check.ListenerSamples)
            await context.TraceAsync($"Remaining OpenSSH listener: {line}", "error");
        foreach (var line in check.EstablishedConnectionSamples)
            await context.TraceAsync($"Remaining established OpenSSH connection: {line}", "error");

        throw new WorkflowNeedsVerificationException(context.Id)
        {
            Result = JsonSerializer.Serialize(new OperationResult(summary, Complete: false, Facts: JsonSerializer.SerializeToElement(check)))
        };
    }

    private static string[] SocketSamples(string[] sockets) =>
        sockets.Take(5).Select(line => line.Length > 300 ? line[..300] + "…" : line).ToArray();

    private static async Task<string[]> ReadSshSocketsAsync(OperationHost host, string[] arguments, CancellationToken token)
    {
        var sockets = await RunAsync(host, "ss", arguments, token);
        return sockets.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.Contains("(\"sshd\",", StringComparison.Ordinal) ||
                line.Contains("(\"sshd-session\",", StringComparison.Ordinal) ||
                line.Contains("(\"sshd-auth\",", StringComparison.Ordinal))
            .ToArray();
    }

    private static async Task<bool> VerifyAccountAsync(OperationHost host, SshLease lease, CancellationToken token)
    {
        var passwd = await host.ReadAsync("/etc/passwd", token);
        var matching = passwd.Split('\n').Select(line => line.Split(':'))
            .Where(fields => fields.Length == 7 && (fields[0] == lease.User || fields[2] == lease.UserId))
            .ToArray();
        if (matching.Length == 0) return false;
        if (matching.Length != 1 || matching[0][0] != lease.User || matching[0][2] != lease.UserId || matching[0][5] != lease.Home)
            throw new IOException("The temporary account name, UID or home no longer matches the recorded lease.");
        return true;
    }

    private static async Task TerminateSessionsAsync(OperationHost host, SshLease lease, bool accountExists, CancellationToken token)
    {
        var sessions = await RunAsync(host, "loginctl", ["list-sessions", "--no-legend", "--no-pager"], token);
        if (!accountExists)
        {
            if (HasSessions(sessions.Output, lease.UserId))
                throw new IOException("The recorded UID has sessions but its lease account no longer exists.");
            return;
        }
        if (HasSessions(sessions.Output, lease.UserId))
            await RunAsync(host, "loginctl", ["terminate-user", lease.UserId], token);
        await TryStopUserManagerAsync(host, lease.UserId, token);
        await RunAsync(host, "pkill", ["--signal", "KILL", "--uid", lease.UserId], token, allowNoMatches: true);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            sessions = await RunAsync(host, "loginctl", ["list-sessions", "--no-legend", "--no-pager"], token);
            if (!HasSessions(sessions.Output, lease.UserId)) return;
            await Task.Delay(100, token);
        }
        throw new IOException("The lease still has a login session.");
    }

    private static async Task TryStopUserManagerAsync(OperationHost host, string uid, CancellationToken token)
    {
        try
        {
            await host.RunAsync(new NativeCommand("systemctl",
                ["stop", $"user@{uid}.service", $"user-runtime-dir@{uid}.service"], TimeoutSeconds: 10), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Fall through to SIGKILL and explicit ephemeral FUSE cleanup if the user manager
            // refuses to stop cleanly within the grace period.
        }
    }

    private static bool HasSessions(string output, string uid) => output.Split('\n')
        .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        .Any(columns => columns.Length > 1 && columns[1] == uid);

    private static async Task RemoveFirewallRuleAsync(OperationHost host, string tool, SshLease lease, CancellationToken token)
    {
        string[] rule = ["INPUT", "-p", "tcp", "-m", "tcp", "--dport", lease.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-m", "comment", "--comment", lease.FirewallTag, "-j", "ACCEPT"];
        var expected = "-A " + string.Join(' ', rule);
        var listed = await RunAsync(host, tool, ["-w", "3", "-S", "INPUT"], token);
        var owned = listed.Output.Split('\n').Select(line => line.Replace("\"", "", StringComparison.Ordinal))
            .Where(line => line.Split(' ').Contains(lease.FirewallTag)).ToArray();
        if (owned.Any(line => line != expected))
            throw new IOException($"The {tool} rule carrying the lease tag does not match its recorded scope.");
        foreach (var _ in owned)
            await RunAsync(host, tool, ["-w", "3", "-D", ..rule], token);
        var verified = await RunAsync(host, tool, ["-w", "3", "-S", "INPUT"], token);
        if (verified.Output.Contains(lease.FirewallTag, StringComparison.Ordinal))
            throw new IOException($"The lease firewall rule is still present in {tool}.");
    }

    private readonly record struct HomeMount(string MountPoint, string? FileSystemType);

    private static async Task RemoveAccountAsync(MachineWorkflowContext context, OperationHost host, SshLease lease,
        bool accountExists, CancellationToken token)
    {
        var home = new DirectoryInfo(host.FilePath(lease.Home));
        if (home.LinkTarget != null || home.Parent?.LinkTarget != null)
            throw new IOException("The lease home is a symbolic link or contains a mount.");
        if (File.Exists(home.FullName))
            throw new IOException("The lease home is not a directory.");

        await UnmountEphemeralUserSessionMountsAsync(context, host, lease, token);

        var remainingMounts = ReadHomeMounts(await host.ReadAsync("/proc/self/mountinfo", token), lease.Home);
        if (remainingMounts.Length > 0)
            throw new IOException("The lease home is a symbolic link or contains a mount.");

        var sudo = new FileInfo(host.FilePath("/etc/sudoers.d/" + lease.FirewallTag));
        if (sudo.Exists || sudo.LinkTarget != null) sudo.Delete();
        if (accountExists)
            await RunAsync(host, "userdel", ["--", lease.User], token);
        if (home.Exists) home.Delete(recursive: true);
        if (await VerifyAccountAsync(host, lease, token) || Directory.Exists(home.FullName) ||
            File.Exists(sudo.FullName))
            throw new IOException("An account, home or sudo grant belonging to the lease remains.");
    }

    private static async Task UnmountEphemeralUserSessionMountsAsync(MachineWorkflowContext context,
        OperationHost host, SshLease lease, CancellationToken token)
    {
        var mounts = ReadHomeMounts(await host.ReadAsync("/proc/self/mountinfo", token), lease.Home);
        if (mounts.Length == 0) return;

        if (mounts.Any(mount => !IsSafeEphemeralUserSessionMount(host, lease.Home, mount)))
            throw new IOException("The lease home is a symbolic link or contains a mount.");

        foreach (var mount in mounts
                     .DistinctBy(m => m.MountPoint, StringComparer.Ordinal)
                     .OrderByDescending(m => m.MountPoint.Length))
        {
            await context.TraceAsync($"Unmounting ephemeral user-session FUSE mount {mount.MountPoint} ({mount.FileSystemType}).");
            var result = await host.RunAsync(new NativeCommand("umount", ["--", mount.MountPoint], TimeoutSeconds: 20), token);
            if (result.ExitCode != 0)
            {
                await context.TraceAsync($"Standard unmount of {mount.MountPoint} returned {result.ExitCode}; retrying lazy unmount.");
                await RunAsync(host, "umount", ["-l", "--", mount.MountPoint], token);
            }
        }
    }

    private static HomeMount[] ReadHomeMounts(string mountInfo, string leaseHome)
    {
        var prefix = leaseHome + "/";
        var matches = new List<HomeMount>();
        foreach (var line in mountInfo.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split(' ');
            if (fields.Length < 5) continue;
            var path = UnescapeMountPath(fields[4]);
            if (path != leaseHome && !path.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            var separator = fields.Length > 6 ? Array.IndexOf(fields, "-", 6) : -1;
            var fsType = separator >= 6 && separator + 1 < fields.Length ? fields[separator + 1] : null;
            matches.Add(new HomeMount(path, fsType));
        }
        return matches.ToArray();
    }

    private static string UnescapeMountPath(string path) => path
        .Replace("\\040", " ", StringComparison.Ordinal)
        .Replace("\\011", "\t", StringComparison.Ordinal)
        .Replace("\\012", "\n", StringComparison.Ordinal)
        .Replace("\\134", "\\", StringComparison.Ordinal);

    private static bool IsSafeEphemeralUserSessionMount(OperationHost host, string leaseHome, HomeMount mount)
    {
        var prefix = leaseHome + "/";
        if (!mount.MountPoint.StartsWith(prefix, StringComparison.Ordinal) || mount.MountPoint.EndsWith('/'))
            return false;
        if (mount.FileSystemType == null || !EphemeralUserSessionFuseTypes.Contains(mount.FileSystemType))
            return false;

        var relative = mount.MountPoint[prefix.Length..];
        if (string.IsNullOrEmpty(relative) || relative.Contains("//", StringComparison.Ordinal))
            return false;

        var segments = relative.Split('/');
        if (segments.Length == 0 || segments.Any(s => string.IsNullOrEmpty(s) || s is "." or ".."))
            return false;

        // Verify no intermediate directory between leaseHome and the mount point is a symlink.
        // We intentionally do not stat the mount point itself because a dead FUSE endpoint can fail with ENOTCONN.
        var current = leaseHome;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            current = current + "/" + segments[i];
            var directory = new DirectoryInfo(host.FilePath(current));
            if (directory.LinkTarget != null)
                return false;
        }
        return true;
    }

    internal static async Task<NativeResult> RunAsync(OperationHost host, string tool, string[] args,
        CancellationToken token, bool allowNoMatches = false)
    {
        var result = await host.RunAsync(new NativeCommand(tool, args, TimeoutSeconds: 20), token);
        if (result.ExitCode != 0 && !(allowNoMatches && result.ExitCode == 1))
            throw new IOException($"{tool} exited with code {result.ExitCode}. {result.Error[..Math.Min(1000, result.Error.Length)].Trim()}");
        return result;
    }
}
