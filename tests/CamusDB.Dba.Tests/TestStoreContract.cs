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
using CamusDB.Dba.Testing;

namespace CamusDB.Dba.Tests;

/// <summary>
/// Runs the store contract of the package <c>CamusDB.Dba.Testing</c> against the two stores of this
/// repository, and against stores that break it. A scenario that no broken store can fail proves nothing.
/// </summary>
public class TestStoreContract
{
    private string folder = "";

    [SetUp]
    public void MakeFolder() => folder = Directory.CreateTempSubdirectory("camusdb-dba-contract-").FullName;

    [TearDown]
    public void DeleteFolder() => Directory.Delete(folder, recursive: true);

    [TestCaseSource(typeof(StoreScenarios), nameof(StoreScenarios.All))]
    public Task SqliteKeepsTheContract(StoreScenario scenario) =>
        scenario.RunAsync(_ => Task.FromResult(SqliteBackends.Open(Path.Combine(folder, "history.db"))), CancellationToken.None);

    [TestCaseSource(typeof(StoreScenarios), nameof(StoreScenarios.All))]
    public Task InMemoryKeepsTheContract(StoreScenario scenario)
    {
        (InMemoryHistoryStore history, InMemoryFindingStore findings) = (new(), new());
        return scenario.RunAsync(_ => Task.FromResult(InMemoryBackends.Over(history, findings)), CancellationToken.None);
    }

    private static async Task<string[]> FailuresAsync(IReadOnlyList<StoreScenario> scenarios, StoreFactory open)
    {
        List<string> failed = [];

        foreach (StoreScenario scenario in scenarios)
            try
            {
                await scenario.RunAsync(open, CancellationToken.None);
            }
            catch (ScenarioFailedException)
            {
                failed.Add(scenario.Name);
            }

        return [.. failed];
    }

    /// <summary>The mistakes that a reader with a <c>COALESCE(…, 0)</c> or a <c>GROUP BY … WITH FILL</c> makes.</summary>
    public enum Gap
    {
        Buckets,
        Capabilities,
        Indexes,
        Gauges,
        ObservedSince,
    }

    /// <summary>A reader that fills one kind of gap with zeros.</summary>
    private sealed class ZeroFillingHistory(InMemoryHistoryStore inner, Gap gap) : IHistoryReader
    {
        public Task<long?> HistoryStartMsAsync(string cluster, CancellationToken ct = default) => inner.HistoryStartMsAsync(cluster, ct);

        public async Task<IReadOnlyList<NodeStatus>> LatestNodeStatusAsync(string cluster, CancellationToken ct = default)
        {
            IReadOnlyList<NodeStatus> nodes = await inner.LatestNodeStatusAsync(cluster, ct);
            return gap == Gap.Capabilities ? [.. nodes.Select(n => n with { Capabilities = n.Capabilities | Capabilities.IndexUsage })] : nodes;
        }

        public Task<IReadOnlyList<StatementWindow>> StatementWindowsAsync(string cluster, long fromMs, long toMs, string? database = null, CancellationToken ct = default) =>
            inner.StatementWindowsAsync(cluster, fromMs, toMs, database, ct);

        public async Task<IReadOnlyList<StatementBucket>> StatementSeriesAsync(string cluster, string database, string shapeId, long fromMs, long toMs, long bucketMs, CancellationToken ct = default)
        {
            IReadOnlyList<StatementBucket> buckets = await inner.StatementSeriesAsync(cluster, database, shapeId, fromMs, toMs, bucketMs, ct);

            if (gap != Gap.Buckets)
                return buckets;

            List<StatementBucket> filled = [];

            for (long at = fromMs / bucketMs * bucketMs; at < toMs; at += bucketMs)
                filled.Add(buckets.FirstOrDefault(b => b.BucketMs == at) ?? new StatementBucket(at, 0, 0, 0, 0, 0));

            return filled;
        }

        public async Task<IReadOnlyList<IndexWindow>> IndexWindowsAsync(string cluster, long fromMs, long toMs, string? database = null, CancellationToken ct = default)
        {
            IReadOnlyList<IndexWindow> indexes = await inner.IndexWindowsAsync(cluster, fromMs, toMs, database, ct);

            return gap switch
            {
                // Every node of the cluster counts as a node that reported zero reads.
                Gap.Indexes when (await inner.LatestNodeStatusAsync(cluster, ct)).Count is var nodes => [.. indexes.Select(i => i with { Nodes = nodes })],
                Gap.ObservedSince => [.. indexes.Select(i => i with { ObservedSinceMs = Math.Min(fromMs, i.ObservedSinceMs) })],
                _ => indexes,
            };
        }

        public Task<IReadOnlyList<NodeSlowQuery>> SlowQueriesAsync(string cluster, long fromMs, long toMs, int limit = 5000, CancellationToken ct = default) =>
            inner.SlowQueriesAsync(cluster, fromMs, toMs, limit, ct);

        public async Task<IReadOnlyList<MetricWindow>> MetricWindowsAsync(string cluster, string prefix, long fromMs, long toMs, CancellationToken ct = default)
        {
            IReadOnlyList<MetricWindow> metrics = await inner.MetricWindowsAsync(cluster, prefix, fromMs, toMs, ct);
            return gap == Gap.Gauges ? [.. metrics.Select(m => m with { First = m.First ?? 0, Last = m.Last ?? 0 })] : metrics;
        }

        public Task<IReadOnlyDictionary<string, long>> SlowLogLostAsync(string cluster, long fromMs, long toMs, CancellationToken ct = default) => inner.SlowLogLostAsync(cluster, fromMs, toMs, ct);

        public Task<IReadOnlyDictionary<string, long>> RestartsAsync(string cluster, long fromMs, long toMs, CancellationToken ct = default) => inner.RestartsAsync(cluster, fromMs, toMs, ct);

        public Task<IReadOnlyList<StoredVariable>> VariablesAsync(string cluster, string? like = null, CancellationToken ct = default) => inner.VariablesAsync(cluster, like, ct);

        public Task<IReadOnlyList<VariableChange>> VariableChangesAsync(string cluster, long fromMs, long toMs, CancellationToken ct = default) => inner.VariableChangesAsync(cluster, fromMs, toMs, ct);

        public Task<IReadOnlyList<TableStatsHistory>> LatestTableStatsAsync(string cluster, long lookbackFromMs, CancellationToken ct = default) => inner.LatestTableStatsAsync(cluster, lookbackFromMs, ct);
    }

    [TestCase(Gap.Buckets, nameof(HistoryScenarios.StatementBucketsAreAlignedAndHaveNoZeros))]
    [TestCase(Gap.Capabilities, nameof(HistoryScenarios.AViewThatANodeDoesNotServeIsNotZero))]
    [TestCase(Gap.Indexes, nameof(HistoryScenarios.AViewThatANodeDoesNotServeIsNotZero))]
    [TestCase(Gap.Gauges, nameof(HistoryScenarios.GaugesHaveTheirFirstAndLastValue))]
    [TestCase(Gap.ObservedSince, nameof(HistoryScenarios.ObservedSinceIsNotBeforeTheFirstSample))]
    public async Task AStoreThatFillsAGapWithZerosFails(Gap gap, string scenario)
    {
        InMemoryHistoryStore store = new();
        InMemoryFindingStore findings = new();

        string[] failed = await FailuresAsync(StoreScenarios.History, _ => Task.FromResult(new DbaBackends(new ZeroFillingHistory(store, gap), store, findings, "broken")));

        Assert.That(failed, Does.Contain(scenario));
    }

    /// <summary>
    /// A store that looks for the finding first and writes later, as a store without a transaction or a
    /// unique key does. Each step alone is correct.
    /// </summary>
    private sealed class CheckThenWriteFindings(InMemoryFindingStore inner) : IFindingStore
    {
        public async Task<UpsertOutcome> UpsertFindingAsync(Finding finding, long nowMs, CancellationToken ct = default)
        {
            StoredFinding? known = await inner.GetFindingAsync(finding.Id, ct);
            await Task.Delay(5, ct);
            UpsertOutcome outcome = await inner.UpsertFindingAsync(finding, nowMs, ct);

            return known is null ? UpsertOutcome.Opened : known.Status == FindingStatus.Resolved ? UpsertOutcome.Reopened : outcome;
        }

        public Task<int> MarkCleanRunsAsync(string cluster, string detector, IReadOnlySet<string> reportedIds, int resolveAfter, long nowMs, CancellationToken ct = default) =>
            inner.MarkCleanRunsAsync(cluster, detector, reportedIds, resolveAfter, nowMs, ct);

        public Task<StoredFinding?> GetFindingAsync(string id, CancellationToken ct = default) => inner.GetFindingAsync(id, ct);

        public Task<IReadOnlyList<StoredFinding>> ListFindingsAsync(string? cluster, FindingStatus? status, Severity? minSeverity, int limit = 100, CancellationToken ct = default) =>
            inner.ListFindingsAsync(cluster, status, minSeverity, limit, ct);

        public Task<bool> SetFindingStatusAsync(string id, FindingStatus status, string? note, long nowMs, Actor actor, CancellationToken ct = default) =>
            inner.SetFindingStatusAsync(id, status, note, nowMs, actor, ct);

        public Task<IReadOnlyList<FindingEvent>> FindingEventsAsync(string findingId, CancellationToken ct = default) => inner.FindingEventsAsync(findingId, ct);

        public Task MarkAgentRunAsync(IEnumerable<string> findingIds, long nowMs, CancellationToken ct = default) => inner.MarkAgentRunAsync(findingIds, nowMs, ct);

        public Task<long> AddRecommendationAsync(
            string findingId, string author, string summary, string diagnosis, IReadOnlyList<RecommendedAction> actions,
            string evidence, string risk, string verification, string confidence, long nowMs, Actor actor, CancellationToken ct = default) =>
            inner.AddRecommendationAsync(findingId, author, summary, diagnosis, actions, evidence, risk, verification, confidence, nowMs, actor, ct);

        public Task<IReadOnlyList<Recommendation>> ListRecommendationsAsync(string? findingId, string? cluster = null, int limit = 100, CancellationToken ct = default) =>
            inner.ListRecommendationsAsync(findingId, cluster, limit, ct);

        public Task<bool> SetRecommendationStatusAsync(long id, string status, CancellationToken ct = default) => inner.SetRecommendationStatusAsync(id, status, ct);

        public Task<long> StartAgentRunAsync(string cluster, string command, IEnumerable<string> findingIds, long nowMs, CancellationToken ct = default) =>
            inner.StartAgentRunAsync(cluster, command, findingIds, nowMs, ct);

        public Task FinishAgentRunAsync(long id, int exitCode, string output, long nowMs, CancellationToken ct = default) => inner.FinishAgentRunAsync(id, exitCode, output, nowMs, ct);

        public Task<long?> LastAgentRunStartMsAsync(string cluster, CancellationToken ct = default) => inner.LastAgentRunStartMsAsync(cluster, ct);
    }

    [Test]
    public async Task AStoreThatOpensAFindingTwiceFails()
    {
        InMemoryHistoryStore history = new();
        InMemoryFindingStore store = new();

        string[] failed = await FailuresAsync(StoreScenarios.Findings, _ => Task.FromResult(new DbaBackends(history, history, new CheckThenWriteFindings(store), "broken")));

        Assert.That(failed, Is.EquivalentTo(new[] { nameof(FindingScenarios.TwoRunsAtOnceOpenOneFinding), nameof(FindingScenarios.TwoRunsAtOnceReopenOnce) }),
            "only two runs at once show the mistake, so no other scenario finds it");
    }
}
