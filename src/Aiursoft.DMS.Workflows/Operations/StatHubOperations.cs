using System.Text;
using System.Text.RegularExpressions;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Workflows.Operations;

public sealed record StatHubPaths(
    string ToolPath = "/opt/stathub-client",
    string SystemdDirectory = "/etc/systemd/system",
    string ConfigDirectory = "/root/.local/share/StatHubClient",
    string MotdPath = "/etc/motd")
{
    public static readonly StatHubPaths Default = new();
    public string BinaryPath => Path.Combine(ToolPath, "stathub-client");
    public string ServiceUnitPath => Path.Combine(SystemdDirectory, "stathub.service");
    public string UpdateServiceUnitPath => Path.Combine(SystemdDirectory, "stathub-update.service");
    public string UpdateTimerUnitPath => Path.Combine(SystemdDirectory, "stathub-update.timer");
    public string ConfigFilePath => Path.Combine(ConfigDirectory, "config.conf");
}

public static partial class StatHubOperations
{
    public static Task<OperationResult> StatusAsync(MachineWorkflowContext context,
        EmptyInput _,
        AgentEnvironment agent,
        CancellationToken token) => StatusCoreAsync(context, agent, StatHubPaths.Default, token);

    public static Task<OperationResult> InstallAsync(MachineWorkflowContext context,
        StatHubInstallInput input,
        AgentEnvironment agent,
        CancellationToken token) => InstallCoreAsync(context, input, agent, StatHubPaths.Default, token);

    public static Task<OperationResult> UninstallAsync(MachineWorkflowContext context,
        StatHubUninstallInput input,
        AgentEnvironment agent,
        CancellationToken token) => UninstallCoreAsync(context, input, agent, StatHubPaths.Default, token);

    internal static async Task<OperationResult> StatusCoreAsync(MachineWorkflowContext context,
        AgentEnvironment agent,
        StatHubPaths paths,
        CancellationToken token)
    {
        var snapshot = await CollectStatusAsync(agent, paths, token);
        var summary = snapshot.Installed
            ? $"StatHub Client {(snapshot.ClientVersion ?? "unknown")} is installed (service={snapshot.ServiceActiveState}, timer={snapshot.UpdateTimerActiveState})."
            : "StatHub Client is not installed on this machine.";
        return await OperationOutput.ReportAsync(context, summary, snapshot.ToFacts());
    }

    internal static async Task<OperationResult> InstallCoreAsync(MachineWorkflowContext context,
        StatHubInstallInput input,
        AgentEnvironment agent,
        StatHubPaths paths,
        CancellationToken token)
    {
        input.Validate();
        var server = input.NormalizedServer();

        await OperationOutput.CommandAsync(context,
            agent,
            "/usr/bin/env",
            ["DEBIAN_FRONTEND=noninteractive", "apt-get", "update", "-y"],
            token,
            change: true,
            seconds: 180);

        await OperationOutput.CommandAsync(context,
            agent,
            "/usr/bin/env",
            ["DEBIAN_FRONTEND=noninteractive", "apt-get", "install", "-y", "pcp", "dotnet10"],
            token,
            change: true,
            seconds: 300);

        var motdDir = Path.GetDirectoryName(paths.MotdPath);
        if (!string.IsNullOrEmpty(motdDir)) Directory.CreateDirectory(motdDir);
        if (!File.Exists(paths.MotdPath)) await File.WriteAllTextAsync(paths.MotdPath, string.Empty, token);

        if (input.ResetClientId && File.Exists(paths.ConfigFilePath))
            File.Delete(paths.ConfigFilePath);

        Directory.CreateDirectory(paths.ToolPath);
        var host = OperationOutput.Host(agent);
        var toolInstall = await host.RunAsync(
            new NativeCommand("/usr/bin/dotnet",
                ["tool", "install", "Aiursoft.StatHub.Client", "--tool-path", paths.ToolPath],
                180),
            token);
        if (toolInstall.ExitCode != 0)
        {
            await OperationOutput.CommandAsync(context,
                agent,
                "/usr/bin/dotnet",
                ["tool", "update", "Aiursoft.StatHub.Client", "--tool-path", paths.ToolPath],
                token,
                change: true,
                seconds: 180);
        }

        Directory.CreateDirectory(paths.SystemdDirectory);
        var utf8NoBom = new UTF8Encoding(false);
        await File.WriteAllTextAsync(paths.ServiceUnitPath, RenderServiceUnit(paths.ToolPath, server), utf8NoBom, token);
        await File.WriteAllTextAsync(paths.UpdateServiceUnitPath, RenderUpdateServiceUnit(paths.ToolPath), utf8NoBom, token);
        await File.WriteAllTextAsync(paths.UpdateTimerUnitPath, RenderUpdateTimerUnit(), utf8NoBom, token);

        await OperationOutput.CommandAsync(context, agent, "systemctl", ["daemon-reload"], token, change: true, seconds: 60);
        await OperationOutput.CommandAsync(context, agent, "systemctl", ["enable", "stathub.service"], token, change: true, seconds: 60);
        await OperationOutput.CommandAsync(context, agent, "systemctl", ["restart", "stathub.service"], token, change: true, seconds: 60);
        await OperationOutput.CommandAsync(context, agent, "systemctl", ["enable", "--now", "stathub-update.timer"], token, change: true, seconds: 60);

        var after = await CollectStatusAsync(agent, paths, token);
        var active = string.Equals(after.ServiceActiveState, "active", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(after.UpdateTimerActiveState, "active", StringComparison.OrdinalIgnoreCase);

        return await OperationOutput.ReportAsync(context,
            active
                ? $"StatHub Client installed and active (server={server})."
                : $"StatHub Client installed, but service or update timer is not active (service={after.ServiceActiveState}, timer={after.UpdateTimerActiveState}).",
            new
            {
                Server = server,
                input.ResetClientId,
                Status = after.ToFacts()
            },
            active);
    }

    internal static async Task<OperationResult> UninstallCoreAsync(MachineWorkflowContext context,
        StatHubUninstallInput input,
        AgentEnvironment agent,
        StatHubPaths paths,
        CancellationToken token)
    {
        input.Validate();
        var host = OperationOutput.Host(agent);

        foreach (var unit in new[] { "stathub.service", "stathub-update.timer", "stathub-update.service" })
        {
            await host.RunAsync(new NativeCommand("systemctl", ["stop", "--", unit]), token);
            await host.RunAsync(new NativeCommand("systemctl", ["disable", "--", unit]), token);
        }

        foreach (var unitFile in new[] { paths.ServiceUnitPath, paths.UpdateServiceUnitPath, paths.UpdateTimerUnitPath })
        {
            if (File.Exists(unitFile)) File.Delete(unitFile);
        }

        await OperationOutput.CommandAsync(context, agent, "systemctl", ["daemon-reload"], token, change: true, seconds: 60);

        if (Directory.Exists(paths.ToolPath)) Directory.Delete(paths.ToolPath, recursive: true);
        if (Directory.Exists(paths.ConfigDirectory)) Directory.Delete(paths.ConfigDirectory, recursive: true);

        var after = await CollectStatusAsync(agent, paths, token);
        var clean = !after.Installed && !File.Exists(paths.ServiceUnitPath) && !File.Exists(paths.UpdateTimerUnitPath);
        return await OperationOutput.ReportAsync(context,
            clean
                ? "StatHub Client uninstalled and systemd units removed (pcp and dotnet10 preserved)."
                : "StatHub Client uninstall completed with remaining artifacts.",
            new { Removed = clean, Status = after.ToFacts() },
            clean);
    }

    private sealed record StatHubStatusSnapshot(
        bool Installed,
        string? ClientVersion,
        string? ServerUrl,
        string? ClientId,
        string ServiceLoadState,
        string ServiceActiveState,
        string ServiceSubState,
        string ServiceUnitFileState,
        string UpdateTimerActiveState,
        string UpdateTimerUnitFileState)
    {
        public object ToFacts() => new
        {
            Installed,
            ClientVersion,
            ServerUrl,
            ClientId,
            ServiceLoadState,
            ServiceActiveState,
            ServiceSubState,
            ServiceUnitFileState,
            UpdateTimerActiveState,
            UpdateTimerUnitFileState
        };
    }

    private static async Task<StatHubStatusSnapshot> CollectStatusAsync(
        AgentEnvironment agent,
        StatHubPaths paths,
        CancellationToken token)
    {
        var installed = File.Exists(paths.BinaryPath);
        string? version = null;
        var host = OperationOutput.Host(agent);

        if (installed)
        {
            var listRes = await host.RunAsync(
                new NativeCommand("/usr/bin/dotnet", ["tool", "list", "--tool-path", paths.ToolPath], 30),
                token);
            if (listRes.ExitCode == 0)
            {
                foreach (var line in listRes.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = line.Trim();
                    if (!trimmed.StartsWith("aiursoft.stathub.client", StringComparison.OrdinalIgnoreCase)) continue;
                    var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2)
                    {
                        version = parts[1];
                        break;
                    }
                }
            }
        }

        string? serverUrl = null;
        if (File.Exists(paths.ServiceUnitPath))
        {
            var unitText = await File.ReadAllTextAsync(paths.ServiceUnitPath, token);
            var match = ServerArgRegex().Match(unitText);
            if (match.Success) serverUrl = match.Groups[1].Value;
        }

        string? clientId = null;
        if (File.Exists(paths.ConfigFilePath))
        {
            var confText = await File.ReadAllTextAsync(paths.ConfigFilePath, token);
            var match = ClientIdRegex().Match(confText);
            if (match.Success) clientId = match.Groups[1].Value.Trim();
        }

        var svcProps = await ReadSystemdPropertiesAsync(host, "stathub.service", token);
        var timerProps = await ReadSystemdPropertiesAsync(host, "stathub-update.timer", token);

        return new StatHubStatusSnapshot(
            Installed: installed,
            ClientVersion: version,
            ServerUrl: serverUrl,
            ClientId: clientId,
            ServiceLoadState: svcProps.GetValueOrDefault("LoadState", "unknown"),
            ServiceActiveState: svcProps.GetValueOrDefault("ActiveState", "unknown"),
            ServiceSubState: svcProps.GetValueOrDefault("SubState", "unknown"),
            ServiceUnitFileState: svcProps.GetValueOrDefault("UnitFileState", ""),
            UpdateTimerActiveState: timerProps.GetValueOrDefault("ActiveState", "unknown"),
            UpdateTimerUnitFileState: timerProps.GetValueOrDefault("UnitFileState", ""));
    }

    private static async Task<Dictionary<string, string>> ReadSystemdPropertiesAsync(
        OperationHost host,
        string unit,
        CancellationToken token)
    {
        var props = new Dictionary<string, string>(StringComparer.Ordinal);
        var res = await host.RunAsync(
            new NativeCommand("systemctl",
                ["show", "--property=LoadState,ActiveState,SubState,UnitFileState", "--", unit],
                30),
            token);
        if (res.ExitCode != 0) return props;
        foreach (var line in res.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = line.IndexOf('=');
            if (eq > 0) props[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }

        return props;
    }

    private static string RenderServiceUnit(string toolPath, string server) =>
        $"""
        [Unit]
        Description=Stathub Client
        After=network.target
        Wants=network.target

        [Service]
        Type=simple
        User=root
        ExecStart={toolPath}/stathub-client -s "{server}"
        WorkingDirectory={toolPath}
        Restart=always
        RestartSec=10
        KillSignal=SIGINT

        [Install]
        WantedBy=multi-user.target
        """;

    private static string RenderUpdateServiceUnit(string toolPath) =>
        $"""
        [Unit]
        Description=Stathub Client Update

        [Service]
        Type=oneshot
        User=root
        ExecStart=/usr/bin/dotnet tool update Aiursoft.StatHub.Client --tool-path {toolPath}
        ExecStartPost=/usr/bin/systemctl restart stathub.service

        [Install]
        WantedBy=multi-user.target
        """;

    private static string RenderUpdateTimerUnit() =>
        """
        [Unit]
        Description=Run Stathub Client Update daily

        [Timer]
        OnCalendar=daily
        RandomizedDelaySec=4h
        Persistent=true

        [Install]
        WantedBy=timers.target
        """;

    [GeneratedRegex(@"-s\s+""?(https?://[^\s""]+)""?", RegexOptions.IgnoreCase)]
    private static partial Regex ServerArgRegex();

    [GeneratedRegex(@"(?:ClientId|client_id)\s*[:=]\s*""?([A-Za-z0-9_-]{8,128})""?", RegexOptions.IgnoreCase)]
    private static partial Regex ClientIdRegex();
}
