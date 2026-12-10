/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text.RegularExpressions;
using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.History;

namespace CamusDB.Dba.Testing;

/// <summary>
/// An <see cref="IHistoryReader"/> and <see cref="ISnapshotSink"/> that keeps everything in lists. It is
/// for the tests of a host, and it is the shortest complete example of the rules that a store must
/// follow. It reads whole lists for each question, so do not use it for a real history.
/// </summary>
public sealed class InMemoryHistoryStore : IHistoryReader, ISnapshotSink
{
    private sealed record NodeRow(long Id, NodeSnapshot Snapshot, long SlowLogLost, bool Restarted);

    private sealed record StatementRow(string Cluster, string Node, long TakenMs, StatementStatRow Change);

    private sealed record IndexRow(string Cluster, string Node, long TakenMs, string Key, long Reads, long ConstraintReads, long EntriesRead, long Writes, bool Reset);

    private sealed record IndexSighting(string Cluster, string Node, IndexUsageRow Newest, long FirstSeenMs, long LastSeenMs, long? LastReadMs);

    private sealed record MetricRow(string Cluster, string Node, long TakenMs, EngineMetric Metric, double DeltaCount, double DeltaTotal);

    private sealed record Shape(string SampleSql, long FirstSeenMs);

    private readonly Lock gate = new();

    private readonly List<NodeRow> nodes = [];

    private readonly List<(string Cluster, NodeSlowQuery Entry)> slowQueries = [];

    private readonly List<StatementRow> statements = [];

    private readonly Dictionary<(string Cluster, string Node, string Key), StatementStatRow> statementCounters = [];

    private readonly Dictionary<(string Cluster, string Key), Shape> shapes = [];

    private readonly List<IndexRow> indexChanges = [];

    private readonly Dictionary<(string Cluster, string Node, string Key), IndexSighting> indexes = [];

    private readonly List<MetricRow> metrics = [];

    private readonly Dictionary<(string Cluster, string Node, string Name), VariableRow> variables = [];

    private readonly List<(string Cluster, VariableChange Change)> variableChanges = [];

    private readonly List<(string Cluster, long TakenMs, TableStatsRow Row)> tableStats = [];

    private long nextId;

    private Task<T> Read<T>(Func<T> body, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<T>(ct);

        lock (gate)
            return Task.FromResult(body());
    }

    private static bool In(long at, long fromMs, long toMs) => at >= fromMs && at < toMs;

    // ---------------------------------------------------------------------------------------------
    // ISnapshotSink
    // ---------------------------------------------------------------------------------------------

    /// <inheritdoc/>
    public Task<IReadOnlyDictionary<string, long>> StoreAsync(ClusterSnapshot snapshot, CancellationToken ct = default) =>
        Read<IReadOnlyDictionary<string, long>>(() =>
        {
            Dictionary<string, long> ids = new(StringComparer.Ordinal);

            foreach (NodeSnapshot node in snapshot.Nodes)
                ids[node.Node] = StoreNode(node);

            if (snapshot.TableStatsCollected)
                tableStats.AddRange(snapshot.TableStats.Select(t => (snapshot.Cluster, snapshot.TakenAtMs, t)));

            return ids;
        }, ct);

    /// <inheritdoc/>
    public Task PruneAsync(long cutoffMs, CancellationToken ct = default) =>
        Read(() =>
        {
            nodes.RemoveAll(n => n.Snapshot.TakenAtMs < cutoffMs);
            statements.RemoveAll(s => s.TakenMs < cutoffMs);
            indexChanges.RemoveAll(i => i.TakenMs < cutoffMs);
            metrics.RemoveAll(m => m.TakenMs < cutoffMs);
            slowQueries.RemoveAll(q => q.Entry.Row.StartedAtMs < cutoffMs);
            variableChanges.RemoveAll(v => v.Change.ChangedMs < cutoffMs);
            tableStats.RemoveAll(t => t.TakenMs < cutoffMs);
            return true;
        }, ct);

    private long StoreNode(NodeSnapshot node)
    {
        // An unreachable node has no counters, so the next change is measured from the last time it answered.
        NodeRow? previous = nodes
            .Where(n => n.Snapshot.Cluster == node.Cluster && n.Snapshot.Node == node.Node && n.Snapshot.Reachable)
            .MaxBy(n => n.Snapshot.TakenAtMs);

        // The node restarted since the previous snapshot when its uptime is shorter than the gap.
        bool restarted = node.Resources?.UptimeSeconds is { } uptime && previous is not null
            && uptime * 1000 < node.TakenAtMs - previous.Snapshot.TakenAtMs;

        long lost = node.Has(Capabilities.SlowQueries) ? StoreSlowQueries(node) : 0;
        long id = ++nextId;
        nodes.Add(new NodeRow(id, node, lost, restarted));

        if (!node.Reachable)
            return id;

        // A view that the node did not serve is not stored at all. An empty list is not a zero.
        if (node.Has(Capabilities.EngineStats))
            StoreMetrics(node, previous?.Snapshot);

        if (node.Has(Capabilities.Variables))
            StoreVariables(node);

        if (node.Has(Capabilities.StatementStats))
            StoreStatements(node);

        if (node.Has(Capabilities.IndexUsage))
            StoreIndexes(node);

        return id;
    }

    private long StoreSlowQueries(NodeSnapshot node)
    {
        List<SlowQueryRow> known = [.. slowQueries.Where(q => q.Cluster == node.Cluster && q.Entry.Node == node.Node).Select(q => q.Entry.Row)];
        long? newestKnown = known.OrderByDescending(q => q.StartedAtMs).ThenByDescending(q => q.Seq).FirstOrDefault()?.Seq;
        long lost = 0;

        // The sequence counts each entry of the node, so a jump larger than the number of new entries is
        // a loss. A sequence that went down is a restart, and nothing is known about a loss then.
        if (newestKnown is { } last && node.SlowQueries.Count > 0 && node.SlowQueries.Max(q => q.Seq) is var newest && newest >= last)
            lost = Math.Max(0, newest - last - node.SlowQueries.Count(q => q.Seq > last));

        foreach (SlowQueryRow q in node.SlowQueries)
            if (!known.Exists(k => k.Seq == q.Seq && k.StartedAtMs == q.StartedAtMs))
                slowQueries.Add((node.Cluster, new NodeSlowQuery(node.Node, q)));

        return lost;
    }

    private void StoreMetrics(NodeSnapshot node, NodeSnapshot? previous)
    {
        Dictionary<string, EngineMetric> before = new(StringComparer.Ordinal);

        foreach (EngineMetric metric in previous?.EngineMetrics ?? [])
            before[metric.Key] = metric;

        foreach (EngineMetric metric in node.EngineMetrics)
        {
            before.TryGetValue(metric.Key, out EngineMetric? old);

            // The engine adds a counter to the view at its first event, so a counter that the previous
            // snapshot did not have was zero there.
            bool comparable = metric.IsCumulative && before.Count > 0;

            metrics.Add(new MetricRow(
                node.Cluster, node.Node, node.TakenAtMs, metric,
                comparable ? CounterDelta.Of(metric.Count ?? 0, old is null ? 0 : old.Count) : 0,
                comparable ? CounterDelta.Of(metric.Total ?? 0, old is null ? 0 : old.Total) : 0));
        }
    }

    private void StoreVariables(NodeSnapshot node)
    {
        foreach (VariableRow variable in node.Variables)
        {
            (string, string, string) key = (node.Cluster, node.Node, variable.Name);

            if (variables.TryGetValue(key, out VariableRow? old) && old.Value != variable.Value)
                variableChanges.Add((node.Cluster, new VariableChange(node.Node, variable.Name, old.Value, variable.Value, node.TakenAtMs)));

            variables[key] = variable;
        }
    }

    private void StoreStatements(NodeSnapshot node)
    {
        foreach (StatementStatRow row in node.StatementStats)
        {
            (string, string, string) key = (node.Cluster, node.Node, row.Key);
            bool known = statementCounters.TryGetValue(key, out StatementStatRow? old);

            shapes.TryAdd((node.Cluster, row.Key), new Shape(row.SampleSql, node.TakenAtMs));
            statementCounters[key] = row;

            // The history of a shape that is older than the collector is not a burst in the first window.
            if (!known && !(row.FirstSeenMs is { } first && first >= node.TakenAtMs - 2L * 60 * 60 * 1000))
                continue;

            // The node restarted when the calls went down. Then no counter has a previous value.
            if (old is null || row.Calls < old.Calls)
                old = row with { Calls = 0, Errors = 0, TotalMs = 0, SumSqMs = 0, RowsRead = 0, RowsReturned = 0, FullScans = 0, Spills = 0, Retries = 0, PlanChanges = 0 };

            if (row.Calls == old.Calls)
                continue;

            statements.Add(new StatementRow(node.Cluster, node.Node, node.TakenAtMs, row with
            {
                Calls = CounterDelta.Of(row.Calls, old.Calls),
                Errors = CounterDelta.Of(row.Errors, old.Errors),
                TotalMs = CounterDelta.Of(row.TotalMs, old.TotalMs),
                SumSqMs = CounterDelta.Of(row.SumSqMs, old.SumSqMs),
                RowsRead = CounterDelta.Of(row.RowsRead, old.RowsRead),
                RowsReturned = CounterDelta.Of(row.RowsReturned, old.RowsReturned),
                FullScans = CounterDelta.Of(row.FullScans, old.FullScans),
                Spills = CounterDelta.Of(row.Spills, old.Spills),
                Retries = CounterDelta.Of(row.Retries, old.Retries),
                PlanChanges = CounterDelta.Of(row.PlanChanges, old.PlanChanges),
            }));
        }
    }

    private void StoreIndexes(NodeSnapshot node)
    {
        foreach (IndexUsageRow row in node.IndexUsage)
        {
            (string, string, string) key = (node.Cluster, node.Node, row.Key);

            if (!indexes.TryGetValue(key, out IndexSighting? known))
            {
                indexes[key] = new IndexSighting(node.Cluster, node.Node, row, node.TakenAtMs, node.TakenAtMs, row.LastReadAtMs);
                continue;
            }

            // The counters restarted when tracked_since moved, also when no counter went down yet.
            IndexUsageRow old = known.Newest;
            bool reset = row.TrackedSinceMs != old.TrackedSinceMs || row.Reads < old.Reads || row.Writes < old.Writes;

            indexChanges.Add(new IndexRow(node.Cluster, node.Node, node.TakenAtMs, row.Key,
                reset ? row.Reads : row.Reads - old.Reads,
                reset ? row.ConstraintReads : row.ConstraintReads - old.ConstraintReads,
                reset ? row.EntriesRead : row.EntriesRead - old.EntriesRead,
                reset ? row.Writes : row.Writes - old.Writes,
                reset));

            indexes[key] = known with { Newest = row, LastSeenMs = node.TakenAtMs, LastReadMs = row.LastReadAtMs ?? known.LastReadMs };
        }
    }

    // ---------------------------------------------------------------------------------------------
    // IHistoryReader
    // ---------------------------------------------------------------------------------------------

    /// <inheritdoc/>
    public Task<long?> HistoryStartMsAsync(string cluster, CancellationToken ct = default) =>
        Read(() => nodes.Where(n => n.Snapshot.Cluster == cluster).Min(n => (long?)n.Snapshot.TakenAtMs), ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<NodeStatus>> LatestNodeStatusAsync(string cluster, CancellationToken ct = default) =>
        Read<IReadOnlyList<NodeStatus>>(() =>
        [.. nodes
            .Where(n => n.Snapshot.Cluster == cluster)
            .GroupBy(n => n.Snapshot.Node)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.MaxBy(n => n.Snapshot.TakenAtMs)!.Snapshot)
            .Select(s => new NodeStatus(
                s.Node, s.TakenAtMs, s.Reachable, s.Error, s.Capabilities, new Dictionary<string, string>(s.ViewErrors), s.Resources, [.. s.RunningQueries])
            {
                OpenTransactions = [.. s.OpenTransactions],
                Partitions = [.. s.Partitions],
                ExperimentBranches = [.. s.ExperimentBranches],
            })], ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<StatementWindow>> StatementWindowsAsync(string cluster, long fromMs, long toMs, string? database = null, CancellationToken ct = default) =>
        Read<IReadOnlyList<StatementWindow>>(() =>
        [.. statements
            .Where(s => s.Cluster == cluster && In(s.TakenMs, fromMs, toMs) && (database is null || s.Change.Database == database))
            .GroupBy(s => (s.Change.Database, s.Change.ShapeId))
            .OrderBy(g => g.Key.Database, StringComparer.Ordinal).ThenBy(g => g.Key.ShapeId, StringComparer.Ordinal)
            .Select(g =>
            {
                Shape shape = shapes[(cluster, g.First().Change.Key)];

                return new StatementWindow(
                    g.Key.Database, g.Key.ShapeId, g.First().Change.Kind, shape.SampleSql, shape.FirstSeenMs,
                    g.Sum(s => s.Change.Calls), g.Sum(s => s.Change.Errors), g.Sum(s => s.Change.TotalMs), g.Sum(s => s.Change.SumSqMs), g.Max(s => s.Change.MaxMs),
                    g.Sum(s => s.Change.RowsRead), g.Sum(s => s.Change.RowsReturned), g.Sum(s => s.Change.FullScans), g.Sum(s => s.Change.Spills),
                    g.Sum(s => s.Change.Retries), g.Sum(s => s.Change.PlanChanges), g.Select(s => s.Node).Distinct().Count());
            })], ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<StatementBucket>> StatementSeriesAsync(
        string cluster, string database, string shapeId, long fromMs, long toMs, long bucketMs, CancellationToken ct = default) =>
        Read<IReadOnlyList<StatementBucket>>(() =>
        [.. statements
            .Where(s => s.Cluster == cluster && s.Change.Database == database && s.Change.ShapeId == shapeId && In(s.TakenMs, fromMs, toMs))
            .GroupBy(s => s.TakenMs / Math.Max(1, bucketMs) * Math.Max(1, bucketMs))
            .OrderBy(g => g.Key)
            .Select(g => new StatementBucket(
                g.Key, g.Sum(s => s.Change.Calls), g.Sum(s => s.Change.TotalMs), g.Sum(s => s.Change.RowsRead), g.Sum(s => s.Change.FullScans), g.Sum(s => s.Change.PlanChanges)))], ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<IndexWindow>> IndexWindowsAsync(string cluster, long fromMs, long toMs, string? database = null, CancellationToken ct = default) =>
        Read<IReadOnlyList<IndexWindow>>(() =>
        [.. indexes.Values
            .Where(i => i.Cluster == cluster && (database is null || i.Newest.Database == database))
            .GroupBy(i => (i.Newest.Database, i.Newest.Table, i.Newest.Index))
            .OrderBy(g => g.Key.Database, StringComparer.Ordinal).ThenBy(g => g.Key.Table, StringComparer.Ordinal).ThenBy(g => g.Key.Index, StringComparer.Ordinal)
            .Select(g =>
            {
                List<IndexRow> changes = [.. indexChanges.Where(c => c.Cluster == cluster && c.Key == g.First().Newest.Key && In(c.TakenMs, fromMs, toMs))];

                return new IndexWindow(
                    g.Key.Database, g.Key.Table, g.Key.Index, g.Any(i => i.Newest.Unique),
                    changes.Sum(c => c.Reads), changes.Sum(c => c.ConstraintReads), changes.Sum(c => c.EntriesRead), changes.Sum(c => c.Writes),
                    changes.Count(c => c.Reset), g.Count(),
                    // The latest first sighting: before it, at least one node was not watched.
                    g.Max(i => i.FirstSeenMs), g.Max(i => i.LastSeenMs), g.Max(i => i.LastReadMs));
            })], ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<NodeSlowQuery>> SlowQueriesAsync(string cluster, long fromMs, long toMs, int limit = 5000, CancellationToken ct = default) =>
        Read<IReadOnlyList<NodeSlowQuery>>(() =>
        [.. slowQueries
            .Where(q => q.Cluster == cluster && In(q.Entry.Row.StartedAtMs, fromMs, toMs))
            .Select(q => q.Entry)
            .OrderByDescending(q => q.Row.StartedAtMs).ThenByDescending(q => q.Node, StringComparer.Ordinal).ThenByDescending(q => q.Row.Seq)
            .Take(limit)], ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<MetricWindow>> MetricWindowsAsync(string cluster, string prefix, long fromMs, long toMs, CancellationToken ct = default) =>
        Read<IReadOnlyList<MetricWindow>>(() =>
        [.. metrics
            .Where(m => m.Cluster == cluster && In(m.TakenMs, fromMs, toMs) && m.Metric.Metric.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .GroupBy(m => (m.Node, m.Metric.Metric, m.Metric.Tags))
            .OrderBy(g => g.Key.Node, StringComparer.Ordinal).ThenBy(g => g.Key.Metric, StringComparer.Ordinal).ThenBy(g => g.Key.Tags, StringComparer.Ordinal)
            .Select(g => new MetricWindow(
                g.Key.Node, g.Key.Metric, g.Key.Tags, g.First().Metric.Kind, g.Sum(m => m.DeltaCount), g.Sum(m => m.DeltaTotal), g.Max(m => m.Metric.Max),
                g.MaxBy(m => m.TakenMs)!.Metric.Last, g.MinBy(m => m.TakenMs)!.Metric.Last))], ct);

    /// <inheritdoc/>
    public Task<IReadOnlyDictionary<string, long>> SlowLogLostAsync(string cluster, long fromMs, long toMs, CancellationToken ct = default) =>
        SumPerNode(cluster, fromMs, toMs, n => n.SlowLogLost, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyDictionary<string, long>> RestartsAsync(string cluster, long fromMs, long toMs, CancellationToken ct = default) =>
        SumPerNode(cluster, fromMs, toMs, n => n.Restarted ? 1 : 0, ct);

    private Task<IReadOnlyDictionary<string, long>> SumPerNode(string cluster, long fromMs, long toMs, Func<NodeRow, long> value, CancellationToken ct) =>
        Read<IReadOnlyDictionary<string, long>>(() => nodes
            .Where(n => n.Snapshot.Cluster == cluster && In(n.Snapshot.TakenAtMs, fromMs, toMs))
            .GroupBy(n => n.Snapshot.Node)
            .ToDictionary(g => g.Key, g => g.Sum(value), StringComparer.Ordinal), ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<StoredVariable>> VariablesAsync(string cluster, string? like = null, CancellationToken ct = default) =>
        Read<IReadOnlyList<StoredVariable>>(() =>
        [.. variables
            .Where(v => v.Key.Cluster == cluster && (like is null || Like(v.Key.Name, like)))
            .OrderBy(v => v.Key.Name, StringComparer.Ordinal).ThenBy(v => v.Key.Node, StringComparer.Ordinal)
            .Select(v => new StoredVariable(v.Key.Node, v.Key.Name, v.Value.Value, v.Value.Default, v.Value.Source, v.Value.Mutability, v.Value.Scope))], ct);

    /// <summary>SQL LIKE: <c>%</c> is any text and <c>_</c> is one character.</summary>
    private static bool Like(string text, string pattern) =>
        Regex.IsMatch(text, "^" + Regex.Escape(pattern).Replace("%", ".*", StringComparison.Ordinal).Replace("_", ".", StringComparison.Ordinal) + "$", RegexOptions.IgnoreCase | RegexOptions.Singleline);

    /// <inheritdoc/>
    public Task<IReadOnlyList<VariableChange>> VariableChangesAsync(string cluster, long fromMs, long toMs, CancellationToken ct = default) =>
        Read<IReadOnlyList<VariableChange>>(() =>
        [.. variableChanges
            .Where(v => v.Cluster == cluster && In(v.Change.ChangedMs, fromMs, toMs))
            .Select(v => v.Change)
            .OrderByDescending(v => v.ChangedMs)], ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<TableStatsHistory>> LatestTableStatsAsync(string cluster, long lookbackFromMs, CancellationToken ct = default) =>
        Read<IReadOnlyList<TableStatsHistory>>(() =>
        {
            List<(string Cluster, long TakenMs, TableStatsRow Row)> all = [.. tableStats.Where(t => t.Cluster == cluster)];
            long newest = all.Count == 0 ? 0 : all.Max(t => t.TakenMs);

            return
            [.. all.Where(t => t.TakenMs == newest).Select(t =>
            {
                // The oldest reading with the same last_analyzed, so the table had no refresh since then.
                var before = all
                    .Where(o => o.Row.Database == t.Row.Database && o.Row.Table == t.Row.Table && o.TakenMs >= lookbackFromMs && o.Row.LastAnalyzedMs == t.Row.LastAnalyzedMs)
                    .OrderBy(o => o.TakenMs)
                    .Select(o => ((long? Rows, long? At)?)(o.Row.EstimatedRows, o.TakenMs))
                    .FirstOrDefault();

                return new TableStatsHistory(
                    t.Row.Database, t.Row.Table, t.TakenMs, t.Row.EstimatedRows, t.Row.LastAnalyzedMs, t.Row.StaleMutations, [.. t.Row.Indexes], before?.Rows, before?.At);
            })];
        }, ct);
}
