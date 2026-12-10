/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CamusDB.Dba.Mcp;

namespace CamusDB.Dba.Tests;

/// <summary>
/// Calls every MCP tool with its main argument forms, in a fixed order, and returns the text per tool.
/// An error is recorded with its type and its message, because the agent reads the message.
/// </summary>
/// <param name="tools">The tools under test.</param>
/// <param name="advance">Moves the clock of the tools, so that each new snapshot is newer than the last one.</param>
internal sealed partial class RecordedToolCalls(DbaTools tools, Action<TimeSpan> advance)
{
    private readonly SortedDictionary<string, StringBuilder> results = new(StringComparer.Ordinal);

    // The name of an experiment branch has the time and a random suffix.
    [GeneratedRegex("dba_whatif_[0-9]{14}_[0-9a-f]{6}")]
    private static partial Regex BranchName();

    private async Task<string> Call(string tool, string label, Func<DbaTools, Task<string>> body)
    {
        string text;

        try
        {
            text = await body(tools);
        }
        catch (Exception ex)
        {
            text = $"{ex.GetType().Name}: {ex.Message}";
        }

        if (!results.TryGetValue(tool, out StringBuilder? into))
            results[tool] = into = new StringBuilder();

        into.Append("### ").Append(label).Append('\n').Append(BranchName().Replace(text, "dba_whatif_BRANCH")).Append('\n');
        return text;
    }

    public async Task<IReadOnlyDictionary<string, string>> RunAsync()
    {
        string all = await Call("list_findings", "status=all limit=500", t => t.ListFindings(status: "all", limit: 500));
        string[] ids = [.. JsonNode.Parse(all)!.AsArray().Select(f => f!["id"]!.GetValue<string>())];

        await Call("list_findings", "defaults", t => t.ListFindings());
        await Call("list_findings", "min_severity=critical limit=2", t => t.ListFindings("test", min_severity: "critical", limit: 2));
        await Call("list_findings", "unknown status", t => t.ListFindings(status: "nope"));

        foreach (string id in ids.Order(StringComparer.Ordinal))
            await Call("get_finding", id, t => t.GetFinding(id));

        await Call("get_finding", "unknown id", t => t.GetFinding("missing"));

        await Call("cluster_overview", "defaults", t => t.ClusterOverview());
        await Call("cluster_overview", "unknown cluster", t => t.ClusterOverview("nope"));

        foreach (string order in (string[])["total_ms", "mean_ms", "calls", "rows_read", "read_amplification", "retries", "errors", "plan_changes"])
            await Call("top_statements", $"order_by={order}", t => t.TopStatements(order_by: order));

        await Call("top_statements", "window=10 database=shop limit=2", t => t.TopStatements("test", 10, "calls", "shop", 2));
        await Call("top_statements", "database without statements", t => t.TopStatements(database: "other"));

        await Call("statement_history", "s-slow, 2 h in 15 min", t => t.StatementHistory("shop", "s-slow", hours: 2));
        await Call("statement_history", "s-scan, 240 h in 1 day", t => t.StatementHistory("shop", "s-scan", "test", 240, 1440));

        await Call("slow_queries", "defaults", t => t.SlowQueries());
        await Call("slow_queries", "entries limit=3", t => t.SlowQueries(group: false, limit: 3));
        await Call("slow_queries", "6 days, database, limit=1", t => t.SlowQueries("test", 6 * 1440, "shop", limit: 1));

        await Call("index_usage", "defaults", t => t.IndexUsage("shop"));
        await Call("index_usage", "table=ORDERS days=30", t => t.IndexUsage("shop", "ORDERS", "test", 30));

        await Call("settings", "defaults", t => t.Settings());
        await Call("settings", "like, only changed", t => t.Settings("slow_query%", true, "test"));

        await Call("engine_metrics", "kahuna.", t => t.EngineMetrics("kahuna."));
        await Call("engine_metrics", "raft. 120 min", t => t.EngineMetrics("raft.", 120, "test"));

        await Call("explain_query", "select", t => t.ExplainQuery("shop", "SELECT * FROM orders WHERE region = 'emea' ORDER BY id"));
        await Call("explain_query", "explain on n2", t => t.ExplainQuery("shop", "EXPLAIN SELECT * FROM orders", node: "n2"));
        await Call("explain_query", "placeholder", t => t.ExplainQuery("shop", "SELECT * FROM orders WHERE id = @id"));
        await Call("explain_query", "write", t => t.ExplainQuery("shop", "DELETE FROM orders"));
        await Call("explain_query", "unknown node", t => t.ExplainQuery("shop", "SELECT 1", node: "n9"));

        await Call("run_diagnostic_query", "show", t => t.RunDiagnosticQuery("SHOW INDEXES FROM orders", "shop"));
        await Call("run_diagnostic_query", "select", t => t.RunDiagnosticQuery("SELECT 1", "shop", node: "n2", max_rows: 5));
        await Call("run_diagnostic_query", "select without a database", t => t.RunDiagnosticQuery("SELECT 1", node: "n2"));
        await Call("run_diagnostic_query", "write", t => t.RunDiagnosticQuery("DROP TABLE orders", "shop"));
        await Call("run_diagnostic_query", "two statements", t => t.RunDiagnosticQuery("SHOW TABLES; DROP TABLE orders", "shop"));
        await Call("run_diagnostic_query", "node down", t => t.RunDiagnosticQuery("SHOW TABLES", node: "n3"));

        await Call("whatif_index", "one index", t => t.WhatIfIndex("shop", "SELECT * FROM orders WHERE region = 'emea'", ["CREATE INDEX ix_region ON orders (region)"], runs: 2));
        await Call("whatif_index", "not an index", t => t.WhatIfIndex("shop", "SELECT * FROM orders", ["DROP TABLE orders"]));

        await Call("record_recommendation", "two actions", t => t.RecordRecommendation(ids[0], "Add an index", "Full scan",
            [
                new DbaTools.ActionInput { Description = "Create it", Sql = "CREATE INDEX ix ON orders (region)", Rollback = "DROP INDEX ix ON orders" },
                new DbaTools.ActionInput { Description = "Tell the owner" },
            ],
            "top_statements, 60 min: 60 calls", "backfill load", "top_statements: mean_ms < 20", "HIGH", "claude-code"));
        await Call("record_recommendation", "no action", t => t.RecordRecommendation(ids[0], "s", "d", [], "e", "r", "v", "low"));
        await Call("record_recommendation", "unknown finding", t => t.RecordRecommendation("missing", "s", "d", [new DbaTools.ActionInput()], "e", "r", "v", "low"));

        await Call("list_recommendations", "defaults", t => t.ListRecommendations());
        await Call("list_recommendations", "other cluster", t => t.ListRecommendations(cluster: "other"));

        await Call("update_finding_status", "acknowledged", t => t.UpdateFindingStatus(ids[0], "acknowledged", "known"));
        await Call("update_finding_status", "suppressed", t => t.UpdateFindingStatus(ids[1], "Suppressed", "intended"));
        await Call("update_finding_status", "resolved", t => t.UpdateFindingStatus(ids[2], "resolved", "x"));
        await Call("update_finding_status", "unknown id", t => t.UpdateFindingStatus("missing", "open", "x"));
        await Call("get_finding", "after the recommendation and the note", t => t.GetFinding(ids[0]));
        await Call("list_findings", "acknowledged", t => t.ListFindings(status: "acknowledged"));

        advance(TimeSpan.FromMinutes(1));
        await Call("collect_now", "defaults", t => t.CollectNow());
        advance(TimeSpan.FromMinutes(1));
        await Call("collect_now", "with table statistics", t => t.CollectNow("test", true));
        await Call("collect_now", "again at once", t => t.CollectNow());
        advance(TimeSpan.FromMinutes(10));
        await Call("collect_now", "with table statistics, ten minutes later", t => t.CollectNow("test", true));
        await Call("cluster_overview", "after collect_now", t => t.ClusterOverview());

        return results.ToDictionary(r => r.Key, r => r.Value.ToString());
    }
}
