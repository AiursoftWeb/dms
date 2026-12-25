# On-demand server operations

[Back to CLI setup](cli-and-agent.md) · [Role permissions](permissions.md) · [Author a workflow](authoring-workflows.md)

Client 1.3.0 and Agent 1.4.0 add 86 public Machine workflows in ten categories. Update the Controller, CLI and selected Agents before using these definitions. Hardware-specific tools must already be installed on the target Ubuntu/AnduinOS host; a diagnostic never installs software implicitly.

## Submit and investigate

Every request in the catalog below requires `--reason`. Select one or more explicit `--machine-id` values or `--all-machines`; selection is frozen when submitted. The target may be omitted when the Controller has exactly one active machine. Submissions return only `LockboxId` and nullable `WorkflowId`. The prefixed `lb/<UUID>` Lockbox ID is always present. Pending or denied requests create no Workflow; approval creates the actual execution root. Pending requests expire automatically 4 hours after submission and leave the default lists; expired requests are deleted 7 days after expiry.

```sh
dms machine performance processes --machine-id "$MACHINE_ID" --sort memory --reason "Find the largest processes"
dms workflow status "$WORKFLOW_ID"
dms workflow callstack "$WORKFLOW_ID"
dms workflow trace "$WORKFLOW_ID"
dms workflow trace "$CHILD_WORKFLOW_ID" --recursive false
```

Use `dms lockbox status "lb/<UUID>"` to inspect the decision and obtain its optional Workflow ID. A pending request performs no machine operation. Run `workflow status` with the root ID to see the execution status, followed by child workflows and their results grouped by workflow and labeled with the machine name when available. The default submission receipt prints the command for checking approval or reading the result. `workflow status --output-format Json` and `Csv` describe the selected workflow. Use `workflow callstack --output-format Json` to get the subtree in one response.

After approval and execution of a `machine filesystem ls` request, run `dms workflow result "$WORKFLOW_ID"` with the root ID to see each target's directory listing together. This requires the existing Read DMS operations permission. Empty directories, incomplete listings and failed machines have distinct statuses. JSON includes the machine statuses and entries; CSV writes one row per directory entry and reports statuses needing attention on standard error. Large historical listings depend on the retained trace data. The Controller reads the pending spool as well as the archive, so results can be available before trace archival finishes.

With Client 1.23.0 and an updated Controller, follow the command printed in the table receipt. A receipt without a Workflow ID points to `dms lockbox status lb/<UUID>`. An approved listing points to `dms workflow result <WorkflowId>`. JSON and CSV retain their existing fields.

Trace entries include their UTC time, Workflow ID, definition, source and text. Workflow authors use `TraceAsync` for execution context and `WarningAsync` for incomplete observations; native process output is written as `stdout` and `stderr`. Fixed operations report their tool, time limit, elapsed time, exit code and output character counts. Completed `OperationWorkflow` functions also write their result summary. These diagnostics do not dump arguments, standard input or environment variables; operations that suppress raw output retain that choice.

Agent 1.40.0 records the SSH lease inspection outcome even when no lease needs recovery, and records the installed and Controller versions when a scheduled Agent upgrade finds no newer release. A baseline run that receives no policy records a warning, finishes with `Warning`, and returns `Complete=false` with the reason it skipped applying the baseline. FRPS inspections record a completion message pointing to their report. These logs are emitted by new runs after the Agent update.

Machine events are persisted in the Agent journal before delivery through its outbound WebSocket. The Controller durably spools trace events before acknowledging them and flushes them to ClickHouse `DmsWorkflowTrace`. Unacknowledged events can be retransmitted; event IDs deduplicate archive reads. Workflow metadata and Lockbox decisions remain in the relational database, with structured investigation facts archived separately to `DmsWorkflowAudit`. ClickHouse downtime retains a bounded backlog rather than silently discarding trace. Trace queries can briefly lag execution; `PendingArchiveEvents` reports the Controller-wide backlog, not just the selected workflow.

Agent 1.44.0 appends events to the local task journal and records the Controller's cumulative acknowledgements. The 32 MiB per-task pending budget counts serialized events, including report data. A full task can still record a distinct root completion or recovery outcome. Reconnecting sends the oldest 64 pending events per task per pass, in sequence. Acknowledged prefixes are compacted as they accumulate. A running task that catches up after every line can reuse its journal up to 64 KiB. Finished and fully acknowledged tasks keep only their execution and scheduling checkpoint.

Upgrading reads existing journals automatically. On restart, the Agent recovers complete records and trims an unfinished final append. A malformed committed record stops recovery and leaves the journal available for investigation. The Agent writes the original single-JSON checkpoint format when a finished task is fully acknowledged or the journal closes cleanly. If rolling back to a pre-1.44 Agent after an abrupt stop, let 1.44 or later recover and checkpoint its pending work first. Preserve the installation identity and journal together.

The Controller archives up to 100 trace entries per insert and frees the corresponding spool files after ClickHouse acknowledges the batch. A full batch with more entries waiting is followed immediately by another delivery pass. The 256 MiB spool budget counts each file in 4 KiB increments, allowing at most 65,536 pending files. When the next event would exceed the budget, the Agent keeps it for retry. Detailed logs and report chunks have a default retention of 120 days. [Controller retention settings](configuration.md#persistent-storage)

`workflow trace` combines the selected workflow and all its descendants by time. Pass a child ID to read that subtree, or use `--recursive false` to read a single workflow. Each page contains up to 200 archived events. Continue with `--skip 200`, `--skip 400` and so on, keeping the selected ID and recursive option the same. Direct API calls can request the same behavior with `?recursive=true`. The web operation page displays the selected node's first 200 archived entries with links to its children.

`workflow trace` defaults to plain log output. Use `--output-format Table` to display trace metadata and entries as a table. If the requested page contains no archived entries, the CLI prints a `workflow status` command to standard error so you can find any available results with the same ID. A successful workflow can return a result without emitting trace entries.

```sh
dms workflow trace "$WORKFLOW_ID" | code -
dms workflow trace "$WORKFLOW_ID" > a.log
```

Single-line events print in the form `2026-11-23T06:38:42.0000000Z [INFO] Starting operation`.
The severity comes from the trace source. Engine messages and stdout use `INFO`, warnings and stderr use
`WARN`, and errors use `ERROR`. Consecutive chunks from the same stream (`stdout`, `stderr`, `data`) are
reassembled and printed with real line breaks indented under their timestamp header (JSON payloads are indented, flat JSON/NDJSON/TSV and headered CSV outputs are
aligned into tables, and terminal control characters are sanitized). Empty pages produce no output.
Use `--output-format Json` or `--output-format Csv` when raw per-event records are required, and use the
same `--skip` and `--recursive` options when exporting additional pages.

For disk investigations, `filesystem du` records the actual path, depth, one-filesystem scope and 60-second limit. Exit code 124 means that limit was reached. An unreadable mount or a file disappearing during a live scan can also fail `du`; earlier byte counts remain partial evidence. `layout df` and `layout inodes` explain that one unreadable mount can fail the entire query even when other filesystem rows are present. Read the native stderr for the affected path. Failed queries stay failed; their trace must not be interpreted as a complete inventory. Several Btrfs subvolume rows can represent the same filesystem and must not be added as independent capacity.

Use `--request-id` when retrying exactly the same request. Script/SQL uploads also reuse their frozen artifact identity for the same request ID and file bytes. Changed input is rejected for that ID. A started mutation with an unknown outcome is `NeedsVerification`; it is never automatically replayed. Cancellation does not roll back completed effects.

The Controller applies the [workflow risk classification policy](workflow-risk.md). Requesting a High operation needs `CanRequestHighRiskWorkflow`. Manual approval needs `CanApproveHighRiskWorkflow`, and manual self-approval also needs `CanApproveOwnWorkflow`. Arbitrary scripts and writable SQL use High permissions. See [Role permissions](permissions.md) for the complete matrix.

## Command catalog

Paths in this table follow `dms machine`. All listed options are operation-specific; common submission, authentication and formatting options are described above. `required` marks mandatory options; `=value` shows a default. Run the command with `--help` for the complete syntax. Repeated package/node/column options accept multiple arguments.

### Filesystem (15)

Literal paths, bounded text reads and explicit directory recursion. File transfers reject links and special entries. `mkdir` (v2) and `prepare-volume-dir` accept octal (`0755`, `0o755`) or decimal (`493`) `--mode` values plus optional numeric `--uid` and `--gid` (with `--no-dereference`, applied only to newly created directories in `mkdir`, and idempotently within `/swarm-vol/<app>/...` in `prepare-volume-dir` while blocking `boxfor*` and hidden top-level paths).

| Command | Risk | Options |
| --- | --- | --- |
| `filesystem ls` | Low | `--path` required; `--limit=200`; `--depth=1` |
| `filesystem du-top` | Low | `--path` required; `--depth=1` (`0..6`); `--limit=30` (`1..200`); returns largest entries sorted descending with human-readable sizes |
| `filesystem stat` | Low | `--path` required |
| `filesystem cat` | Low | `--path` required; `--lines=100`; `--max-bytes=65536`; requires read permission for other users |
| `filesystem cat-as-root` | VeryHigh | `--path` required; `--lines=100`; `--max-bytes=65536`; reads with Agent privileges |
| `filesystem tail` | Low | `--path` required; `--lines=100`; `--max-bytes=65536`; requires read permission for other users |
| `filesystem tail-as-root` | VeryHigh | `--path` required; `--lines=100`; `--max-bytes=65536`; reads with Agent privileges |
| `filesystem download` | Low | `--path` required; `--recursive`; `--output-file`; `--max-bytes=268435456`; requires read permission for other users |
| `filesystem download-as-root` | VeryHigh | `--path` required; `--recursive`; `--output-file`; `--max-bytes=268435456`; reads with Agent privileges |
| `filesystem find` | Low | `--path` required; `--name`; `--min-bytes`; `--modified-after`; `--limit=200`; `--depth=5` |
| `filesystem mkdir` | Medium | `--path` required; `--parents`; `--mode=0700` (octal or decimal); `--uid`; `--gid` |
| `filesystem prepare-volume-dir` | Medium | `--path` required (under `/swarm-vol/`); `--mode=0755` (octal or decimal); `--uid`; `--gid` |
| `filesystem cp` | VeryHigh | `--source` required; `--destination` required; `--recursive`; `--overwrite` |
| `filesystem mv` | VeryHigh | `--source` required; `--destination` required; `--recursive`; `--overwrite` |
| `filesystem export` | Low | `--path` required; `--recursive`; `--max-bytes=268435456`; requires read permission for other users |
| `filesystem import` | VeryHigh | `--artifact-id` required; `--path` required; `--overwrite` |

A root Agent drops privileges for `filesystem cat`, `filesystem tail`, `filesystem export`, and `filesystem download`. Files such as `0600` and `0700` require `filesystem cat-as-root`, `filesystem tail-as-root`, or `filesystem download-as-root`. All `*-as-root` requests require independent approval by another user. These commands direct Box `.env.prod` reads to the dedicated `box get-secret-raw` workflow.

### Layout and storage (10)

Read partition, mount, inode and open-deleted-file evidence; query SMART and bcache; safely tune or flush bcache devices. SMART short tests wait for a new completed result. `layout bcache-info` collects full cache-set, cache-device, backing-device, holder, mount, optional superblock, and multi-window stat details, uploading a downloadable `bcache-info.json` artifact when `--export-artifact` is passed or the JSON exceeds 8 KB. `layout bcache-tune` modifies only whitelisted reversible sysfs attributes with before/after readback. `layout bcache-flush` temporarily drives `writeback_percent=0` (and optional `writeback_rate_minimum`), polls until `dirty_data` reaches zero within `--wait-seconds`, and restores temporary pacing overrides even on timeout or cancellation.

| Command | Risk | Options |
| --- | --- | --- |
| `layout fdisk-query` | Safe | — |
| `layout mounts` | Low | — |
| `layout inodes` | Safe | — |
| `layout open-deleted` | Low | — |
| `layout smart` | Low | `--device` required |
| `layout smart-test` | Low | `--device` required; `--wait-seconds=120` |
| `layout bcache-info` | Low | `--export-artifact` |
| `layout bcache-audit` | Low | `--baseline-path` |
| `layout bcache-tune` | Medium | `--device`; `--cache-set`; `--cache-slot`; `--cache-mode`; `--sequential-cutoff`; `--writeback-percent`; `--writeback-delay`; `--writeback-rate-minimum`; `--writeback-running`; `--readahead`; `--congested-read-threshold-us`; `--congested-write-threshold-us`; `--journal-delay-ms`; `--discard`; `--cache-replacement-policy` |
| `layout bcache-flush` | Medium | `--device` required; `--wait-seconds=120`; `--switch-to-writethrough`; `--temporary-writeback-rate-minimum`; `--poll-interval-seconds=2` |

### Processes and performance (7)

Process ownership/cgroup observations, CPU and I/O deltas, memory components, finite sampling, PSI and bounded OOM evidence. Sampling lasts at most 300 seconds. Unreadable per-process I/O and PSS are unknown, not zero.

| Command | Risk | Options |
| --- | --- | --- |
| `performance processes` | Low | `--limit=50`; `--sort=cpu` |
| `performance cpu-sample` | Low | `--seconds=10`; `--interval=1` |
| `performance memory-breakdown` | Low | — |
| `performance io-sample` | Low | `--seconds=10`; `--interval=1`; `--limit=50` |
| `performance dstat-sample` | Low | `--seconds=10`; `--interval=1` |
| `performance pressure` | Safe | — |
| `performance oom-history` | Low | `--since`; `--until`; `--limit=200` |

### Incident history and blocked I/O (9)

Client 1.5.0, Agent 1.6.0 and Contracts/SDK 10.5.0 add the following standard workflows. Update the Controller and target Agents before submitting them. Every operation uses the existing Role risk permissions and Lockbox; no collector, tool, package or additional permission is installed automatically.

| Command | Risk | Options |
| --- | --- | --- |
| `performance history-sources` | Low | `--since`; `--until`; `--limit=200` |
| `performance history cpu` | Low | `--since`; `--until`; `--interval-seconds=60`; `--limit=200`; `--after`; `--cpu` |
| `performance history load` | Low | same time/interval/limit/after options |
| `performance history memory` | Low | same time/interval/limit/after options |
| `performance history disk` | Low | same time/interval/limit/after options; `--device` |
| `performance history network` | Low | same time/interval/limit/after options; `--interface` |
| `performance pcp-history` | Low | `--archive-id` required; repeated `--metric` required; `--instance`; time/interval/limit/after options |
| `performance blocked-processes` | Low | `--pid`; `--container`; `--limit=50` |
| `system kernel-events` | Low | `--since`; `--until`; `--category`; `--boot`; `--before-cursor`; `--limit=200` |

History defaults to the hour ending at execution time. Use explicit UTC offsets and a fixed `--until` for reproducible incident queries; windows cannot exceed seven days. Queries have a 60-second reader budget, archive/output limits and at most 1,000 returned rows. `history-sources` reports existing sysstat archives and PCP archive IDs, tool versions and archive metadata. PCP metric discovery lists at most 100 names per archive. A missing optional tool or an unreadable archive produces partial evidence with a warning. Installing tools or enabling retention requires a separate approved operation.

```sh
dms machine performance history-sources --machine-id "$MACHINE_ID" --reason "Find retained incident history"
dms machine performance history disk --machine-id "$MACHINE_ID" --since 2026-11-17T14:00:00Z --until 2026-11-17T17:00:00Z --device sdc --reason "Inspect the disk queue during the incident"
dms machine performance history cpu --machine-id "$MACHINE_ID" --since 2026-11-17T14:00:00Z --until 2026-11-17T17:00:00Z --reason "Distinguish CPU execution from I/O wait"
dms machine performance pcp-history --machine-id "$MACHINE_ID" --archive-id "$ARCHIVE_ID" --metric kernel.all.load --instance '1 minute' --since 2026-11-17T14:00:00Z --until 2026-11-17T17:00:00Z --reason "Replay retained numeric load samples"
dms machine performance blocked-processes --machine-id "$MACHINE_ID" --limit 50 --reason "Identify threads currently waiting in D state"
dms machine system kernel-events --machine-id "$MACHINE_ID" --since 2026-11-17T14:00:00Z --until 2026-11-17T17:00:00Z --category io-error hung-task --reason "Search retained disk and blocked-task events"
```

Sysstat results retain native field names, explicit units and original sample intervals. `--interval-seconds` selects the first original sample per resource in each interval bucket anchored at the requested start; it does not average, interpolate or turn ten-minute observations into one-second measurements. Archive dates come from their headers, not `saDD` filenames. Restarts and missing coverage remain visible. CPU iowait is separate from CPU execution. Disk latency is milliseconds; throughput is KiB/s; memory is KiB. Interfaces and stacked block devices must not be summed as independent traffic/storage. Results are ordered by timestamp and resource. When truncated, repeat the identical explicit window and filters with `--after` set to `NextCursor`; a timestamp alone cannot safely page multiple resources.

PCP replay accepts discovered local archive IDs and literal numeric metric names/instances. It returns raw stored values, including raw counter semantics, and never evaluates derived expressions or connects to a remote PMCD. Missing values remain null. Native interval metadata may be unavailable for PCP values; archive labels and returned timestamps are evidence of coverage, not a guarantee of continuous recording. A metric that was never collected cannot be reconstructed.

`blocked-processes` reports current D-state threads, PID/TID, comm, UID, wait symbol and cgroup/container association. Hidden symbols and threads that exit during observation are reported as unknown/partial. It does not read command lines or environment, enable tracing or stop any process. A wait symbol alone does not prove a failed physical disk.

`io-sample` additionally reports actual elapsed time, read/write bytes/s and IOPS, read/write/combined await, average queue depth, busy percent and current inflight I/O. Original byte-delta fields remain available. New/reset devices and new/unreadable/reset process counters have unknown rates; a device that disappears is listed separately. Await is null when no operations completed. Device busy is not a multi-queue saturation verdict.

`system journal` also accepts `--kernel` and `--before-cursor`. Kernel events select fixed categories (`oom`, `hung-task`, `io-error`, `filesystem`, `reset`) inside journalctl before its result limit. Results are newest first, preserve multiline records, and expose `HasMore`, `NextCursor`, requested/observed bounds and native diagnostics. For another page, repeat the same filters/window with `--before-cursor` set to `NextCursor`; equal timestamps do not lose records. Kernel transport does not implicitly restrict the query to the current boot. A no-match result cannot prove absence of an incident when retention is incomplete.

Read operation results and child trace using the normal IDs:

```sh
dms workflow status "$WORKFLOW_ID"
dms workflow callstack "$WORKFLOW_ID"
dms workflow trace "$CHILD_WORKFLOW_ID" --output-format json
```

Valid partial results are Warning with `Complete=false`; invalid input, corrupt/unsupported response formats and execution errors are not successful empty measurements. Large history reports can also be returned as a normal authorized JSON artifact when Agent artifact transport is available. These commands use retained data and finite observations; they do not add continuous process/network collection or recover missing historical client attribution.

### NVIDIA (7)

Driver-reported snapshots, compute/graphics processes, finite samples, ECC/Xid evidence, topology and CUDA compatibility. N/A stays unavailable; shared-memory GPUs need not expose all discrete-GPU fields.

| Command | Risk | Options |
| --- | --- | --- |
| `nvidia smi` | Safe | — |
| `nvidia overview` | Low | — |
| `nvidia processes` | Low | — |
| `nvidia sample` | Low | `--seconds=10`; `--interval=1` |
| `nvidia errors` | Low | — |
| `nvidia topology` | Low | — |
| `nvidia driver-info` | Low | — |

Run `dms machine nvidia overview --machine-id "$MACHINE_ID" --reason "Inspect GPU usage"`, then use
`dms workflow trace "$WORKFLOW_ID"` to see the driver, each GPU's utilization and framebuffer memory,
driver-reported compute and graphics processes, and the topology matrix. The GB10 reports host-wide unified memory
separately. Unavailable GPU readings are shown as `N/A`. An unavailable process list or topology is reported as a
warning and collected information remains in the trace. Update the Controller, CLI and target Agent for this command.

### Docker containers and files (12)

Runtime/health/image evidence excludes raw container environment and secret contents. Lifecycle commands accept complete container IDs and refuse Swarm tasks. File copy commands stay on the selected machine and its local Docker socket.

| Command | Risk | Options |
| --- | --- | --- |
| `docker inspect` | Low | `--container` required |
| `docker stats-sample` | Low | `--seconds=10`; `--interval=1`; `--limit=50` |
| `docker events` | Low | `--container` required; `--since`; `--until`; `--limit=200` |
| `docker diagnose-startup` | Low | `--container` required |
| `docker stop` | Medium | `--container` required; `--timeout-seconds=30` |
| `docker start` | Medium | `--container` required |
| `docker restart` | Medium | `--container` required; `--timeout-seconds=30` |
| `docker system-df` | Low | `--verbose=false`; `--limit=100` (structured JSON breakdown of images, containers, volumes, and build cache) |
| `docker image prune` | Medium | `--all=false`; `--until` |
| `docker builder prune` | Medium | `--all=false`; `--until`; `--keep-storage` (BuildKit cache only; never touches containers or volumes) |
| `docker container prune` | Medium | `--until` (stopped containers only; never touches running containers or volumes) |
| `docker filesystem export` | Low | `--container` required; `--path` required; `--recursive`; `--max-bytes=268435456`; requires read permission for other users |
| `docker filesystem export-as-root` | VeryHigh | `--container` required; `--path` required; `--recursive`; `--max-bytes=268435456`; exports with Agent privileges |
| `docker filesystem cp-to` | VeryHigh | `--container` required; `--source` required; `--destination` required; `--recursive`; `--overwrite` |
| `docker filesystem cp-from` | VeryHigh | `--container` required; `--source` required; `--destination` required; `--recursive`; `--overwrite` |

### Swarm services (11)

Manager-local operations. `swarm service rolling-restart` supports both `replicated` and `global` Swarm services, increments `ForceUpdate` in place (preserving image and config), refuses `stop-first` services unless `--allow-downtime` is explicitly set, and waits for rollout convergence. `swarm service rollout-status` likewise evaluates convergence for both `replicated` and `global` services. `swarm service env-summary` reports spec and running task environment variables while redacting sensitive values as `[redacted len=N]`. Other Swarm mutations (`stop`, `start`, `update`, `rollback`) require an expected service version and the explicit Swarm node IDs displayed by service inspect; they support replicated services only and reject global/job services before changing them.

| Command | Risk | Options |
| --- | --- | --- |
| `swarm service list` | Low | — |
| `swarm service inspect` | Low | `--service` required |
| `swarm service env-summary` | Low | `--service` required |
| `swarm service ps` | Low | `--service` required |
| `swarm service logs` | Low | `--service` required; `--lines=100`; `--since` |
| `swarm service rollout-status` | Low | `--service` required. The previous `update-status` spelling is an alias. |
| `swarm service rolling-restart` | Medium | `--service` required; `--allow-downtime=false`; `--timeout-seconds=180` |
| `swarm service stop` | Medium | `--service` required; `--expected-version` required; `--node-id` required; `--timeout-seconds=120` |
| `swarm service start` | Medium | `--service` required; `--expected-version` required; `--node-id` required; `--replicas=1`; `--timeout-seconds=120` |
| `swarm service update` | High | `--service` required; `--expected-version` required; `--node-id` required; `--image` required; `--timeout-seconds=120` |
| `swarm service rollback` | Medium | `--service` required; `--expected-version` required; `--node-id` required; `--timeout-seconds=120` |

### System, systemd and APT (16)

System/clock/boot observations, systemd state/journal/timers, package inspection and approved changes. Agent lifecycle uses its dedicated workflow. Reboot confirmation and arbitrary script execution have the additional rules below.

| Command | Risk | Options |
| --- | --- | --- |
| `system info` | Safe | — |
| `system uptime` | Safe | — |
| `systemctl list` | Low | `--failed-only`; `--limit=200` |
| `systemctl cat` | Low | `--service` required (`.service`, `.timer`, `.socket`, `.target`, `.path`, `.mount`, `.slice`, `.scope`); `--max-lines=500`; merges vendor unit and drop-ins with sensitive `Environment=`, `SetCredential=`, and `Exec*` secrets redacted |
| `systemctl start` | Medium | `--service` required |
| `systemctl stop` | Medium | `--service` required |
| `system journal` | Low | `--service`; `--boot`; `--level`; `--since`; `--until`; `--limit=200`; `--kernel`; `--before-cursor` |
| `system journal-vacuum` | Medium | at least one of `--vacuum-size`, `--vacuum-time`, `--vacuum-files`; `--no-rotate` |
| `system timers` | Low | — |
| `apt inspect` | Low | — |
| `apt install` | Medium | `--package` required |
| `apt upgrade` | Medium | `--package name=version` required |
| `apt update` | Medium | — |
| `apt upgrade-all` | Low (preview), Medium (apply) | `--dry-run` or `--plan <preview-workflow-id>` |
| `apt autoremove` | Low (preview), Medium (apply) | `--dry-run` or `--plan <preview-workflow-id>`; `--purge` |
| `system reboot` | Medium | `--delay-seconds=15` |
| `system poweroff` | Medium | `--delay-seconds=15` (alias `--countdown-seconds`) |
| `system execute-script` | High | `--language` required; `--script-file` required; `--timeout-seconds=60` |

### Database containers (9)

The `machine database` commands accept either a registered connection profile (`--connection`) or a local MySQL, MariaDB, or PostgreSQL container full 64-hex ID (`--container`) returned by `database discover`. When targeting `--container`, the Agent reads database credentials strictly inside the container process (never emitting passwords to host environment variables, traces, or Lockbox records) and wraps read-only queries in an explicit read-only transaction with engine-specific statement timeouts. `database upsert` inserts or updates one structured row and transfers optional `--secret-column` values out-of-band over HTTPS so secrets never enter Lockbox, audit, or trace logs.

| Command | Risk | Options |
| --- | --- | --- |
| `database discover` | Low | — |
| `database list-databases` | Low | `--connection` or `--container` required |
| `database list-tables` | Low | `--connection` or `--container` required; `--database` required |
| `database describe-table` | Low | `--connection` or `--container` required; `--database` required; `--table` required |
| `database query-table` | Low | `--connection` or `--container` required; `--database` required; `--table` required; `--column` required; `--filters`; `--sort-by`; `--descending`; `--limit=100`; `--offset=0` |
| `database query-sql` | Low | `--connection` or `--container` required; `--database` optional; `--sql-file` required; `--timeout-seconds=30`; `--max-rows=1000` |
| `database execute-sql` | High | `--connection` or `--container` required; `--database` optional; `--sql-file` required; `--timeout-seconds=30`; `--max-rows=1000` |
| `database upsert` | High | `--connection` or `--container` required; `--database` required; `--table` required; `--match` required; `--set` / `--values-json`; `--secret-column`; `--secret-stdin`; `--timeout-seconds=30` |
| `database diagnostics` | Low | `--connection` or `--container` required |

### ClickHouse (6)

The Agent finds the unique local ClickHouse server container and runs its native client. See [ClickHouse setup and usage](#clickhouse-setup-and-usage).

| Command | Risk | Options |
| --- | --- | --- |
| `clickhouse find-container` | Open | — |
| `clickhouse list-databases` | Open | — |
| `clickhouse list-tables` | Open | `--database` required |
| `clickhouse describe-table` | Open | `--database` and `--table` required |
| `clickhouse sql` (read) | Low | `--sql`, `--sql-file`, or standard input; `--timeout-seconds=30`; `--max-rows=100` |
| `clickhouse sql` (write) | High | Same SQL sources; `--reason` required |

### Clean Traffic blocklist management (9)

Manage [Clean-Traffic](https://github.com/Anduin2017/Clean-Traffic) IPv4 (`ufw-blocklist-ipsum`) and IPv6 (`ufw-blocklist-ipsum-ipv6`) ipset blocklists using only the standard README commands (`ipset`, `/etc/ufw/after.init`, `/etc/cron.daily/auto-blacklist-update`) without hand-writing `iptables`/`ip6tables` rules. Mutating operations reuse the DMS Lockbox audit context (`--reason`, requester, Lockbox ID), persist a thin machine-side ledger at `/var/lib/aiursoft-dms-clean-traffic/entries.json` to distinguish `manual` vs `upstream` entries across daily refreshes, and perform mandatory read-back verification. Removing protection (`unban` and single-machine `flush`) is intentionally elevated to `High` risk so lowering firewall defenses requires stricter approval than adding a temporary block (`ban`, `Medium`). Because Clean Traffic matches `ctstate NEW`, `ban` reports active `ESTABLISHED` TCP sockets from the banned CIDR and supports optional `--kill-existing` (bounded `ss -K`). Manual ipset entries are temporary and cleared on daily refresh, `ufw reload`, or reboot; permanent blocks belong in the ShameList GitLab source MR workflow.

| Command | Risk | Options |
| --- | --- | --- |
| `clean-traffic install` | High | `--skip-initial-refresh`; `--reason` required (verifies active UFW, deploys SHA-256 verified hooks, reloads UFW, verifies active state) |
| `clean-traffic uninstall` | High | Single machine only; `--confirm uninstall` required; `--reason` required (runs `/etc/ufw/after.init stop`, removes verified hooks, preserves APT packages) |
| `clean-traffic status` | Low | — |
| `clean-traffic list` | Low | `--family=all` (`v4`, `v6`, `all`); `--contains`; `--source=all` (`all`, `manual`, `upstream`); `--limit=200` |
| `clean-traffic test` | Low | `--ip` required |
| `clean-traffic ban` | Medium | `--cidr` required (public IP/CIDR, v4 >= `/16`, v6 >= `/48`); `--incident`; `--kill-existing`; `--reason` required |
| `clean-traffic unban` | High | `--cidr` required; `--reason` required |
| `clean-traffic refresh` | Medium | `--reason` required |
| `clean-traffic flush` | High | Single machine only; `--set` required (`v4`, `v6`, `all`); `--confirm` required (must match `--set`); `--reason` required |

### StatHub Client management (3)

| Command (`dms machine ...`) | Risk | Notes |
| --- | --- | --- |
| `stathub status` | Low | Reports installation state, client version, target server URL, `ClientId`, and `stathub.service` / `stathub-update.timer` states |
| `stathub install` | High | `--server=https://stathub.aiursoft.com` (`https://` only); `--reset-client-id=false` (preserves existing `ClientId` by default); installs `pcp` + `dotnet10` + `Aiursoft.StatHub.Client`, writes systemd units, and verifies active state |
| `stathub uninstall` | High | Single machine only; `--confirm=uninstall-stathub` required; removes units and `/opt/stathub-client` while preserving `pcp` and `dotnet10` |

### Mailcow mailbox administration (5)

Single-machine Mailcow Dovecot administration (`--machine-id` targeting the Mailcow host). The Agent auto-discovers the unique running Mailcow Dovecot container (or uses an explicit full 64-hex `--container`) and executes `doveadm` directly without shell interpolation. Mutating Sieve workflows compile and dry-run candidate scripts inside the container as `vmail` using `sievec` and `sieve-test` before activating them, enforce optimistic concurrency via SHA-256 (`--expected-sha256` plus a pre-write live re-check), verify exact parsed RFC-5322 headers before moving messages by UID, and never return raw message bodies or unredacted URL tokens during `inspect-sender`.

| Command | Risk | Options |
| --- | --- | --- |
| `mailcow sieve-get` | Low | `--mailbox` required; `--script`; `--container` |
| `mailcow inspect-sender` | Low | `--mailbox` required; `--sender` required; `--folder`; `--limit=10`; `--no-links`; `--container` |
| `mailcow mark-as-junk` | Medium | `--mailbox` required; `--sender` required (repeatable); `--folder="INBOX/From annoying person"`; `--source-folder=INBOX`; `--no-move`; `--create-folder`; `--script=sogo`; `--expected-sha256`; `--container`. Alias `block-sender`. |
| `mailcow unmark-junk` | Medium | `--mailbox` required; `--sender` required (repeatable); `--folder="INBOX/From annoying person"`; `--restore-folder=INBOX`; `--move-back`; `--script=sogo`; `--expected-sha256`; `--container`. Alias `unblock-sender`. |
| `mailcow folder-rule` | Medium | `--mailbox` required; `--folder` required; `--from` (repeatable) and/or `--subject-contains` (repeatable); `--no-create-folder`; `--no-move`; `--source-folder=INBOX`; `--script=sogo`; `--expected-sha256`; `--container` |

### Networking (8)

Machine-local routes, interface/socket ownership, resolver answers, bounded endpoint probes and traffic metadata, firewall rules/counters and TLS validation. Traffic samples do not capture application payloads.

| Command | Risk | Options |
| --- | --- | --- |
| `networking interfaces` | Low | — |
| `networking routes` | Low | — |
| `networking sockets` | Low | — |
| `networking dns-query` | Low | `--host` required |
| `networking probe` | Low | `--host` required; `--port=443`; `--url`; `--timeout-seconds=10` |
| `networking traffic-sample` | Low | `--seconds=10`; `--interval=1`; `--limit=50` |
| `networking firewall-info` | Low | — |
| `networking tls-check` | Low | `--host` required; `--port=443`; `--timeout-seconds=10` |

### Security observations and baselines (8)

Observed Secure Boot and encryption state, effective SSH settings for an explicit Match context, Fail2ban/CleanTraffic status, authentication events, account metadata and versioned baseline comparison. Missing evidence remains unknown.

| Command | Risk | Options |
| --- | --- | --- |
| `security secure-boot` | Safe | — |
| `security disk-encryption` | Low | — |
| `security ssh-audit` | Low | `--user=root`; `--address=127.0.0.1`; `--host=localhost` |
| `security fail2ban-status` | Low | — |
| `security clean-traffic-status` | Low | — |
| `security auth-events` | Low | `--since`; `--until`; `--limit=200` |
| `security accounts-audit` | Low | — |
| `security baseline-audit` | Low | `--baseline-path` |

## Files and directories

An export workflow reads the approved path after approval and returns an immutable artifact ID, SHA256, length and kind in its typed result. The bytes travel over the Agent's outbound HTTP connection to its Controller. They are stored privately under `Dms:StatePath/artifacts`, outside ClickHouse and the relational database. Trace contains metadata and progress, not the binary payload.

Run `dms artifact ls` to see the IDs, names, sizes and expiration times of your completed, unexpired artifacts. It needs Run open workflows and is automatically approved and audited. Use `--limit` from 1 to 20 (default 20), `--offset` to skip entries in newest-first order, or `--output-format json` or `csv`. A blank expiration indicates an input retained for audit. Workflow status and the call tree show execution metadata. Only the requester can retrieve the listing through its Open Lockbox result.

To download a file, you can run the convenience command `dms machine filesystem download` (or `filesystem download-as-root` for restricted files), which submits an export workflow, waits for completion, verifies SHA256, and downloads the file to your local machine in one step:

```sh
dms machine filesystem download --machine-id "$MACHINE_ID" --path /srv/reports --output-file ./reports.tar --recursive --reason "Download reports"
```

Alternatively, copy its artifact ID from an export run or `dms artifact ls` and run `dms artifact download --id "$ARTIFACT_ID" --file ./report.tar`.

```sh
dms machine filesystem export --machine-id "$MACHINE_ID" --path /srv/reports --recursive --reason "Export these reports"
# After approval, inspect callstack and the Machine child's result for Artifact.Id.
dms artifact get --id "$ARTIFACT_ID"
dms artifact download --id "$ARTIFACT_ID" --file ./reports.tar
```

Container export uses `docker filesystem export --container <full-id> --path /path --recursive` (or `docker filesystem export-as-root` for restricted `0600`/`0700` container files, which requires independent approval by another user and still refuses Box `.env.prod` mount sources). Downloading an artifact is an authenticated, audited delivery action. It does not run another machine workflow. The ID alone grants no download permission: access belongs to its owner, or to an authorized reviewer of a request using that exact input.

```sh
dms artifact upload --file ./settings.json
dms machine filesystem import --machine-id "$MACHINE_ID" --artifact-id "$ARTIFACT_ID" --path /srv/settings.json --reason "Import the reviewed file"
```

Import resolves the artifact's actual metadata before submission and freezes that manifest in the approval. Directory uploads use an uncompressed relative-path tar with `dms artifact upload --file ./reports.tar --kind directory-tar`. Imported files receive private permissions. The archive must contain regular files/directories only: absolute or parent paths, links, devices, sockets, duplicate files and more than 10,000 entries are rejected. Directory overwrite must be explicit and merges entries; it preserves unrelated destination entries. Path operations reject symlink components. Directory transfers refuse nested mount points and are captures over an interval, rather than atomic filesystem snapshots.

Each artifact is limited to one GiB; exports default to 256 MiB. Transfers use eight-MiB upload chunks and validated offsets. A repeated chunk must have identical bytes. Interrupted downloads resume the same immutable artifact; the complete length and SHA256 must match before the local destination is replaced. Local overwrite requires `--overwrite`. Failed/cancelled downloads remove their private temporary file.

Temporary transfers expire after 24 hours and are reclaimed when a new upload begins. Script and SQL source files referenced by submitted requests are retained for approval audit, including after a decision. Capacity defaults to ten GiB and can be configured with `Dms:Artifacts:MaximumTotalBytes` (one GiB to one TiB). Capacity exhaustion refuses new uploads. Keep this directory in the Controller's normal persistent-state and backup procedure.

## SOAP and XML workflows

Start with `fetch-wsdl → inspect-wsdl → query → assert-field`. Deploy the updated Controller, CLI and Agent first. On the machine that can reach the service, an administrator registers the endpoint and its allowed operations in `/etc/aiursoft-dms-agent/soap-services.json`. The directory and file must not be writable by group or others. The Controller never contacts SOAP services; it reads only the requester-owned artifacts named in the approved request.

```sh
dms machine soap fetch-wsdl --machine-id "$MACHINE_ID" --service qad-test --reason 'Fetch the QAD contract'
dms soap inspect-wsdl --artifact-id "$CONTRACT_ID" --reason 'Identify response fields'
dms machine soap query --machine-id "$MACHINE_ID" --service qad-test --operation Lookup \
  --args-file ./args.json --reason 'Check a sample response'
dms xml assert-field --artifact-id "$RESPONSE_ID" \
  --path '/{http://schemas.xmlsoap.org/soap/envelope/}Envelope/{http://schemas.xmlsoap.org/soap/envelope/}Body/{urn:example}LookupResponse/{urn:example}Row/{urn:example}NewField' \
  --expect nonempty --reason 'Check the new field on each returned row'
dms artifact download --id "$RESPONSE_ID" --file ./response-result.xml
```

Follow each submission's Lockbox receipt to approval and its workflow ID. For Agent workflows, use `dms workflow callstack "$WORKFLOW_ID"` to find the machine child, then `dms workflow status "$CHILD_ID" --output-format json` to find `Artifact.Id`, the reported outcome and, for calls, HTTP status and elapsed time. For Controller workflows, read the result of the root workflow. Artifacts are private and expire after 24 hours; download them before expiry if needed. The argument file is also uploaded to DMS; do not put passwords or tokens in it. Do not put secrets in `--expect`, reasons or other approval inputs.

Other commands (each requires `--reason`):

```sh
dms soap diff-wsdl --before "$OLD_CONTRACT_ID" --after "$CONTRACT_ID" --reason 'Review the interface changes'
dms xml validate --xml-artifact-id "$XML_ID" --schema-artifact-id "$XSD_ID" --reason 'Validate the XML'
dms machine soap call-test --machine-id "$MACHINE_ID" --service qad-test --operation SaveFixture \
  --args-file ./test-args.json --reason 'Verify test-only write and receipt'
```

The contract inspector supports WSDL 1.1 operations and message fields, not bindings or endpoints. Oversized contracts or analysis results fail with an explicit limit error. Validation accepts a standalone XSD or the fetched contract bundle. Supply XML matching a global element in the schema (for a schema describing only the payload, upload the payload rather than the outer SOAP envelope). Schema references must be available in the bundle; instance schema hints are ignored. Validation reports sanitized diagnostics with line and column when available, distinguishing type mismatches, missing required attributes or child content, and unexpected structure where possible. Assertions use absolute element paths, not XPath. Write `{namespace-uri}localName` for namespaced elements (including elements with a default namespace) and a bare name only for elements with no namespace. Prefix spelling in the XML does not matter. Quote the path in the shell. Every matching parent of the final step is checked: `Parents` counts those parents, `Missing` counts parents without the field, and `Nil`, `Empty`, and `Nonempty` count parents with a matching field in each state. A parent with multiple matching fields can contribute to more than one state, but only once per state. `Matches` counts field elements; `MatchingExpectation` counts parents that satisfy the expectation. For `missing`, all matched parents must lack the field; for `present`, `nil`, `empty`, `nonempty`, or `equals:<text>`, every parent must contain the field and every matching field must satisfy the expectation. No matched parent means the assertion fails rather than passing vacuously. To verify a particular row, use the registered query's filters to narrow the returned rows. Validation failures and failed assertions return details with a warning status.

### Agent SOAP profile example

To fetch only the WSDL from a machine such as `rms`, register just `services.qad-test.wsdl` (the confirmed WSDL URL, not necessarily the POST URL), `environment: "test"`, and `wsdlDependencies` if it has imports. No invocation endpoint, operation, or arguments file is needed. The profile file and its parent directories must be root-owned and not group/other writable; symlinks are not accepted. Metadata GETs are unauthenticated and do not follow redirects. If the WSDL or any dependency requires authentication, this workflow cannot fetch it as implemented. After approval, download the machine child's `Artifact.Id` as `soap-contract.json`; `Documents[Root]` is the WSDL, and the other entries are its referenced documents.

Replace the example URLs, operation names, SOAP envelope, and argument rules with the service's actual test configuration. `args.json` for this example is `{"id":"112233"}`. For the QAD R1 call, register `xxcaitmiqreq` as `read-only` after confirming its behavior. Use the existing request envelope as the template (including the QAD headers and session context), set `action` to the empty string, and replace the six request field values with `{{reqID}}`, `{{reqdate1}}`, `{{reqdate2}}`, `{{reqcanbr}}`, `{{reqitmlot}}` and `{{reqitmpart}}`. Pass those same keys in the JSON file, using empty strings for unused filters. The WSDL URL must be confirmed independently; it is not inferred from the POST URL.

```json
{
  "services": {
    "qad-test": {
      "environment": "test",
      "wsdl": "https://qad-test.example.invalid/service?wsdl",
      "wsdlDependencies": ["https://qad-test.example.invalid/schemas/lookup.xsd"],
      "endpoint": "https://qad-test.example.invalid/service",
      "timeoutSeconds": 30,
      "redactNames": ["PersonalIdentifier"],
      "redactEntries": [{ "element": "ttContext", "matchChild": "propertyName" }],
      "operations": {
        "Lookup": {
          "mode": "read-only",
          "action": "urn:example:Lookup",
          "template": "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" xmlns:q=\"urn:example\"><s:Body><q:Lookup><q:Id>{{id}}</q:Id></q:Lookup></s:Body></s:Envelope>",
          "arguments": { "id": { "type": "string", "maxLength": 24 } }
        }
      }
    }
  }
}
```

The Agent accepts only registered service and operation names. List every WSDL/XSD dependency explicitly; dependencies must use the same origin as the registered WSDL. `query` accepts only `read-only` operations. `call-test` is for `test-only` operations on services marked `test`; it requires manual High-risk approval. Before the Agent will send a test write, its operation must declare both `"responseElement": "{urn:example}SaveFixtureResponse"` and `"businessSuccess": { "path": ["{urn:example}SaveFixtureResponse", "{urn:example}Success"], "equals": "true" }`. The response must match by namespace and local name; each step of the business path must resolve to exactly one non-nil element, and its final text must equal the configured value. A valid scalar reporting a different value is a business failure. An unrelated response, an absent, ambiguous, or nil confirmation field, or an HTTP 502 or 504 without a SOAP Fault after sending the request yields `NeedsVerification`. Verify the effect in the test system before resubmitting; DMS does not retry the POST.

Restrict access to the profile and keep production and test services separate. For Basic auth, use HTTPS and set `basicAuth` to `{"username":"<account>","passwordFile":"/etc/aiursoft-dms-agent/qad-password"}` with a private password file (0600). Do not put authentication material in templates or argument files. All configured arguments must appear in the JSON object. Whole-element text placeholders are escaped as XML values; `{{dmsMessageId}}` generates a fresh WS-Addressing `urn:uuid:` value and is not supplied in JSON.

Add service-specific element/attribute names to `redactNames`. Use `redactEntries` to remove an entire `element` when a direct `matchChild` matches the condition. In these rules, `{namespace-uri}name` matches exactly; a bare name matches the local name case-insensitively across namespaces. With `equals`, the trimmed child text must equal the configured value (case-sensitive); without it, the trimmed child text is checked against the built-in and configured sensitive names, ignoring case, hyphens and underscores. **Before upgrading an Agent that queries QAD, add the `ttContext` rule shown above to each QAD profile** to keep removing sensitive context entries. Do not add that rule to unrelated services. SOAP headers and raw fault details are not published. Treat the remaining business data as private.

## Database profiles and SQL

An administrator registers connections in `/etc/aiursoft-dms-agent/database-connections.json`, readable only by the Agent account. Passwords live in separate 0600 files on the Agent host. For example, replace these demonstration values with the intended target and private password-file path:

```json
[
  {
    "Name": "reporting-read",
    "Engine": "postgresql",
    "Host": "database.internal",
    "Port": 5432,
    "User": "dms_reader",
    "Database": "reporting",
    "PasswordFile": "/etc/aiursoft-dms-agent/reporting-read.password",
    "ReadOnly": true,
    "Tls": true,
    "Container": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
  }
]
```

Use `mysql` or `postgresql` and the full ID of a local database container. DMS starts the native client in that container. Set `Host` to an address reachable from the container, normally `127.0.0.1` for its own database server. TLS is enabled by default and verifies the configured identity. Each PostgreSQL profile names one database. Update the stored ID when a database container is recreated. Existing profiles with no container ID or a ClickHouse HTTP endpoint need to migrate before using the new Agent.

Database diagnostics cover activity, locks, storage and available slow-query statistics. MySQL uses performance_schema digest statistics. PostgreSQL uses the optional pg_stat_statements extension. Missing privileges or extensions appear as warnings. Slow-query metadata excludes raw statements.

Read workflows require a dedicated `ReadOnly: true` profile. MySQL readers may have only direct SELECT/SHOW VIEW/USAGE/PROCESS grants; role-based and privileged grants are refused. PostgreSQL readers cannot be superusers, create roles/databases, bypass RLS or use server-file/program roles. Read-only sessions, statement deadlines, output/row limits and an SQL grammar/function allowlist are additional restrictions. Configure the underlying database account with the required least privileges; a profile flag alone does not create database grants. Diagnostic system tables may require separate read grants, and unavailable sources are warnings.

```sh
dms machine database list-tables --connection reporting-read --database reporting --machine-id "$MACHINE_ID" --reason "Inspect available tables"
dms machine database query-table --connection reporting-read --database reporting --table events --column id name --filters '[{"Column":"name","Operator":"eq","Value":"example"}]' --limit 100 --machine-id "$MACHINE_ID" --reason "Inspect matching events"
dms machine database query-sql --connection reporting-read --sql-file ./investigate.sql --machine-id "$MACHINE_ID" --reason "Review this read query"
dms machine database execute-sql --connection reporting-write --sql-file ./change.sql --machine-id "$MACHINE_ID" --reason "Apply the reviewed SQL"
```

Typed filters accept `eq`, `ne`, `lt`, `le`, `gt`, `ge`, `contains` and `is-null`, joined with AND. Identifiers are validated and values are encoded as data. Arbitrary WHERE text belongs in the Low-risk `query-sql` command. SQL files are bounded UTF-8 input (128 KiB); they are uploaded before submission and remain visible from the Web Lockbox's frozen-input link. Query text is not repeated into general trace. Results still may contain sensitive business values, so grant investigation access accordingly.

`execute-sql` is High and may use a separately registered write profile. It can perform DML/DDL and multiple statements. Engine transaction rules apply. Failed or interrupted writes become `NeedsVerification`. Credentials and SQL text are excluded from process arguments.

## ClickHouse setup and usage

Tell DMS which machine to use. The Agent uses Docker to look for exactly one running server container whose image repository ends in `clickhouse-server`. This covers official and registry-mirrored images. If the number of matches differs from one, the command reports the count and candidate names. The Agent runs `clickhouse-client` against the loopback server inside the selected container with no shell.

Agent 1.39.0 and newer use the native client's existing connection settings inside the container, including `CLICKHOUSE_USER` and `CLICKHOUSE_PASSWORD` inherited from its environment. No separate DMS database account, client XML file or additional mount is required. Credentials stay inside the container; DMS does not extract them into command arguments, results or traces. The existing database account determines which databases and tables are accessible. Read operations enforce a read-only session and resource limits; supported writes still require High-risk approval and the frozen container identity.

```sh
dms machine clickhouse list-databases --machine-id "$MACHINE_ID"
dms machine clickhouse list-tables --machine-id "$MACHINE_ID" --database logs
dms machine clickhouse describe-table --machine-id "$MACHINE_ID" --database logs --table events
dms machine clickhouse sql --machine-id "$MACHINE_ID" --sql 'SELECT count() FROM logs.events' --output-format json
dms machine clickhouse sql --machine-id "$MACHINE_ID" --sql-file ./change.sql --reason "Apply the reviewed change"
dms machine clickhouse result "lb/<UUID>" --output-format json
```

For piped SQL, omit both flags. Each submission holds one bounded UTF-8 statement. The Controller classifies the frozen SQL, and the Agent checks it again before execution. Structure commands are fixed Open workflows and return rows directly to callers with Open permission. Investigation queries use a bounded read-only ClickHouse session and the normal Low role permissions. With Low automatic approval, the CLI waits briefly for results. Pending Low requests return a Lockbox receipt. After approval, use `clickhouse result` with your Lockbox ID. Query rows stay out of ordinary workflow traces and investigation results.

Supported High operations include INSERT, UPDATE and DELETE, and common ALTER TABLE column changes. These requests require an approval decision under High permissions, even for roles that automatically approve other High workflows. The approval freezes the full container ID and SQL bytes. If the container is replaced, submit a new request against the current container. Unsupported or mixed statements are rejected at submission. A write that cannot confirm completion needs verification before retrying.

## Service updates, packages and reboot

Use the dedicated Box deployment workflows for Box-managed services when their repository is the authoritative configuration. Swarm service update supports an explicit image change, without arbitrary entrypoint, mounts, environment, privileges or Docker arguments. Inspect the service first to obtain its current version and node IDs:

```sh
dms machine swarm service inspect --service example_service --machine-id "$MANAGER_ID" --reason "Inspect rollout scope"
dms machine swarm service update --service example_service --expected-version 123 --node-id "$SWARM_NODE_ID" --image example/image:version --machine-id "$MANAGER_ID" --reason "Roll out this version on the approved node"
```

Service changes refuse drift in the expected version or active task scope. They add a per-service `aiursoft.dms.service-scope.<service-id>=true` label to approved nodes and a corresponding placement constraint, preserving other labels and constraints. Node labels may have changed if a later step fails. Expanding/changing a previous node scope requires all affected nodes in the new approval. `stop` sets a replicated service to zero and records its previous desired replicas; `start` uses the approved explicit replica count. `rollback` uses the previous specification from the approved version. Global/job modes are rejected.

Convergence checks desired replicas, actual task states, exact image strings/digests and update/rollback state. Running tasks on remote nodes do not independently prove application readiness; inspect their container health or run an explicit approved probe. A timeout after mutation is `NeedsVerification`, with no automatic retry or rollback. Stopping a service uses its configured stop behavior; application connection draining remains an application concern.

For fleet maintenance, refresh the indexes first and wait for the target workflows to complete. Run a preview against the machines you want to maintain. Preview uses each machine's current indexes. Read the per-machine results with `apt plan` and use the same preview workflow ID to submit the exact plan for approval.

```sh
dms machine apt update --all-machines --reason "Refresh package indexes"
dms machine apt upgrade-all --all-machines --dry-run --reason "Plan package upgrades"
dms machine apt plan "$UPGRADE_PREVIEW_ID"
dms machine apt upgrade-all --plan "$UPGRADE_PREVIEW_ID" --reason "Upgrade reviewed packages"

dms machine apt autoremove --all-machines --purge --dry-run --reason "Preview unused packages and configuration"
dms machine apt plan "$CLEANUP_PREVIEW_ID"
dms machine apt autoremove --purge --plan "$CLEANUP_PREVIEW_ID" --reason "Purge reviewed unused packages"
```

Use the root workflow ID from the approved preview. Omit the target flags when applying to reuse the preview's targets, or use `--machine-id` to select a successfully previewed subset. Pass `--purge` to both commands when you want to remove package configuration. Upgrading allows new dependencies and excludes any transaction that removes packages. Upgrades found only in a plan that would remove packages are listed separately for review. APT holds and phased updates continue to apply. The Lockbox shows the plans for each target. If a target's proposed package actions change, its workflow stops and reports the difference. Other targets use their own plans. The preview reports a workflow size error if a target’s plan exceeds the transport limits.

APT install/upgrade uses the already configured trusted APT sources and simulates the plan before applying it. It refuses removals or additional unapproved package names. Include required dependencies explicitly. Upgrade requires every package as `name=version`; an altered plan is rejected. No package-index refresh or unapproved service deployment is implicit. Package operations can run maintainer scripts and restart services; review their Medium risk accordingly.

```sh
dms machine apt install --package smartmontools --machine-id "$MACHINE_ID" --reason "Install the approved diagnostics tool"
dms machine apt upgrade --package example-package=1.2.3 --machine-id "$MACHINE_ID" --reason "Apply this frozen package version"
dms machine system reboot --delay-seconds 5 --machine-id "$MACHINE_ID" --reason "Reboot during the approved window"
```

Reboot requires an installed Agent identity and durable journal. It records the old kernel boot ID before handing the reboot to systemd. The same installation must reconnect with a new boot ID within 15 minutes to confirm success. A successful scheduling command alone is insufficient. No new boot ID, expired confirmation, changed identity or uncertain outcome remains `NeedsVerification`; a reboot is never replayed. A reboot subworkflow gets its own ID; a lost parent C# stack cannot be resumed after the machine restarts.

Poweroff (`dms machine system poweroff` or alias `shutdown`) is a Medium risk operation. It schedules a system poweroff with a configurable countdown (`--delay-seconds` or `--countdown-seconds`, 5 to 3600 seconds, default 15s) using systemd. Unlike reboot, the machine powers off permanently and the Agent will stop and cannot be restarted remotely through DMS.

`system execute-script --language bash|python --script-file ./task --timeout-seconds 60` is the High-risk workflow for running a supplied program. The actual frozen source is available to the authorized approver on the Web. Its output uses normal workflow trace. It does not grant lower-risk operations an arbitrary shell option.

## Health and compliance conclusions

Baseline audit requires an explicit JSON baseline path on the target. A bcache baseline contains `Version`, `ExpectedCacheMode`, `RequireAttachedCache` and `RequireRunning`. A security baseline contains `Version`, `RequireSecureBoot`, `EncryptedMounts`, `RequireCertificateCa`, `RequireFail2ban`, `RequireCleanTraffic` and an optional `BcacheBaselinePath`. Its defaults require Secure Boot, encryption of `/`, an SSH certificate CA, Fail2ban and CleanTraffic; SSH password/root/public-key checks are always evaluated. With no baseline or missing sources, results are observations and Unknown/Warning rather than a compliance pass.

Secure Boot reports firmware evidence, not remote attestation. Encryption reports each visible block-backed mount's ancestry. SSH password/keyboard-interactive, root login, ordinary public keys and certificate CA configuration are separate observations for the supplied user/address/host Match context. A configured CA path is reported as configuration, not proof that a particular certificate can log in. A large traffic sample is evidence to investigate and does not itself identify an attacker.
