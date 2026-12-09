/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.Detection.Detectors;
using CamusDB.Dba.Core.History;

namespace CamusDB.Dba.Tests;

/// <summary>
/// Proves that the detectors depend on <see cref="IHistoryReader"/> and nothing else, so a
/// Prometheus or CamusDB backend can replace SQLite one method at a time.
/// </summary>
public class TestHistorySeam
{
    /// <summary>A reader that holds a few lists in memory and returns empty results for the rest.</summary>
    private sealed class InMemoryHistory : IHistoryReader
    {
        public List<NodeStatus> Nodes { get; } = [];

        public List<StatementWindow> Statements { get; } = [];

        public List<IndexWindow> Indexes { get; } = [];

        public long? Start { get; set; }

        public Task<long?> HistoryStartMsAsync(string cluster, CancellationToken ct = default) => Task.FromResult<long?>(Start);

        public Task<IReadOnlyList<NodeStatus>> LatestNodeStatusAsync(string cluster, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<NodeStatus>>(Nodes);

        public Task<IReadOnlyList<StatementWindow>> StatementWindowsAsync(string cluster, long fromMs, long toMs, string? database = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<StatementWindow>>(Statements);

        public Task<IReadOnlyList<StatementBucket>> StatementSeriesAsync(string cluster, string database, string shapeId, long fromMs, long toMs, long bucketMs, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<StatementBucket>>([]);

        public Task<IReadOnlyList<IndexWindow>> IndexWindowsAsync(string cluster, long fromMs, long toMs, string? database = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<IndexWindow>>(Indexes);

        public Task<IReadOnlyList<NodeSlowQuery>> SlowQueriesAsync(string cluster, long fromMs, long toMs, int limit = 5000, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<NodeSlowQuery>>([]);

        public Task<IReadOnlyList<MetricWindow>> MetricWindowsAsync(string cluster, string prefix, long fromMs, long toMs, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MetricWindow>>([]);

        public Task<IReadOnlyDictionary<string, long>> SlowLogLostAsync(string cluster, long fromMs, long toMs, CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());

        public Task<IReadOnlyDictionary<string, long>> RestartsAsync(string cluster, long fromMs, long toMs, CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());

        public Task<IReadOnlyList<StoredVariable>> VariablesAsync(string cluster, string? like = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<StoredVariable>>([]);

        public Task<IReadOnlyList<VariableChange>> VariableChangesAsync(string cluster, long fromMs, long toMs, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<VariableChange>>([]);

        public Task<IReadOnlyList<TableStatsHistory>> LatestTableStatsAsync(string cluster, long lookbackFromMs, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TableStatsHistory>>([]);
    }

    private static readonly long Now = TestHistory.Minutes(60 * 24 * 10);

    private static NodeStatus Node(string node, Capabilities capabilities) =>
        new(node, Now, true, null, capabilities, new Dictionary<string, string>(), null, []);

    private static async Task<DetectionContext> Context(IHistoryReader history) => new()
    {
        Cluster = new ClusterConfig { Name = "seam", Nodes = ["n1", "n2"] },
        Thresholds = new Thresholds(),
        History = history,
        NowMs = Now,
        Nodes = await history.LatestNodeStatusAsync("seam"),
    };

    [Test]
    public async Task MissingIndexRunsOnAReaderWithoutSqlite()
    {
        InMemoryHistory history = new();
        history.Nodes.Add(Node("n1", TestHistory.AllViews));
        history.Statements.Add(new StatementWindow(
            "shop", "s1", "select", "SELECT * FROM orders WHERE region = 'emea'", Now - 3_600_000,
            Calls: 500, Errors: 0, TotalMs: 25_000, SumSqMs: 1_300_000, MaxMs: 90,
            RowsRead: 10_000_000, RowsReturned: 20_000, FullScans: 500, Spills: 0, Retries: 0, PlanChanges: 0, Nodes: 2));

        DetectorResult result = await new MissingIndexDetector().RunAsync(await Context(history), CancellationToken.None);

        Finding finding = result.Findings.Single();
        Assert.That(finding.Subject, Is.EqualTo("shape:shop:s1"));
        Assert.That(finding.Evidence["read_amplification"]!.GetValue<double>(), Is.EqualTo(500));
    }

    [Test]
    public async Task UnusedIndexRunsOnAReaderWithoutSqlite()
    {
        InMemoryHistory history = new();
        history.Nodes.Add(Node("n1", TestHistory.AllViews));
        history.Indexes.Add(new IndexWindow("shop", "orders", "ix_note", false, Reads: 0, ConstraintReads: 0, EntriesRead: 0,
            Writes: 4_000, Resets: 0, Nodes: 1, ObservedSinceMs: Now - 30L * 86_400_000, LastSeenMs: Now, LastReadMs: null));

        DetectorResult result = await new UnusedIndexDetector().RunAsync(await Context(history), CancellationToken.None);

        Assert.That(result.Findings.Single().Subject, Is.EqualTo("shop.orders.ix_note"));
    }

    [Test]
    public async Task AReaderWithoutTheViewMakesTheDetectorSkip()
    {
        InMemoryHistory history = new();
        history.Nodes.Add(Node("n1", TestHistory.AllViews & ~Capabilities.IndexUsage));

        DetectorResult result = await new UnusedIndexDetector().RunAsync(await Context(history), CancellationToken.None);

        Assert.That(result.Ran, Is.False, "a backend without the data must make the detector skip, not report a clean result");
    }
}
