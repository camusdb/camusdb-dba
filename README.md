# camusdb-dba

A DBA agent for [CamusDB](https://github.com/camusdb/camusdb). It monitors clusters continuously,
diagnoses performance problems, and records evidence-backed recommendations that an operator
reviews and applies. Claude Code or Codex does the diagnosis through an MCP server. Deterministic
code does the monitoring.

## What it finds

| Detector | Finds | Evidence | Needs |
|---|---|---|---|
| `missing_index` | Statements that read far more rows than they return through full scans | Read amplification, full-scan share, time share, live `EXPLAIN`, and a candidate `CREATE INDEX` | `SHOW STATEMENT STATS` (or the slow query log as a fallback) |
| `unused_index` | Secondary indexes with no reads on any node for 7 days | Reads, constraint reads and writes summed over all nodes, and the observation window | `SHOW INDEX USAGE` |
| `latency` | Statements slower than their 24 h baseline, and bursts in the slow query log | Both windows, with rows per call and plan changes | `SHOW STATEMENT STATS`, `SHOW SLOW QUERIES` |
| `stale_statistics` | Tables never analyzed, or changed by more than half since `ANALYZE` | `SHOW STATISTICS FOR`, and the automatic-ANALYZE settings | — |
| `contention` | Retryable conflicts per statement, lock-conflict counters, the admission queue, long writes, idle transactions that hold locks | Retry share, `kahuna.*` counters, `SHOW QUERIES`, `SHOW TRANSACTIONS` | `SHOW ENGINE STATS` and others |
| `configuration` | Cluster-scope settings that drift between nodes, restart-class changes not in effect yet, risky values | `SHOW VARIABLES` on each node, and the change history | — |
| `resources` | Disk, memory and CPU pressure; Raft elections, heartbeat delay, refused proposals, stalled Raft log, backlog gate; followers that lag; hash joins that ran as nested loops | Node stats, `raft.*`, `kahuna.persistence.*`, `join.*`, `SHOW PARTITIONS` | — |
| `workload_change` | Call-rate changes, new statement shapes, and read/write mix shifts | Recent hour against the baseline, per database | `SHOW STATEMENT STATS` |
| `observability` | Unreachable nodes, refused logins (`CADB0519`), missing views, disabled diagnostics, slow-log overflow | The collector's own view of each node | — |

A detector whose input is missing reports **skipped**. It never reports a clean result for
something it could not check.

## How it works

```
CamusDB nodes ──SHOW … every minute──▶ collector ──▶ SQLite history ──▶ detectors ──▶ findings
                                                                                         │
                     operator ◀── report / recommendations ◀── Claude Code or Codex ◀────┘
                                                                (MCP tools, read-only)
```

- **Collector.** Reads every node's node-local views: `SHOW ENGINE STATS`, `SHOW VARIABLES`,
  `SHOW SLOW QUERIES`, `SHOW STATEMENT STATS`, `SHOW INDEX USAGE`, `SHOW QUERIES`, `SHOW TRANSACTIONS`,
  `SHOW PARTITIONS`, node stats, and every N cycles `SHOW STATISTICS FOR` each table. It sends only
  `SHOW` statements.
- **History.** CamusDB keeps these views in memory, and a restart resets them. A SQLite
  store saves the change of every counter since the previous snapshot, so a window is a sum and a
  restart does not corrupt it. The detectors read only through `IHistoryReader`, so a host
  application can keep the history in its own database without a change to them.
- **Detectors.** Deterministic rules with thresholds that you can configure. A finding has a
  stable id, evidence with windows, and suggested next steps. It resolves after three clean runs.
- **Agent.** Claude Code (through `CLAUDE.md`, which imports it) or Codex reads `AGENTS.md`,
  investigates through the MCP tools, and calls `record_recommendation`. No tool writes to a
  production database.
- **What-if experiments** (opt-in). `whatif_index` branches the database with
  `CREATE DATABASE … BRANCH FROM`, builds the candidate index on the branch, compares
  `EXPLAIN (ANALYZE)` before and after, and drops the branch.

## Quick start

```sh
dotnet build CamusDB.Dba.slnx
dotnet publish src/CamusDB.Dba -c Release -o .local/bin

cp examples/camusdb-dba.example.json camusdb-dba.json     # edit the clusters
export CAMUS_DBA_CONFIG="$PWD/camusdb-dba.json"
.local/bin/camusdb-dba collect --once                       # one snapshot + detection
.local/bin/camusdb-dba findings
.local/bin/camusdb-dba report --out report.md
```

### Which configuration file is read

1. The file that `--config` names.
2. Else the file that `$CAMUS_DBA_CONFIG` names.
3. Else `camusdb-dba.json` next to the binary.

A file that `--config` or `$CAMUS_DBA_CONFIG` names must exist. A `camusdb-dba.json` in the
current directory is read only when one of them names it, because the file chooses the endpoints
that receive the credentials and the command that `collect --agent` runs. With no file, the agent
watches one unauthenticated cluster at `http://localhost:5095` and prints a warning.

At startup every command prints to stderr the configuration path, the endpoints of each cluster,
and the names (never the values) of the credential variables. It also warns about plain HTTP to
another host and about a credential variable that is not set.

The client sends no password and no token to a node on plain `http` to another host. It refuses
with `CADB0519` before it sends anything, and the `observability` detector opens a
`credentials_refused` finding for the node. When the link to the nodes protects the credentials
(a private network, a VPN, or a tunnel that ends TLS elsewhere), set
`"allow_insecure_credentials": true` for the cluster. A node that requires TLS for a login
still refuses plain `http`. Then use its `https` endpoint.

Run continuously with `camusdb-dba collect`, or as a macOS service with
`examples/co.camusdb.dba.plist`.

`scripts/mcp.sh` runs the published binary and does not build it again when the source changes. After
each update of this repository, stop the collector and the sessions that use the MCP server, and run
the `dotnet publish` command again. A history file from an older version gets its new columns when
the new version opens it.

The agent is tested against CamusDB 0.20.0. The live tools (`explain_query`,
`run_diagnostic_query`, `whatif_index`) and the live `EXPLAIN` of the `missing_index` detector need
CamusDB **0.18.5 or later**, and they refuse an older node. The collector works with an older
server too: a view that the server does not have becomes an `observability` finding, and the
checks that need the view do not run.

Turn on the views that the detectors need on each node:

```sql
SET CLUSTER SETTING slow_query_log_enabled = true;
SET CLUSTER SETTING statement_stats_enabled = true;
```

`index_usage_enabled`, `engine_metrics_enabled` and `query_activity_enabled` are on by default. When
authentication is on, the agent's account must be a superuser. These views describe the whole node,
and another account sees only its own rows in `SHOW QUERIES` and `SHOW TRANSACTIONS`.

## Using it with Claude Code

`.mcp.json` registers the server for this directory. Start `claude` here, then ask it:

> Diagnose the open findings on cluster local.

To run it headless from the collector, set `"agent": { "enabled": true }` and start
`camusdb-dba collect --agent`. New `warning` and `critical` findings start one run per cluster,
with a cooldown per finding (`agent.cooldown_minutes`) and at least
`agent.min_minutes_between_runs` between two runs of one cluster. A run does not start when the
working directory has no `AGENTS.md`. The working directory is `agent.working_directory`, or else
the directory of the configuration file; it is never the current directory.

## Using it with Codex

Register the server (see `examples/codex-config.toml`):

```sh
codex mcp add camusdb-dba -- "$PWD/scripts/mcp.sh"
```

Codex reads `AGENTS.md`. For headless runs, use this agent configuration. It runs Codex in a
read-only sandbox, without your user configuration (so no other MCP server or hook runs), and it
passes the run file to the MCP server explicitly, because Codex does not pass the collector's
environment to an MCP server:

```json
"agent": {
  "enabled": true,
  "command": "codex",
  "args": [
    "exec", "--sandbox", "read-only", "--ignore-user-config", "--ephemeral",
    "-c", "mcp_servers.camusdb-dba.command=\"{workdir}/scripts/mcp.sh\"",
    "-c", "mcp_servers.camusdb-dba.env={CAMUS_DBA_RUN_FILE=\"{run_file}\"}",
    "-c", "mcp_servers.camusdb-dba.startup_timeout_sec=120",
    "-c", "mcp_servers.camusdb-dba.tool_timeout_sec=600",
    "{prompt}"
  ]
}
```

## Using it inside an application

The collector, the detectors and the tool logic are also packages: `CamusDB.Dba.Core`, `CamusDB.Dba.Sqlite`
and `CamusDB.Dba.Testing`. A host application can run them in its own process, with its own stores and its own
agent runtime. It needs no configuration file and no MCP server. See
[Run inside a host](https://github.com/camusdb/camusdb-dba/blob/main/docs/run-inside-a-host.md) and the example in
`examples/EmbeddedHost`.

## MCP tools

| Tool | Kind | Purpose |
|---|---|---|
| `list_findings`, `get_finding` | history | The detectors' findings with full evidence |
| `cluster_overview` | history | Nodes, views, resources, open transactions, partitions, restarts, setting changes |
| `top_statements`, `statement_history` | history | Statement shapes over a window, and one shape over time |
| `slow_queries` | history | Slow-log entries from all nodes, grouped by fingerprint |
| `index_usage` | history | Index reads and writes over a window, with observation coverage |
| `settings`, `engine_metrics` | history | Settings with drift, and engine counters over a window |
| `explain_query` | live, read-only | Plain `EXPLAIN` and candidate indexes. Refuses a `@placeholder`, because its plan misleads |
| `run_diagnostic_query` | live, read-only | One `SELECT`/`SHOW`/`DESCRIBE`/`EXPLAIN`, through the statement guard, with a `LIMIT` added. No `SELECT` when `diagnostics.allow_select` is `false` |
| `whatif_index` | branch, opt-in, destructive | Measured before and after for a candidate index; creates and drops a branch database |
| `collect_now` | live, read-only | A fresh snapshot and detection pass. Resolves no finding; waits `collect_interval_seconds` between snapshots |
| `record_recommendation`, `list_recommendations`, `update_finding_status` | agent store | The agent's output, with the run that recorded it |

The history tools that return statement text (`top_statements`, `slow_queries`, `get_finding`,
`cluster_overview`) and `run_diagnostic_query` return it normalized: each literal is `?`. The
option `include_raw_sql` returns the text as the application sent it, cut to 2000 characters.

## Safety

### Statements

- The collector sends only `SHOW` statements, all of them written in this repository.
- A statement that the agent writes, or that comes from the cluster (the sample statement that
  the `missing_index` detector explains), passes three layers:
  1. A guard refuses writes, more than one statement, `nextval`/`setval`, `FOR UPDATE`/`FOR SHARE`,
     and `EXPLAIN (ANALYZE)`. The guard reads literals and comments with the rules of the CamusDB
     lexer, so a write cannot hide in `E'…'`, `"…"` or `$$…$$`. It also refuses text that the two
     lexers can read differently: a character outside a literal that is not printable ASCII, a
     control character in a quoted literal, and `E'` after a digit, `@` or `~`.
  2. A node older than CamusDB 0.18.5 is refused.
  3. Every statement except a plain `SHOW` or `DESCRIBE` runs in a transaction that the client
     declares read-only. The server then refuses a write, DDL, `nextval` and `setval` that the
     guard missed, with the error `CADB0849`.
- One MCP server sends one live statement at a time, and at most `live_statements_per_minute`
  (default 30) per minute.
- A tool result goes to the model provider. Set `diagnostics.allow_select` to `false` when application rows must not
  go there. The live tools then accept only `SHOW`, `DESCRIBE` and plain `EXPLAIN`. They also refuse an `EXPLAIN` with
  a nested query, because the plan shows the value of that query. Some column values still pass, for example
  the lowest and the highest value in `SHOW STATISTICS`.
- The agent never runs `KILL TRANSACTION` or `CANCEL QUERY`. It recommends them to the operator.
- `whatif_index` is off until `experiments.allow_branch_experiments` is true. It accepts only a
  query and one `CREATE INDEX` / `ALTER TABLE … ADD INDEX` action per statement, refuses tables
  above `experiments.max_table_rows`, and drops its branch when it ends. A hard stop of the MCP
  server can leave the branch; the `observability` detector reports a branch older than one hour.

### Databases

`databases`, `exclude_databases` and the branch prefix apply everywhere. The collector drops the
rows of every other database from every view before it stores them. The MCP tools refuse such a
database as an argument, and drop its rows from live results.

### The headless agent

- The prompt names each finding by id, severity and detector only. Titles quote cluster data.
- In a headless run the agent cannot suppress a finding: `camusdb-dba set-status` does that, as
  the operator.
- Each status change (`finding_events`) and each recommendation records when it was made and by
  which run.
- The report escapes all text that it did not write, puts each SQL action in a fence that the SQL
  cannot close, labels each recommendation as written by the coding agent, and marks SQL that
  drops, grants, changes rows or a setting, or does more than one thing.

### Credentials

- Credentials come from environment variables that the configuration names, or from the
  `NodeCredentialSource` of a host application. They are never in the file. Each variable name
  must start with `CAMUS_DBA_`, so a configuration from someone else cannot send another secret
  of your environment to its endpoints.
- A headless run gets no credential in its environment: the collector removes every `CAMUS_DBA_*`
  variable from it. The collector writes the credentials of the one cluster under diagnosis to a
  run file (mode `0600`, in a directory of mode `0700`), and deletes it when the run ends. The MCP
  server reads the file that `CAMUS_DBA_RUN_FILE` names.
- **Limit.** The coding agent runs as your user, so it can still read the run file while the run
  lasts. The full fix is an MCP server that the collector hosts over HTTP on loopback, so that no
  process the agent starts holds a credential. That is not done yet.

## Data flow and retention

What leaves your network: the coding agent sends every tool result to its model provider
(Anthropic for Claude Code, OpenAI for Codex). Tool results contain:

- statement text, normalized unless a call asks for raw text;
- table, index and database names, settings (secret settings are masked), and server error text;
- user names and client addresses of open transactions;
- the rows that `run_diagnostic_query` reads, unless `diagnostics.allow_select` is `false`.

What stays on the host: the history file (`store_path`, default `~/.camusdb-dba/history.db`). Its
directory has mode `0700` and the file has mode `0600`. It holds the slow-log and statement text
as the server reports it, with literal values. The collector deletes, at most once per hour, what
is older than `retention_days`: snapshots, slow-log entries, table statistics, setting changes, agent runs,
statement shapes not seen since, and the settings of nodes not seen since. A finding that resolved
(or is suppressed and was not seen) before the cutoff keeps its title and recommendations, but its
evidence is cleared. An open finding keeps its evidence. `secure_delete` overwrites deleted rows
in the file.

## Tests

```sh
dotnet test tests/CamusDB.Dba.Tests
```

To leave out the live test: `--filter "FullyQualifiedName!~LiveCycleAgainstALocalNode"`.

The live test runs one real cycle against `CAMUS_DBA_TEST_ENDPOINT` (default
`http://localhost:5095`). It skips when no node answers.

## License

MIT. See [LICENSE.txt](https://github.com/camusdb/camusdb-dba/blob/main/LICENSE.txt).
