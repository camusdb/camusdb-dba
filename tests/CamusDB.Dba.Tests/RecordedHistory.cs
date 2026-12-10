/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.Analysis;
using CamusDB.Dba.Core.Client;
using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.Config;
using static CamusDB.Dba.Tests.TestHistory;

namespace CamusDB.Dba.Tests;

/// <summary>
/// Ten days of one sick cluster, the same on every run: two nodes that answer and one that does not,
/// with enough wrong that every detector reports something. The tool results and the findings for
/// this history are recorded under <c>Golden/</c>, so a change that should not alter them can prove
/// that it did not.
/// </summary>
internal static class RecordedHistory
{
    private const double HourMinutes = 60;

    private const double EndMinutes = 240 * HourMinutes;

    /// <summary>The time every recorded tool call sees as now.</summary>
    public static readonly long Now = Minutes(EndMinutes);

    public static readonly string[] Nodes = ["n1", "n2", "n3"];

    public static DbaConfig Config() => new()
    {
        Clusters = [new ClusterConfig { Name = Cluster, Nodes = [.. Nodes] }],
        Experiments = new ExperimentConfig { AllowBranchExperiments = true },
    };

    /// <summary>The snapshots, oldest first: one per hour, and one per five minutes in the last hour.</summary>
    public static IEnumerable<ClusterSnapshot> Snapshots()
    {
        for (double m = 0; m < EndMinutes - HourMinutes; m += HourMinutes)
            yield return Snapshot(m, tableStats: m % (10 * HourMinutes) == 0);

        for (double m = EndMinutes - HourMinutes; m <= EndMinutes; m += 5)
            yield return Snapshot(m, tableStats: m == EndMinutes);
    }

    private static ClusterSnapshot Snapshot(double m, bool tableStats)
    {
        long at = Minutes(m);
        ClusterSnapshot snapshot = new() { Cluster = Cluster, TakenAtMs = at };
        snapshot.Nodes.Add(Build("n1", m, startedAt: -5_000));
        snapshot.Nodes.Add(Build("n2", m, startedAt: m < 100 * HourMinutes ? -5_000 : 100 * HourMinutes - 10));
        snapshot.Nodes.Add(new NodeSnapshot { Cluster = Cluster, Node = "n3", TakenAtMs = at, Reachable = false, Error = "connection refused" });

        if (tableStats)
        {
            snapshot.TableStatsCollected = true;
            snapshot.TableStats.Add(new TableStatsRow("shop", "orders", 100_000 + (long)m, T0 - 86_400_000, 1_000 + (long)(m * 20), ["~pk", "ix_unused", "ix_used"]));
            snapshot.TableStats.Add(new TableStatsRow("shop", "users", 50_000, null, 0, ["~pk"]));
            snapshot.TableStats.Add(new TableStatsRow("shop", "fresh", 20_000, at - 60_000, 10, ["~pk"]));
        }

        return snapshot;
    }

    private static NodeSnapshot Build(string node, double m, double startedAt)
    {
        NodeSnapshot n = Node(node, Minutes(m));

        // Every counter starts at zero with the node, so the restart of n2 resets all of them.
        double since = startedAt < 0 ? m : m - startedAt;
        double recent = Math.Max(0, m - (EndMinutes - 15));
        double lastHour = Math.Max(0, m - (EndMinutes - HourMinutes));

        AddStatements(n, since, recent, lastHour);
        AddIndexes(n, node, since, startedAt);
        AddSlowQueries(n, m, recent);
        AddMetrics(n, node, since, recent);
        AddVariables(n, node, m);

        n.Resources = new NodeResources(
            1_000_000_000, node == "n1" ? 90_000_000 : 600_000_000, false, 42.5, 8, node == "n1" ? 20 : 1.5,
            2_000_000_000, node == "n2" ? 400_000_000 : 8_000_000_000, 16_000_000_000, (long)((m - startedAt) * 60));

        if (m < EndMinutes)
            return n;

        n.RunningQueries.Add(new RunningQueryRow("q1", "shop", null, "update", "executing", 95_000, "UPDATE orders SET note = 'x'"));
        n.OpenTransactions.Add(Tx($"{node}-t1.0", idleMs: 45_000, modifiedKeys: 3, ageMs: 700_000));
        n.OpenTransactions.Add(Tx($"{node}-t2.0", idleMs: 2_000, modifiedKeys: 0));
        n.Partitions.Add(new PartitionRow(1, "data", "active", "n1", node == "n1", false, 12.5, 3, 0.8, node == "n1" ? 25_000 : null, node == "n1" ? 1 : null));
        n.Partitions.Add(new PartitionRow(2, "data", "active", "n2", node == "n2", true, 4.25, 0, 0.2, node == "n2" ? 10 : null, node == "n2" ? 0 : null));
        return n;
    }

    private static void AddStatements(NodeSnapshot n, double since, double recent, double lastHour)
    {
        long scan = (long)since;
        n.StatementStats.Add(Stmt("s-scan", scan, scan * 50, rowsRead: scan * 10_000, rowsReturned: scan * 10, fullScans: scan,
            sql: "SELECT * FROM orders WHERE region = 'emea'"));

        long steady = (long)(since * 10);
        n.StatementStats.Add(Stmt("s-slow", steady, steady * 10 + recent * 10 * 90, rowsRead: steady * 5, rowsReturned: steady, planChanges: recent > 0 ? 1 : 0,
            sql: "SELECT * FROM users WHERE email = 'a@b.com'"));

        long update = (long)(since * 2);
        n.StatementStats.Add(Stmt("s-upd", update, update * 8, rowsRead: update, rowsReturned: update, retries: update / 10, errors: update / 10, kind: "update",
            sql: "UPDATE orders SET note = 'x' WHERE id = 7"));

        long insert = (long)(since + lastHour * 60);
        n.StatementStats.Add(Stmt("s-ins", insert, insert * 2, kind: "insert", sql: "INSERT INTO orders (id, note) VALUES (1, 'x')"));

        if (lastHour > 0)
        {
            long fresh = (long)(lastHour * 5);
            n.StatementStats.Add(Stmt("s-new", fresh, fresh * 400, rowsRead: fresh * 100, rowsReturned: fresh * 50,
                sql: "SELECT count(*) FROM orders GROUP BY region", firstSeen: Minutes(EndMinutes - HourMinutes + 1)));
        }
    }

    private static void AddIndexes(NodeSnapshot n, string node, double since, double startedAt)
    {
        long writes = (long)(since * 3);
        long tracked = Minutes(startedAt);

        n.IndexUsage.Add(Idx("~pk", (long)since, writes, unique: true, trackedSince: tracked));
        n.IndexUsage.Add(Idx("ix_unused", 0, writes, trackedSince: tracked));
        n.IndexUsage.Add(Idx("ix_used", node == "n2" ? (long)since : 0, writes, trackedSince: tracked));
        n.IndexUsage.Add(Idx("ix_fk", 0, writes, constraintReads: (long)since, trackedSince: tracked));
        n.IndexUsage.Add(new IndexUsageRow("shop", "users", "ux_email", true, (long)since, 0, (long)since, Minutes(since), 4, tracked));
    }

    /// <summary>The ring holds 10 entries. Every four hours one arrives. In the last 15 minutes three a minute arrive, so the ring loses some between two readings.</summary>
    private static void AddSlowQueries(NodeSnapshot n, double m, double recent)
    {
        List<SlowQueryRow> all = [];
        long seq = 0;

        for (double at = 0; at <= Math.Min(m, EndMinutes - 15); at += 4 * HourMinutes)
            all.Add(Entry(++seq, at, "SELECT * FROM orders WHERE region = 'emea'", "select", null));

        for (int i = 0; i < (int)(recent * 3); i++)
            all.Add(Entry(++seq, EndMinutes - 15 + i / 3.0, i % 3 == 0 ? $"UPDATE orders SET note = 'x' WHERE id = {i}" : $"SELECT * FROM orders WHERE region = 'r{i}'",
                i % 3 == 0 ? "update" : "select", i % 3 == 0 ? "CADB0502" : null));

        n.SlowQueries.AddRange(all.TakeLast(10));
    }

    private static SlowQueryRow Entry(long seq, double at, string sql, string kind, string? error) =>
        new(seq, Minutes(at), 1_200 + seq, "shop", "app", kind, 10, 50_000, error is null, seq % 7 == 0, error is null ? "completed" : "failed", error, sql, SqlFingerprint.Of(sql));

    private static void AddMetrics(NodeSnapshot n, string node, double since, double recent)
    {
        void Counter(string name, double value) => n.EngineMetrics.Add(new EngineMetric("kahuna", name, "", "counter", value, value, null, null, null));
        void Gauge(string name, double value, string tags = "") => n.EngineMetrics.Add(new EngineMetric("kahuna", name, tags, "gauge", 1, null, null, null, value));

        Counter("kahuna.transactions.range_lock_acquire_intent_conflicts", since + recent * 100);
        Counter("kahuna.kv.retry_waits", since * 2);
        Gauge("kahuna.tx_admission.queued", recent > 0 ? 4 : 0, "priority=normal");
        Gauge("kahuna.tx_admission.rejected_queue_full", node == "n1" ? 7 + (recent >= 5 ? 3 : 0) : 0);
        Counter("raft.elections_started_total", 1 + (recent >= 10 ? 1 : 0));
        n.EngineMetrics.Add(new EngineMetric("kommander", "raft.heartbeat_delay_ms", "", "histogram", since * 60, since * 60 * 4 + recent * 60 * 400, 0.1, 900, null));
        Gauge("raft.wal.write_stalled", node == "n2" && recent > 0 ? 1 : 0);
        Gauge("raft.wal.delayed_write_rate", 0);

        if (recent > 0)
        {
            Counter("join.nested_loop_fallbacks", (int)recent);
            Counter("statement_stats.dropped", (int)(recent * 2));
        }
    }

    private static void AddVariables(NodeSnapshot n, string node, double m)
    {
        void Set(string name, string? value, string? @default, string mutability = "runtime", string scope = "cluster", string source = "default") =>
            n.Variables.Add(new VariableRow(name, value, @default, value == @default ? "default" : source, mutability, scope));

        Set("auto_analyze_enabled", "false", "true", source: "cluster");
        Set("auto_analyze_fraction_stale_rows", "0.2", "0.2");
        Set("default_isolation_level", node == "n1" ? "serializable" : "read committed", "serializable", source: "config");
        Set("slow_query_log_enabled", "true", "false", source: "cluster");
        Set("slow_query_log_threshold_ms", m < EndMinutes - 12 * HourMinutes ? "1000" : "0", "1000", source: "cluster");
        Set("slow_query_log_max_entries", "10", "512", "restart", "node", "config");
        Set("statement_stats_max_shapes", m < EndMinutes - 20 * HourMinutes ? "1000" : "2000", "5000", "restart", "node", "config");
        Set("index_usage_enabled", "true", "true");
        Set("engine_metrics_enabled", node == "n2" ? "false" : "true", "true", "restart", "node", "env");
        Set("spill_enabled", "false", "true", source: "cluster");
        Set("transaction_idle_timeout_ms", "300000", "300000");
        Set("node_label", null, null, scope: "node");
    }

    /// <summary>What a live node answers while the tools run.</summary>
    public static SqlResult Answer(string? database, string sql) => sql switch
    {
        _ when sql.StartsWith("EXPLAIN (ANALYZE)", StringComparison.Ordinal) => FakeNode.Table(
        [
            [("node", "filter"), ("detail", "region = 'emea'"), ("actual_rows", 10L), ("rows_read", 0L), ("actual_time_ms", 12.5)],
            [("node", "table-scan"), ("detail", "table=orders"), ("actual_rows", 10_000L), ("rows_read", 10_000L), ("actual_time_ms", 11.0)],
        ]),
        _ when sql.StartsWith("EXPLAIN", StringComparison.Ordinal) => FakeNode.Table(
        [
            [("node", "sort"), ("detail", "id"), ("estimated_rows", 5L)],
            [("node", "filter"), ("detail", "region = 'emea'"), ("estimated_rows", 5L)],
            [("node", "table-scan"), ("detail", "table=orders"), ("estimated_rows", 100_000L)],
        ]),
        _ when sql.StartsWith("SHOW STATISTICS", StringComparison.Ordinal) => FakeNode.Rows(("kind", "table"), ("target", "orders"), ("estimated_rows", 1_000L), ("stale_mutations", 3L)),
        "SHOW DATABASES" => FakeNode.Table([[("Database", "shop")]]),
        "SHOW TABLES" => FakeNode.Table([[("Table", "orders")]]),
        "SHOW INDEXES FROM orders" => FakeNode.Table(
        [
            [("Table", "orders"), ("Index", "~pk"), ("Key", "id"), ("Unique", true), ("Include", null)],
            [("Table", "orders"), ("Index", "ix_used"), ("Key", "region, note DESC"), ("Unique", false), ("Include", "é <b>")],
        ]),
        // run_diagnostic_query adds a limit of max_rows + 1 to a query without one.
        _ when sql.StartsWith("SELECT 1", StringComparison.Ordinal) => FakeNode.Rows(("x", 1L), ("ratio", 0.5), ("text", "it's \"quoted\"")),
        _ => SqlResult.Empty,
    };

    /// <summary>The clients of the cluster: n1 and n2 answer, and n3 refuses the connection.</summary>
    public static FakeFactory Clients() => new(
        new FakeNode("n1") { Respond = Answer },
        new FakeNode("n2") { Respond = Answer },
        new FakeNode("n3") { Respond = (_, _) => throw new HttpRequestException("connection refused") });
}
