# Run inside a host

A host application can load the DBA agent as a package. The host then runs the collector, the detectors
and the tool logic in its own process, with its own database and its own agent runtime. It needs no
configuration file, no SQLite file, no MCP server and no coding agent on the machine.

| Package | Content | Dependencies |
|---|---|---|
| `CamusDB.Dba.Core` | Collector, detectors, report, tool logic, statement guard | `CamusDB.Client` |
| `CamusDB.Dba.Sqlite` | The store of the command-line program: one local file | Core, `Microsoft.Data.Sqlite` |
| `CamusDB.Dba.Testing` | The store contract as scenarios, and in-memory stores | Core |

[`examples/EmbeddedHost`](../examples/EmbeddedHost/Program.cs) is a complete host in one file. Run it against
a node:

```sh
dotnet run --project examples/EmbeddedHost -- http://localhost:5095
```

## Build the configuration in code

```csharp
DbaConfig config = new()
{
    Clusters = [new ClusterConfig { Name = "prod", Nodes = ["https://db1:7141", "https://db2:7141"] }],
    Diagnostics = new DiagnosticsConfig { AllowSelect = false },
};
config.Validate();
```

Call `Validate()`. `DbaConfig.Load` calls it for a file, and nothing calls it for an object. A cluster
without a node, or two clusters with one name, then gives an error at the start and not in a cycle.

`StorePath` has no effect in a host. Only `CamusDB.Dba.Sqlite` reads it.

## Give the credentials

The default is the environment: `ClusterConfig.UserEnv`, `PasswordEnv` and `AccessTokenEnv` name the
variables. A host with a secret store gives a `NodeCredentialSource` instead:

```csharp
CamusNodeClientFactory clients = new(config, async (cluster, ct) =>
{
    Secret secret = await secrets.GetAsync(cluster.Name, ct);
    return new NodeCredentials(secret.User, secret.Password);
});
```

The client calls the source before each connection, so a new password needs no restart. A cycle opens many
connections, so keep the answer in memory for a short time when the source is slow. A null result uses the
environment variables.

### A node on a private `http` link

`CamusDB.Client` sends no credential to a node on plain `http` to another host. It refuses with `CADB0519`, and
the `observability` detector opens a `credentials_refused` finding for the node. When the host reaches its nodes
over a link that protects the credentials (a private network, a VPN, or a tunnel that ends TLS elsewhere), turn
the option on for the cluster:

```csharp
new ClusterConfig { Name = "prod", Nodes = ["http://10.0.0.2:5096"], Protocol = "Grpc", AllowInsecureCredentials = true }
```

Do not put `AllowInsecureCredentials=true` in the endpoint text. The endpoint is also the name of the node in
every finding and in every tool lookup. The option changes only the client's rule: a node that requires TLS for
a login still refuses plain `http`.

## Supply the stores

`DbaBackends` takes three interfaces. Its constructor is the supported entry point for a host:

```csharp
DbaBackends backends = new(history, sink, findings, "history in ClickHouse, findings in CamusDB");
```

| Interface | Role |
|---|---|
| `IHistoryReader` | What the detectors, the tools and the report read |
| `ISnapshotSink` | What the collector writes. Null when the reader has another source, such as Prometheus |
| `IFindingStore` | The findings, the recommendations and the record of agent runs |

Three rules matter most, because a store that breaks one gives wrong findings and no error:

1. **A gap is not a zero.** When a node does not serve a view, clear the flag of the view in
   `NodeStatus.Capabilities` and return no rows. A zero makes `unused_index` recommend the drop of an index
   that is in use.
2. **The sink receives cumulative counters.** Store the change since the previous snapshot of the node.
   `CounterDelta.Of` handles a restart of the node.
3. **`UpsertFindingAsync` and `MarkCleanRunsAsync` are atomic.** Two detection runs can happen at once. Exactly
   one of them opens a new finding.

### Test the stores

`CamusDB.Dba.Testing` has the whole contract as scenarios. It needs no test framework. With NUnit:

```csharp
[TestCaseSource(typeof(StoreScenarios), nameof(StoreScenarios.All))]
public Task MyStoreKeepsTheContract(StoreScenario scenario) =>
    scenario.RunAsync(ct => OpenMyStoreAsync(ct), CancellationToken.None);
```

The factory must open the **same** storage on each call. A scenario that opens it twice acts as two
processes. The storage does not need to be empty, because each scenario uses a new cluster name.

### Retention

`Monitor` calls `ISnapshotSink.PruneAsync` one time per hour with a cutoff from `RetentionDays`. When the
database of the host has its own retention, such as a TTL on the table, make the method a no-op:

```csharp
public Task PruneAsync(long cutoffMs, CancellationToken ct = default) => Task.CompletedTask;
```

Keep the history for longer than the longest window that a detector reads: `UnusedIndexMinDays` (7 days)
and `BaselineHours` (24 hours) by default, and 30 days for pending restarts. Do not apply the retention to
the findings.

## Run the cycles

```csharp
Monitor monitor = new(config, backends, clients, time: timeProvider);
await monitor.RunCycleAsync(runAgent: false, log: line => logger.LogInformation("{Line}", line), ct);
```

Call `RunCycleAsync` from the scheduler of the host, or call `RunForeverAsync` in a background service. Keep
one `Monitor` object: it counts the cycles, to know when to read the table statistics and when to prune.

With `runAgent: false`, the monitor starts no process and reads no file. Read the new findings from
`CycleResult.Detection.NewFindingIds` and start your own agent with them. `AgentLauncher` and the `agent` section of
the configuration are for the command-line program.

The `TimeProvider` sets the time of the snapshots, the findings and the windows. A test of the host can move
it.

### Two replicas need a lock

The package takes no lock between processes. Two replicas that run the cycles at the same time store two
snapshots, send each `SHOW` statement two times, and count two clean runs where one minute passed. A finding then
resolves too early.

The host must take a lock or a lease around the cycle, so that one replica runs it. Hold it for the whole
cycle, and let it expire when the replica stops. `DbaToolService.CollectNowAsync` stores a snapshot and runs the
detectors too, so take the same lock there. All other tool methods are safe in each replica.

## Call the tools

`DbaToolService` has one method for each MCP tool, with the same arguments and the same JSON result. Give
them to your agent runtime as functions:

```csharp
DbaToolService tools = new(config, backends, clients, timeProvider);

try
{
    return await tools.TopStatementsAsync(cluster, windowMinutes: 60, orderBy: "total_ms", ct: ct);
}
catch (Exception ex) when (DbaToolService.IsActionable(ex))
{
    return ex.Message; // The model can correct its call.
}
```

`IsActionable` is true for a refused statement, a bad argument, a CamusDB error code, a node that does not
answer and a missing credential. Do not give the message of another exception to the model. It comes from a bug
or from your store.

Two more arguments of the constructor decide what the model can do:

- `actor`: who calls the tools. Give `Actor.AgentRun(id)` when no person approves the calls of the model. The
  service then refuses to suppress a finding, because a suppressed finding stays hidden from each later run. Each
  status change and each recommendation records the actor. The default is `Actor.InteractiveSession`.
- `budget`: the limit on live statements. One `LiveBudget` sends one statement at a time, and at most
  `DbaConfig.LiveStatementsPerMinute` per minute. Give all the services of a process the same budget; without one,
  each service makes its own.

`AGENTS.md` in the repository has the instructions for the model: the rules, the playbook for each detector and
the format of a recommendation.

### Keep application rows away from the model

A tool result goes to the model provider. The account of the agent can read each database on the node, and
`run_diagnostic_query` accepts a `SELECT` by default. Set `Diagnostics.AllowSelect` to `false` (`diagnostics.allow_select`
in the file) to change that:

- `run_diagnostic_query` accepts only `SHOW`, `DESCRIBE` and plain `EXPLAIN`. Give your runtime the text of
  `DbaToolService.DescribeDiagnosticQuery(config)` as the tool description, so that the model knows it.
- `run_diagnostic_query`, `explain_query` and `whatif_index` refuse a statement with a nested query. The planner
  runs an uncorrelated subquery and prints its value in the plan, so `EXPLAIN SELECT … WHERE note = (SELECT secret …)`
  returns the secret.

Some column values still pass, and only a privilege on the server can stop them:

- `SHOW STATISTICS` has the lowest and the highest value of a column.
- The slow log, the statement statistics and the findings have the SQL text of the application. The tools
  replace each literal with `?`, unless the call sets `includeRawSql`. Other column values of a live result are
  not changed.
- The plan of a view has the value of a subquery that the view itself contains.
