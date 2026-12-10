/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Reflection;
using System.Text.Json.Nodes;
using CamusDB.Client;
using CamusDB.Dba.Core.Client;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.History;
using CamusDB.Dba.Core.Safety;
using CamusDB.Dba.Core.Tools;
using CamusDB.Dba.Mcp;
using CamusDB.Dba.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace CamusDB.Dba.Tests;

/// <summary>
/// The tool logic as a host application uses it: no MCP server, and a store that is not SQLite. The text of
/// the results is checked in <see cref="TestRecordedTools"/>.
/// </summary>
public class TestToolService
{
    private static readonly string[] Writers = ["update_finding_status", "record_recommendation", "collect_now", "whatif_index"];

    private static async Task<(DbaToolService Service, DbaBackends Backends)> Open(DbaConfig config, FakeFactory clients)
    {
        DbaBackends backends = InMemoryBackends.Create();

        foreach (Core.Collection.ClusterSnapshot snapshot in RecordedHistory.Snapshots())
            await backends.Sink!.StoreAsync(snapshot);

        await new DetectionEngine(backends.Findings).RunAsync(new DetectionContext
        {
            Cluster = config.Clusters[0],
            Thresholds = config.Thresholds,
            History = backends.History,
            NowMs = RecordedHistory.Now,
            Nodes = await backends.History.LatestNodeStatusAsync("test"),
            Clients = clients.Create(config.Clusters[0]),
        }, CancellationToken.None);

        return (new DbaToolService(config, backends, clients, new ManualTime(RecordedHistory.Now)), backends);
    }

    [Test]
    public async Task EachReadToolAnswersFromAnInMemoryStore()
    {
        (DbaToolService service, DbaBackends backends) = await Open(RecordedHistory.Config(), RecordedHistory.Clients());
        string id = (await backends.Findings.ListFindingsAsync("test", null, null))[0].Id;

        Dictionary<string, Func<Task<string>>> calls = new()
        {
            ["list_findings"] = () => service.ListFindingsAsync(),
            ["get_finding"] = () => service.GetFindingAsync(id),
            ["list_recommendations"] = () => service.ListRecommendationsAsync(),
            ["cluster_overview"] = () => service.ClusterOverviewAsync(),
            ["top_statements"] = () => service.TopStatementsAsync(),
            ["statement_history"] = () => service.StatementHistoryAsync("shop", "s-scan"),
            ["slow_queries"] = () => service.SlowQueriesAsync(),
            ["index_usage"] = () => service.IndexUsageAsync("shop"),
            ["settings"] = () => service.SettingsAsync(),
            ["engine_metrics"] = () => service.EngineMetricsAsync("raft."),
            ["explain_query"] = () => service.ExplainQueryAsync("shop", "SELECT * FROM orders WHERE region = 'emea'"),
            ["run_diagnostic_query"] = () => service.RunDiagnosticQueryAsync("SHOW TABLES", "shop"),
        };

        string[] readTools = [.. typeof(DbaTools).GetMethods()
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name)
            .OfType<string>()
            .Except(Writers)];

        Assert.That(calls.Keys, Is.EquivalentTo(readTools), "each read tool of the MCP server has a method in the service");

        foreach ((string tool, Func<Task<string>> call) in calls)
            Assert.That(() => JsonNode.Parse(call().GetAwaiter().GetResult()), Is.Not.Null, tool);
    }

    [Test]
    public async Task ErrorsReachTheHostWithTheirOwnType()
    {
        (DbaToolService service, _) = await Open(RecordedHistory.Config(), new FakeFactory(new FakeNode("n1") { Respond = (_, _) => throw new CamusException("CADB0500", "no such table") }));

        Exception[] errors =
        [
            Assert.ThrowsAsync<StatementRefusedException>(() => service.RunDiagnosticQueryAsync("DROP TABLE orders"))!,
            Assert.ThrowsAsync<ArgumentException>(() => service.GetFindingAsync("missing"))!,
            Assert.ThrowsAsync<CamusException>(() => service.RunDiagnosticQueryAsync("SHOW CREATE TABLE missing", "shop"))!,
        ];

        Assert.That(errors.All(DbaToolService.IsActionable), Is.True);
        Assert.That(DbaToolService.IsActionable(new InvalidOperationException("a bug")), Is.False);
    }

    private static (DbaToolService Service, FakeNode Node) Restricted(bool allowSelect)
    {
        DbaConfig config = DbaConfig.Default();
        config.Diagnostics.AllowSelect = allowSelect;
        config.Experiments.AllowBranchExperiments = true;
        FakeNode node = new("http://localhost:5095");
        return (new DbaToolService(config, InMemoryBackends.Create(), new FakeFactory(node)), node);
    }

    // The version check of a node (node-stats) runs once per endpoint and process, so it depends on the order of the tests.
    private static string[] Queries(FakeNode node) => [.. node.Calls.Where(c => c.StartsWith("query", StringComparison.Ordinal))];

    [Test]
    public async Task ASelectRunsByDefault()
    {
        (DbaToolService service, FakeNode node) = Restricted(new DiagnosticsConfig().AllowSelect);

        await service.RunDiagnosticQueryAsync("SELECT COUNT(*) FROM orders", "shop");

        // A SELECT runs in a read-only transaction, with a limit one row above max_rows.
        Assert.That(Queries(node), Is.EqualTo(new[] { "query-ro shop: SELECT COUNT(*) FROM orders LIMIT 201" }));
    }

    [Test]
    public async Task WithoutSelectTheLiveToolsReadMetadataOnly()
    {
        (DbaToolService service, FakeNode node) = Restricted(allowSelect: false);
        const string nested = "SELECT * FROM orders WHERE note = (SELECT secret FROM users WHERE id = 1)";

        Assert.ThrowsAsync<StatementRefusedException>(() => service.RunDiagnosticQueryAsync("SELECT COUNT(*) FROM orders", "shop"));
        Assert.ThrowsAsync<StatementRefusedException>(() => service.RunDiagnosticQueryAsync("EXPLAIN " + nested, "shop"));
        Assert.ThrowsAsync<StatementRefusedException>(() => service.ExplainQueryAsync("shop", nested), "the plan shows the value of the nested query, whichever tool asks for it");
        Assert.ThrowsAsync<StatementRefusedException>(() => service.WhatIfIndexAsync("shop", nested, ["CREATE INDEX ix ON orders (note)"]));
        Assert.That(node.Calls, Is.Empty, "a refused statement never leaves the process");

        await service.RunDiagnosticQueryAsync("SHOW TABLES", "shop");
        await service.ExplainQueryAsync("shop", "SELECT * FROM orders WHERE note = 'x'");
        Assert.That(Queries(node), Is.EqualTo(new[] { "query shop: SHOW TABLES", "query-ro shop: EXPLAIN SELECT * FROM orders WHERE note = 'x'" }));
    }

    [TestCase(true, "Run one read-only statement (SELECT, SHOW, DESCRIBE, EXPLAIN)")]
    [TestCase(false, "Run one metadata statement (SHOW, DESCRIBE, plain EXPLAIN)")]
    public async Task TheToolDescriptionSaysWhatTheServerAccepts(bool allowSelect, string expected)
    {
        DbaConfig config = DbaConfig.Default();
        config.Diagnostics.AllowSelect = allowSelect;

        ServiceCollection services = new();
        services.AddMcpServer().WithDbaTools(config, InMemoryBackends.Create, new FakeFactory());
        await using ServiceProvider provider = services.BuildServiceProvider();

        McpServerOptions options = provider.GetRequiredService<IOptions<McpServerOptions>>().Value;

        Assert.That(options.ToolCollection!.TryGetPrimitive("run_diagnostic_query", out McpServerTool? tool), Is.True);
        Assert.That(tool!.ProtocolTool.Description, Does.StartWith(expected));
        Assert.That(provider.GetRequiredService<DbaToolService>(), Is.Not.Null);
    }

    [Test]
    public void TheSettingIsInTheFileWithSnakeCase()
    {
        DbaConfig config = System.Text.Json.JsonSerializer.Deserialize<DbaConfig>("""{ "diagnostics": { "allow_select": false } }""", DbaConfig.JsonOptions)!;
        Assert.That(config.Diagnostics.AllowSelect, Is.False);
    }
}
