/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.Collection;

namespace CamusDB.Dba.Core.History;

// The records below are the contract of IHistoryReader. Every backend returns them, so they say
// what a value means, not where it was stored.

/// <summary>A statement shape summed over every node of a cluster inside a time window.</summary>
public sealed record StatementWindow(
    string Database,
    string ShapeId,
    string Kind,
    string SampleSql,
    long FirstSeenMs,
    long Calls,
    long Errors,
    double TotalMs,
    double SumSqMs,
    double MaxMs,
    long RowsRead,
    long RowsReturned,
    long FullScans,
    long Spills,
    long Retries,
    long PlanChanges,
    int Nodes)
{
    public double MeanMs => Calls > 0 ? TotalMs / Calls : 0;

    /// <summary>Standard deviation over the window, from the sums of durations and their squares.</summary>
    public double StddevMs => Calls > 1 ? Math.Sqrt(Math.Max(0, SumSqMs / Calls - MeanMs * MeanMs)) : 0;

    /// <summary>Rows read from storage per row returned; the signature of a predicate no index serves.</summary>
    public double ReadAmplification => (double)RowsRead / Math.Max(1, RowsReturned);

    public double FullScanShare => Calls > 0 ? (double)FullScans / Calls : 0;

    public bool IsWrite => Kind is "insert" or "update" or "delete";
}

/// <summary>One index summed over every node of a cluster inside a time window.</summary>
public sealed record IndexWindow(
    string Database,
    string Table,
    string Index,
    bool Unique,
    long Reads,
    long ConstraintReads,
    long EntriesRead,
    long Writes,
    int Resets,
    int Nodes,
    long ObservedSinceMs,
    long LastSeenMs,
    long? LastReadMs);

/// <summary>
/// An engine metric series of one node summed over a window. <see cref="First"/> and
/// <see cref="Last"/> are the oldest and the newest value in the window, and only a gauge has them.
/// </summary>
public sealed record MetricWindow(string Node, string Metric, string Tags, string Kind, double DeltaCount, double DeltaTotal, double? Max, double? Last, double? First = null)
{
    /// <summary>
    /// The growth in the window of a gauge that reports a running total since the node started, such
    /// as <c>kahuna.tx_admission.rejected_queue_full</c>. Its <see cref="Last"/> value never goes back
    /// to zero, so only the growth says whether the problem exists now. A value that went down
    /// means that the node restarted, and the new value is the whole growth.
    /// </summary>
    public double RunningTotalGrowth => Last is not { } last || First is not { } first ? 0 : last >= first ? last - first : last;
}

/// <summary>The newest snapshot row of one node.</summary>
public sealed record NodeStatus(
    string Node,
    long TakenAtMs,
    bool Reachable,
    string? Error,
    Capabilities Capabilities,
    IReadOnlyDictionary<string, string> ViewErrors,
    NodeResources? Resources,
    IReadOnlyList<RunningQueryRow> RunningQueries)
{
    /// <summary>Explicit transactions open for a second or more, idle ones included.</summary>
    public IReadOnlyList<OpenTransactionRow> OpenTransactions { get; init; } = [];

    /// <summary>The partitions as this node sees them. Only the newest snapshot has them.</summary>
    public IReadOnlyList<PartitionRow> Partitions { get; init; } = [];

    /// <summary>Databases named with the experiment branch prefix that the node lists.</summary>
    public IReadOnlyList<string> ExperimentBranches { get; init; } = [];
}

/// <summary>The newest value of one setting on one node.</summary>
public sealed record StoredVariable(string Node, string Name, string? Value, string? Default, string? Source, string? Mutability, string? Scope);

/// <summary>A table's statistics in the newest reading, and since when it has been stale.</summary>
public sealed record TableStatsHistory(
    string Database,
    string Table,
    long TakenAtMs,
    long? EstimatedRows,
    long? LastAnalyzedMs,
    long StaleMutations,
    IReadOnlyList<string> Indexes,
    long? EstimatedRowsBefore,
    long? BeforeMs);

/// <summary>One bucket of one statement shape's history, for a chart or a trend line.</summary>
public sealed record StatementBucket(long BucketMs, long Calls, double TotalMs, long RowsRead, long FullScans, long PlanChanges);

/// <summary>A slow-log entry with the node that recorded it.</summary>
public sealed record NodeSlowQuery(string Node, SlowQueryRow Row);

/// <summary>A setting whose value changed on one node, as the backend observed it.</summary>
public sealed record VariableChange(string Node, string Name, string? OldValue, string? NewValue, long ChangedMs);
