/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text.Json;
using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.History;
using Microsoft.Data.Sqlite;

namespace CamusDB.Dba.Sqlite;

public sealed partial class SqliteHistoryStore
{
    /// <summary>Statement shapes summed over the cluster in <c>[fromMs, toMs)</c>.</summary>
    public Task<IReadOnlyList<StatementWindow>> StatementWindowsAsync(string cluster, long fromMs, long toMs, string? database = null, CancellationToken ct = default) =>
        QueryAsync("""
            SELECT d.database, d.shape_id, MAX(d.kind), COALESCE(s.sample_sql, ''), COALESCE(s.first_seen_ms, 0),
                   SUM(d.calls), SUM(d.errors), SUM(d.total_ms), SUM(d.sum_sq_ms), MAX(d.max_ms),
                   SUM(d.rows_read), SUM(d.rows_returned), SUM(d.full_scans), SUM(d.spills), SUM(d.retries), SUM(d.plan_changes),
                   COUNT(DISTINCT d.node)
            FROM statement_deltas d
            LEFT JOIN statement_shapes s ON s.cluster = d.cluster AND s.database = d.database AND s.shape_id = d.shape_id
            WHERE d.cluster = $c AND d.taken_ms >= $f AND d.taken_ms < $t AND ($db IS NULL OR d.database = $db)
            GROUP BY d.database, d.shape_id
            """, r => new StatementWindow(
                r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4),
                r.GetInt64(5), r.GetInt64(6), r.GetDouble(7), r.GetDouble(8), r.GetDouble(9),
                r.GetInt64(10), r.GetInt64(11), r.GetInt64(12), r.GetInt64(13), r.GetInt64(14), r.GetInt64(15),
                r.GetInt32(16)),
            ct, ("$c", cluster), ("$f", fromMs), ("$t", toMs), ("$db", database));

    /// <summary>One shape's calls and time per bucket of <paramref name="bucketMs"/>, for a history chart or a trend.</summary>
    public Task<IReadOnlyList<StatementBucket>> StatementSeriesAsync(
        string cluster, string database, string shapeId, long fromMs, long toMs, long bucketMs, CancellationToken ct = default) =>
        QueryAsync("""
            SELECT (taken_ms / $b) * $b AS bucket, SUM(calls), SUM(total_ms), SUM(rows_read), SUM(full_scans), SUM(plan_changes)
            FROM statement_deltas
            WHERE cluster = $c AND database = $d AND shape_id = $s AND taken_ms >= $f AND taken_ms < $t
            GROUP BY bucket ORDER BY bucket
            """, r => new StatementBucket(r.GetInt64(0), r.GetInt64(1), r.GetDouble(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5)),
            ct, ("$c", cluster), ("$d", database), ("$s", shapeId), ("$f", fromMs), ("$t", toMs), ("$b", Math.Max(1, bucketMs)));

    /// <summary>
    /// Every index the catalog knows in the cluster, with its reads and writes summed over
    /// <c>[fromMs, toMs)</c>. <see cref="IndexWindow.ObservedSinceMs"/> is the latest of the first
    /// sightings across nodes: the index has been watched on every node since then, which is the
    /// only span over which "zero reads" is a claim about the whole cluster.
    /// </summary>
    public Task<IReadOnlyList<IndexWindow>> IndexWindowsAsync(string cluster, long fromMs, long toMs, string? database = null, CancellationToken ct = default) =>
        QueryAsync("""
            SELECT c.database, c.table_name, c.index_name, MAX(c.is_unique),
                   COALESCE(SUM(d.reads), 0), COALESCE(SUM(d.constraint_reads), 0), COALESCE(SUM(d.entries_read), 0),
                   COALESCE(SUM(d.writes), 0), COALESCE(SUM(d.reset), 0),
                   (SELECT COUNT(*) FROM index_catalog x WHERE x.cluster = c.cluster AND x.database = c.database AND x.table_name = c.table_name AND x.index_name = c.index_name),
                   MAX(c.first_seen_ms), MAX(c.last_seen_ms), MAX(c.last_read_ms)
            FROM index_catalog c
            LEFT JOIN index_deltas d
                ON d.cluster = c.cluster AND d.node = c.node AND d.database = c.database AND d.table_name = c.table_name
               AND d.index_name = c.index_name AND d.taken_ms >= $f AND d.taken_ms < $t
            WHERE c.cluster = $c AND ($db IS NULL OR c.database = $db)
            GROUP BY c.database, c.table_name, c.index_name
            """, r => new IndexWindow(
                r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3) != 0,
                r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.GetInt32(8), r.GetInt32(9),
                r.GetInt64(10), r.GetInt64(11), NullableLong(r, 12)),
            ct, ("$c", cluster), ("$f", fromMs), ("$t", toMs), ("$db", database));

    /// <summary>Slow-log entries of the cluster in <c>[fromMs, toMs)</c>, newest first.</summary>
    public Task<IReadOnlyList<NodeSlowQuery>> SlowQueriesAsync(string cluster, long fromMs, long toMs, int limit = 5000, CancellationToken ct = default) =>
        QueryAsync("""
            SELECT node, seq, started_ms, duration_ms, database, user_name, kind, rows_returned, rows_read, full_scan, spilled, outcome, error_code, sql, fingerprint
            FROM slow_queries WHERE cluster = $c AND started_ms >= $f AND started_ms < $t
            ORDER BY started_ms DESC LIMIT $l
            """, r => new NodeSlowQuery(r.GetString(0), new SlowQueryRow(
                r.GetInt64(1), r.GetInt64(2), r.GetDouble(3), r.GetString(4), NullableString(r, 5), r.GetString(6),
                r.GetInt64(7), r.GetInt64(8), r.GetInt64(9) != 0, r.GetInt64(10) != 0, r.GetString(11), NullableString(r, 12),
                r.GetString(13), r.GetString(14))),
            ct, ("$c", cluster), ("$f", fromMs), ("$t", toMs), ("$l", limit));

    /// <summary>
    /// Engine metrics whose name starts with <paramref name="prefix"/>, per node, over a window.
    /// Counters and histograms give their summed change; gauges give their oldest and newest value.
    /// </summary>
    public Task<IReadOnlyList<MetricWindow>> MetricWindowsAsync(string cluster, string prefix, long fromMs, long toMs, CancellationToken ct = default) =>
        QueryAsync("""
            SELECT s.node, m.metric, m.tags, MAX(m.kind), COALESCE(SUM(m.d_count), 0), COALESCE(SUM(m.d_total), 0), MAX(m.max),
                   (SELECT m2.last FROM engine_metrics m2 JOIN snapshots s2 ON s2.id = m2.snapshot_id
                    WHERE s2.cluster = s.cluster AND s2.node = s.node AND m2.metric = m.metric AND m2.tags = m.tags
                      AND s2.taken_ms >= $f AND s2.taken_ms < $t
                    ORDER BY s2.taken_ms DESC LIMIT 1),
                   (SELECT m3.last FROM engine_metrics m3 JOIN snapshots s3 ON s3.id = m3.snapshot_id
                    WHERE s3.cluster = s.cluster AND s3.node = s.node AND m3.metric = m.metric AND m3.tags = m.tags
                      AND s3.taken_ms >= $f AND s3.taken_ms < $t
                    ORDER BY s3.taken_ms ASC LIMIT 1)
            FROM engine_metrics m JOIN snapshots s ON s.id = m.snapshot_id
            WHERE s.cluster = $c AND s.taken_ms >= $f AND s.taken_ms < $t AND m.metric LIKE $p ESCAPE '\'
            GROUP BY s.node, m.metric, m.tags
            """, r => new MetricWindow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetDouble(4), r.GetDouble(5),
                NullableDouble(r, 6), NullableDouble(r, 7), NullableDouble(r, 8)),
            ct, ("$c", cluster), ("$p", prefix.Replace("_", "\\_", StringComparison.Ordinal) + "%"), ("$f", fromMs), ("$t", toMs));

    /// <summary>The newest snapshot of every node of the cluster.</summary>
    public Task<IReadOnlyList<NodeStatus>> LatestNodeStatusAsync(string cluster, CancellationToken ct = default) =>
        QueryAsync("""
            SELECT s.node, s.taken_ms, s.reachable, s.error, s.capabilities, s.view_errors, s.resources, s.running, s.transactions, s.partitions, s.branches
            FROM snapshots s
            WHERE s.cluster = $c AND s.taken_ms = (SELECT MAX(taken_ms) FROM snapshots x WHERE x.cluster = s.cluster AND x.node = s.node)
            ORDER BY s.node
            """, r => new NodeStatus(
                r.GetString(0), r.GetInt64(1), r.GetInt64(2) != 0, NullableString(r, 3), (Capabilities)r.GetInt32(4),
                r.IsDBNull(5) ? new Dictionary<string, string>() : JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(5)) ?? [],
                r.IsDBNull(6) ? null : JsonSerializer.Deserialize<NodeResources>(r.GetString(6), DbaConfig.JsonOptions),
                JsonList<RunningQueryRow>(r, 7))
            {
                OpenTransactions = JsonList<OpenTransactionRow>(r, 8),
                Partitions = JsonList<PartitionRow>(r, 9),
                ExperimentBranches = JsonList<string>(r, 10),
            },
            ct, ("$c", cluster));

    private static List<T> JsonList<T>(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? [] : JsonSerializer.Deserialize<List<T>>(reader.GetString(ordinal), DbaConfig.JsonOptions) ?? [];

    /// <summary>Slow-log entries the ring overwrote before they were read, per node, over a window.</summary>
    public Task<IReadOnlyDictionary<string, long>> SlowLogLostAsync(string cluster, long fromMs, long toMs, CancellationToken ct = default) =>
        SumPerNodeAsync("slow_log_lost", cluster, fromMs, toMs, ct);

    /// <summary>Node restarts observed per node over a window.</summary>
    public Task<IReadOnlyDictionary<string, long>> RestartsAsync(string cluster, long fromMs, long toMs, CancellationToken ct = default) =>
        SumPerNodeAsync("restarted", cluster, fromMs, toMs, ct);

    private Task<IReadOnlyDictionary<string, long>> SumPerNodeAsync(string column, string cluster, long fromMs, long toMs, CancellationToken ct) =>
        Complete<IReadOnlyDictionary<string, long>>(() =>
            Query($"SELECT node, SUM({column}) FROM snapshots WHERE cluster = $c AND taken_ms >= $f AND taken_ms < $t GROUP BY node",
                r => (Node: r.GetString(0), Sum: r.GetInt64(1)), ("$c", cluster), ("$f", fromMs), ("$t", toMs))
            .ToDictionary(x => x.Node, x => x.Sum, StringComparer.Ordinal), ct);

    /// <inheritdoc/>
    public Task<long?> HistoryStartMsAsync(string cluster, CancellationToken ct = default) =>
        Complete(() => Scalar<long?>("SELECT MIN(taken_ms) FROM snapshots WHERE cluster = $c", ("$c", cluster)), ct);

    /// <summary>The newest settings of every node.</summary>
    public Task<IReadOnlyList<StoredVariable>> VariablesAsync(string cluster, string? like = null, CancellationToken ct = default) =>
        QueryAsync("""
            SELECT node, name, value, default_value, source, mutability, scope FROM variables
            WHERE cluster = $c AND ($l IS NULL OR name LIKE $l) ORDER BY name, node
            """, r => new StoredVariable(r.GetString(0), r.GetString(1), NullableString(r, 2), NullableString(r, 3), NullableString(r, 4),
                NullableString(r, 5), NullableString(r, 6)),
            ct, ("$c", cluster), ("$l", like));

    /// <summary>Setting changes over a window, newest first.</summary>
    public Task<IReadOnlyList<VariableChange>> VariableChangesAsync(string cluster, long fromMs, long toMs, CancellationToken ct = default) =>
        QueryAsync("""
            SELECT node, name, old_value, new_value, changed_ms FROM variable_changes
            WHERE cluster = $c AND changed_ms >= $f AND changed_ms < $t ORDER BY changed_ms DESC
            """, r => new VariableChange(r.GetString(0), r.GetString(1), NullableString(r, 2), NullableString(r, 3), r.GetInt64(4)),
            ct, ("$c", cluster), ("$f", fromMs), ("$t", toMs));

    /// <summary>
    /// The newest statistics reading of every table, with the oldest reading in the lookback that
    /// carried the same <c>last_analyzed</c> — the time the table has gone without a refresh
    /// while the agent watched it.
    /// </summary>
    public Task<IReadOnlyList<TableStatsHistory>> LatestTableStatsAsync(string cluster, long lookbackFromMs, CancellationToken ct = default) =>
        QueryAsync("""
            SELECT t.database, t.table_name, t.taken_ms, t.estimated_rows, t.last_analyzed_ms, t.stale_mutations, t.indexes,
                   (SELECT o.estimated_rows FROM table_stats o WHERE o.cluster = t.cluster AND o.database = t.database AND o.table_name = t.table_name
                      AND o.taken_ms >= $f AND o.last_analyzed_ms IS t.last_analyzed_ms ORDER BY o.taken_ms ASC LIMIT 1),
                   (SELECT o.taken_ms FROM table_stats o WHERE o.cluster = t.cluster AND o.database = t.database AND o.table_name = t.table_name
                      AND o.taken_ms >= $f AND o.last_analyzed_ms IS t.last_analyzed_ms ORDER BY o.taken_ms ASC LIMIT 1)
            FROM table_stats t
            WHERE t.cluster = $c AND t.taken_ms = (SELECT MAX(taken_ms) FROM table_stats x WHERE x.cluster = t.cluster)
            """, r => new TableStatsHistory(
                r.GetString(0), r.GetString(1), r.GetInt64(2), NullableLong(r, 3), NullableLong(r, 4), r.GetInt64(5),
                JsonSerializer.Deserialize<List<string>>(r.GetString(6)) ?? [], NullableLong(r, 7), NullableLong(r, 8)),
            ct, ("$c", cluster), ("$f", lookbackFromMs));
}
