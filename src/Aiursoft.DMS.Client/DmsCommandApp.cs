using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Parsing;
using Aiursoft.CommandFramework;
using Aiursoft.CommandFramework.Framework;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.SDK;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DMS.Client;

public static partial class DmsCommandApp
{
    public static NestedCommandApp Create() => new DmsNavigationApp()
        .WithFeature(new LoginCommand())
        .WithFeature(new Group("artifact", "Manage files uploaded to DMS or exported from a machine to DMS.",
        [
            ArtifactListCommand(),
            new ArtifactCommand("upload"),
            new ArtifactCommand("get"),
            new ArtifactCommand("download")
        ]))
        .WithFeature(new Group("access", "Check your permissions and manage Agent credentials or enrollment.",
        [
            new ManagementCommand("whoami", "identity"),
            new ManagementCommand("get", "access"),
            new ManagementCommand("issue-agent-key", "key"),
            new ManagementCommand("create-join-key", "join-create"),
            new ManagementCommand("list-join-keys", "join-list"),
            new ManagementCommand("revoke-join-key", "join-revoke"),
            new ManagementCommand("list-enrollments", "enrollments")
        ]))
        .WithFeature(new Group("soap", "Inspect and compare saved SOAP contracts.", [SoapInspectCommand(), SoapDiffCommand()]))
        .WithFeature(new Group("xml", "Validate saved XML and check fields in responses.", [XmlValidateCommand(), XmlAssertCommand()]))
        .WithFeature(new Group("cluster", "Run cluster-wide orchestrated operations across approved machines.",
        [
            EmergencyImageRolloutCommand()
        ]))
        .WithFeature(new Group(MachineWorkflowCli.Machine, "List managed machines and run remote operations (Box deploy, Swarm/Docker, files, databases, SSH).",
        [
            StandardCommand("list",
                "Print the machine inventory. Requires Run open workflows.",
                ClusterWorkflows.GetMachines, _ => new EmptyInput()),
            StandardCommand("disk-usage",
                "Summarize filesystem capacity and usage across selected machines.",
                ClusterWorkflows.DiskUsage, _ => new EmptyInput()),
            AddMachineCommand(),
            DisableMachineCommand(),
            EnableMachineCommand(),
            new Group("soap", "Fetch a registered contract or call an approved SOAP operation.",
                [SoapFetchCommand(), SoapCallCommand(test: false), SoapCallCommand(test: true)]),
            new Group("docker", "Inspect and control standalone Docker containers (for Box Swarm services, use 'machine swarm service').",
            [
                DockerPsCommand(),
                DockerLogsCommand(),
                DockerExecCommand(),
                DockerKillCommand(),
                NewDockerInspectCommand(),
                NewDockerStatsSampleCommand(),
                NewDockerEventsCommand(),
                NewDockerDiagnoseStartupCommand(),
                NewDockerStopCommand(),
                NewDockerStartCommand(),
                NewDockerRestartCommand(),
                new Group("filesystem", "Export container files or copy files between a container and its host.",
                [
                    NewDockerFilesystemExportCommand(),
                    NewDockerFilesystemExportCommand(asRoot: true),
                    NewDockerFilesystemCpToCommand(),
                    NewDockerFilesystemCpFromCommand()
                ]),
                NewDockerSystemDfCommand(),
                new Group("image", "Manage Docker images on the machine.",
                [
                    NewDockerImagePruneCommand()
                ]),
                new Group("builder", "Manage Docker BuildKit build cache on the machine.",
                [
                    NewDockerBuilderPruneCommand()
                ]),
                new Group("container", "Manage stopped Docker containers on the machine.",
                [
                    NewDockerContainerPruneCommand()
                ]),
                new Group("system", "Inspect Docker storage usage.",
                [
                    StandardCommand("df",
                        "Show disk space used by Docker images, containers, volumes, and build cache.",
                        MachineWorkflows.DockerDiskUsage, _ => new EmptyInput())
                ])
            ]),
            new Group("filesystem", "Inspect, read, search, move, transfer, and delete files or directories on a machine.",
            [
                DirectoryUsageCommand(),
                NewFilesystemDuTopCommand(),
                RemovePathCommand(),
                NewFilesystemLsCommand(),
                NewFilesystemStatCommand(),
                NewFilesystemCatCommand(),
                NewFilesystemCatCommand(asRoot: true),
                NewFilesystemTailCommand(),
                NewFilesystemTailCommand(asRoot: true),
                NewFilesystemDownloadCommand(),
                NewFilesystemDownloadCommand(asRoot: true),
                NewFilesystemFindCommand(),
                NewFilesystemMkdirCommand(),
                NewFilesystemPrepareVolumeDirCommand(),
                NewFilesystemCpCommand(),
                NewFilesystemMvCommand(),
                NewFilesystemExportCommand(),
                NewFilesystemImportCommand()
            ]),
            new Group("frps", "Inspect or deploy the FRP server on a machine.",
            [
                StandardCommand("status", "Request FRPS versions, systemd state, listeners, and recent journal counts. View the report with dms workflow status <WorkflowId>.",
                    MachineWorkflows.FrpsStatus, _ => new EmptyInput()),
                FrpsDeployCommand()
            ]),
            new Group(MachineWorkflowCli.Box, "Deploy Box stacks, update the Box Git repository, refresh Puller images, or manage .env.prod secrets.",
            [
                StandardCommand("inspect",
                    "Check the local Box repository's branch, commit, and working tree (read-only).",
                    MachineWorkflows.BoxInspect, _ => new EmptyInput()),
                StandardCommand("update-only",
                    "Fast-forward the local Box Git repository without deploying any stacks.",
                    MachineWorkflows.BoxUpdateOnly, _ => new EmptyInput()),
                BoxSetGitSshIdentityCommand(),
                BoxDeployCommand(),
                BoxDeployStackCommand(),
                new BoxSecretCommand(BoxSecretCommandKind.List),
                new BoxSecretCommand(BoxSecretCommandKind.Summary),
                new BoxSecretCommand(BoxSecretCommandKind.Set),
                new BoxSecretCommand(BoxSecretCommandKind.SetMeta),
                new BoxSecretCommand(BoxSecretCommandKind.Raw),
                StandardCommand("audit-secrets",
                    "Scan .env.prod for expiring, expired, invalid, or unannotated secrets without reading values.",
                    MachineWorkflows.BoxAuditSecretExpiry, _ => new EmptyInput()),
                new Group(MachineWorkflowCli.Puller, "Force-refresh container images mirrored by the Box Puller.",
                [
                    PullerCommand()
                ])
            ]),
            new Group("performance", "Inspect running processes and diagnose CPU, memory, disk I/O, and OOM history.",
            [
                StandardCommand("info",
                    "Show a machine's CPU, memory, and load snapshot.",
                    MachineWorkflows.Performance, _ => new EmptyInput()),
                NewPerformanceProcessesCommand(),
                NewPerformanceCpuSampleCommand(),
                NewPerformanceMemoryBreakdownCommand(),
                NewPerformanceIoSampleCommand(),
                NewPerformanceDstatSampleCommand(),
                NewPerformancePressureCommand(),
                NewPerformanceOomHistoryCommand(),
                HistorySourcesCommand(),
                new Group("history", "Read historical performance samples from the selected machine.",
                [
                    HistoryCommand("cpu",
                        "Read recorded CPU utilization.",
                        OperationsWorkflows.PerformanceHistoryCpu, "--cpu"),
                    HistoryCommand("load",
                        "Read recorded system load averages.",
                        OperationsWorkflows.PerformanceHistoryLoad),
                    HistoryCommand("memory",
                        "Read recorded memory and swap usage.",
                        OperationsWorkflows.PerformanceHistoryMemory),
                    HistoryCommand("disk",
                        "Read recorded block-device I/O.",
                        OperationsWorkflows.PerformanceHistoryDisk, "--device"),
                    HistoryCommand("network",
                        "Read recorded network interface activity.",
                        OperationsWorkflows.PerformanceHistoryNetwork, "--interface")
                ]),
                PcpHistoryCommand(),
                BlockedProcessesCommand()
            ]),
            new Group("systemctl", "Inspect and control host systemd services (for app containers, use 'swarm' or 'docker').",
            [
                ServiceCommand("restart", "Restart a systemd service.", MachineWorkflows.Restart),
                ServiceCommand("status",
                    "Read the current status of a systemd service.",
                    MachineWorkflows.ServiceStatus),
                NewSystemctlListCommand(),
                NewSystemctlCatCommand(),
                NewSystemctlStartCommand(),
                NewSystemctlStopCommand()
            ]),
            new Group(MachineWorkflowCli.Agent, "Check DMS Agent health/version or upgrade the Agent.",
            [
                StandardCommand(MachineWorkflowCli.AgentStatus.Name,
                    "Check Agent version, connection identity, and pending events.",
                    MachineWorkflowCli.AgentStatus.Definition, _ => new EmptyInput()),
                new ActionCommand("upgrade",
                    "Upgrade the Agent and confirm that the new version reconnects.",
                    WorkflowNames.AgentUpgrade, MachineWorkflows.AgentUpgrade)
            ]),
            new Group("layout", "Inspect disks, partitions, mounts, storage health, and bcache (lsblk, df, SMART).",
            [
                StandardCommand("lsblk",
                    "List disks, partitions, and their filesystems.",
                    MachineWorkflows.ListBlockDevices, _ => new EmptyInput()),
                NewLayoutDfCommand(),
                NewLayoutFdiskQueryCommand(),
                NewLayoutMountsCommand(),
                NewLayoutInodesCommand(),
                NewLayoutOpenDeletedCommand(),
                NewLayoutSmartCommand(),
                NewLayoutSmartTestCommand(),
                NewLayoutBcacheInfoCommand(),
                NewLayoutBcacheAuditCommand(),
                NewLayoutBcacheTuneCommand(),
                NewLayoutBcacheFlushCommand()
            ]),
            new Group("nvidia", "Inspect NVIDIA GPUs, drivers, and workload usage.",
            [
                NewNvidiaSmiCommand(),
                NewNvidiaOverviewCommand(),
                NewNvidiaProcessesCommand(),
                NewNvidiaSampleCommand(),
                NewNvidiaErrorsCommand(),
                NewNvidiaTopologyCommand(),
                NewNvidiaDriverInfoCommand()
            ]),
            new Group("swarm", "Inspect or operate Docker Swarm services (preferred for Box-deployed apps: logs, ps, rollout, restart).",
            [
                new Group("service", "Inspect Box/Swarm service tasks, logs, and rollouts, or manage restarts, scaling, and rollback.",
                [
                    NewSwarmServiceListCommand(),
                    NewSwarmServiceInspectCommand(),
                    NewSwarmServiceEnvSummaryCommand(),
                    NewSwarmServicePsCommand(),
                    NewSwarmServiceLogsCommand(),
                    NewSwarmServiceRolloutStatusCommand(),
                    NewSwarmServiceRollingRestartCommand(),
                    NewSwarmServiceStopCommand(),
                    NewSwarmServiceStartCommand(),
                    NewSwarmServiceUpdateCommand(),
                    NewSwarmServiceRollbackCommand()
                ])
            ]),
            new Group("system", "Check host OS details, uptime, journal logs, timers, reboot, or run a script.",
            [
                NewSystemInfoCommand(),
                NewSystemUptimeCommand(),
                NewSystemJournalCommand(),
                NewSystemJournalVacuumCommand(),
                NewSystemTimersCommand(),
                NewSystemRebootCommand(),
                NewSystemPoweroffCommand(),
                NewSystemExecuteScriptCommand(),
                KernelEventsCommand()
            ]),
            new Group("apt", "Inspect, refresh, upgrade, or clean up APT packages.",
            [
                NewAptInspectCommand(),
                NewAptInstallCommand(),
                NewAptUpgradeCommand(),
                NewAptUpdateCommand(),
                new ActionCommand("plan", "Show the package changes from an APT preview workflow.", "apt-plan", positionalOnly: true),
                NewAptMaintenanceCommand(AptMaintenance.UpgradeAll),
                NewAptMaintenanceCommand(AptMaintenance.Autoremove)
            ]),
            new Group("database", "Inspect, query, and update databases on a machine. Supports MySQL, PostgreSQL, and SQLite.",
            [
                NewDatabaseDiscoverCommand(),
                NewDatabaseListDatabasesCommand(),
                NewDatabaseListTablesCommand(),
                NewDatabaseDescribeTableCommand(),
                NewDatabaseQueryTableCommand(),
                NewDatabaseQuerySqlCommand(),
                NewDatabaseExecuteSqlCommand(),
                new DatabaseUpsertCommand(),
                NewDatabaseDiagnosticsCommand()
            ]),
            CleanTrafficCommands(),
            StatHubCommands(),
            ClickHouseCommands(),
            MailcowCommands(),
            new Group("networking", "Inspect network interfaces, routes, sockets, firewall rules, TLS, and connectivity.",
            [
                NewNetworkingInterfacesCommand(),
                .. DeclaredMachineCommands("machine.networking"),
                NewNetworkingSocketsCommand(),
                NewNetworkingProbeCommand(),
                NewNetworkingTrafficSampleCommand(),
                NewNetworkingFirewallInfoCommand(),
                NewNetworkingTlsCheckCommand()
            ]),
            new Group(MachineWorkflowCli.Ssh, "Request temporary time-limited SSH access or disable SSH immediately.",
            [
                NewSshOpenCommand(),
                StandardCommand(MachineWorkflowCli.SshDisable.Name,
                    "Stop SSH, revoke the temporary lease, and verify closure. Existing ordinary SSH sessions may remain.",
                    MachineWorkflowCli.SshDisable.Definition, _ => new EmptyInput())
            ]),
            new Group("security", "Check host security controls and authentication events.",
            [
                NewSecuritySecureBootCommand(),
                NewSecurityDiskEncryptionCommand(),
                NewSecuritySshAuditCommand(),
                NewSecurityFail2banStatusCommand(),
                NewSecurityCleanTrafficStatusCommand(),
                NewSecurityAuthEventsCommand(),
                NewSecurityAccountsAuditCommand(),
                NewSecurityBaselineAuditCommand()
            ])
        ]))
        .WithFeature(new Group("lockbox", "View, approve, reject, or withdraw Lockbox approval requests.",
        [
            new ActionCommand("history", "List Lockbox lifecycle events: submissions, approvals, denials, withdrawals, and expirations.", "lockbox-history"),
            new ActionCommand("list", "List Lockbox requests, optionally filtered by decision.", "lockboxes"),
            new ActionCommand("status",
                "Show a Lockbox's approval status, frozen workflow, target machines, inputs, requester, decision, and eligible approvers.",
                "lockbox-status", positionalOnly: true),
            new ActionCommand("get", "Read the full raw Lockbox record, including submitted JSON parameters.", "get"),
            new ActionCommand("approve", "Approve a pending Lockbox and queue its workflow.", "approve"),
            new ActionCommand("deny", "Reject a pending Lockbox request.", "deny"),
            new ActionCommand("withdraw", "Withdraw one of your pending Lockbox requests.", "withdraw")
        ]))
        .WithFeature(new Group("workflow", "Check execution status, outputs, child workflows, and logs after approval.",
        [
            new ActionCommand("history", "List workflow execution events: creations and state changes, on any machine.", "workflow-history"),
            new ActionCommand("status",
                "Show a workflow's execution status and output (general way to check results; default table includes child workflows).",
                "workflow", positionalOnly: true),
            new ActionCommand("callstack",
                "Show a workflow and its descendants as a tree.",
                "callstack", positionalOnly: true),
            new ActionCommand("result", "View a directory listing from a 'machine filesystem ls' request (for other workflows, use 'workflow status').",
                "filesystem-result", positionalOnly: true),
            new ActionCommand("trace", "Read archived execution logs for a workflow and its descendants. Use 'dms workflow status <WorkflowId>' to see results.", "trace", positionalOnly: true)
        ]))
        .WithFeature(new Group("operation", "Browse the full workflow catalog, search audit history, or cancel a running workflow.",
        [
            new ActionCommand("list-definitions",
                "List workflow definitions, risk levels, and your permissions.",
                "definitions"),
            new ActionCommand("query-audit", "Search archived Lockbox and workflow events.", "audit"),
            new ActionCommand("kill-workflow",
                "Request cancellation of a workflow and its descendants.",
                ClusterWorkflows.Cancel.Name, ClusterWorkflows.Cancel,
                inputFromWorkflowId: id => ClusterWorkflows.Cancel.Serialize(new CancelWorkflowInput(id)))
        ]));

    private static ActionCommand ArtifactListCommand()
    {
        var limit = new Option<int>("--limit")
            { DefaultValueFactory = _ => new ArtifactListInput().Limit, Description = "Number of artifacts to return, from 1 to 20." };
        var offset = new Option<int>("--offset")
            { Description = "Skip this many artifacts, ordered newest first." };
        return StandardCommand("ls", """
            List files you uploaded to DMS or exported from a machine. Requires Run open workflows.
            Download a file using its listed ID.
              dms artifact download --id <ArtifactId> --file ./report.tar
            """,
            ClusterWorkflows.ListArtifacts, context => new ArtifactListInput(context.GetValue(offset), context.GetValue(limit)), limit, offset);
    }

    private static ActionCommand AddMachineCommand()
    {
        var name = new Option<string>("--name")
            { Required = true, Description = "Name to give the new machine in the Controller inventory." };
        return StandardCommand("add", "Add a machine record to the Controller inventory.",
            ClusterWorkflows.AddMachine, p => new AddMachineInput(p.GetValue(name)!), name);
    }

    private static ActionCommand DisableMachineCommand()
    {
        var machineId = new Option<Guid>(MachineWorkflowCli.MachineIdOption)
            { Required = true, Description = "ID of the machine to disable in the Controller inventory." };
        return StandardCommand("disable",
            "Disable a machine, disconnect its active Agent session, and cancel its unstarted tasks.",
            ClusterWorkflows.DisableMachine, p => new DisableMachineInput(p.GetValue(machineId)), machineId);
    }

    private static ActionCommand EnableMachineCommand()
    {
        var machineId = new Option<Guid>(MachineWorkflowCli.MachineIdOption)
            { Required = true, Description = "ID of the disabled machine to re-enable in the Controller inventory." };
        return StandardCommand("enable",
            "Re-enable a previously disabled machine in the Controller inventory.",
            ClusterWorkflows.EnableMachine, p => new EnableMachineInput(p.GetValue(machineId)), machineId);
    }

    private static ActionCommand StandardCommand<TInput, TResult>(string name,
        string description,
        WorkflowDefinition<TInput, TResult> definition,
        Func<ParseResult, TInput> input,
        params Option[] options) =>
        new(name, description, definition.Name, definition, context => definition.Serialize(input(context)), options,
            readResult: definition.Risk == RiskLevel.Open ? result => definition.ReadResult(result)! : null);

    private static ActionCommand FrpsDeployCommand()
    {
        var token = new Option<string?>("--frps-token")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "Required for a fresh installation. Omit or leave empty to retain existing authentication."
        };
        return StandardCommand("deploy", "Install or upgrade the FRP server.",
            MachineWorkflows.FrpsDeploy, context => new FrpsDeployInput(context.GetValue(token)), token);
    }

    private static ActionCommand BoxDeployCommand()
    {
        var stage = new Option<int>("--stage")
        {
            DefaultValueFactory = _ => 4, Description = "Starting stage, 0 to 4 (default 4). Runs this stage and all later stages."
        };
        var filter = new Option<string?>("--filter")
        {
            Description =
                "Literal stage-4 stack-name substring (e.g. rms); omit for all stacks. " +
                "Earlier stages and shared preparation are not filtered."
        };
        return StandardCommand("deploy",
            "Pull the Box repo and run staged deployment from --stage through 4 (High risk; for a single stage-4 app, prefer 'deploy-stack').",
            MachineWorkflows.BoxDeploy,
            context => new BoxDeployInput(context.GetValue(stage), context.GetValue(filter)),
            stage,
            filter);
    }

    private static ActionCommand BoxDeployStackCommand()
    {
        var stack = new Option<string>("--stack")
        {
            Required = true,
            Description = "Exact stage-4 stack name (e.g. rms, blogs) to render in memory and deploy via docker stack deploy."
        };
        var noPull = new Option<bool>("--no-pull")
        {
            DefaultValueFactory = _ => false,
            Description = "Skip fast-forwarding the local Box repository before deploying."
        };
        var resolveImage = new Option<string>("--resolve-image")
        {
            DefaultValueFactory = _ => "changed",
            Description = "Registry image resolution mode passed to docker stack deploy: changed (default), always, or never."
        };
        var noWaitRollout = new Option<bool>("--no-wait-rollout")
        {
            DefaultValueFactory = _ => false,
            Description = "Return after docker stack deploy exits without waiting to verify Swarm service rollout."
        };
        var rolloutTimeout = new Option<int>("--rollout-timeout")
        {
            DefaultValueFactory = _ => 60,
            Description = "Seconds to wait for Swarm services in the stack to converge after deploy (5 to 600, default 60)."
        };
        return StandardCommand("deploy-stack",
            "Deploy one stage-4 Box stack directly (preferred for routine single-app updates; pulls repo and waits for Swarm rollout).",
            MachineWorkflows.BoxDeployStack,
            context => new BoxDeployStackInput(
                context.GetValue(stack)!,
                !context.GetValue(noPull),
                context.GetValue(resolveImage)!,
                !context.GetValue(noWaitRollout),
                context.GetValue(rolloutTimeout)),
            stack,
            noPull,
            resolveImage,
            noWaitRollout,
            rolloutTimeout);
    }

    private static ActionCommand NewLayoutDfCommand()
    {
        var path = new Option<string?>("--path")
        {
            DefaultValueFactory = _ => null,
            Description = "Optional absolute path to scope df to one filesystem mount (avoids unrelated unreachable mounts)."
        };
        return StandardCommand("df",
            "Show used and available space on mounted filesystems.",
            MachineWorkflows.DiskFree,
            context => new FilesystemScopeInput(context.GetValue(path)),
            path);
    }

    private static ActionCommand DirectoryUsageCommand()
    {
        var path = new Option<string>("--path")
            { Required = true, Description = "Absolute directory path on the machine; contents are not read." };
        var depth = new Option<int>("--depth")
        {
            DefaultValueFactory = _ => 1,
            Description = "Directory depth, 0 to 3 (default 1). Scan is limited to one filesystem and low CPU/IO priority."
        };
        var timeoutSeconds = new Option<int?>("--timeout-seconds")
        {
            DefaultValueFactory = _ => null,
            Description = "Optional scan timeout in seconds, 5 to 300 (default 60)."
        };
        return StandardCommand("du",
            "Measure disk usage under a directory.",
            MachineWorkflows.DirectoryUsage,
            context => new DirectoryUsageInput(context.GetValue(path)!, context.GetValue(depth), context.GetValue(timeoutSeconds)),
            path,
            depth,
            timeoutSeconds);
    }

    private static ActionCommand RemovePathCommand()
    {
        var path = new Option<string>("--path")
        {
            Required = true,
            Description = "One exact absolute path to delete. No wildcard expansion; deletion is permanent."
        };
        var recursive = new Option<bool>("--recursive")
        {
            Description =
                "Also remove directory contents without crossing to a different " +
                "filesystem device. Symlink parents are rejected."
        };
        return StandardCommand("rm",
            "Permanently remove the specified file or directory.",
            MachineWorkflows.RemovePath,
            context => new RemovePathInput(context.GetValue(path)!, context.GetValue(recursive)),
            path,
            recursive);
    }

    private static ActionCommand BoxSetGitSshIdentityCommand()
    {
        var identity = new Option<string>("--identity-file")
            { Required = true, Description = "Existing machine-local, private, read-only Box deployment key file." };
        var hosts = new Option<string>("--known-hosts-file")
            { Required = true, Description = "Existing machine-local file containing verified GitLab host keys." };
        var command = StandardCommand("set-git-ssh-identity",
            "Select the existing machine-local SSH key and known-hosts file for Box Git pulls.",
            MachineWorkflows.BoxConfigureGit,
            context => new BoxGitInput(context.GetValue(identity)!, context.GetValue(hosts)!),
            identity,
            hosts);
        command.CommandAliases = ["configure-git"];
        return command;
    }

    private static ActionCommand PullerCommand()
    {
        var image = new Option<string?>(MachineWorkflowCli.ImageOption)
            { Description = "One image; omit to refresh all images configured in the selected Puller." };
        var puller = new Option<string>(MachineWorkflowCli.PullerOption)
            { Description = "Puller to refresh. Use main (default), cn, or dockerhub." };
        return StandardCommand(MachineWorkflowCli.PullerForceUpdate.Name,
            "Force-refresh one mirrored image (or all images if --image is omitted) through the Box Puller.",
            MachineWorkflowCli.PullerForceUpdate.Definition,
            context => new PullerForceUpdateInput(context.GetValue(image), context.GetValue(puller) ?? "main"),
            image,
            puller);
    }

    private static ActionCommand EmergencyImageRolloutCommand()
    {
        var image = new Option<string>("--image")
            { Description = "One concrete whitelisted image name with optional tag (e.g. aiursoft/nupkg:latest). Wildcards are prohibited.", Required = true };
        var targets = new Option<string[]?>("--target")
            { Description = "Target subset to roll out (dockerhub, cn, global, hl). Omit to roll out across all targets.", AllowMultipleArgumentsPerToken = true };
        var triggerSwarm = new Option<bool>("--trigger-swarm-update")
            { Description = "Trigger Docker Swarm rolling updates and verify digest/replica convergence after registry sync (default: true).", DefaultValueFactory = _ => true };
        return StandardCommand("emergency-image-rollout",
            "Pin digest on Proart, sync a single whitelisted image across Docker Hub/CN/Global/Hl, and optionally roll out Swarm services (High risk).",
            ClusterWorkflows.EmergencyImageRollout,
            context => new EmergencyImageRolloutInput(
                context.GetValue(image)!,
                context.GetValue(targets),
                context.GetValue(triggerSwarm)),
            image,
            targets,
            triggerSwarm);
    }

    private static ActionCommand DockerPsCommand()
    {
        var all = new Option<bool>("--all") { Description = "Include stopped containers." };
        var name = new Option<string?>("--grep-name")
            { Description = "Only containers whose names contain this literal text." };
        return StandardCommand("ps",
            "List Docker containers and their full IDs.",
            MachineWorkflows.DockerPs,
            context => new DockerPsInput(context.GetValue(all), context.GetValue(name)),
            all,
            name);
    }

    private static Option<string> ContainerOption() => new("--container")
    {
        Required = true, Description = "Full container ID from dms machine docker ps."
    };

    private static ActionCommand DockerLogsCommand()
    {
        var container = ContainerOption();
        var tail = new Option<int>("--tail")
            { DefaultValueFactory = _ => 100, Description = "Last 1 to 1000 lines (default 100)." };
        var since = new Option<DateTimeOffset?>("--since")
            { Description = "Only logs since this timestamp with UTC offset." };
        return StandardCommand("logs",
            "Read recent stdout and stderr from a Docker container.",
            MachineWorkflows.DockerLogs,
            context => new DockerLogsInput(context.GetValue(container)!,
                context.GetValue(tail),
                context.GetValue(since)),
            container,
            tail,
            since);
    }

    private static ActionCommand DockerExecCommand()
    {
        var container = ContainerOption();
        var command = new Argument<string[]>("command")
        {
            Arity = ArgumentArity.OneOrMore,
            Description = "Executable and arguments after --. Include the shell explicitly when needed."
        };
        return new ActionCommand("exec",
            "Run an executable inside a Docker container.",
            MachineWorkflows.DockerExec.Name,
            MachineWorkflows.DockerExec,
            context => MachineWorkflows.DockerExec.Serialize(new DockerExecInput(context.GetValue(container)!,
                context.GetValue(command)!)),
            [
                container
            ],
            command);
    }

    private static ActionCommand DockerKillCommand()
    {
        var container = ContainerOption();
        return StandardCommand("kill",
            "Send SIGKILL to a running Docker container.",
            MachineWorkflows.DockerKill,
            context => new DockerContainerInput(context.GetValue(container)!),
            container);
    }

    private static ActionCommand ServiceCommand(string name,
        string description,
        MachineWorkflowDefinition<ServiceInput, ProcessResult> definition)
    {
        var service = new Option<string>("--service")
            { Required = true, Description = "systemd unit name, such as nginx.service." };
        return StandardCommand(name,
            description,
            definition,
            context => new ServiceInput(context.GetValue(service) ?? string.Empty),
            service);
    }

    private sealed class DmsNavigationApp : NestedCommandApp
    {
        public DmsNavigationApp()
        {
            RootCommand.Description = "Request server operations, check approvals, and inspect workflow results.";
            RootCommand.SetAction(new HelpAction().Invoke);
        }
    }

    private sealed class Group(string name, string description, CommandHandlerBuilder[] children)
        : NavigationCommandHandlerBuilder
    {
        protected override string Name => name;
        protected override string Description => description;
        protected override CommandHandlerBuilder[] GetSubCommandHandlers() => children;

        public override Command BuildAsCommand()
        {
            var command = base.BuildAsCommand();
            command.SetAction(new HelpAction().Invoke);
            return command;
        }
    }

    private sealed class ActionCommand(
        string name,
        string description,
        string action,
        WorkflowDefinition? definition = null,
        Func<ParseResult, string>? input = null,
        Option[]? options = null,
        Argument? argument = null,
        Func<DmsApiClient, ParseResult, Guid, Task<string>>? preparedInput = null,
        bool positionalOnly = false,
        Func<string, object>? readResult = null,
        Func<Guid, string>? inputFromWorkflowId = null,
        Func<ParseResult, (string Workflow, string Input)>? selectOperation = null,
        string? targetDescription = null) : DmsCommandHandler(supportsLog: action == "trace")
    {
        private sealed record WorkflowStatusView(JObject Selected, JArray Descendants);

        public string[] CommandAliases { private get; set; } = [];
        protected override string[] Alias => CommandAliases;

        public override Command BuildAsCommand()
        {
            var command = base.BuildAsCommand();
            if (argument != null) command.Arguments.Add(argument);
            if (UsesId)
            {
                _positionalId.Arity = positionalOnly ? ArgumentArity.ExactlyOne : ArgumentArity.ZeroOrOne;
                _positionalId.Description = UsesLockboxId ? "Lockbox ID (lb/<UUID>)." : "Workflow ID.";
                command.Arguments.Add(_positionalId);
                command.Validators.Add(ValidateId);
            }
            return command;
        }

        private bool UsesLockboxId =>
            action is "lockbox-status" or "get" or "approve" or "deny" or "withdraw" or "clickhouse-result";
        private bool UsesId => UsesLockboxId ||
            action is "workflow" or "callstack" or "trace" or "apt-plan" or "filesystem-result" ||
            inputFromWorkflowId != null;
        private bool IsSubmission => definition != null;
        protected override string Name => name;

        protected override string Description => description;

        private readonly Argument<string?> _positionalId = new("id");

        private readonly Option<Guid[]> _machines = new(MachineWorkflowCli.MachineIdOption)
        {
            AllowMultipleArgumentsPerToken = true,
            Description = "Target machine IDs. Omit when exactly one machine is enabled."
        };

        private readonly Option<bool> _all = new("--all-machines")
            { Description = "Select every enabled machine at submission time." };
        private readonly Option<Guid> _id = new("--id")
            { Description = "Workflow ID from a Lockbox or workflow query." };

        private readonly Option<Guid> _request = new("--request-id")
            { Description = "Reuse this ID only to retry the same submission." };

        private readonly Option<bool> _showLockboxId = new("--show-lockbox-id")
            { Description = "Print the Lockbox and workflow IDs immediately after submission." };

        private readonly Option<string> _reason = new(MachineWorkflowCli.ReasonOption);
        private readonly Option<int> _skip = new("--skip")
            { Description = "Skip this many trace entries before returning the next page." };
        private readonly Option<bool> _recursive = new("--recursive")
        {
            DefaultValueFactory = _ => true,
            Description = "Include descendants in the time-ordered trace page (default: true). Use --recursive false for only the specified workflow."
        };

        private readonly Option<DateTimeOffset?> _from = new("--from")
        {
            Description =
                "Inclusive archive recording time, ISO 8601 with UTC offset; defaults to 24 hours before --until."
        };

        private readonly Option<DateTimeOffset?> _until = new("--until")
        {
            Description =
                "Exclusive archive recording time, ISO 8601 with UTC offset; defaults to now. Maximum range: 31 days."
        };

        private readonly Option<DateTimeOffset?> _historyFrom = new("--from")
        {
            Description =
                "Inclusive archive recording time, ISO 8601 with UTC offset; defaults to 7 days before --until."
        };

        private readonly Option<DateTimeOffset?> _historyUntil = new("--until")
        {
            Description =
                "Exclusive archive recording time, ISO 8601 with UTC offset; defaults to now. Maximum range: 31 days."
        };

        private readonly Option<string?> _requesterName = new("--requester")
            { Description = "Filter by requester: username, display name, or user ID." };

        private readonly Option<string?> _approverName = new("--approver")
            { Description = "Filter by approver: username, display name, or user ID." };

        private readonly Option<string?> _machineName = new("--machine")
            { Description = "Filter by machine: machine name or machine ID." };

        private readonly Option<RiskLevel?> _risk = new("--risk")
            { Description = "Filter by requested risk: Safe, Low, Medium, High, VeryHigh, or Open." };

        private readonly Option<WorkflowTrigger?> _trigger = new("--trigger")
            { Description = "Filter by trigger: ManualRequest, Subworkflow, Cron, or AgentStartup." };

        private readonly Option<Guid?> _machineFilter = new("--machine-id")
            { Description = "Filter events to the specified machine ID." };
        private readonly Option<Guid?> _workflowFilter = new("--workflow-id")
            { Description = "Filter events to the specified workflow ID." };
        private readonly Option<Guid?> _rootFilter = new("--root-workflow-id")
            { Description = "Filter events by root workflow ID to include an execution tree." };
        private readonly Option<LockboxId?> _lockboxFilter = new("--lockbox-id")
            { Description = "Filter events to the specified Lockbox ID (lb/<UUID>).", CustomParser = ParseLockboxId };

        private readonly Option<LockboxId> _lockboxId = new("--id")
            { Description = "Lockbox ID, lb/<UUID>.", CustomParser = result => ParseLockboxId(result) ?? default };
        private readonly Option<bool> _verbose = new("--verbose")
            { Description = "Include full execution parameters and target machines in the output." };
        private readonly Option<bool> _wait = new("--wait")
            { DefaultValueFactory = _ => false, Description = "Wait for an automatically approved workflow to finish and display its final status and results." };
        private readonly Option<int> _waitTimeout = new("--wait-timeout")
            { DefaultValueFactory = _ => 120, Description = "Maximum seconds to wait when --wait is enabled (5 to 600)." };

        private readonly Option<DecisionState?> _decision = new("--decision")
            { Description = "Filter by Pending, Approved, Denied, Withdrawn, or Expired." };
        private readonly Option<string?> _requester = new("--requester-id")
            { Description = "Filter events to the specified requester user ID." };
        private readonly Option<string?> _approver = new("--approver-id")
            { Description = "Filter events to the specified approver user ID." };
        private readonly Option<string?> _definitionFilter = new("--definition")
            { Description = "Filter by the workflow definition recorded for the event." };
        private readonly Option<string?> _requestedDefinition = new("--requested-definition")
            { Description = "Filter by the workflow the Lockbox originally requested." };
        private readonly Option<WorkflowAuditKind?> _kind = new("--kind")
            { Description = "Filter by audit event type." };
        private readonly Option<RunState?> _state = new("--state")
            { Description = "Filter by the workflow state recorded in the event." };
        private readonly Option<WorkflowOrigin?> _origin = new("--origin") { Description = "Filter by Manual or Automatic execution origin." };
        private readonly Option<bool?> _automatic = new("--automatic-approval")
            { Description = "Filter decisions by whether approval was automatic." };

        private readonly Option<int> _page = new("--page")
        {
            Description = action switch
            {
                "lockboxes" => "Zero-based page of 50 Lockbox requests.",
                "lockbox-history" or "workflow-history" => "Zero-based page of 50 history events.",
                _ => "Zero-based page of 50 audit events."
            }
        };

        private static LockboxId? ParseLockboxId(ArgumentResult result)
        {
            if (result.Tokens.Count == 0) return null;
            if (LockboxId.TryParse(result.Tokens[0].Value, out var id)) return id;
            result.AddError("Expected a Lockbox ID in the form lb/<UUID>.");
            return null;
        }

        private void ValidateId(CommandResult result)
        {
            var positional = result.GetValue(_positionalId);
            var option = UsesLockboxId ? (Option)_lockboxId : _id;
            var suppliedOption = result.GetResult(option) != null;
            if (!positionalOnly && positional == null && !suppliedOption)
                result.AddError(UsesLockboxId ? "Provide a Lockbox ID (lb/<UUID>)." : "Provide a Workflow ID.");
            else if (positional != null && suppliedOption)
                result.AddError("Pass the ID once, as an argument or with --id.");
            else if (positional != null && !(UsesLockboxId ? LockboxId.TryParse(positional, out _) : Guid.TryParse(positional, out _)))
                result.AddError(UsesLockboxId ? "Expected a Lockbox ID in the form lb/<UUID>." : "Expected a Workflow UUID.");
        }

        protected override IEnumerable<Option> GetActionOptions()
        {
            if (IsSubmission)
            {
                _reason.Required = readResult == null;
                _reason.Description = readResult == null
                    ? "Reason recorded in the Lockbox. Execution starts after approval."
                    : "Optional reason for the automatically approved Lockbox.";
                yield return _request;
                yield return _reason;
                if (readResult != null) yield return _showLockboxId;
                else
                {
                    yield return _wait;
                    yield return _waitTimeout;
                }
                if (definition?.RequiresTargets == true)
                {
                    if (definition.SingleMachineOnly)
                    {
                        _machines.AllowMultipleArgumentsPerToken = false;
                        _machines.Description = "Target machine ID. Omit when exactly one machine is enabled.";
                    }
                    if (targetDescription != null) _machines.Description = targetDescription;
                    yield return _machines;
                    if (!definition.SingleMachineOnly) yield return _all;
                }

                foreach (var option in options ??
                         [
                         ]) yield return option;
                if (inputFromWorkflowId != null) yield return _id;
            }
            else if (action == "audit")
            {
                foreach (var option in new Option[]
                         {
                             _from, _until, _machineFilter, _workflowFilter, _rootFilter, _lockboxFilter,
                             _requester, _approver, _definitionFilter, _requestedDefinition, _kind, _state, _automatic, _origin,
                             _page
                         }) yield return option;
            }
            else if (action is "lockbox-history" or "workflow-history")
            {
                foreach (var option in new Option[]
                         {
                             _historyFrom, _historyUntil, _requesterName, _approverName, _machineName,
                             _definitionFilter, _lockboxFilter, _workflowFilter, _page
                         }) yield return option;
                if (action == "lockbox-history")
                    foreach (var option in new Option[] { _decision, _risk, _automatic }) yield return option;
                else
                    foreach (var option in new Option[] { _state, _origin, _trigger, _rootFilter }) yield return option;
            }
            else if (action == "lockboxes")
            {
                yield return _page;
                yield return _decision;
            }
            else if (UsesLockboxId)
            {
                if (!positionalOnly) yield return _lockboxId;
                if (action is "approve" or "deny")
                {
                    _reason.Description = "Optional explanation recorded with the approval or rejection.";
                    yield return _reason;
                }
                if (action is "approve" or "deny" or "withdraw")
                {
                    yield return _verbose;
                }
            }
            else if (UsesId)
            {
                if (!positionalOnly) yield return _id;
                if (action == "trace")
                {
                    yield return _skip;
                    yield return _recursive;
                }
            }
        }

        private Task<DmsResponse> HistoryAsync(DmsApiClient client, ParseResult context)
        {
            var query = new HistoryQuery
            {
                From = context.GetValue(_historyFrom), Until = context.GetValue(_historyUntil),
                Requester = context.GetValue(_requesterName), Approver = context.GetValue(_approverName),
                Machine = context.GetValue(_machineName), Definition = context.GetValue(_definitionFilter),
                Risk = context.GetValue(_risk), Decision = context.GetValue(_decision),
                AutomaticApproval = context.GetValue(_automatic), State = context.GetValue(_state),
                Origin = context.GetValue(_origin), Trigger = context.GetValue(_trigger),
                LockboxId = context.GetValue(_lockboxFilter), WorkflowId = context.GetValue(_workflowFilter),
                RootWorkflowId = context.GetValue(_rootFilter), Page = context.GetValue(_page)
            };
            return action == "lockbox-history" ? client.LockboxHistoryAsync(query) : client.WorkflowHistoryAsync(query);
        }

        protected override bool Callstack => action == "callstack";
        protected override bool Catalog => action == "definitions";
        protected override bool Audit => action == "audit";
        protected override bool History => action is "lockbox-history" or "workflow-history";
        protected override bool LockboxHistory => action == "lockbox-history";
        protected override bool LockboxStatus => action == "lockbox-status";

        protected override async Task<DmsResponse> RequestAsync(DmsApiClient client, ParseResult context)
        {
            var positional = UsesId ? context.GetValue(_positionalId) : null;
            var id = !UsesLockboxId && positional != null ? Guid.Parse(positional) : context.GetValue(_id);
            var lockboxId = UsesLockboxId && positional != null ? LockboxId.Parse(positional) : context.GetValue(_lockboxId);
            DmsResponse response;
            if (IsSubmission)
            {
                var requestId = context.GetValue(_request);
                if (requestId == Guid.Empty) requestId = Guid.NewGuid();
                var selected = selectOperation?.Invoke(context);
                response = await client.SubmitAsync(new OperationRequest
                {
                    RequestId = requestId,
                    Workflow = selected?.Workflow ?? action, MachineIds = (context.GetValue(_machines) ??
                    [
                    ]).ToList(),
                    AllMachines = context.GetValue(_all), Reason = context.GetValue(_reason) ?? string.Empty,
                    Input = selected?.Input ?? (action == WorkflowNames.AgentUpgrade
                        ? MachineWorkflows.AgentUpgrade.Serialize(
                            new AgentUpgradeInput((await client.AgentReleasesAsync()).Data))
                        : preparedInput != null
                            ? await preparedInput(client, context, requestId)
                            : inputFromWorkflowId?.Invoke(id) ?? input?.Invoke(context) ?? "{}")
                });
                if (ShouldWaitForOpenResult(context))
                    response = await ReadOpenResultAsync(client, response, requestId, context);
                else if (readResult == null && context.GetValue(_wait))
                    response = await WaitForSubmissionAsync(client, response, context);
            }
            else if (action == "clickhouse-result")
            {
                var (reply, result) = await ReadClickHouseResultAsync(client, lockboxId, context.InvocationConfiguration.Error);
                reply.Data = ClickHouseOutput(result);
                response = reply;
            }
            else
                response = action switch
                {
                    "audit" => await client.AuditEventsAsync(new WorkflowAuditQuery
                    {
                        From = context.GetValue(_from), Until = context.GetValue(_until),
                        MachineId = context.GetValue(_machineFilter), WorkflowId = context.GetValue(_workflowFilter),
                        RootWorkflowId = context.GetValue(_rootFilter), LockboxId = context.GetValue(_lockboxFilter),
                        RequesterId = context.GetValue(_requester), ApproverId = context.GetValue(_approver),
                        Definition = context.GetValue(_definitionFilter),
                        RequestedDefinition = context.GetValue(_requestedDefinition),
                        Kind = context.GetValue(_kind), State = context.GetValue(_state),
                        Origin = context.GetValue(_origin), AutomaticApproval = context.GetValue(_automatic), Page = context.GetValue(_page)
                    }),
                    "lockbox-history" or "workflow-history" => await HistoryAsync(client, context),
                    "definitions" => await client.ListDefinitionsAsync(),
                    "lockboxes" => await client.ListLockboxesAsync(context.GetValue(_page),
                        context.GetValue(_decision)),
                    "lockbox-status" => await client.LockboxStatusAsync(lockboxId, includeDefinition: SelectedFormat(context) == OutputFormat.Table),
                    "get" => await client.GetLockboxAsync(lockboxId),
                    "withdraw" => await client.WithdrawAsync(lockboxId),
                    "approve" or "deny" => await client.DecideAsync(lockboxId,
                        action == "approve",
                        context.GetValue(_reason) ?? string.Empty),
                    "workflow" => await ReadWorkflowStatusAsync(client, id, SelectedFormat(context)),
                    "callstack" => await client.CallstackAsync(id),
                    "apt-plan" => await ReadAptPlanAsync(client, id),
                    "filesystem-result" => await client.FilesystemResultAsync(id),
                    "trace" => await client.TraceAsync(id, context.GetValue(_skip), context.GetValue(_recursive)),
                    _ => throw new InvalidOperationException("Unsupported command.")
                };

            return response;
        }

        private static async Task<DmsResponse> ReadWorkflowStatusAsync(DmsApiClient client, Guid id, OutputFormat format)
        {
            var response = await client.GetWorkflowAsync(id);
            if (format != OutputFormat.Table) return response;

            var tree = await client.CallstackAsync(id);
            if (response.Data is not JObject selected || tree.Data is not JArray nodes)
                throw new ArgumentException("The Controller returned an invalid workflow status or callstack.");

            var descendants = new JArray(nodes.OfType<JObject>()
                .Where(node => node["Id"]?.ToObject<Guid>() != id));
            response.Data = new WorkflowStatusView(selected, descendants);
            return response;
        }

        private async Task<DmsResponse> WaitForSubmissionAsync(DmsApiClient client, DmsResponse response, ParseResult context)
        {
            var waitTimeout = context.GetValue(_waitTimeout);
            if (waitTimeout is < 5 or > 600)
                throw new ArgumentException("--wait-timeout must be between 5 and 600 seconds.");

            var receipt = (response.Data as JObject)?.ToObject<LockboxReceipt>();
            if (receipt == null) return response;

            if (receipt.WorkflowId == null)
            {
                context.InvocationConfiguration.Error.WriteLine(
                    $"Lockbox {receipt.LockboxId} requires approval before execution; not waiting.");
                return response;
            }

            var workflowId = receipt.WorkflowId.Value;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(waitTimeout);
            var delayMs = 500;
            var timedOut = true;

            while (true)
            {
                var status = await client.GetWorkflowAsync(workflowId);
                var state = (status.Data as JObject)?["State"]?.ToObject<RunState?>();
                if (state.HasValue && (state.Value.Terminal() || state.Value == RunState.NeedsVerification))
                {
                    timedOut = false;
                    break;
                }

                var remaining = deadline - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero) break;
                var sleep = remaining < TimeSpan.FromMilliseconds(delayMs)
                    ? remaining
                    : TimeSpan.FromMilliseconds(delayMs);
                await Task.Delay(sleep);
                delayMs = Math.Min(1000, delayMs + 250);
            }

            if (timedOut)
            {
                context.InvocationConfiguration.Error.WriteLine(
                    $"Timed out waiting {waitTimeout}s for workflow {workflowId}; check later with: dms workflow status {workflowId}");
            }

            return await ReadWorkflowStatusAsync(client, workflowId, SelectedFormat(context));
        }

        private bool ShouldWaitForOpenResult(ParseResult context) =>
            readResult != null && !context.GetValue(_showLockboxId);

        protected override void WriteResponse(ParseResult context, DmsResponse response, OutputFormat format, bool color, int width)
        {
            var output = context.InvocationConfiguration.Output;
            var error = context.InvocationConfiguration.Error;
            if (ShouldWaitForOpenResult(context) || action is "apt-plan" or "clickhouse-result")
                DmsOutputWriter.WriteResult(output, response.Data!, format, color, width);
            else if (action == "filesystem-result")
                DmsOutputWriter.WriteFilesystemResult(output, error,
                    ((JObject)response.Data!).ToObject<FilesystemListResult>()!, format, color, width);
            else if (response.Data is WorkflowStatusView status)
                DmsOutputWriter.WriteWorkflowStatus(output, status.Selected, status.Descendants, color, width);
            else
            {
                var verbose = action switch
                {
                    "approve" or "deny" or "withdraw" => context.GetValue(_verbose),
                    _ => true
                };
                DmsOutputWriter.Write(output, response, format, Callstack, color, width,
                    catalog: Catalog, audit: Audit, lockboxStatus: LockboxStatus, verbose: verbose,
                    history: History, lockboxHistory: LockboxHistory,
                    lockboxDetails: action is "lockboxes" or "get" or "approve" or "deny" or "withdraw",
                    controllerEndpoint: ControllerEndpoint);
                if (format == OutputFormat.Table && response.Data is JObject data)
                    WriteResultNextStep(output, data);
                if (action == "trace" && format is OutputFormat.Log or OutputFormat.Table &&
                    response.Data is JObject page)
                    DmsOutputWriter.WriteEmptyTraceHint(error, page, Guid.Parse(context.GetValue(_positionalId)!));
            }
        }

        private void WriteResultNextStep(TextWriter output, JObject data)
        {
            var workflow = action is "lockbox-status" or "approve" ? data["Definition"]?.Value<string>() : action;
            var directoryListing = workflow == OperationsWorkflows.FilesystemLs.Name;
            if (!IsSubmission && action is not ("lockbox-status" or "approve")) return;

            Guid? workflowId;
            if (IsSubmission && data.ToObject<LockboxReceipt>() is { } receipt)
            {
                workflowId = receipt.WorkflowId;
                if (workflowId == null)
                {
                    output.WriteLine();
                    output.WriteLine("Check approval status with this command.");
                    output.WriteLine($"  dms lockbox status {receipt.LockboxId}");
                    return;
                }
            }
            else if (action is "lockbox-status" or "approve" &&
                     data["Decision"]?.Value<int>() == (int)DecisionState.Approved &&
                     Guid.TryParse(data["WorkflowId"]?.ToString(), out var approvedWorkflowId))
                workflowId = approvedWorkflowId;
            else
                return;

            output.WriteLine();
            output.WriteLine(directoryListing
                ? "View the directory listing after execution. Requires Read DMS operations."
                : "Check execution status and available workflow results. Requires Read DMS operations.");
            output.WriteLine($"  dms workflow {(directoryListing ? "result" : "status")} {workflowId}");
        }

        private async Task<DmsResponse> ReadOpenResultAsync(DmsApiClient client, DmsResponse response, Guid requestId,
            ParseResult context)
        {
            var receipt = (response.Data as JObject)?.ToObject<LockboxReceipt>()
                ?? throw new ArgumentException("The Controller returned no Lockbox receipt.");
            var approvalUrl = receipt.ApprovalUrl ?? (ControllerEndpoint != null ? receipt.LockboxId.ApprovalUrl(ControllerEndpoint) : null);
            var workflowId = receipt.WorkflowId ?? throw new ArgumentException(
                approvalUrl != null
                    ? $"Lockbox {receipt.LockboxId} requires approval before execution. Share this link with an approver: {approvalUrl}"
                    : $"Lockbox {receipt.LockboxId} has no approved execution. Check its status before submitting a new request.");
            try
            {
                if (WorkflowMetadata.FindDeclaredPolicy(action)?.DedicatedResultChannel == DedicatedResultChannel.ClickHouse)
                {
                    var (clickHouse, result) = await ReadClickHouseResultAsync(client, receipt.LockboxId, context.InvocationConfiguration.Error);
                    clickHouse.Data = ClickHouseOutput(result);
                    return clickHouse;
                }
                var reply = await client.WaitForOpenResultAsync(receipt.LockboxId);
                var run = (reply.Data as JObject)?.ToObject<OpenWorkflowResult>();
                if (run == null || run.WorkflowId != workflowId)
                    throw new ArgumentException("The Controller returned an unexpected workflow result.");
                if (run.State is RunState.Succeeded or RunState.Warning)
                {
                    var payload = run.Result?.Trim();
                    var result = payload is null or "" or "null" ? null : readResult!(payload);
                    if (run.State == RunState.Warning)
                        context.InvocationConfiguration.Error.WriteLine($"Warning: Workflow {workflowId} reported warnings.");
                    reply.Data = result is null or EmptyResult
                        ? new { run.WorkflowId, State = run.State.ToString() }
                        : result;
                    return reply;
                }

                if (run.State.Terminal() || run.State == RunState.NeedsVerification)
                    throw new ArgumentException($"Workflow state is {run.State}.");
                throw new ArgumentException($"Timed out waiting for the result. Workflow state: {run.State}.");
            }
            catch
            {
                context.InvocationConfiguration.Error.WriteLine(
                    $"Lockbox {receipt.LockboxId}, Workflow {workflowId}. Retry the same request with --request-id {requestId}.");
                throw;
            }
        }
    }
}
