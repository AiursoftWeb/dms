# All Workflows

[Discover workflows and permissions](workflow-discovery.md) · [CLI and Agent setup](cli-and-agent.md) · [Operation options](operations.md)

Each row shows the workflow ID you will see in execution history, how it starts, its schedule in UTC, and what it does. DMS has 176 requestable entries in this catalog and 10 scheduled or internal entries, including the Controller’s dispatch workflow.

Enter a CLI command with `--help` to see its options. Workflow requests generally need a reason and, where applicable, a machine target. The `Open` inventory workflow uses the **Run open workflows** permission. For other risk levels, request, automatic approval, and manual approval are separate role permissions. Self-approval requires its own permission. Internal and scheduled entries show their registered risk and run through their parent or schedule. See [Role permissions](permissions.md).

Run `dms operation list-definitions` to check the public definitions and your permissions on the Controller you use. Installed Agents must support the applicable workflow version. Review **Workflow history** for actual scheduled executions. A dash in the schedule column means the workflow has no independent schedule.

| Workflow | ID | How to trigger | Schedule (UTC) | Behavior |
| --- | --- | --- | --- | --- |
| Add a machine | `cluster.add-machine` | `dms machine add` (Medium) | — | Adds an inventory record. An Agent enrollment can submit the same workflow and associates the approved machine with that enrollment. |
| List personal artifacts | `cluster.artifact.ls` | `dms artifact ls` (Open) | — | Lists unexpired artifacts uploaded by or exported for the requester, ordered newest first. Run open workflows permission automatically approves the Lockbox request. |
| Disable a machine | `cluster.disable-machine` | `dms machine disable` (Medium) | — | Marks a machine disabled in the Controller inventory, disconnects its active Agent session, cancels its unstarted tasks, and marks in-progress tasks `NeedsVerification`. |
| Summarize fleet disk usage | `cluster.disk-usage` | `dms machine disk-usage` (Safe) | — | Calls the disk-usage child on each selected machine and aggregates filesystem capacity, usage, and partial results. |
| Re-enable a machine | `cluster.enable-machine` | `dms machine enable` (Medium) | — | Clears the disabled state of a previously disabled machine in the Controller inventory so its Agent can reconnect and receive work. |
| List managed machines | `cluster.get-machines` | `dms machine list` (Open) | — | Returns the Controller inventory with machine names, IDs, Agent versions, and last-seen timestamps. Run open workflows permission automatically approves the Lockbox request. |
| Dispatch approved machine work | `cluster.machine-batch` | Controller creates the root after a Machine workflow request is approved | — | Creates one child run per approved target. The Lockbox binds the requested definition, version, parameters, and targets. |
| Cancel a workflow | `operation.kill-workflow` | `dms operation kill-workflow` (Medium) | — | Requests cancellation of an existing workflow and its descendants. Effects already applied stay in place. |
| Scheduled Agent health check | `machine.agent.scheduled-status` | Agent schedule and startup (Safe) | Every 5 minutes and at Agent startup | Calls the Agent status workflow and records the Agent identity, version, and task and event backlog. |
| Scheduled Agent upgrade | `machine.agent.scheduled-upgrade` | Agent schedule on every managed machine (High) | 00:00, 08:00, and 16:00 daily | Checks for a newer Controller release. Waits for other workflows to exit and for 10 seconds of continuous idle time before upgrading. Catches up the latest missed occurrence. |
| Inspect Agent status | `machine.agent.status` | `dms machine agent status` (Safe) | — | Check Agent version, connection identity, and pending events. |
| Upgrade an Agent | `machine.agent.upgrade` | `dms machine agent upgrade` (Medium) | — | Installs the Controller-selected Agent release. The workflow checks that the upgraded Agent reconnects. |
| Inspect FRPS | `machine.frps.status` | `dms machine frps status` (Low) | — | Reports installed and running versions, systemd state, local listeners, and recent journal counts. |
| Deploy FRPS | `machine.frps.deploy` | `dms machine frps deploy` (VeryHigh) | — | Installs or upgrades FRPS on one Linux host. A fresh installation requires a token; an empty token preserves existing authentication. |
| Inspect APT packages | `machine.apt.inspect` | `dms machine apt inspect` (Low) | — | Show installed packages and available APT updates. |
| Install APT packages | `machine.apt.install` | `dms machine apt install` (Medium) | — | Install the requested APT packages. |
| Upgrade APT packages | `machine.apt.upgrade` | `dms machine apt upgrade` (Medium) | — | Upgrade the specified installed APT packages. |
| Refresh APT indexes | `machine.apt.update` | `dms machine apt update` (Medium) | — | Refresh each target's package indexes. Any source error fails that target. |
| Preview APT maintenance | `machine.apt.plan` | `dms machine apt upgrade-all --dry-run` or `dms machine apt autoremove --dry-run` (Low) | — | Record each target's package actions using its existing indexes. |
| Upgrade available APT packages | `machine.apt.upgrade-all` | `dms machine apt upgrade-all --plan` (Medium) | — | Upgrade the reviewed per-machine packages and any approved new dependencies without removals. |
| Remove unused APT packages | `machine.apt.autoremove` | `dms machine apt autoremove --plan` (Medium) | — | Remove the reviewed unused packages. `--purge` also removes their package configuration files. |
| Audit Box secret expiration | `machine.box.audit-secret-expiry` | `dms machine box audit-secrets` (Low) | — | Scans Box `.env.prod` `# @dms` expiration metadata comments and reports expired, expiring, invalid, or unannotated keys without reading secret values. |
| Configure Box Git access | `machine.box.configure-git` | `dms machine box set-git-ssh-identity` (Medium) | — | Configures which existing SSH identity file and known-hosts file Box uses for Git pulls. |
| Update a Box checkout | `machine.box.update-only` | `dms machine box update-only` (Medium) | — | Fast-forwards the checkout and reports the previous and current commits. |
| Deploy a Box | `machine.box.deploy` | `dms machine box deploy` (High) | — | Updates the Box checkout and deploys from the selected stage onward. The service filter can limit the deployment. |
| Deploy one Box stack | `machine.box.deploy-stack` | `dms machine box deploy-stack` (Medium) | — | Renders one named stack's Compose template in memory with Box `.env` and `.env.prod` secrets and deploys it via `docker stack deploy` (default `--resolve-image changed`), then verifies Swarm service rollout convergence so `paused`, rollback, or newly rejected/failed tasks fail instead of reporting green success. |
| Reveal one Box secret value | `machine.box.get-secret-raw` | `dms machine box get-secret-raw` (VeryHigh, independent approval) | — | Transfers one raw `.env.prod` secret value once over an encrypted channel to the requester after independent approval by another user, without persisting the value in Lockbox, audit, or trace logs. |
| Inspect one Box secret summary | `machine.box.get-secret-summary` | `dms machine box get-secret-summary` (Low) | — | Reports the configuration state, fingerprint, and `# @dms` expiration metadata of one `.env.prod` key without revealing its raw value. |
| Inspect a Box checkout | `machine.box.inspect` | `dms machine box inspect` (Low) | — | Produces a structured report of Box Git status, stages, stacks, Swarm running stacks, service replica health, and secrets inventory. |
| List Box secret keys | `machine.box.list-secret` | `dms machine box list-secret` (Low) | — | Lists `.env.prod` key names, configuration state, and expiration metadata on one machine without revealing raw secret values. |
| Refresh images with Box Puller | `machine.box.puller.force-update` | `dms machine box puller force-update` (Medium) | — | Refreshes a selected image or the configured image set through the specified Box Puller. |
| Scheduled Box secret expiration audit | `machine.box.scheduled-secret-expiry-audit` | Agent schedule on every managed machine (Low) | 01:00 daily | Calls `machine.box.audit-secret-expiry` to scan Box `.env.prod` expiration metadata without reading secret values. Catches up the latest missed occurrence. |
| Set a Box secret | `machine.box.set-secret` | `dms machine box set-secret` (VeryHigh) | — | Confidentially updates one `.env.prod` key and its required `# @dms` expiration metadata via one-time encrypted transfer without recording the secret value in Lockbox, audit, or trace logs. |
| Update Box secret metadata | `machine.box.set-secret-metadata` | `dms machine box set-secret-meta` (Medium) | — | Updates `# @dms` expiration metadata comments in `.env.prod` for one or more existing keys without reading or changing secret values. |
| Ban IP/CIDR in Clean Traffic | `machine.clean-traffic.ban` | `dms machine clean-traffic ban` (Medium) | — | Adds a public IPv4/IPv6 address or canonical CIDR to the matching Clean Traffic ipset (`ufw-blocklist-ipsum` or `ufw-blocklist-ipsum-ipv6`), records audit metadata in `/var/lib/aiursoft-dms-clean-traffic/entries.json`, verifies via read-back (`ipset test` + counter baseline), checks active established sockets, and optionally terminates them with bounded `ss -K` (`--kill-existing`). |
| Flush Clean Traffic blocklists | `machine.clean-traffic.flush` | `dms machine clean-traffic flush` (High) | — | Flushes Clean Traffic IPv4, IPv6, or all blocklist sets on a single machine using standard README commands (`ipset flush` or `/etc/ufw/after.init flush-all`), requires explicit `--confirm`, updates the machine ledger, and verifies 0 remaining entries. |
| List Clean Traffic blocklist entries | `machine.clean-traffic.list` | `dms machine clean-traffic list` (Low) | — | Lists members of Clean Traffic IPv4/IPv6 ipsets enriched with local ledger audit metadata (`manual` vs `upstream`, added-by, reason, incident), bounded by `--limit` and filterable by `--family`, `--contains`, and `--source`. |
| Refresh Clean Traffic blocklists | `machine.clean-traffic.refresh` | `dms machine clean-traffic refresh` (Medium) | — | Executes `/etc/cron.daily/auto-blacklist-update`, reports IPv4/IPv6 entry count changes, reconciles active manual ledger entries against the refreshed sets, and warns explicitly if any manual entries were cleared. |
| Inspect Clean Traffic status | `machine.clean-traffic.status` | `dms machine clean-traffic status` (Low) | — | Reports Clean Traffic installation state, active IPv4/IPv6 ipset counts, firewall hit counters, rule attachments, recent block logs, and any drifted manual ledger entries. |
| Test IP against Clean Traffic blocklist | `machine.clean-traffic.test` | `dms machine clean-traffic test` (Low) | — | Tests whether a single IPv4 or IPv6 address is currently matched by Clean Traffic ipset and surfaces any matching local ledger records. |
| Unban IP/CIDR in Clean Traffic | `machine.clean-traffic.unban` | `dms machine clean-traffic unban` (High) | — | Removes an IPv4/IPv6 address or canonical CIDR from the matching Clean Traffic ipset, records removal in the local ledger, and verifies via read-back (warning if another broader CIDR still covers the address). |
| Find a ClickHouse container | `machine.clickhouse.find-container` | `dms machine clickhouse find-container` (Open) | — | Find the unique running ClickHouse server container on the target machine. |
| List ClickHouse databases | `machine.clickhouse.list-databases` | `dms machine clickhouse list-databases` (Open) | — | List databases visible to the local read account. |
| List ClickHouse tables | `machine.clickhouse.list-tables` | `dms machine clickhouse list-tables` (Open) | — | List visible tables in one database. |
| Describe a ClickHouse table | `machine.clickhouse.describe-table` | `dms machine clickhouse describe-table` (Open) | — | Display column names and types. |
| Investigate ClickHouse | `machine.clickhouse.query` | `dms machine clickhouse sql` (Low) | — | Run one bounded read-only statement and return its rows to the requester. |
| Change ClickHouse data or columns | `machine.clickhouse.execute` | `dms machine clickhouse sql` (High) | — | Apply an approved write to the frozen local container. |
| Describe a database table | `machine.database.describe-table` | `dms machine database describe-table` (Low) | — | Show a database table's columns and types. |
| Inspect database activity | `machine.database.diagnostics` | `dms machine database diagnostics` (Low) | — | Inspect a database's active queries, connections, and resource usage. |
| Discover database services | `machine.database.discover` | `dms machine database discover` (Low) | — | Find local MySQL/MariaDB/PostgreSQL containers (with Swarm service/stack labels and default database metadata, never password values) and configured connection profiles. |
| Execute SQL from a file | `machine.database.execute-sql` | `dms machine database execute-sql` (High) | — | Runs approved SQL from a file against a configured writable connection or local database container (`--container`). The file can contain writes or schema changes. |
| List databases | `machine.database.list-databases` | `dms machine database list-databases` (Low) | — | List databases available through a configured connection or local database container (`--container`). |
| List tables | `machine.database.list-tables` | `dms machine database list-tables` (Low) | — | List tables in the specified database. |
| Query SQL from a file | `machine.database.query-sql` | `dms machine database query-sql` (Low) | — | Runs read-only SQL from a local file through a configured read-only database connection or local database container (`--container`) in a read-only transaction with bounded output. |
| Query table rows | `machine.database.query-table` | `dms machine database query-table` (Low) | — | Read selected table columns with optional filters and sorting. |
| Upsert a database row | `machine.database.upsert` | `dms machine database upsert` (High) | — | Inserts or updates one row with structured typed columns. Optional `--secret-column` values use encrypted one-time transfer and never enter Lockbox, audit, or trace logs. |
| Diagnose Docker startup | `machine.docker.diagnose-startup` | `dms machine docker diagnose-startup` (Low) | — | Gather a container's state, recent logs, and startup events. |
| Read Docker events | `machine.docker.events` | `dms machine docker events` (Low) | — | Read recent Docker events for a container. |
| Run a command in Docker | `machine.docker.exec` | `dms machine docker exec` (High) | — | Runs an approved executable and arguments inside the selected Docker container. |
| Copy files out of a container | `machine.docker.filesystem.cp-from` | `dms machine docker filesystem cp-from` (VeryHigh) | — | Copy a file or directory from a container to its host. |
| Copy files into a container | `machine.docker.filesystem.cp-to` | `dms machine docker filesystem cp-to` (VeryHigh) | — | Copy a file or directory from the host into a container. |
| Export public container files | `machine.docker.filesystem.export` | `dms machine docker filesystem export` (Low) | — | Exports a container file or directory readable by other users as a downloadable artifact, refusing restricted (`0600`/`0700`) paths or mount sources and Box `.env.prod`. |
| Export container files with Agent privileges | `machine.docker.filesystem.export-as-root` | `dms machine docker filesystem export-as-root` (VeryHigh, independent approval) | — | Exports a container file or directory using the Agent's privileges after independent approval by another user, while refusing symbolic links and Box `.env.prod` mount sources. |
| Prune unused Docker images | `machine.docker.image.prune` | `dms machine docker image prune` (Medium) | — | Removes dangling (`<none>`) images by default, or all unused images with `--all` and optional `--until` age/timestamp filter, without touching containers or volumes. |
| Inspect a Docker container | `machine.docker.inspect` | `dms machine docker inspect` (Low) | — | Show container image, state, health, and mounts. |
| Kill a Docker container | `machine.docker.kill` | `dms machine docker kill` (Medium) | — | Send SIGKILL to a running Docker container. |
| Read Docker logs | `machine.docker.logs` | `dms machine docker logs` (Low) | — | Read recent stdout and stderr from a Docker container. |
| List Docker containers | `machine.docker.ps` | `dms machine docker ps` (Low) | — | List Docker containers and their full IDs. |
| Restart a Docker container | `machine.docker.restart` | `dms machine docker restart` (Medium) | — | Restart a standalone container. |
| Start a Docker container | `machine.docker.start` | `dms machine docker start` (Medium) | — | Start an existing standalone container. |
| Sample Docker resource usage | `machine.docker.stats-sample` | `dms machine docker stats-sample` (Low) | — | Sample Docker container CPU, memory, and I/O usage. |
| Stop a Docker container | `machine.docker.stop` | `dms machine docker stop` (Medium) | — | Gracefully stop a standalone container. |
| Inspect Docker storage usage | `machine.docker.system.df` | `dms machine docker system df` (Low) | — | Show disk space used by Docker images, containers, volumes, and build cache. |
| Read the start of a public file | `machine.filesystem.cat` | `dms machine filesystem cat` (Low) | — | Read the first lines of a file readable by other users. |
| Read the start of a file with Agent privileges | `machine.filesystem.cat-as-root` | `dms machine filesystem cat-as-root` (VeryHigh) | — | Read the first lines of a file using the Agent's privileges. |
| Copy files | `machine.filesystem.cp` | `dms machine filesystem cp` (VeryHigh) | — | Copy a file or directory on the same machine. |
| Collect machine disk usage | `machine.filesystem.disk-usage` | Fleet disk-usage workflow (Safe) | — | Collects filesystem capacity and usage for one machine and returns its observations to the fleet disk-usage workflow. |
| Measure directory disk usage | `machine.filesystem.du` | `dms machine filesystem du` (Low) | — | Measure disk usage under a directory. |
| Download public files | `machine.filesystem.download` | `dms machine filesystem download` (Low) | — | Export and download files readable by other users to the local machine. |
| Download files with Agent privileges | `machine.filesystem.download-as-root` | `dms machine filesystem download-as-root` (VeryHigh) | — | Export and download files using the Agent's privileges to the local machine. |
| Export machine files | `machine.filesystem.export` | `dms machine filesystem export` (Low) | — | Packages an approved path readable by other users as an authorized downloadable artifact. |
| Find files | `machine.filesystem.find` | `dms machine filesystem find` (Low) | — | Find files by name, size, or modification time. |
| Import a file artifact | `machine.filesystem.import` | `dms machine filesystem import` (VeryHigh) | — | Writes the approved artifact to the destination path. Overwrite must be explicitly requested. |
| List directory entries | `machine.filesystem.ls` | `dms machine filesystem ls` (Low) | — | List files and directories under a path. |
| Create a directory | `machine.filesystem.mkdir` | `dms machine filesystem mkdir` (Medium) | — | Create a directory on a machine with optional octal/decimal `--mode`, `--uid`, and `--gid` applied only to newly created directories. |
| Prepare a Swarm volume directory | `machine.filesystem.prepare-volume-dir` | `dms machine filesystem prepare-volume-dir` (Medium) | — | Idempotently creates a data subdirectory under `/swarm-vol/` (excluding `boxfor*` and hidden directories) and ensures its mode and ownership. |
| Move or rename files | `machine.filesystem.mv` | `dms machine filesystem mv` (VeryHigh) | — | Move or rename a file or directory on the same machine. |
| Remove a file or directory | `machine.filesystem.rm` | `dms machine filesystem rm` (Medium) | — | Permanently removes the approved path. Directory recursion requires an explicit request. |
| Inspect file metadata | `machine.filesystem.stat` | `dms machine filesystem stat` (Low) | — | Read a file's type, size, ownership, permissions, and timestamps. |
| Read the end of a public file | `machine.filesystem.tail` | `dms machine filesystem tail` (Low) | — | Read the last lines of a file readable by other users. |
| Read the end of a file with Agent privileges | `machine.filesystem.tail-as-root` | `dms machine filesystem tail-as-root` (VeryHigh) | — | Read the last lines of a file using the Agent's privileges. |
| Audit bcache settings | `machine.layout.bcache-audit` | `dms machine layout bcache-audit` (Low) | — | Compare the machine's bcache configuration with a baseline. |
| Flush bcache dirty data | `machine.layout.bcache-flush` | `dms machine layout bcache-flush` (Medium) | — | Drains dirty bcache writeback data with optional writethrough switch and temporary pacing boost, restoring temporary settings when finished or timed out. |
| Inspect bcache | `machine.layout.bcache-info` | `dms machine layout bcache-info` (Low) | — | Inspects full bcache topology (cache sets, cache devices, backing devices, holders, mounts, optional superblocks), sysfs parameters, windowed stats, and exports `bcache-info.json` artifact when requested or over 8 KB. |
| Tune bcache runtime parameters | `machine.layout.bcache-tune` | `dms machine layout bcache-tune` (Medium) | — | Updates whitelisted reversible bcache sysfs parameters on a backing device, cache set, or cache device slot with preflight checks and before/after readback. |
| Inspect filesystem capacity | `machine.layout.df` | `dms machine layout df` (Safe) | — | Show used and available space on mounted filesystems. |
| Inspect disk partition tables | `machine.layout.fdisk-query` | `dms machine layout fdisk-query` (Safe) | — | Read partition tables and disk geometry. |
| Inspect inode usage | `machine.layout.inodes` | `dms machine layout inodes` (Safe) | — | Show used and available inodes on mounted filesystems. |
| List block devices | `machine.layout.lsblk` | `dms machine layout lsblk` (Safe) | — | List disks, partitions, and their filesystems. |
| List mounted filesystems | `machine.layout.mounts` | `dms machine layout mounts` (Low) | — | Show mounted filesystems, sources, and mount options. |
| Find open deleted files | `machine.layout.open-deleted` | `dms machine layout open-deleted` (Low) | — | Find deleted files that processes still hold open. |
| Read SMART data | `machine.layout.smart` | `dms machine layout smart` (Low) | — | Read a disk's SMART health and error information. |
| Run a short SMART self-test | `machine.layout.smart-test` | `dms machine layout smart-test` (Low) | — | Starts a short SMART self-test and polls for completion within the requested wait budget. |
| Upsert a Mailcow folder rule | `machine.mailcow.folder-rule` | `dms machine mailcow folder-rule` (Medium) | — | Creates and subscribes a Mailcow folder when requested, upserts an idempotent Sieve routing rule matching exact sender(s) and/or subject substring(s), validates with `sievec` and `sieve-test`, activates it with SHA-256 concurrency checking, and optionally moves existing matching messages. |
| Inspect Mailcow messages by sender | `machine.mailcow.inspect-sender` | `dms machine mailcow inspect-sender` (Low) | — | Inspects Mailcow message headers, SPF/DKIM/DMARC authentication results, folder counts, and sanitized link targets for a sender without fetching external URLs or returning raw bodies. |
| Mark Mailcow sender as junk | `machine.mailcow.mark-as-junk` | `dms machine mailcow mark-as-junk` (Medium). Alias `block-sender` | — | Adds exact sender address(es) to a Mailcow Sieve archive/junk rule, verifies the candidate script with `sievec` and `sieve-test`, activates it with SHA-256 concurrency checking, and optionally moves exact-matching existing messages. |
| Read Mailcow Sieve script | `machine.mailcow.sieve-get` | `dms machine mailcow sieve-get` (Low) | — | Reads a Mailcow mailbox's folder list, Sieve script names, active script SHA-256, content, and sender-rule summary. |
| Unmark Mailcow junk sender | `machine.mailcow.unmark-junk` | `dms machine mailcow unmark-junk` (Medium). Alias `unblock-sender` | — | Removes exact sender address(es) from a Mailcow Sieve archive/junk rule, validates with `sievec` and `sieve-test`, activates it with SHA-256 concurrency checking, and optionally restores matching messages. |
| Resolve a DNS name | `machine.networking.dns-query` | `dms machine networking dns-query` (Low) | — | Resolve a hostname from the selected machine. |
| Inspect firewall rules | `machine.networking.firewall-info` | `dms machine networking firewall-info` (Low) | — | Read firewall rules and packet counters. |
| Inspect network interfaces | `machine.networking.interfaces` | `dms machine networking interfaces` (Low) | — | Show network interfaces, addresses, and link counters. |
| Probe network connectivity | `machine.networking.probe` | `dms machine networking probe` (Low) | — | Tests TCP reachability from the selected machine and optionally reads the HTTP response status. |
| Inspect routes | `machine.networking.routes` | `dms machine networking routes` (Low) | — | Show routing tables and policy routing rules. |
| Inspect network sockets | `machine.networking.sockets` | `dms machine networking sockets` (Low) | — | Show listening sockets, connections, and their processes. |
| Check endpoint TLS | `machine.networking.tls-check` | `dms machine networking tls-check` (Low) | — | Check an endpoint's TLS handshake and certificate. |
| Sample network traffic | `machine.networking.traffic-sample` | `dms machine networking traffic-sample` (Low) | — | Samples interface counters and connection metadata. |
| Inspect NVIDIA drivers | `machine.nvidia.driver-info` | `dms machine nvidia driver-info` (Low) | — | Check NVIDIA driver, CUDA, and container runtime information. |
| Read NVIDIA errors | `machine.nvidia.errors` | `dms machine nvidia errors` (Low) | — | Read NVIDIA driver and GPU error events. |
| Inspect NVIDIA GPU overview | `machine.nvidia.overview` | `dms machine nvidia overview` (Low) | — | Show NVIDIA GPUs, driver, memory, active processes, and topology in one trace. |
| List NVIDIA GPU processes | `machine.nvidia.processes` | `dms machine nvidia processes` (Low) | — | List processes using NVIDIA GPUs. |
| Sample NVIDIA GPU usage | `machine.nvidia.sample` | `dms machine nvidia sample` (Low) | — | Sample NVIDIA GPU utilization and memory over time. |
| Inspect NVIDIA GPU status | `machine.nvidia.smi` | `dms machine nvidia smi` (Safe) | — | Show NVIDIA GPU usage, memory, temperature, and power. |
| Inspect NVIDIA GPU topology | `machine.nvidia.topology` | `dms machine nvidia topology` (Low) | — | Show NVIDIA GPU interconnects and topology. |
| Find blocked processes | `machine.performance.blocked-processes` | `dms machine performance blocked-processes` (Low) | — | Find processes blocked in uninterruptible sleep. |
| Sample CPU activity | `machine.performance.cpu-sample` | `dms machine performance cpu-sample` (Low) | — | Sample CPU utilization, I/O wait, and steal time by core. |
| Sample system activity | `machine.performance.dstat-sample` | `dms machine performance dstat-sample` (Low) | — | Sample CPU, memory, disk, and network activity together. |
| Discover performance archives | `machine.performance.history-sources` | `dms machine performance history-sources` (Low) | — | Find historical performance data and archive IDs. |
| Read CPU history | `machine.performance.history.cpu` | `dms machine performance history cpu` (Low) | — | Read recorded CPU utilization. |
| Read disk I/O history | `machine.performance.history.disk` | `dms machine performance history disk` (Low) | — | Read recorded block-device I/O. |
| Read load history | `machine.performance.history.load` | `dms machine performance history load` (Low) | — | Read recorded system load averages. |
| Read memory and swap history | `machine.performance.history.memory` | `dms machine performance history memory` (Low) | — | Read recorded memory and swap usage. |
| Read network history | `machine.performance.history.network` | `dms machine performance history network` (Low) | — | Read recorded network interface activity. |
| Inspect machine performance | `machine.performance.info` | `dms machine performance info` (Safe) | — | Show a machine's CPU, memory, and load snapshot. |
| Sample block-device I/O | `machine.performance.io-sample` | `dms machine performance io-sample` (Low) | — | Sample block-device I/O over time. |
| Inspect process memory | `machine.performance.memory-breakdown` | `dms machine performance memory-breakdown` (Low) | — | Break down RAM, swap, and memory usage by process. |
| Read OOM history | `machine.performance.oom-history` | `dms machine performance oom-history` (Low) | — | Find recent out-of-memory and OOM-kill events. |
| Read Performance Co-Pilot history | `machine.performance.pcp-history` | `dms machine performance pcp-history` (Low) | — | Read selected metrics from a Performance Co-Pilot archive. |
| Read resource pressure | `machine.performance.pressure` | `dms machine performance pressure` (Safe) | — | Read CPU, memory, and I/O stall metrics. |
| List resource usage by process | `machine.performance.processes` | `dms machine performance processes` (Low) | — | List processes sorted by CPU, memory, or process ID. |
| Audit local accounts | `machine.security.accounts-audit` | `dms machine security accounts-audit` (Low) | — | Reads login accounts, privileged groups, sudo rules, and authorized-key file metadata. |
| Apply the security baseline | `machine.security.apply-baseline` | Agent schedule. Application requires a matching Controller policy. (High) | Daily at 03:00 UTC | Fetches the target machine’s policy from the Controller. On included machines, it closes ordinary SSH when no lease remains and preserves valid leases. The policy can also install Fail2ban and set UFW. UFW changes wait while a lease is present. |
| Read authentication events | `machine.security.auth-events` | `dms machine security auth-events` (Low) | — | Read recent login, authentication, and privilege events. |
| Audit the security baseline | `machine.security.baseline-audit` | `dms machine security baseline-audit` (Low) | — | Collects SSH, Secure Boot, encryption, Fail2ban, Clean Traffic, and firewall evidence. It compares observations with a versioned baseline when supplied. |
| Inspect Clean Traffic | `machine.security.clean-traffic-status` | `dms machine security clean-traffic-status` (Low) | — | Check Clean Traffic service status and recent activity. |
| Inspect disk encryption | `machine.security.disk-encryption` | `dms machine security disk-encryption` (Low) | — | Show encryption status for disks and mounted filesystems. |
| Inspect Fail2ban | `machine.security.fail2ban-status` | `dms machine security fail2ban-status` (Low) | — | Check Fail2ban status, jails, and active bans. |
| Check Secure Boot | `machine.security.secure-boot` | `dms machine security secure-boot` (Safe) | — | Check whether UEFI Secure Boot is enabled. |
| Audit SSH configuration | `machine.security.ssh-audit` | `dms machine security ssh-audit` (Low) | — | Reads effective OpenSSH settings for a specified user, client address, and host in a local configuration check. |
| Fetch SOAP contract | `machine.soap.fetch-wsdl` | `dms machine soap fetch-wsdl` (Low) | — | Saves the registered WSDL and allowlisted imports as a private contract artifact. |
| Inspect SOAP contract | `cluster.soap.inspect-wsdl` | `dms soap inspect-wsdl` (Low) | — | Reports operations, namespaces, and request/response fields and types without network access. |
| Compare SOAP contracts | `cluster.soap.diff-wsdl` | `dms soap diff-wsdl` (Low) | — | Shows operation and field changes including types and requiredness. |
| Query a SOAP service | `machine.soap.query` | `dms machine soap query` (Low) | — | Calls a registered read-only operation once and saves a redacted response artifact. |
| Validate stored XML | `cluster.xml.validate` | `dms xml validate` (Low) | — | Validates an XML artifact against an XSD offline. |
| Assert a stored XML field | `cluster.xml.assert-field` | `dms xml assert-field` (Low) | — | Checks a field path and distinguishes missing, nil, empty and nonempty values. |
| Call a SOAP test endpoint | `machine.soap.call-test` | `dms machine soap call-test` (High, manual approval) | — | Calls a registered test operation once and records its response. |
| Disable SSH | `machine.ssh.disable` | `dms machine ssh disable` (Medium) | — | Masks and stops the system SSH service and socket. An existing DMS lease is revoked immediately, with its sessions stopped and its temporary account and access removed. |
| Reconcile SSH leases | `machine.ssh.reconcile-lease` | Agent schedule and startup (Medium) | Every 5 minutes and at Agent startup | Reclaims expired or invalid SSH leases on the Agent. Valid leases remain active. Without a lease, the existing SSH state is preserved. |
| Open a temporary SSH lease | `machine.ssh.temp-allow-ssh` | `dms machine ssh temp-allow-ssh` (VeryHigh) | — | Opens a temporary account with the requester’s verified personal keys after managed closure is established. Use `--key-id` to select one. One lease per machine, 30 minutes by default, 30–270 minutes supported. Sudo is opt-in. |
| Summarize Swarm service env | `machine.swarm.service.env-summary` | `dms machine swarm service env-summary` (Low) | — | Show a Swarm service's spec and running task environment variables with sensitive values redacted (`[redacted len=N]`). |
| Inspect a Swarm service | `machine.swarm.service.inspect` | `dms machine swarm service inspect` (Low) | — | Show a Swarm service's configuration and current version. |
| List Swarm services | `machine.swarm.service.list` | `dms machine swarm service list` (Low) | — | List Swarm services, images, and replica counts. |
| Read Swarm service logs | `machine.swarm.service.logs` | `dms machine swarm service logs` (Low) | — | Read recent logs from a Swarm service. |
| List Swarm service tasks | `machine.swarm.service.ps` | `dms machine swarm service ps` (Low) | — | Show Swarm service tasks, assigned nodes, and scheduling errors. |
| Rolling-restart a Swarm service | `machine.swarm.service.rolling-restart` | `dms machine swarm service rolling-restart` (Medium) | — | Increments `TaskTemplate.ForceUpdate` to trigger a same-image rolling restart and waits for convergence; blocks `stop-first` services unless `--allow-downtime` is set. |
| Roll back a Swarm service | `machine.swarm.service.rollback` | `dms machine swarm service rollback` (Medium) | — | Rolls back the selected service to its previous spec after checking the expected service version and approved Swarm nodes. |
| Start a Swarm service | `machine.swarm.service.start` | `dms machine swarm service start` (Medium) | — | Scales a replicated Swarm service to the requested replica count after checking the service version and approved nodes. |
| Stop a Swarm service | `machine.swarm.service.stop` | `dms machine swarm service stop` (Medium) | — | Scales a replicated Swarm service to zero after checking the service version and approved nodes. |
| Update a Swarm service | `machine.swarm.service.update` | `dms machine swarm service update` (High) | — | Updates a replicated Swarm service to an approved image after checking the service version and approved nodes. |
| Inspect Swarm rollout status | `machine.swarm.service.update-status` | `dms machine swarm service rollout-status` (Low). Alias `update-status` | — | Check a Swarm rollout's image, replicas, and task state. |
| Run an uploaded script | `machine.system.execute-script` | `dms machine system execute-script` (High) | — | Runs the approved Bash or Python file within the workflow’s time limit. |
| Inspect operating system information | `machine.system.info` | `dms machine system info` (Safe) | — | Show operating system, kernel, architecture, and time settings. |
| Read the system journal | `machine.system.journal` | `dms machine system journal` (Low) | — | Read systemd journal entries by unit, boot, or priority. |
| Vacuum systemd journal logs | `machine.system.journal-vacuum` | `dms machine system journal-vacuum` (Medium) | — | Rotates active journals by default (disable with `--no-rotate`) and vacuums archived systemd journal files down to the approved `--vacuum-size`, `--vacuum-time`, or `--vacuum-files` retention limit. |
| Read kernel events | `machine.system.kernel-events` | `dms machine system kernel-events` (Low) | — | Read kernel events with time, boot, and category filters. |
| Reboot a machine | `machine.system.reboot` | `dms machine system reboot` (Medium) | — | Requests a machine reboot and verifies that the Agent reconnects after the boot changes. |
| Shut down and power off a machine | `machine.system.poweroff` | `dms machine system poweroff` (Medium). Alias `shutdown` | — | Schedules a machine poweroff with a countdown and shuts down the system. |
| List host timers and cron jobs | `machine.system.timers` | `dms machine system timers` (Low) | — | Lists host systemd timers, world-readable system cron schedules (`/etc/crontab`, `/etc/anacrontab`, `/etc/cron.d/*`), and metadata-only summaries for private user crontabs (`/var/spool/cron/crontabs/*`) without returning their contents. |
| Inspect system uptime | `machine.system.uptime` | `dms machine system uptime` (Safe) | — | Show how long the machine has been running and its boot ID. |
| List systemd services | `machine.systemctl.list` | `dms machine systemctl list` (Low) | — | List systemd services and their states. |
| Restart a systemd service | `machine.systemctl.restart` | `dms machine systemctl restart` (Medium) | — | Restart a systemd service. |
| Start a systemd service | `machine.systemctl.start` | `dms machine systemctl start` (Medium) | — | Start a systemd service. |
| Inspect systemd service status | `machine.systemctl.status` | `dms machine systemctl status` (Low) | — | Read the current status of a systemd service. |
| Stop a systemd service | `machine.systemctl.stop` | `dms machine systemctl stop` (Medium) | — | Stop a systemd service. |
| Run a native process | `internal.process` | Parent Machine workflow executes a native command (VeryHigh) | — | Records a native command launched by a parent workflow as a child with its own result and available output. |
| Check a local SSH lease | `internal.ssh.check-lease` | SSH lease reconciliation or security baseline workflow (Medium) | With the parent | Preserves a healthy, unexpired lease and reclaims expired or invalid leases. The baseline passes `CloseSshWhenNoLease=true` to close ordinary SSH when no lease remains. |
| Recover an SSH lease | `internal.ssh.recover-lease` | Internal recovery call for an expected lease ID (Medium) | — | Rechecks the expected lease ID and whether recovery is still due before removing lease resources. |
