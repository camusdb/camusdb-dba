/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.History;
using static CamusDB.Dba.Testing.ScenarioData;

namespace CamusDB.Dba.Testing;

/// <summary>
/// The rules that an <see cref="IHistoryReader"/> and its <see cref="ISnapshotSink"/> must keep. The
/// detectors trust them: a store that breaks one gives wrong findings, not an error. See
/// <see cref="StoreScenarios"/> for the way to run them.
/// </summary>
public static class HistoryScenarios
{
    /// <summary>A window has its first millisecond and not its last one, in each method that takes a window.</summary>
    public static async Task WindowsAreHalfOpen(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);

        // One more of everything each minute, and a restart each minute.
        for (int minute = 0; minute <= 3; minute++)
        {
            NodeSnapshot n = d.Node("n1", minute);
            n.StatementStats.Add(d.Statement("s1", 100 + minute, 1_000 + minute * 10));
            n.IndexUsage.Add(d.Index("ix", 50 + minute, 20));
            n.EngineMetrics.Add(Counter("raft.sent", 500 + minute));
            n.Variables.Add(new VariableRow("cache", $"{minute}", "0", "file", "live", "node"));
            n.SlowQueries.Add(d.Slow(minute * 2 + 1, minute));
            n.Resources = new NodeResources(null, null, false, null, null, null, null, null, null, UptimeSeconds: 10);
            await d.StoreAsync(b, minute, ct, n).ConfigureAwait(false);
        }

        long from = d.Minute(1);
        long to = d.Minute(2);

        Equal(1, One(await b.History.StatementWindowsAsync(d.Cluster, from, to, ct: ct).ConfigureAwait(false), "StatementWindowsAsync").Calls, "StatementWindowsAsync takes [from, to)");
        Equal(1, One(await b.History.StatementSeriesAsync(d.Cluster, "shop", "s1", from, to, 60_000, ct).ConfigureAwait(false), "StatementSeriesAsync").Calls, "StatementSeriesAsync takes [from, to)");
        Equal(1, One(await b.History.IndexWindowsAsync(d.Cluster, from, to, ct: ct).ConfigureAwait(false), "IndexWindowsAsync").Reads, "IndexWindowsAsync takes [from, to)");
        Equal(1, One(await b.History.MetricWindowsAsync(d.Cluster, "raft.", from, to, ct).ConfigureAwait(false), "MetricWindowsAsync").DeltaCount, "MetricWindowsAsync takes [from, to)");
        Equal("1", One(await b.History.VariableChangesAsync(d.Cluster, from, to, ct).ConfigureAwait(false), "VariableChangesAsync").NewValue, "VariableChangesAsync takes [from, to)");
        Equal(from, One(await b.History.SlowQueriesAsync(d.Cluster, from, to, ct: ct).ConfigureAwait(false), "SlowQueriesAsync").Row.StartedAtMs, "SlowQueriesAsync takes [from, to)");
        Equal(1, (await b.History.RestartsAsync(d.Cluster, from, to, ct).ConfigureAwait(false)).GetValueOrDefault("n1"), "RestartsAsync takes [from, to)");
        Equal(1, (await b.History.SlowLogLostAsync(d.Cluster, from, to, ct).ConfigureAwait(false)).GetValueOrDefault("n1"), "SlowLogLostAsync takes [from, to)");
    }

    /// <summary>
    /// A cumulative counter that went down means that the node restarted. The new value is then the change,
    /// and the window has the calls before and after the restart.
    /// </summary>
    public static async Task ACounterResetInsideAWindowIsNotNegative(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);

        (long Calls, double Sent, long Reads, long? TrackedSince)[] readings =
        [
            (100, 500, 50, null),
            (130, 530, 60, null),
            (7, 20, 70, d.Minute(1.5)), // The node restarted. The index already has more reads than before.
            (12, 25, 75, d.Minute(1.5)),
        ];

        for (int minute = 0; minute < readings.Length; minute++)
        {
            NodeSnapshot n = d.Node("n1", minute);
            n.StatementStats.Add(d.Statement("s1", readings[minute].Calls, readings[minute].Calls * 10));
            n.EngineMetrics.Add(Counter("raft.sent", readings[minute].Sent));
            n.IndexUsage.Add(d.Index("ix", readings[minute].Reads, 0, readings[minute].TrackedSince));
            await d.StoreAsync(b, minute, ct, n).ConfigureAwait(false);
        }

        StatementWindow statement = One(await b.History.StatementWindowsAsync(d.Cluster, d.Minute(1), d.Minute(4), ct: ct).ConfigureAwait(false), "StatementWindowsAsync");
        Equal(30 + 7 + 5, statement.Calls, "The calls of a window with a restart are the sum of the changes before and after it");
        Equal(420.0, statement.TotalMs, "The time of a window with a restart is the sum of the changes before and after it");

        MetricWindow metric = One(await b.History.MetricWindowsAsync(d.Cluster, "raft.", d.Minute(1), d.Minute(4), ct).ConfigureAwait(false), "MetricWindowsAsync");
        Equal(30.0 + 20 + 5, metric.DeltaCount, "The change of an engine counter with a restart is the sum of the changes before and after it");

        IndexWindow index = One(await b.History.IndexWindowsAsync(d.Cluster, d.Minute(1), d.Minute(4), ct: ct).ConfigureAwait(false), "IndexWindowsAsync");
        Equal(10 + 70 + 5, index.Reads, "The reads of an index restart when tracked_since moves, also when the counter did not go down");
        Equal(1, index.Resets, "IndexWindow.Resets counts the restarts of the counters");
    }

    /// <summary>A value of a statement or an index is the sum over the nodes, and a metric stays per node.</summary>
    public static async Task CountersAreSummedOverTheNodes(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);

        NodeSnapshot Snap(string node, int minute, long value)
        {
            NodeSnapshot n = d.Node(node, minute);
            n.StatementStats.Add(d.Statement("s1", value, value * 10));
            n.IndexUsage.Add(d.Index("ix", value, value));
            n.EngineMetrics.Add(Counter("raft.sent", value));
            return n;
        }

        await d.StoreAsync(b, 0, ct, Snap("n1", 0, 100), Snap("n2", 0, 1_000)).ConfigureAwait(false);
        await d.StoreAsync(b, 1, ct, Snap("n1", 1, 140), Snap("n2", 1, 1_060)).ConfigureAwait(false);

        StatementWindow statement = One(await b.History.StatementWindowsAsync(d.Cluster, d.Minute(1), d.Minute(2), ct: ct).ConfigureAwait(false), "StatementWindowsAsync");
        Equal(
            (Calls: 100L, Errors: 10L, TotalMs: 1_000.0, SumSqMs: 2_000.0, RowsRead: 10_000L, RowsReturned: 200L, FullScans: 50L, Spills: 20L, Retries: 25L, PlanChanges: 33L, Nodes: 2),
            (statement.Calls, statement.Errors, statement.TotalMs, statement.SumSqMs, statement.RowsRead, statement.RowsReturned, statement.FullScans, statement.Spills, statement.Retries, statement.PlanChanges, statement.Nodes),
            "Each counter of a statement is the sum of its changes on the two nodes");
        Equal("SELECT * FROM orders WHERE region = 's1'", statement.SampleSql, "A statement window has its sample");
        Equal(50.0, statement.MaxMs, "MaxMs is the largest value of the nodes, not the sum");

        IndexWindow index = One(await b.History.IndexWindowsAsync(d.Cluster, d.Minute(1), d.Minute(2), ct: ct).ConfigureAwait(false), "IndexWindowsAsync");
        Equal((100L, 50L, 1_000L, 100L, 2), (index.Reads, index.ConstraintReads, index.EntriesRead, index.Writes, index.Nodes), "Each counter of an index is the sum of its changes on the two nodes");

        IReadOnlyList<MetricWindow> metrics = await b.History.MetricWindowsAsync(d.Cluster, "raft.", d.Minute(1), d.Minute(2), ct).ConfigureAwait(false);
        Equivalent([("n1", 40.0), ("n2", 60.0)], metrics.Select(m => (m.Node, m.DeltaCount)), "An engine metric has one series per node");
    }

    /// <summary>
    /// A view that a node does not serve clears the flag of the node, and gives no rows. "No reads" and
    /// "not measured" lead to opposite recommendations, so a zero in a gap makes the agent recommend the
    /// drop of an index that is in use.
    /// </summary>
    public static async Task AViewThatANodeDoesNotServeIsNotZero(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);
        const Capabilities old = AllViews & ~(Capabilities.StatementStats | Capabilities.IndexUsage | Capabilities.EngineStats | Capabilities.SlowQueries);

        for (int minute = 0; minute <= 1; minute++)
        {
            NodeSnapshot full = d.Node("n1", minute);
            full.StatementStats.Add(d.Statement("s1", 10 * (minute + 1), 100 * (minute + 1)));
            full.IndexUsage.Add(d.Index("ix", 10 * (minute + 1), 5));
            full.EngineMetrics.Add(Counter("raft.sent", 10 * (minute + 1)));

            NodeSnapshot partial = d.Node("n2", minute, old);
            partial.ViewErrors["SHOW INDEX USAGE"] = "not supported";

            NodeSnapshot down = new() { Cluster = d.Cluster, Node = "n3", TakenAtMs = d.Minute(minute), Reachable = false, Error = "refused" };
            await d.StoreAsync(b, minute, ct, full, partial, down).ConfigureAwait(false);
        }

        IReadOnlyList<NodeStatus> status = await b.History.LatestNodeStatusAsync(d.Cluster, ct).ConfigureAwait(false);
        Equivalent([("n1", (int)AllViews), ("n2", (int)old), ("n3", 0)], status.Select(s => (s.Node, (int)s.Capabilities)), "A node has the flags of the views that it served, and no other flag");
        Equal("not supported", status.Single(s => s.Node == "n2").ViewErrors.GetValueOrDefault("SHOW INDEX USAGE"), "A node status has the error of a view that the node refused");

        Equal(1, One(await b.History.StatementWindowsAsync(d.Cluster, d.Minute(0), d.Minute(2), ct: ct).ConfigureAwait(false), "StatementWindowsAsync").Nodes, "A node without statement statistics does not count in StatementWindow.Nodes");
        Equal(1, One(await b.History.IndexWindowsAsync(d.Cluster, d.Minute(0), d.Minute(2), ct: ct).ConfigureAwait(false), "IndexWindowsAsync").Nodes, "A node without index usage does not count in IndexWindow.Nodes");
        Equivalent(["n1"], (await b.History.MetricWindowsAsync(d.Cluster, "", d.Minute(0), d.Minute(2), ct).ConfigureAwait(false)).Select(m => m.Node), "A node without engine metrics has no metric series");

        // A cluster where no node serves the views has no rows at all.
        ScenarioData none = new();
        await none.StoreAsync(b, 0, ct, none.Node("n1", 0, old)).ConfigureAwait(false);
        await none.StoreAsync(b, 1, ct, none.Node("n1", 1, old)).ConfigureAwait(false);

        Empty(await b.History.StatementWindowsAsync(none.Cluster, none.Minute(0), none.Minute(2), ct: ct).ConfigureAwait(false), "Without statement statistics there is no statement window");
        Empty(await b.History.IndexWindowsAsync(none.Cluster, none.Minute(0), none.Minute(2), ct: ct).ConfigureAwait(false), "Without index usage there is no index window");
        Empty(await b.History.MetricWindowsAsync(none.Cluster, "", none.Minute(0), none.Minute(2), ct).ConfigureAwait(false), "Without engine metrics there is no metric window");
        Empty(await b.History.SlowQueriesAsync(none.Cluster, none.Minute(0), none.Minute(2), ct: ct).ConfigureAwait(false), "Without a slow log there is no slow query");
    }

    /// <summary>
    /// A snapshot without the view is not a zero in between. The next change is measured from the last value
    /// that the node gave.
    /// </summary>
    public static async Task AGapInAViewDoesNotRestartTheCounters(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);

        NodeSnapshot With(int minute, long value)
        {
            NodeSnapshot n = d.Node("n1", minute);
            n.StatementStats.Add(d.Statement("s1", value, value));
            n.IndexUsage.Add(d.Index("ix", value, 0));
            return n;
        }

        await d.StoreAsync(b, 0, ct, With(0, 1_000)).ConfigureAwait(false);
        await d.StoreAsync(b, 1, ct, d.Node("n1", 1, Capabilities.NodeStats)).ConfigureAwait(false);
        await d.StoreAsync(b, 2, ct, new NodeSnapshot { Cluster = d.Cluster, Node = "n1", TakenAtMs = d.Minute(2), Reachable = false, Error = "refused" }).ConfigureAwait(false);
        await d.StoreAsync(b, 3, ct, With(3, 1_005)).ConfigureAwait(false);

        Equal(5, One(await b.History.StatementWindowsAsync(d.Cluster, d.Minute(1), d.Minute(4), ct: ct).ConfigureAwait(false), "StatementWindowsAsync").Calls, "The change after a gap is measured from the last known value");
        Equal(5, One(await b.History.IndexWindowsAsync(d.Cluster, d.Minute(1), d.Minute(4), ct: ct).ConfigureAwait(false), "IndexWindowsAsync").Reads, "The index reads after a gap are measured from the last known value");
    }

    /// <summary>
    /// <see cref="IndexWindow.ObservedSinceMs"/> is the time when the last node started to report the index.
    /// The server counts for longer than that, but the store did not see those counters.
    /// </summary>
    public static async Task ObservedSinceIsNotBeforeTheFirstSample(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);

        NodeSnapshot Snap(string node, int minute)
        {
            NodeSnapshot n = d.Node(node, minute);
            n.IndexUsage.Add(d.Index("ix", 0, 100 + minute));
            return n;
        }

        await d.StoreAsync(b, 0, ct, Snap("n1", 0)).ConfigureAwait(false);
        Equal(d.Minute(0), One(await b.History.IndexWindowsAsync(d.Cluster, d.Minute(-600), d.Minute(1), ct: ct).ConfigureAwait(false), "IndexWindowsAsync").ObservedSinceMs, "ObservedSinceMs is the first sample, not tracked_since and not the start of the window");

        await d.StoreAsync(b, 5, ct, Snap("n1", 5), Snap("n2", 5)).ConfigureAwait(false);
        await d.StoreAsync(b, 6, ct, Snap("n1", 6), Snap("n2", 6)).ConfigureAwait(false);

        IndexWindow index = One(await b.History.IndexWindowsAsync(d.Cluster, d.Minute(-600), d.Minute(7), ct: ct).ConfigureAwait(false), "IndexWindowsAsync");
        Equal(d.Minute(5), index.ObservedSinceMs, "ObservedSinceMs is the latest of the first samples of the nodes");
        Equal((0L, 7L, 2, d.Minute(6)), (index.Reads, index.Writes, index.Nodes, index.LastSeenMs), "The first sample of a node adds nothing, and an index without reads still has a row");
    }

    /// <summary>
    /// A bucket starts at a multiple of its length. The buckets are oldest first, and a time without a sample
    /// has no bucket.
    /// </summary>
    public static async Task StatementBucketsAreAlignedAndHaveNoZeros(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);

        (double Minute, long Calls)[] readings = [(0, 100), (3, 110), (14, 130), (46, 170)];

        foreach ((double minute, long calls) in readings)
        {
            NodeSnapshot n = d.Node("n1", minute);
            n.StatementStats.Add(d.Statement("s1", calls, calls * 10));
            n.StatementStats.Add(d.Statement("other", calls * 7, calls));
            await d.StoreAsync(b, minute, ct, n).ConfigureAwait(false);
        }

        IReadOnlyList<StatementBucket> buckets = await b.History.StatementSeriesAsync(d.Cluster, "shop", "s1", d.Minute(1), d.Minute(60), 15 * 60_000, ct).ConfigureAwait(false);

        Sequence(
            [(d.Minute(0), 30L, 300.0), (d.Minute(45), 40L, 400.0)],
            buckets.Select(x => (x.BucketMs, x.Calls, x.TotalMs)),
            "A series has aligned buckets, oldest first, and no bucket for a time without a sample");
    }

    /// <summary>
    /// The sequence of the slow log counts each entry. A jump that the new entries do not explain is a loss.
    /// The ring gives an entry many times, and the store keeps it once.
    /// </summary>
    public static async Task SlowLogEntriesAreKeptOnceAndLossIsCounted(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);

        async Task Read(double minute, params long[] held)
        {
            NodeSnapshot n = d.Node("n1", minute);
            n.SlowQueries.AddRange(held.Select(seq => d.Slow(seq, seq)));
            await d.StoreAsync(b, minute, ct, n).ConfigureAwait(false);
        }

        await Read(20, 1, 2).ConfigureAwait(false);
        await Read(21, 1, 2, 3).ConfigureAwait(false);
        Equal(0, (await b.History.SlowLogLostAsync(d.Cluster, d.Minute(0), d.Minute(60), ct).ConfigureAwait(false)).GetValueOrDefault("n1"), "Entries that follow each other are not a loss");

        // The ring holds 8 to 10 now, so 4 to 7 were overwritten before the collector read them.
        await Read(22, 8, 9, 10).ConfigureAwait(false);
        Equal(4, (await b.History.SlowLogLostAsync(d.Cluster, d.Minute(0), d.Minute(60), ct).ConfigureAwait(false)).GetValueOrDefault("n1"), "Overwritten entries are counted as lost");

        IReadOnlyList<NodeSlowQuery> entries = await b.History.SlowQueriesAsync(d.Cluster, d.Minute(0), d.Minute(60), ct: ct).ConfigureAwait(false);
        Sequence([10L, 9, 8, 3, 2, 1], entries.Select(e => e.Row.Seq), "Each entry is kept once, newest first");
        Equal(new NodeSlowQuery("n1", d.Slow(10, 10)), entries[0], "A slow-log entry comes back with each field");
        Sequence([10L, 9], (await b.History.SlowQueriesAsync(d.Cluster, d.Minute(0), d.Minute(60), 2, ct).ConfigureAwait(false)).Select(e => e.Row.Seq), "The limit keeps the newest entries");
    }

    /// <summary>An uptime that is shorter than the time since the last snapshot is a restart.</summary>
    public static async Task RestartsAreCountedPerNode(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);

        NodeSnapshot Snap(string node, int minute, long uptimeSeconds)
        {
            NodeSnapshot n = d.Node(node, minute);
            n.Resources = new NodeResources(null, null, false, null, null, null, null, null, null, uptimeSeconds);
            return n;
        }

        // The first snapshot has nothing to compare with, so a short uptime is not a restart there.
        await d.StoreAsync(b, 0, ct, Snap("n1", 0, 5), Snap("n2", 0, 100)).ConfigureAwait(false);
        await d.StoreAsync(b, 10, ct, Snap("n1", 10, 605), Snap("n2", 10, 30)).ConfigureAwait(false);
        await d.StoreAsync(b, 20, ct, Snap("n1", 20, 1_205), Snap("n2", 20, 40)).ConfigureAwait(false);

        IReadOnlyDictionary<string, long> restarts = await b.History.RestartsAsync(d.Cluster, d.Minute(0), d.Minute(60), ct).ConfigureAwait(false);
        Equal((0L, 2L), (restarts.GetValueOrDefault("n1"), restarts.GetValueOrDefault("n2")), "A restart is an uptime that is shorter than the time since the last snapshot");
    }

    /// <summary>
    /// The first reading of a setting is not a change. A later difference is one, with the old and the new
    /// value, and <see cref="IHistoryReader.VariablesAsync"/> gives the newest value.
    /// </summary>
    public static async Task SettingChangesAreRecorded(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);

        NodeSnapshot Snap(string node, int minute, string? cache)
        {
            NodeSnapshot n = d.Node(node, minute);
            n.Variables.Add(new VariableRow("cache_size", cache, "64", "cluster", "restart", "cluster"));
            n.Variables.Add(new VariableRow("spill_enabled", "true", "true", "default", "live", "node"));
            return n;
        }

        await d.StoreAsync(b, 0, ct, Snap("n1", 0, "64"), Snap("n2", 0, "64")).ConfigureAwait(false);
        Empty(await b.History.VariableChangesAsync(d.Cluster, d.Minute(0), d.Minute(60), ct).ConfigureAwait(false), "The first reading of a setting is not a change");

        await d.StoreAsync(b, 1, ct, Snap("n1", 1, "128"), Snap("n2", 1, "64")).ConfigureAwait(false);
        await d.StoreAsync(b, 2, ct, Snap("n1", 2, null), Snap("n2", 2, "64")).ConfigureAwait(false);

        Sequence(
            [new VariableChange("n1", "cache_size", "128", null, d.Minute(2)), new VariableChange("n1", "cache_size", "64", "128", d.Minute(1))],
            await b.History.VariableChangesAsync(d.Cluster, d.Minute(0), d.Minute(60), ct).ConfigureAwait(false),
            "A change has the old and the new value, newest first, and a null value stays null");

        IReadOnlyList<StoredVariable> cache = await b.History.VariablesAsync(d.Cluster, "cache%", ct).ConfigureAwait(false);
        Equivalent([("n1", "null"), ("n2", "64")], cache.Select(v => (v.Node, v.Value ?? "null")), "VariablesAsync has the newest value of each node, and the LIKE pattern filters on the name");
        Equal(new StoredVariable("n2", "cache_size", "64", "64", "cluster", "restart", "cluster"), cache.Single(v => v.Node == "n2"), "A setting comes back with each field");
        Equal(4, (await b.History.VariablesAsync(d.Cluster, ct: ct).ConfigureAwait(false)).Count, "Without a pattern, VariablesAsync has each setting of each node");
    }

    /// <summary>
    /// <see cref="TableStatsHistory.BeforeMs"/> is the oldest reading with the same <c>last_analyzed</c> in the
    /// lookback. It says for how long the table had no refresh while the agent watched.
    /// </summary>
    public static async Task TableStatisticsKnowHowLongTheyAreStale(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);

        Empty(await b.History.LatestTableStatsAsync(d.Cluster, d.Minute(0), ct).ConfigureAwait(false), "Before the first reading there are no table statistics");

        async Task Read(int minute, long? ordersRows, long? ordersAnalyzed, long? neverRows) =>
            await d.StoreAsync(b, minute,
            [
                new TableStatsRow("shop", "orders", ordersRows, ordersAnalyzed, minute * 10, ["~pk", "ix"]),
                new TableStatsRow("shop", "never", neverRows, null, 0, []),
            ], ct, d.Node("n1", minute)).ConfigureAwait(false);

        long first = d.Minute(-100);
        long second = d.Minute(8);
        await Read(0, 1_000, first, null).ConfigureAwait(false);
        await Read(10, 2_000, second, null).ConfigureAwait(false);
        await Read(20, 3_000, second, 5).ConfigureAwait(false);
        await Read(30, 4_000, second, 9).ConfigureAwait(false);

        // A cycle that does not read the statistics must not hide the last reading.
        await d.StoreAsync(b, 31, ct, d.Node("n1", 31)).ConfigureAwait(false);

        async Task Check(double lookback, string table, (long? Rows, long? Analyzed, long? RowsBefore, long? Before) expected, string rule)
        {
            TableStatsHistory row = One((await b.History.LatestTableStatsAsync(d.Cluster, d.Minute(lookback), ct).ConfigureAwait(false)).Where(t => t.Table == table), $"LatestTableStatsAsync for {table}");
            Equal(d.Minute(30), row.TakenAtMs, "LatestTableStatsAsync has the newest reading");
            Equal(expected, (row.EstimatedRows, row.LastAnalyzedMs, row.EstimatedRowsBefore, row.BeforeMs), rule);
        }

        await Check(0, "orders", (4_000, second, 2_000, d.Minute(10)), "The reading before is the oldest one with the same last_analyzed").ConfigureAwait(false);
        await Check(15, "orders", (4_000, second, 3_000, d.Minute(20)), "The reading before is not older than the lookback").ConfigureAwait(false);
        await Check(0, "never", (9, null, null, d.Minute(0)), "A table without ANALYZE has the same last_analyzed (null) in each reading, and unknown rows stay null").ConfigureAwait(false);

        TableStatsHistory orders = (await b.History.LatestTableStatsAsync(d.Cluster, d.Minute(0), ct).ConfigureAwait(false)).Single(t => t.Table == "orders");
        Equal(300, orders.StaleMutations, "The stale mutations come back");
        Sequence(["~pk", "ix"], orders.Indexes, "The index names come back");
    }

    /// <summary>
    /// A shape that ran for a month before the first snapshot does not put its month into the first window.
    /// A shape that is new on the node does count.
    /// </summary>
    public static async Task OldCountersAreNotABurst(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);

        NodeSnapshot n = d.Node("n1", 10);
        n.StatementStats.Add(d.Statement("old", 1_000_000, 5_000_000, firstSeenMs: d.Start - 30L * 86_400_000));
        n.StatementStats.Add(d.Statement("new", 7, 70, firstSeenMs: d.Minute(9)));
        n.IndexUsage.Add(d.Index("ix", 1_000_000, 1_000_000));
        n.EngineMetrics.Add(Counter("raft.sent", 1_000_000));
        await d.StoreAsync(b, 10, ct, n).ConfigureAwait(false);

        StatementWindow statement = One(await b.History.StatementWindowsAsync(d.Cluster, d.Minute(0), d.Minute(60), ct: ct).ConfigureAwait(false), "StatementWindowsAsync");
        Equal(("new", 7L), (statement.ShapeId, statement.Calls), "The first snapshot counts only a shape that the node first saw shortly before it");

        IndexWindow index = One(await b.History.IndexWindowsAsync(d.Cluster, d.Minute(0), d.Minute(60), ct: ct).ConfigureAwait(false), "IndexWindowsAsync");
        Equal((0L, 0L), (index.Reads, index.Writes), "The first sample of an index is the base, not a change");
        Equal(0.0, (await b.History.MetricWindowsAsync(d.Cluster, "raft.", d.Minute(0), d.Minute(60), ct).ConfigureAwait(false)).Sum(m => m.DeltaCount), "The first sample of a counter is the base, not a change");
    }

    /// <summary>
    /// The engine adds a counter to its view at the first event. A counter that the last snapshot did not have
    /// was zero there, so its whole value is the change. The first rejection of a queue must not disappear.
    /// </summary>
    public static async Task ACounterThatAppearsCountsFromZero(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);

        NodeSnapshot before = d.Node("n1", 0);
        before.EngineMetrics.Add(Counter("raft.sent", 5));
        NodeSnapshot after = d.Node("n1", 1);
        after.EngineMetrics.Add(Counter("raft.sent", 6));
        after.EngineMetrics.Add(Counter("raft.rejected", 40));

        await d.StoreAsync(b, 0, ct, before).ConfigureAwait(false);
        await d.StoreAsync(b, 1, ct, after).ConfigureAwait(false);

        IReadOnlyList<MetricWindow> metrics = await b.History.MetricWindowsAsync(d.Cluster, "raft.", d.Minute(0), d.Minute(2), ct).ConfigureAwait(false);
        Equivalent([("raft.rejected", 40.0), ("raft.sent", 1.0)], metrics.Select(m => (m.Metric, m.DeltaCount)), "A counter that appears in the view counts from zero");
    }

    /// <summary>A gauge has its oldest and its newest value in the window. The prefix is text, not a pattern.</summary>
    public static async Task GaugesHaveTheirFirstAndLastValue(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);

        double[] values = [9, 3, 7, 5];

        for (int minute = 0; minute < values.Length; minute++)
        {
            NodeSnapshot n = d.Node("n1", minute);
            n.EngineMetrics.Add(Gauge("tx_queue.depth", values[minute]));
            n.EngineMetrics.Add(Gauge("txaqueue.depth", 1));
            n.EngineMetrics.Add(new EngineMetric("raft", "tx_queue.wait", "lane=a", "histogram", 10 * (minute + 1), 200 * (minute + 1), 1, 90 + minute, null));
            n.EngineMetrics.Add(new EngineMetric("raft", "tx_queue.wait", "lane=b", "histogram", 1, 5, 1, 5, null));
            await d.StoreAsync(b, minute, ct, n).ConfigureAwait(false);
        }

        IReadOnlyList<MetricWindow> metrics = await b.History.MetricWindowsAsync(d.Cluster, "tx_", d.Minute(1), d.Minute(4), ct).ConfigureAwait(false);
        Equivalent(["tx_queue.depth ", "tx_queue.wait lane=a", "tx_queue.wait lane=b"], metrics.Select(m => $"{m.Metric} {m.Tags}"), "The prefix is text (an underscore is not a wildcard), and each set of tags is a series");

        MetricWindow gauge = metrics.Single(m => m.Kind == "gauge");
        Equal(((double?)3, (double?)5), (gauge.First, gauge.Last), "A gauge has the oldest and the newest value inside the window");

        MetricWindow histogram = metrics.Single(m => m.Tags == "lane=a");
        Equal((30.0, 600.0, (double?)93), (histogram.DeltaCount, histogram.DeltaTotal, histogram.Max), "A histogram has the change of its count and its total, and the largest maximum");
        Equal(((double?)null, (double?)null), (histogram.First, histogram.Last), "A series without a last value has null there, not zero");
    }

    /// <summary>The newest state of a node comes back with each field, and an unknown value stays null.</summary>
    public static async Task TheNewestNodeStatusComesBack(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);

        NodeResources resources = new(1_000, 90, true, 12.5, 8, null, 5_000, null, null, 3_600);
        RunningQueryRow query = new("q1", "shop", null, "select", "execute", 5_000.5, "SELECT 1");
        OpenTransactionRow transaction = new("t1", "shop", null, "10.0.0.7", "Serializable", "Pessimistic", "ReadWrite", "idle", 9_000, 8_000, 3, true, "UPDATE orders SET note = 'x'");
        PartitionRow partition = new(3, "data", "active", null, false, true, 1.5, 0, null, null, 0);

        NodeSnapshot older = d.Node("n1", 0);
        older.RunningQueries.Add(query with { QueryId = "older" });
        NodeSnapshot newest = d.Node("n1", 1);
        newest.Resources = resources;
        newest.RunningQueries.Add(query);
        newest.OpenTransactions.Add(transaction);
        newest.Partitions.Add(partition);
        newest.ExperimentBranches.AddRange(["dba_whatif_shop_1", "dba_whatif_shop_2"]);

        await d.StoreAsync(b, 0, ct, older, d.Node("n2", 0)).ConfigureAwait(false);
        await d.StoreAsync(b, 1, ct, newest, new NodeSnapshot { Cluster = d.Cluster, Node = "n2", TakenAtMs = d.Minute(1), Reachable = false, Error = "refused" }).ConfigureAwait(false);

        IReadOnlyList<NodeStatus> status = await b.History.LatestNodeStatusAsync(d.Cluster, ct).ConfigureAwait(false);
        Equivalent(["n1", "n2"], status.Select(s => s.Node), "There is one status per node");

        NodeStatus n1 = status.Single(s => s.Node == "n1");
        Equal((d.Minute(1), true, (string?)null, resources), (n1.TakenAtMs, n1.Reachable, n1.Error, n1.Resources), "The status is the newest snapshot, and an unknown resource stays null");
        Equal(query, One(n1.RunningQueries, "NodeStatus.RunningQueries"), "A running query comes back with each field");
        Equal(transaction, One(n1.OpenTransactions, "NodeStatus.OpenTransactions"), "An open transaction comes back with each field");
        Equal(partition, One(n1.Partitions, "NodeStatus.Partitions"), "A partition comes back with each field, and a value that was not measured stays null");
        Sequence(["dba_whatif_shop_1", "dba_whatif_shop_2"], n1.ExperimentBranches, "The experiment branches that the node lists come back in their order");

        NodeStatus n2 = status.Single(s => s.Node == "n2");
        Equal((false, (string?)"refused", (NodeResources?)null), (n2.Reachable, n2.Error, n2.Resources), "A node that stopped to answer is not reachable, and its old resources are not shown as new");
    }

    /// <summary>Two clusters with the same node names, shapes and indexes do not mix.</summary>
    public static async Task ClustersAndDatabasesStaySeparate(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData one = new();
        ScenarioData two = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);

        foreach ((ScenarioData d, long step) in new[] { (one, 10L), (two, 1_000L) })
            for (int minute = 0; minute <= 1; minute++)
            {
                NodeSnapshot n = d.Node("n1", minute);
                n.StatementStats.Add(d.Statement("s1", step * (minute + 1), step));
                n.StatementStats.Add(d.Statement("s1", 3 * (minute + 1), step, database: "other"));
                n.IndexUsage.Add(d.Index("ix", step * (minute + 1), 0));
                n.IndexUsage.Add(d.Index("ix", 3 * (minute + 1), 0, database: "other"));
                await d.StoreAsync(b, minute, ct, n).ConfigureAwait(false);
            }

        foreach ((ScenarioData d, long step) in new[] { (one, 10L), (two, 1_000L) })
        {
            Equivalent([("other", 3L), ("shop", step)], (await b.History.StatementWindowsAsync(d.Cluster, d.Minute(1), d.Minute(2), ct: ct).ConfigureAwait(false)).Select(w => (w.Database, w.Calls)), "The statements of two clusters and two databases do not mix");
            Equal(step, One(await b.History.StatementWindowsAsync(d.Cluster, d.Minute(1), d.Minute(2), "shop", ct).ConfigureAwait(false), "StatementWindowsAsync for one database").Calls, "The database filter keeps one database");
            Equal(step, One(await b.History.IndexWindowsAsync(d.Cluster, d.Minute(1), d.Minute(2), "shop", ct).ConfigureAwait(false), "IndexWindowsAsync for one database").Reads, "The indexes of two clusters and two databases do not mix");
            Equal(d.Minute(0), await b.History.HistoryStartMsAsync(d.Cluster, ct).ConfigureAwait(false), "The history starts at the first snapshot of the cluster");
        }
    }

    /// <summary>A cluster without data gives empty results and a null start. It is not an error.</summary>
    public static async Task AnUnknownClusterIsEmpty(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);
        (long from, long to) = (d.Minute(0), d.Minute(60));

        Equal(null, await b.History.HistoryStartMsAsync(d.Cluster, ct).ConfigureAwait(false), "A cluster without data has no history start");
        Empty(await b.History.LatestNodeStatusAsync(d.Cluster, ct).ConfigureAwait(false), "A cluster without data has no node");
        Empty(await b.History.StatementWindowsAsync(d.Cluster, from, to, ct: ct).ConfigureAwait(false), "A cluster without data has no statement");
        Empty(await b.History.StatementSeriesAsync(d.Cluster, "shop", "s1", from, to, 60_000, ct).ConfigureAwait(false), "A cluster without data has no bucket");
        Empty(await b.History.IndexWindowsAsync(d.Cluster, from, to, ct: ct).ConfigureAwait(false), "A cluster without data has no index");
        Empty(await b.History.SlowQueriesAsync(d.Cluster, from, to, ct: ct).ConfigureAwait(false), "A cluster without data has no slow query");
        Empty(await b.History.MetricWindowsAsync(d.Cluster, "", from, to, ct).ConfigureAwait(false), "A cluster without data has no metric");
        Empty((await b.History.SlowLogLostAsync(d.Cluster, from, to, ct).ConfigureAwait(false)).Where(x => x.Value != 0), "A cluster without data lost no slow query");
        Empty((await b.History.RestartsAsync(d.Cluster, from, to, ct).ConfigureAwait(false)).Where(x => x.Value != 0), "A cluster without data has no restart");
        Empty(await b.History.VariablesAsync(d.Cluster, ct: ct).ConfigureAwait(false), "A cluster without data has no setting");
        Empty(await b.History.VariableChangesAsync(d.Cluster, from, to, ct).ConfigureAwait(false), "A cluster without data has no setting change");
        Empty(await b.History.LatestTableStatsAsync(d.Cluster, from, ct).ConfigureAwait(false), "A cluster without data has no table statistics");
    }

    /// <summary>
    /// The collector and <c>collect_now</c> are two processes on one storage. A change is measured from the
    /// newest snapshot of either one, and a snapshot can be read as soon as <c>StoreAsync</c> completes.
    /// </summary>
    public static async Task TwoProcessesShareTheCounters(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends first = await open(ct).ConfigureAwait(false);
        using DbaBackends second = await open(ct).ConfigureAwait(false);

        for (int minute = 0; minute <= 3; minute++)
        {
            NodeSnapshot n = d.Node("n1", minute);
            n.StatementStats.Add(d.Statement("s1", 1_000 + minute * 10, 1_000 + minute * 10));
            n.EngineMetrics.Add(Counter("raft.sent", 1_000 + minute * 10));

            (DbaBackends writer, DbaBackends reader) = minute % 2 == 0 ? (first, second) : (second, first);
            await d.StoreAsync(writer, minute, ct, n).ConfigureAwait(false);
            Equal(d.Minute(minute), One(await reader.History.LatestNodeStatusAsync(d.Cluster, ct).ConfigureAwait(false), "LatestNodeStatusAsync").TakenAtMs, "Another process reads a snapshot as soon as StoreAsync completes");
        }

        Equal(30, One(await first.History.StatementWindowsAsync(d.Cluster, d.Minute(1), d.Minute(4), ct: ct).ConfigureAwait(false), "StatementWindowsAsync").Calls, "A change is measured from the newest snapshot of either process");
        Equal(30.0, One(await second.History.MetricWindowsAsync(d.Cluster, "raft.", d.Minute(1), d.Minute(4), ct).ConfigureAwait(false), "MetricWindowsAsync").DeltaCount, "A metric change is measured from the newest snapshot of either process");
    }

    /// <summary>
    /// <see cref="ISnapshotSink.PruneAsync"/> keeps the history from the cutoff on, and each finding. The
    /// scenario does not check that old rows are gone, because a store with its own retention ignores the call.
    /// </summary>
    public static async Task PruneKeepsNewerHistoryAndFindings(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);

        for (int minute = 0; minute <= 2; minute++)
        {
            NodeSnapshot n = d.Node("n1", minute);
            n.StatementStats.Add(d.Statement("s1", 100 + minute, 100));
            n.SlowQueries.Add(d.Slow(minute + 1, minute));
            await d.StoreAsync(b, minute, ct, n).ConfigureAwait(false);
        }

        Core.Detection.Finding finding = FindingScenarios.Sample(d, "old");
        await b.Findings.UpsertFindingAsync(finding, d.Minute(-1_000), ct).ConfigureAwait(false);

        await b.Sink!.PruneAsync(d.Minute(1), ct).ConfigureAwait(false);

        Equal(2, One(await b.History.StatementWindowsAsync(d.Cluster, d.Minute(1), d.Minute(3), ct: ct).ConfigureAwait(false), "StatementWindowsAsync").Calls, "PruneAsync keeps the statements from the cutoff on");
        Equal(2, (await b.History.SlowQueriesAsync(d.Cluster, d.Minute(1), d.Minute(3), ct: ct).ConfigureAwait(false)).Count, "PruneAsync keeps the slow queries from the cutoff on");
        True(await b.Findings.GetFindingAsync(finding.Id, ct).ConfigureAwait(false) is not null, "PruneAsync never deletes a finding");

        // The change after the prune is measured from the last snapshot, which is still the base.
        NodeSnapshot next = d.Node("n1", 3);
        next.StatementStats.Add(d.Statement("s1", 109, 100));
        await d.StoreAsync(b, 3, ct, next).ConfigureAwait(false);
        Equal(7, One(await b.History.StatementWindowsAsync(d.Cluster, d.Minute(3), d.Minute(4), ct: ct).ConfigureAwait(false), "StatementWindowsAsync").Calls, "PruneAsync keeps the base of the next change");
    }
}
