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
| `observability` | Unreachable nodes, missing views, disabled diagnostics, slow-log overflow | The collector's own view of each node | — |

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
- **Agent.** Claude Code or Codex reads `AGENTS.md`, investigates through the MCP tools, and calls
  `record_recommendation`. No tool writes to a production database.
- **What-if experiments** (opt-in). `whatif_index` branches the database with
  `CREATE DATABASE … BRANCH FROM`, builds the candidate index on the branch, compares
  `EXPLAIN (ANALYZE)` before and after, and drops the branch.

## Quick start

```sh
dotnet build CamusDB.Dba.slnx
dotnet publish src/CamusDB.Dba -c Release -o .local/bin

cp examples/camusdb-dba.example.json camusdb-dba.json     # edit the clusters
.local/bin/camusdb-dba collect --once                       # one snapshot + detection
.local/bin/camusdb-dba findings
.local/bin/camusdb-dba report --out report.md
```

Run continuously with `camusdb-dba collect`, or as a macOS service with
`examples/co.camusdb.dba.plist`.

`scripts/mcp.sh` runs the published binary and does not build it again when the source changes. After
each update of this repository, stop the collector and the sessions that use the MCP server, and run
the `dotnet publish` command again. A history file from an older version gets its new columns when
the new version opens it.

The agent is tested against CamusDB 0.20.0. An older server works too: a view that it does not have
becomes an `observability` finding, and the checks that need the view do not run.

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
with a cooldown.

## Using it with Codex

Register the server (see `examples/codex-config.toml`):

```sh
codex mcp add camusdb-dba -- "$PWD/scripts/mcp.sh"
```

Codex reads `AGENTS.md`. For headless runs, set `"command": "codex"` and `"args": ["exec", "{prompt}"]`
in the agent configuration.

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
| `run_diagnostic_query` | live, read-only | One `SELECT`/`SHOW`/`DESCRIBE`/`EXPLAIN`, through the statement guard. No `SELECT` when `diagnostics.allow_select` is `false` |
| `whatif_index` | branch, opt-in | Measured before and after for a candidate index |
| `collect_now` | live, read-only | A fresh snapshot and detection pass |
| `record_recommendation`, `list_recommendations`, `update_finding_status` | agent store | The agent's output |

## Safety

- The collector sends only `SHOW` statements. Live tools pass a guard that refuses writes, more
  than one statement, `nextval`/`setval`, `FOR UPDATE`/`FOR SHARE`, and `EXPLAIN (ANALYZE)`. The guard
  reads literals and comments with the rules of the CamusDB lexer, so a write cannot hide in
  `E'…'`, `"…"` or `$$…$$`.
- A tool result goes to the model provider. Set `diagnostics.allow_select` to `false` when application rows must not
  go there. The live tools then accept only `SHOW`, `DESCRIBE` and plain `EXPLAIN`. They also refuse an `EXPLAIN` with
  a nested query, because the plan shows the value of that query. Some column values still pass, for example
  the lowest and the highest value in `SHOW STATISTICS`.
- The agent never runs `KILL TRANSACTION` or `CANCEL QUERY`. It recommends them to the operator.
- `whatif_index` is off until `experiments.allow_branch_experiments` is true. It accepts only a
  query and `CREATE INDEX` / `ALTER TABLE … ADD INDEX`, refuses tables above
  `experiments.max_table_rows`, and always drops its branch.
- Credentials come from environment variables that the configuration names. They are never in
  the file.

## Tests

```sh
dotnet test tests/CamusDB.Dba.Tests
```

The live test runs one real cycle against `CAMUS_DBA_TEST_ENDPOINT` (default
`http://localhost:5095`). It skips when no node answers.

## License

MIT. See [LICENSE.txt](https://github.com/camusdb/camusdb-dba/blob/main/LICENSE.txt).
