using System.CommandLine;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Client;

public static partial class DmsCommandApp
{
    private static Group StatHubCommands() =>
        new("stathub", "Inspect, install, or uninstall the Aiursoft StatHub monitoring client on a machine.",
        [
            NewStatHubStatusCommand(),
            NewStatHubInstallCommand(),
            NewStatHubUninstallCommand()
        ]);

    private static ActionCommand NewStatHubStatusCommand() =>
        StandardCommand("status",
            "Inspect StatHub Client installation, version, target server URL, ClientId, and systemd service/timer states.",
            OperationsWorkflows.StatHubStatus,
            _ => new EmptyInput());

    private static ActionCommand NewStatHubInstallCommand()
    {
        var server = new Option<string>("--server")
        {
            DefaultValueFactory = _ => "https://stathub.aiursoft.com",
            Description = "StatHub HTTPS base URL to report metrics to (default: https://stathub.aiursoft.com)."
        };
        var resetClientId = new Option<bool>("--reset-client-id")
        {
            DefaultValueFactory = _ => false,
            Description = "Delete existing /root/.local/share/StatHubClient/config.conf before starting so a new ClientId is generated."
        };
        return StandardCommand("install",
            "Install or upgrade Aiursoft.StatHub.Client, write official systemd service/update units, and verify active state.",
            OperationsWorkflows.StatHubInstall,
            p => new StatHubInstallInput(p.GetValue(server)!, p.GetValue(resetClientId)),
            server,
            resetClientId);
    }

    private static ActionCommand NewStatHubUninstallCommand()
    {
        var confirm = new Option<string>("--confirm")
        {
            Required = true,
            Description = $"Explicit confirmation token; must be '{StatHubUninstallInput.RequiredConfirmation}'."
        };
        return StandardCommand("uninstall",
            "Stop and remove StatHub Client systemd units and /opt/stathub-client on a single machine (preserving pcp and dotnet10).",
            OperationsWorkflows.StatHubUninstall,
            p => new StatHubUninstallInput(p.GetValue(confirm)!),
            confirm);
    }
}
