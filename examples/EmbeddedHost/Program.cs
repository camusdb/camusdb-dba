/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

// The smallest host of the DBA agent: no configuration file, no SQLite file, no MCP server. It runs one
// cycle against a node and asks each read tool once.
//
//   dotnet run --project examples/EmbeddedHost -- http://localhost:5095

using System.Text.Json.Nodes;
using CamusDB.Dba.Core.Client;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.History;
using CamusDB.Dba.Core.Monitoring;
using CamusDB.Dba.Core.Tools;
using CamusDB.Dba.Testing;
using Monitor = CamusDB.Dba.Core.Monitoring.Monitor;

string endpoint = args.Length > 0 ? args[0] : "http://localhost:5095";

DbaConfig config = new()
{
    Clusters = [new ClusterConfig { Name = "local", Nodes = [endpoint] }],

    // The results of the tools go to a model provider, so the tools of this host read no application rows.
    Diagnostics = new DiagnosticsConfig { AllowSelect = false },
};
config.Validate();

// The client asks before each connection. Null means "no credentials here": this node has no login.
NodeCredentialSource credentials = (_, _) => ValueTask.FromResult<NodeCredentials?>(null);

// A real host gives its own IHistoryReader, ISnapshotSink and IFindingStore.
InMemoryHistoryStore history = new();
InMemoryFindingStore findings = new();
using DbaBackends backends = new(history, history, findings, "in memory");

CamusNodeClientFactory clients = new(config, credentials);
Monitor monitor = new(config, backends, clients);

IReadOnlyList<CycleResult> cycle = await monitor.RunCycleAsync(runAgent: false, Console.WriteLine, CancellationToken.None);

if (cycle.Count != 1 || cycle[0].NodesReachable != 1 || cycle[0].Detection.Failed.Count > 0)
{
    Console.Error.WriteLine($"The cycle failed. Does a CamusDB node answer at {endpoint}?");
    return 1;
}

foreach (StoredFinding f in await backends.Findings.ListFindingsAsync("local", FindingStatus.Open, null))
    Console.WriteLine($"  {f.Severity,-8} {f.Id,-28} {f.Title}");

DbaToolService tools = new(config, backends, clients);
string finding = (await backends.Findings.ListFindingsAsync("local", null, null, 1)) is [StoredFinding first, ..] ? first.Id : "";

// EXPLAIN needs a database, so ask the node for one.
JsonNode databases = JsonNode.Parse(await tools.RunDiagnosticQueryAsync("SHOW DATABASES"))!;

if (databases["rows"]!.AsArray() is not [JsonNode row, ..])
{
    Console.Error.WriteLine("The node has no database. Create one first: CREATE DATABASE shop");
    return 1;
}

string database = row["Database"]!.GetValue<string>();

(string Tool, Func<Task<string>> Call)[] calls =
[
    ("list_findings", () => tools.ListFindingsAsync()),
    ("get_finding", () => tools.GetFindingAsync(finding)),
    ("list_recommendations", () => tools.ListRecommendationsAsync()),
    ("cluster_overview", () => tools.ClusterOverviewAsync()),
    ("top_statements", () => tools.TopStatementsAsync()),
    ("statement_history", () => tools.StatementHistoryAsync(database, "unknown-shape")),
    ("slow_queries", () => tools.SlowQueriesAsync()),
    ("index_usage", () => tools.IndexUsageAsync(database)),
    ("settings", () => tools.SettingsAsync("auto_analyze%")),
    ("engine_metrics", () => tools.EngineMetricsAsync("raft.")),
    ("explain_query", () => tools.ExplainQueryAsync(database, "SELECT 1")),
    ("run_diagnostic_query", () => tools.RunDiagnosticQueryAsync("SHOW DATABASES")),
    ("run_diagnostic_query (a SELECT)", () => tools.RunDiagnosticQueryAsync("SELECT 1", database)),
];

int failed = 0;

foreach ((string tool, Func<Task<string>> call) in calls)
{
    try
    {
        string json = await call();
        JsonNode.Parse(json);
        Console.WriteLine($"{tool}: {json.Length} characters of JSON");
    }
    catch (Exception ex) when (DbaToolService.IsActionable(ex))
    {
        // A host gives this message to the model, which can then correct its call.
        Console.WriteLine($"{tool}: {ex.GetType().Name}: {ex.Message}");
        failed++;
    }
}

// Only the SELECT must fail.
return failed == 1 ? 0 : 1;
