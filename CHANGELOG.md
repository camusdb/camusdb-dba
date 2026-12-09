# Changelog

The packages `CamusDB.Dba.Core`, `CamusDB.Dba.Sqlite` and `CamusDB.Dba.Testing` have one version. The major and the
minor number are those of the CamusDB server that the release is tested against.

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
