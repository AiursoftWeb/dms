using System.CommandLine;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Client;

public static partial class DmsCommandApp
{
    private static Group CleanTrafficCommands() =>
        new("clean-traffic", "Install, inspect, and manage Clean Traffic IPv4/IPv6 ipset blocklists on a machine.",
        [
            NewCleanTrafficInstallCommand(),
            NewCleanTrafficUninstallCommand(),
            NewCleanTrafficStatusCommand(),
            NewCleanTrafficListCommand(),
            NewCleanTrafficTestCommand(),
            NewCleanTrafficBanCommand(),
            NewCleanTrafficUnbanCommand(),
            NewCleanTrafficRefreshCommand(),
            NewCleanTrafficFlushCommand()
        ]);

    private static ActionCommand NewCleanTrafficInstallCommand()
    {
        var skipInitialRefresh = new Option<bool>("--skip-initial-refresh")
        {
            DefaultValueFactory = _ => false,
            Description = "Install/upgrade Clean Traffic hooks and reload UFW without running the initial upstream blocklist download."
        };

        return StandardCommand("install",
            "Install or upgrade Clean Traffic hooks from verified bundled scripts, reload active UFW, run initial refresh, and verify active state.",
            OperationsWorkflows.CleanTrafficInstall,
            p => new CleanTrafficInstallInput(p.GetValue(skipInitialRefresh)),
            skipInitialRefresh);
    }

    private static ActionCommand NewCleanTrafficUninstallCommand()
    {
        var confirm = new Option<string>("--confirm")
        {
            Required = true,
            Description = "Explicit confirmation token; must be 'uninstall' to stop and remove Clean Traffic."
        };

        return StandardCommand("uninstall",
            "Stop and remove Clean Traffic hooks on a single machine (preserving APT packages) and verify ipsets/hooks are removed.",
            OperationsWorkflows.CleanTrafficUninstall,
            p => new CleanTrafficUninstallInput(p.GetValue(confirm)!),
            confirm);
    }

    private static ActionCommand NewCleanTrafficStatusCommand() =>
        StandardCommand("status",
            "Check Clean Traffic installation, active IPv4/IPv6 ipset counts, firewall hit counters, and manual ledger drift.",
            OperationsWorkflows.CleanTrafficStatus,
            _ => new EmptyInput());

    private static ActionCommand NewCleanTrafficListCommand()
    {
        var family = new Option<string>("--family")
        {
            DefaultValueFactory = _ => "all",
            Description = "Address family to list: v4, v6, or all (default: all)."
        };
        var contains = new Option<string?>("--contains")
        {
            DefaultValueFactory = _ => null,
            Description = "Optional single IPv4 or IPv6 address to match against entries or containing CIDRs."
        };
        var source = new Option<string?>("--source")
        {
            DefaultValueFactory = _ => null,
            Description = "Optional source filter: all, manual, or upstream (default: all)."
        };
        var limit = new Option<int>("--limit")
        {
            DefaultValueFactory = _ => CleanTrafficValidation.DefaultListLimit,
            Description = $"Maximum number of matching entries to return, from 1 to {CleanTrafficValidation.MaximumListLimit} (default: {CleanTrafficValidation.DefaultListLimit})."
        };

        return StandardCommand("list",
            "List Clean Traffic ipset members enriched with local ledger audit metadata (bounded by --limit).",
            OperationsWorkflows.CleanTrafficList,
            p => new CleanTrafficListInput(
                p.GetValue(family)!,
                p.GetValue(contains),
                p.GetValue(source),
                p.GetValue(limit)),
            family,
            contains,
            source,
            limit);
    }

    private static ActionCommand NewCleanTrafficTestCommand()
    {
        var ip = new Option<string>("--ip")
        {
            Required = true,
            Description = "Single IPv4 or IPv6 address to test against the Clean Traffic ipset."
        };

        return StandardCommand("test",
            "Test whether a single IPv4 or IPv6 address is currently blocked by Clean Traffic.",
            OperationsWorkflows.CleanTrafficTest,
            p => new CleanTrafficTestInput(p.GetValue(ip)!),
            ip);
    }

    private static ActionCommand NewCleanTrafficBanCommand()
    {
        var cidr = new Option<string>("--cidr")
        {
            Required = true,
            Description = "Public IPv4/IPv6 address or canonical CIDR to ban (v4 >= /16, v6 >= /48; private/reserved ranges rejected)."
        };
        var incident = new Option<string?>("--incident")
        {
            DefaultValueFactory = _ => null,
            Description = "Optional AlertCenter incident ID or reference to record in the machine ledger."
        };
        var killExisting = new Option<bool>("--kill-existing")
        {
            DefaultValueFactory = _ => false,
            Description = "Also terminate active ESTABLISHED TCP connections matching --cidr using bounded ss -K."
        };

        return StandardCommand("ban",
            "Temporarily ban a public IP/CIDR in Clean Traffic ipset, record it in the machine ledger, verify via read-back, and optionally kill established sockets.",
            OperationsWorkflows.CleanTrafficBan,
            p => new CleanTrafficBanInput(
                p.GetValue(cidr)!,
                p.GetValue(incident),
                p.GetValue(killExisting)),
            cidr,
            incident,
            killExisting);
    }

    private static ActionCommand NewCleanTrafficUnbanCommand()
    {
        var cidr = new Option<string>("--cidr")
        {
            Required = true,
            Description = "IPv4/IPv6 address or canonical CIDR to remove from the Clean Traffic ipset."
        };

        return StandardCommand("unban",
            "Remove an IP/CIDR from the Clean Traffic ipset, record the removal in the machine ledger, and verify via read-back.",
            OperationsWorkflows.CleanTrafficUnban,
            p => new CleanTrafficUnbanInput(p.GetValue(cidr)!),
            cidr);
    }

    private static ActionCommand NewCleanTrafficRefreshCommand() =>
        StandardCommand("refresh",
            "Run /etc/cron.daily/auto-blacklist-update and warn if any manual ledger entries were cleared by the refresh.",
            OperationsWorkflows.CleanTrafficRefresh,
            _ => new EmptyInput());

    private static ActionCommand NewCleanTrafficFlushCommand()
    {
        var set = new Option<string>("--set")
        {
            Required = true,
            Description = "Target Clean Traffic blocklist set to flush: v4, v6, or all."
        };
        var confirm = new Option<string>("--confirm")
        {
            Required = true,
            Description = "Explicit confirmation token; must match --set (v4, v6, or all)."
        };

        return StandardCommand("flush",
            "Flush Clean Traffic blocklist set(s) on a single machine using standard README commands and verify 0 remaining entries.",
            OperationsWorkflows.CleanTrafficFlush,
            p => new CleanTrafficFlushInput(
                p.GetValue(set)!,
                p.GetValue(confirm)!),
            set,
            confirm);
    }
}
