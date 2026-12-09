/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

namespace CamusDB.Dba.Core.History;

/// <summary>
/// Everything the detectors, the MCP tools and the report read about the past of a cluster.
///
/// <para><b>Why an interface.</b> The command-line program keeps this history in a SQLite file, and a
/// host application keeps it in its own database. A monitoring system also holds most of it in a
/// production deployment: numeric metrics in Prometheus, and statement and slow-query history in
/// CamusDB itself once the engine persists them. Each method here can move to a different backend
/// on its own, behind a composite reader, without a change to any detector.</para>
///
/// <para><b>Every method is asynchronous</b>, because a store outside the process is a network call. A
/// local store can return a completed task. The package <c>CamusDB.Dba.Testing</c> has the rules below
/// as scenarios that an implementation can run.</para>
///
/// <para><b>Windows are half-open and in Unix milliseconds:</b> <c>[fromMs, toMs)</c>. Every
/// cumulative value in a result is the change inside the window, summed over the nodes, with
/// counter resets (node restarts) already handled.</para>
///
/// <para><b>Missing data is not zero.</b> A backend that cannot answer a method at all says so with
/// an empty result <i>and</i> with the capability flags in <see cref="LatestNodeStatusAsync"/>; the
/// detectors check the flags before they read, and skip when a flag is clear. A backend must never
/// fill a gap with zeros: "no reads" and "not measured" lead to opposite recommendations.</para>
/// </summary>
public interface IHistoryReader
{
    /// <summary>
    /// The earliest time the backend holds data for the cluster, or null when it holds none. The
    /// detectors that compare a recent window with a baseline skip until enough history exists.
    /// </summary>
    Task<long?> HistoryStartMsAsync(string cluster, CancellationToken ct = default);

    /// <summary>
    /// The newest known state of every node: reachability, the diagnostic views it serves
    /// (<see cref="Collection.Capabilities"/>), resources, and statements running for over a second.
    /// A backend sets a capability only when it actually holds that view's data for the node.
    /// </summary>
    Task<IReadOnlyList<NodeStatus>> LatestNodeStatusAsync(string cluster, CancellationToken ct = default);

    /// <summary>
    /// Statement shapes summed over every node. Empty when the backend has no statement
    /// statistics; <see cref="Collection.Capabilities.StatementStats"/> says which.
    /// </summary>
    Task<IReadOnlyList<StatementWindow>> StatementWindowsAsync(string cluster, long fromMs, long toMs, string? database = null, CancellationToken ct = default);

    /// <summary>
    /// One shape's history in buckets of <paramref name="bucketMs"/>, oldest first. A bucket starts at
    /// a multiple of <paramref name="bucketMs"/>. A bucket without a sample is absent, not zero.
    /// </summary>
    Task<IReadOnlyList<StatementBucket>> StatementSeriesAsync(string cluster, string database, string shapeId, long fromMs, long toMs, long bucketMs, CancellationToken ct = default);

    /// <summary>
    /// Every index the backend knows in the cluster, with reads and writes summed over the
    /// window. <see cref="IndexWindow.ObservedSinceMs"/> is the latest of the first observations
    /// across nodes: the index has been watched on every node since then, which is the only span
    /// over which "zero reads" is a claim about the whole cluster. A backend must not report an
    /// observation start earlier than its first real sample.
    /// </summary>
    Task<IReadOnlyList<IndexWindow>> IndexWindowsAsync(string cluster, long fromMs, long toMs, string? database = null, CancellationToken ct = default);

    /// <summary>Slow-log entries from every node, newest first, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<NodeSlowQuery>> SlowQueriesAsync(string cluster, long fromMs, long toMs, int limit = 5000, CancellationToken ct = default);

    /// <summary>
    /// Engine metrics whose name starts with <paramref name="prefix"/>, per node and series:
    /// counters and histograms as their change in the window, gauges as their oldest and newest value.
    /// </summary>
    Task<IReadOnlyList<MetricWindow>> MetricWindowsAsync(string cluster, string prefix, long fromMs, long toMs, CancellationToken ct = default);

    /// <summary>
    /// Slow-log entries the node overwrote before the backend could keep them, per node. Empty
    /// when the backend does not track loss (an event store that receives every entry has none).
    /// </summary>
    Task<IReadOnlyDictionary<string, long>> SlowLogLostAsync(string cluster, long fromMs, long toMs, CancellationToken ct = default);

    /// <summary>Node restarts observed in the window, per node. Empty when none are known.</summary>
    Task<IReadOnlyDictionary<string, long>> RestartsAsync(string cluster, long fromMs, long toMs, CancellationToken ct = default);

    /// <summary>The newest settings of every node, optionally filtered by a SQL LIKE pattern on the name.</summary>
    Task<IReadOnlyList<StoredVariable>> VariablesAsync(string cluster, string? like = null, CancellationToken ct = default);

    /// <summary>Setting changes observed in the window, newest first.</summary>
    Task<IReadOnlyList<VariableChange>> VariableChangesAsync(string cluster, long fromMs, long toMs, CancellationToken ct = default);

    /// <summary>
    /// The newest statistics reading of every table, with the oldest reading since
    /// <paramref name="lookbackFromMs"/> that had the same <c>last_analyzed</c>: how long the table
    /// has gone without a refresh while it was watched. Empty until statistics were read once.
    /// </summary>
    Task<IReadOnlyList<TableStatsHistory>> LatestTableStatsAsync(string cluster, long lookbackFromMs, CancellationToken ct = default);
}

/// <summary>
/// Where the collector writes the snapshots it reads from the nodes. A host that feeds its own
/// history implements it. A backend that reads the history from its source, such as Prometheus,
/// needs none, and <see cref="DbaBackends.Sink"/> is then null.
///
/// <para>The collector sends cumulative counters, as the node reports them. The sink, or the reader
/// behind it, turns them into changes: see <see cref="CounterDelta"/>.</para>
/// </summary>
public interface ISnapshotSink
{
    /// <summary>
    /// Stores one cluster snapshot and returns the snapshot id per node. The detectors run on the
    /// <see cref="IHistoryReader"/> as soon as the task completes, so the reader must see the snapshot then.
    /// </summary>
    Task<IReadOnlyDictionary<string, long>> StoreAsync(Collection.ClusterSnapshot snapshot, CancellationToken ct = default);

    /// <summary>
    /// Deletes history older than <paramref name="cutoffMs"/>. Findings are kept.
    /// <see cref="Monitoring.Monitor"/> calls it once an hour. A store that has its own retention,
    /// such as a TTL on the table, returns a completed task and does nothing.
    /// </summary>
    Task PruneAsync(long cutoffMs, CancellationToken ct = default);
}
