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

        public long? HistoryStartMs(string cluster) => Start;

        public IReadOnlyList<NodeStatus> LatestNodeStatus(string cluster) => Nodes;

        public IReadOnlyList<StatementWindow> StatementWindows(string cluster, long fromMs, long toMs, string? database = null) => Statements;

        public IReadOnlyList<StatementBucket> StatementSeries(string cluster, string database, string shapeId, long fromMs, long toMs, long bucketMs) => [];

        public IReadOnlyList<IndexWindow> IndexWindows(string cluster, long fromMs, long toMs, string? database = null) => Indexes;

        public IReadOnlyList<NodeSlowQuery> SlowQueries(string cluster, long fromMs, long toMs, int limit = 5000) => [];

        public IReadOnlyList<MetricWindow> MetricWindows(string cluster, string prefix, long fromMs, long toMs) => [];

        public IReadOnlyDictionary<string, long> SlowLogLost(string cluster, long fromMs, long toMs) => new Dictionary<string, long>();

        public IReadOnlyDictionary<string, long> Restarts(string cluster, long fromMs, long toMs) => new Dictionary<string, long>();

        public IReadOnlyList<StoredVariable> Variables(string cluster, string? like = null) => [];

        public IReadOnlyList<VariableChange> VariableChanges(string cluster, long fromMs, long toMs) => [];

        public IReadOnlyList<TableStatsHistory> LatestTableStats(string cluster, long lookbackFromMs) => [];
    }

    private static readonly long Now = TestHistory.Minutes(60 * 24 * 10);

    private static NodeStatus Node(string node, Capabilities capabilities) =>
        new(node, Now, true, null, capabilities, new Dictionary<string, string>(), null, []);

    private static DetectionContext Context(IHistoryReader history) => new()
    {
        Cluster = new ClusterConfig { Name = "seam", Nodes = ["n1", "n2"] },
        Thresholds = new Thresholds(),
        History = history,
        NowMs = Now,
        Nodes = history.LatestNodeStatus("seam"),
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

        DetectorResult result = await new MissingIndexDetector().RunAsync(Context(history), CancellationToken.None);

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

        DetectorResult result = await new UnusedIndexDetector().RunAsync(Context(history), CancellationToken.None);

        Assert.That(result.Findings.Single().Subject, Is.EqualTo("shop.orders.ix_note"));
    }

    [Test]
    public async Task AReaderWithoutTheViewMakesTheDetectorSkip()
    {
        InMemoryHistory history = new();
        history.Nodes.Add(Node("n1", TestHistory.AllViews & ~Capabilities.IndexUsage));

        DetectorResult result = await new UnusedIndexDetector().RunAsync(Context(history), CancellationToken.None);

        Assert.That(result.Ran, Is.False, "a backend without the data must make the detector skip, not report a clean result");
    }

    /// <summary>
    /// Only the SQLite backend and the composition root may name SQLite. Everything else goes
    /// through the interfaces, which is what lets a backend change without touching it.
    /// </summary>
    [Test]
    public void OnlyTheSqliteBackendNamesSqlite()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CamusDB.Dba.slnx")))
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("Repository root not found.");

        string src = Path.Combine(root, "src");
        string sqliteFolder = Path.Combine(src, "CamusDB.Dba.Core", "History", "Sqlite") + Path.DirectorySeparatorChar;
        string compositionRoot = Path.Combine(src, "CamusDB.Dba.Core", "History", "DbaBackends.cs");

        List<string> offenders = [.. Directory
            .EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => !f.StartsWith(sqliteFolder, StringComparison.Ordinal) && f != compositionRoot)
            .Where(f =>
            {
                string text = File.ReadAllText(f);
                return text.Contains("Microsoft.Data.Sqlite", StringComparison.Ordinal) || text.Contains("SqliteHistoryStore", StringComparison.Ordinal);
            })
            .Select(f => Path.GetRelativePath(root, f))];

        Assert.That(offenders, Is.Empty);
    }
}
