/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.History;
using CamusDB.Dba.Sqlite;
using static CamusDB.Dba.Tests.TestHistory;

namespace CamusDB.Dba.Tests;

public class TestHistoryStore
{
    [Test]
    public async Task StatementWindowIsTheSumOfDeltas()
    {
        using TestHistory h = new();

        NodeSnapshot a = Node("n1", Minutes(0)); a.StatementStats.Add(Stmt("s1", 10, 100));
        NodeSnapshot b = Node("n1", Minutes(1)); b.StatementStats.Add(Stmt("s1", 25, 400));
        NodeSnapshot c = Node("n1", Minutes(2)); c.StatementStats.Add(Stmt("s1", 30, 450));

        await h.Add(Minutes(0), a);
        await h.Add(Minutes(1), b);
        await h.Add(Minutes(2), c);

        // The first snapshot's 10 calls happened after the shape was first seen at T0, so they count.
        StatementWindow all = (await h.Store.StatementWindowsAsync(Cluster, Minutes(0), Minutes(3))).Single();
        Assert.That(all.Calls, Is.EqualTo(30));
        Assert.That(all.TotalMs, Is.EqualTo(450));

        StatementWindow last = (await h.Store.StatementWindowsAsync(Cluster, Minutes(1.5), Minutes(3))).Single();
        Assert.That(last.Calls, Is.EqualTo(5));
        Assert.That(last.TotalMs, Is.EqualTo(50));
    }

    [Test]
    public async Task ACounterThatWentDownIsARestartNotANegativeDelta()
    {
        using TestHistory h = new();

        NodeSnapshot a = Node("n1", Minutes(0)); a.StatementStats.Add(Stmt("s1", 100, 1000));
        NodeSnapshot b = Node("n1", Minutes(1)); b.StatementStats.Add(Stmt("s1", 7, 70));

        await h.Add(Minutes(0), a);
        await h.Add(Minutes(1), b);

        StatementWindow w = (await h.Store.StatementWindowsAsync(Cluster, Minutes(0.5), Minutes(2))).Single();
        Assert.That(w.Calls, Is.EqualTo(7));
        Assert.That(w.TotalMs, Is.EqualTo(70));
    }

    [Test]
    public async Task AShapeWithOldHistoryDoesNotLandInTheFirstWindowAsABurst()
    {
        using TestHistory h = new();

        NodeSnapshot a = Node("n1", Minutes(600));
        a.StatementStats.Add(Stmt("old", 1_000_000, 5_000_000, firstSeen: T0 - 30L * 86_400_000));
        await h.Add(Minutes(600), a);

        Assert.That(await h.Store.StatementWindowsAsync(Cluster, T0, Minutes(700)), Is.Empty);
    }

    [Test]
    public async Task ShapesAreSummedAcrossNodes()
    {
        using TestHistory h = new();

        NodeSnapshot a1 = Node("n1", Minutes(0)); a1.StatementStats.Add(Stmt("s1", 0, 0));
        NodeSnapshot a2 = Node("n2", Minutes(0)); a2.StatementStats.Add(Stmt("s1", 0, 0));
        NodeSnapshot b1 = Node("n1", Minutes(1)); b1.StatementStats.Add(Stmt("s1", 4, 40));
        NodeSnapshot b2 = Node("n2", Minutes(1)); b2.StatementStats.Add(Stmt("s1", 6, 60));

        await h.Add(Minutes(0), a1, a2);
        await h.Add(Minutes(1), b1, b2);

        StatementWindow w = (await h.Store.StatementWindowsAsync(Cluster, Minutes(0), Minutes(2))).Single();
        Assert.That(w.Calls, Is.EqualTo(10));
        Assert.That(w.Nodes, Is.EqualTo(2));
    }

    [Test]
    public async Task IndexDeltasResetWhenTrackedSinceMoves()
    {
        using TestHistory h = new();

        NodeSnapshot a = Node("n1", Minutes(0)); a.IndexUsage.Add(Idx("ix", reads: 50, writes: 10));
        NodeSnapshot b = Node("n1", Minutes(1)); b.IndexUsage.Add(Idx("ix", reads: 60, writes: 10, trackedSince: Minutes(0.5)));

        await h.Add(Minutes(0), a);
        await h.Add(Minutes(1), b);

        IndexWindow w = (await h.Store.IndexWindowsAsync(Cluster, Minutes(0), Minutes(2))).Single();
        Assert.That(w.Reads, Is.EqualTo(60), "after a restart the whole new count is the change");
        Assert.That(w.Resets, Is.EqualTo(1));
    }

    [Test]
    public async Task SlowLogOverwritesAreCounted()
    {
        using TestHistory h = new();

        SlowQueryRow Entry(long seq) => new(seq, Minutes(seq), 1500, "shop", null, "select", 1, 1000, true, false, "completed", null, "SELECT 1", "fp");

        NodeSnapshot a = Node("n1", Minutes(0));
        a.SlowQueries.AddRange([Entry(1), Entry(2)]);
        await h.Add(Minutes(0), a);

        // The ring now holds seq 8..10; 3..7 were overwritten before the collector read them.
        NodeSnapshot b = Node("n1", Minutes(1));
        b.SlowQueries.AddRange([Entry(8), Entry(9), Entry(10)]);
        await h.Add(Minutes(1), b);

        Assert.That((await h.Store.SlowLogLostAsync(Cluster, 0, Minutes(100)))["n1"], Is.EqualTo(5));
        Assert.That(await h.Store.SlowQueriesAsync(Cluster, 0, Minutes(100)), Has.Count.EqualTo(5));
    }

    [Test]
    public async Task EngineCounterDeltasAndGauges()
    {
        using TestHistory h = new();

        NodeSnapshot a = Node("n1", Minutes(0));
        a.EngineMetrics.Add(new EngineMetric("kahuna", "kahuna.kv.retry_waits", "", "counter", 100, 100, null, null, null));
        a.EngineMetrics.Add(new EngineMetric("kahuna", "kahuna.tx_admission.queued", "priority=normal", "gauge", 1, null, null, null, 0));

        NodeSnapshot b = Node("n1", Minutes(1));
        b.EngineMetrics.Add(new EngineMetric("kahuna", "kahuna.kv.retry_waits", "", "counter", 130, 130, null, null, null));
        b.EngineMetrics.Add(new EngineMetric("kahuna", "kahuna.tx_admission.queued", "priority=normal", "gauge", 1, null, null, null, 4));

        await h.Add(Minutes(0), a);
        await h.Add(Minutes(1), b);

        IReadOnlyList<MetricWindow> windows = await h.Store.MetricWindowsAsync(Cluster, "kahuna.", Minutes(0), Minutes(2));
        Assert.That(windows.Single(m => m.Metric == "kahuna.kv.retry_waits").DeltaCount, Is.EqualTo(30));
        Assert.That(windows.Single(m => m.Metric == "kahuna.tx_admission.queued").Last, Is.EqualTo(4));
    }

    [Test]
    public async Task ACounterThatAppearsCountsFromZero()
    {
        using TestHistory h = new();

        NodeSnapshot a = Node("n1", Minutes(0));
        a.EngineMetrics.Add(new EngineMetric("kommander", "raft.heartbeats_sent_total", "", "counter", 5, 5, null, null, null));

        NodeSnapshot b = Node("n1", Minutes(1));
        b.EngineMetrics.Add(new EngineMetric("kommander", "raft.heartbeats_sent_total", "", "counter", 6, 6, null, null, null));
        b.EngineMetrics.Add(new EngineMetric("kommander", "raft.executor.rejections_total", "", "counter", 40, 40, null, null, null));

        await h.Add(Minutes(0), a);
        await h.Add(Minutes(1), b);

        IReadOnlyList<MetricWindow> windows = await h.Store.MetricWindowsAsync(Cluster, "raft.", Minutes(0), Minutes(2));
        Assert.That(windows.Single(m => m.Metric == "raft.executor.rejections_total").DeltaCount, Is.EqualTo(40), "the engine adds a counter at its first event");
        Assert.That(windows.Single(m => m.Metric == "raft.heartbeats_sent_total").DeltaCount, Is.EqualTo(1), "the first snapshot has nothing to compare with");
    }

    [Test]
    public async Task TransactionsAndPartitionsRoundTrip()
    {
        using TestHistory h = new();

        NodeSnapshot Snap(double minute)
        {
            NodeSnapshot n = Node("n1", Minutes(minute));
            n.OpenTransactions.Add(Tx("a-t1.0", idleMs: 5_000, modifiedKeys: 2));
            n.Partitions.Add(new PartitionRow(3, "data", "active", null, true, false, 1.5, 0, 0.2, null, 0));
            return n;
        }

        await h.Add(Minutes(0), Snap(0));
        await h.Add(Minutes(1), Snap(1));

        NodeStatus status = (await h.Store.LatestNodeStatusAsync(Cluster)).Single();
        Assert.That(status.OpenTransactions.Single(), Is.EqualTo(Tx("a-t1.0", idleMs: 5_000, modifiedKeys: 2)));
        Assert.That(status.Partitions.Single().MaxFollowerLag, Is.Null, "not measured is not zero");
        Assert.That(h.Store.Scalar<long>("SELECT COUNT(*) FROM snapshots WHERE partitions IS NOT NULL"), Is.EqualTo(1), "only the newest snapshot keeps the partitions");
    }

    /// <summary>A history file from before the two columns must open and take a snapshot.</summary>
    [Test]
    public async Task AnOlderFileGetsTheNewColumns()
    {
        string path = Path.Combine(Path.GetTempPath(), $"camusdb-dba-test-{Guid.NewGuid():N}.db");

        try
        {
            using (SqliteHistoryStore store = new(path))
            {
                store.Execute("ALTER TABLE snapshots DROP COLUMN transactions");
                store.Execute("ALTER TABLE snapshots DROP COLUMN partitions");
            }

            using (SqliteHistoryStore store = new(path))
            {
                NodeSnapshot node = Node("n1", Minutes(0));
                node.OpenTransactions.Add(Tx("a-t1.0", idleMs: 5_000, modifiedKeys: 2));

                ClusterSnapshot snapshot = new() { Cluster = Cluster, TakenAtMs = Minutes(0) };
                snapshot.Nodes.Add(node);
                await store.StoreAsync(snapshot);

                Assert.That((await store.LatestNodeStatusAsync(Cluster)).Single().OpenTransactions, Has.Count.EqualTo(1));
            }
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(Path.GetTempPath(), Path.GetFileName(path) + "*"))
                File.Delete(file);
        }
    }

    [Test]
    public async Task FindingLifeCycle()
    {
        using TestHistory h = new();

        Finding finding = new()
        {
            Cluster = Cluster,
            Detector = "d",
            Category = "index",
            Subject = "s",
            Severity = Severity.Warning,
            Title = "t",
            Summary = "s",
        };

        Assert.That(await h.Store.UpsertFindingAsync(finding, 1), Is.EqualTo(UpsertOutcome.Opened));
        Assert.That(await h.Store.UpsertFindingAsync(finding, 2), Is.EqualTo(UpsertOutcome.Updated));

        HashSet<string> none = [];
        Assert.That(await h.Store.MarkCleanRunsAsync(Cluster, "d", none, 3, 3), Is.Zero);
        Assert.That(await h.Store.MarkCleanRunsAsync(Cluster, "d", none, 3, 4), Is.Zero);
        Assert.That(await h.Store.MarkCleanRunsAsync(Cluster, "d", none, 3, 5), Is.EqualTo(1));
        Assert.That((await h.Store.GetFindingAsync(finding.Id))!.Status, Is.EqualTo(FindingStatus.Resolved));

        Assert.That(await h.Store.UpsertFindingAsync(finding, 6), Is.EqualTo(UpsertOutcome.Reopened));

        await h.Store.SetFindingStatusAsync(finding.Id, FindingStatus.Suppressed, "intended", 6, Actor.Operator);
        Assert.That(await h.Store.UpsertFindingAsync(finding, 7), Is.EqualTo(UpsertOutcome.Ignored));
        Assert.That((await h.Store.GetFindingAsync(finding.Id))!.Status, Is.EqualTo(FindingStatus.Suppressed));
    }

    [Test]
    public async Task RecommendationsRoundTrip()
    {
        using TestHistory h = new();
        Finding finding = new() { Cluster = Cluster, Detector = "d", Category = "index", Subject = "s", Severity = Severity.Info, Title = "t", Summary = "s" };
        await h.Store.UpsertFindingAsync(finding, 1);

        long id = await h.Store.AddRecommendationAsync(finding.Id, "claude-code", "Add an index", "Full scan", [new RecommendedAction("Create it", "CREATE INDEX ix ON t (a)", "DROP INDEX ix")],
            "rows_read 2M per call", "backfill load", "rows_read drops", "high", 10, Actor.InteractiveSession);

        Recommendation r = (await h.Store.ListRecommendationsAsync(finding.Id)).Single();
        Assert.That(r.Id, Is.EqualTo(id));
        Assert.That(r.Actions.Single().Sql, Is.EqualTo("CREATE INDEX ix ON t (a)"));
        Assert.That(r.Status, Is.EqualTo("proposed"));

        Assert.ThrowsAsync<ArgumentException>(async () => await h.Store.AddRecommendationAsync("missing", "a", "s", "d", [], "e", "r", "v", "low", 1, Actor.Operator));
    }
}
