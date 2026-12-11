# Changelog

The packages `CamusDB.Dba.Core`, `CamusDB.Dba.Sqlite` and `CamusDB.Dba.Testing` have one version. The major and the
minor number are those of the CamusDB server that the release is tested against.

## 0.20.2

A host can let the collector send credentials to a node over a private `http` link.

### Added

- `ClusterConfig.AllowInsecureCredentials` (`allow_insecure_credentials` in the file, default false). When it is on,
  each connection string of the cluster has `AllowInsecureCredentials=true`, so `CamusDB.Client` sends the password
  or the token to a node over plain `http` to another host. Turn it on only for a link that protects them: a
  private network, a VPN, or a tunnel. Without it, the client refuses with `CADB0519`. A node that requires TLS
  for a login still refuses plain `http`.

### Changed

- The `observability` detector reports a `CADB0519` refusal as `credentials_refused:<node>`, not as
  `unreachable:<node>` ("does not answer"): the node can be up. The title says whether the client or the node
  refused, and the evidence has `code`, `refused_by` and `allow_insecure_credentials`. An open `unreachable:`
  finding of such a node resolves.
- `DbaConfig.Warnings` says, for each node on plain `http` to another host, whether the client sends credentials
  to it.

## 0.20.1

The fixes of a security review (`SECURITY-AUDIT.md`).

### Breaking changes

- `IFindingStore.SetFindingStatusAsync` takes the time and the `Actor` of the change:
  `(id, status, note, nowMs, actor, ct)`. A null note still keeps the old note of the finding.
- `IFindingStore.AddRecommendationAsync` takes the `Actor` that records the recommendation, after `nowMs`.
- `IFindingStore` has two new methods. `FindingEventsAsync` returns the status changes of a finding, oldest first.
  `LastAgentRunStartMsAsync` returns the start of the newest agent run of a cluster, or null.
- `INodeClient` has a new method, `ReadOnlyQueryAsync`: one statement in a transaction that the client declares
  read-only. It needs CamusDB 0.18.5 or later.
- `DbaToolService` results:
  - Statement text (`sample_sql`, `sql`, `last_sql`) is normalized: each literal is `?`. The new argument
    `includeRawSql` returns the text as the application sent it, cut to 2000 characters. The grouped
    `slow_queries` result has `sample_sql` only with `includeRawSql`.
  - `run_diagnostic_query` adds `LIMIT max_rows + 1` to a query without a limit, and returns the statement that it
    sent (`statement`) and `rows_dropped_by_database_filter`. A statement other than a plain `SHOW` or `DESCRIBE`
    needs a database.
  - `collect_now` is refused when the newest snapshot is younger than `collect_interval_seconds`. It resolves no
    finding, and it reads the table statistics at most once in 10 minutes (`table_stats`).
  - `update_finding_status` and `record_recommendation` return `recorded_by`. `get_finding` returns `status_changes`.
    `cluster_overview` returns `experiment_branches` for each node. `settings` and `cluster_overview` show a
    setting value whose name says that it is a secret as `********`.
  - A database that `databases`, `exclude_databases` or the branch prefix leaves out is refused as an argument
    (`ArgumentException`) and dropped from each result.
- `DbaConfig.Load` reads `camusdb-dba.json` next to the binary, not in the current directory. A file that `--config`
  or `$CAMUS_DBA_CONFIG` names must exist. A credential variable must start with `CAMUS_DBA_`.

### Added

- `Actor` and `FindingEvent`. A `DbaToolService` for a headless agent run (`Actor.AgentRun`) refuses to suppress a
  finding.
- `Recommendation.RecordedBy` and `Recommendation.AgentRunId`: who stored the recommendation, apart from the
  `Author` that the agent gives.
- `GuardedQuery` and `ServerVersionGate`: every live statement passes the guard again, needs CamusDB 0.18.5 or later,
  and runs read-only unless it is a plain `SHOW` or `DESCRIBE`.
- `LiveBudget` and `DbaConfig.LiveStatementsPerMinute` (default 30): one live statement at a time.
- `SqlRedaction`, `RecommendationReview` and `PrivateFiles`.
- `AgentRunFile`: the agent process gets no credential. The MCP server of a headless run reads the credentials of
  its cluster from a private run file (`CAMUS_DBA_RUN_FILE`).
- `AgentConfig.MinMinutesBetweenRuns` (default 30) and `AgentLauncher.RunAllowedNowAsync`. `AgentLauncher` does not
  start an agent in a directory without `AGENTS.md`.
- `NodeSnapshot.ExperimentBranches`, `NodeStatus.ExperimentBranches` and `NodeResources.Version`. The `observability`
  detector reports an experiment branch older than one hour.
- `StatementGuard.NeedsReadOnlyTransaction` and `StatementGuard.WithRowLimit`.
- `DetectionEngine.RunAsync` and `Monitor.RunClusterAsync` take `countCleanRuns`. Only the collector counts clean runs.
- Store scenarios: `StatusChangesAreLogged`, `RecommendationsNameTheAgentRun`, `TheLastAgentRunStartComesBack`, and
  the experiment branches in `TheNewestNodeStatusComesBack`.
- The command `camusdb-dba set-status`, and `report --raw-sql`.

### Changed

- `StatementGuard` refuses text that the CamusDB lexer can read differently: a character outside a literal that
  is not printable ASCII, a control character in a quoted literal, and `E'` after a digit, `@` or `~`.
  `RequireIndexDdl` refuses an `ALTER TABLE` with more than one action.
- The collector drops the rows of an unwatched database from every view, and masks a setting whose name ends in
  `password`, `secret`, `token`, `credentials` or `key`.
- `MarkdownReport` escapes all text that it did not write, puts each SQL action in a fence that the SQL cannot
  close, labels each recommendation as written by the coding agent, and marks SQL for review.
- The SQLite file and its directory are private (`0600` and `0700`), and `secure_delete` is on. The store has a new
  table, `finding_events`, and new columns: `snapshots.branches`, `recommendations.recorded_by` and
  `recommendations.agent_run_id`. `PruneAsync` also deletes old statement shapes and the settings of nodes not seen
  since the cutoff, and clears the evidence of a finding that ended before the cutoff.

## 0.20.0

The first release as packages. A host application can run the DBA agent in its own process. See
[Run inside a host](docs/run-inside-a-host.md).

### Public contract

A host can depend on these types. A change that breaks one is in this file, under a heading of its own.

- The stores: `IHistoryReader`, `ISnapshotSink`, `IFindingStore`, `DbaBackends` and `CounterDelta`.
- The records that the stores exchange: `HistoryModels.cs`, and the snapshot records in `Collection/Models.cs`.
- `Finding`, `StoredFinding`, `Recommendation`, `RecommendedAction`, `Severity`, `FindingStatus` and `UpsertOutcome`.
  The id of a finding stays the same for the same cluster, detector and subject.
- `DbaConfig` and its sections.
- `Monitor`, `CycleResult`, `DetectionEngine`, `DetectionSummary`, `DetectionContext` and `IDetector`.
- `INodeClientFactory`, `INodeClient`, `CamusNodeClientFactory`, `NodeCredentials` and `NodeCredentialSource`.
- `StatementGuard` and `StatementRefusedException`.
- `DbaToolService`: the methods, and the keys of their JSON results.
- `StoreScenarios`, `HistoryScenarios`, `FindingScenarios` and the in-memory stores of `CamusDB.Dba.Testing`. A new version
  can add a scenario.

The other public types can change in each release. The evidence keys of a finding, the title texts and the
tables of the SQLite file are not part of the contract.

### Added

- `DbaToolService`: the logic of each tool, with no dependency on the MCP SDK.
- `CamusDB.Dba.Testing`: the store contract as scenarios, and in-memory stores.
- `NodeCredentialSource`: a host gives the credentials in code. The environment variables stay the default.
- A `TimeProvider` argument on `Monitor`, `SnapshotCollector`, `AgentLauncher`, `DbaToolService`, `BranchExperiment` and
  `MarkdownReport.RenderAsync`.
- The setting `diagnostics.allow_select`, default `true`. With `false`, the live tools accept only metadata statements
  (`StatementGuard.RequireMetadataOnly`).

### Changed

- Each method of the three store interfaces is asynchronous, has the suffix `Async` and takes a
  `CancellationToken`. `AgentLauncher.EligibleAsync` and `MarkdownReport.RenderAsync` follow.
- The SQLite store is in the package `CamusDB.Dba.Sqlite`. `SqliteBackends.Open` and `SqliteBackends.FromConfig` replace
  `DbaBackends.Sqlite` and `DbaBackends.FromConfig`. The file format did not change.

### Fixed

- Two detection runs at once, for example the collector and `collect_now`, could fail with a key error or
  report one finding as reopened two times. The SQLite store now changes a finding in one write transaction.
- A failed `PruneAsync` no longer ends `Monitor.RunForeverAsync`. The next cycle tries again.
