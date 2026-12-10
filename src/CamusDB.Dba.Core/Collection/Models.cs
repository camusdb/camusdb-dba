/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

namespace CamusDB.Dba.Core.Collection;

/// <summary>
/// The diagnostic views one node can answer. A view the node rejects (an older server, or a
/// statement the account may not run) is absent, and every detector that needs it reports the
/// gap instead of reading an empty result as "nothing is wrong".
/// </summary>
[Flags]
public enum Capabilities
{
    None = 0,
    EngineStats = 1,
    Variables = 2,
    SlowQueries = 4,
    StatementStats = 8,
    IndexUsage = 16,
    NodeStats = 32,
    RunningQueries = 64,
    Transactions = 128,
    Partitions = 256,
}

/// <summary>One row of <c>SHOW ENGINE STATS</c>.</summary>
public sealed record EngineMetric(
    string Source,
    string Metric,
    string Tags,
    string Kind,
    double? Count,
    double? Total,
    double? Min,
    double? Max,
    double? Last)
{
    /// <summary>Identity of the series across snapshots.</summary>
    public string Key => $"{Metric}|{Tags}";

    /// <summary>
    /// True for a counter or a histogram: their <see cref="Count"/> and <see cref="Total"/> grow
    /// from process start and must be read as a difference between two snapshots.
    /// </summary>
    public bool IsCumulative => Kind is "counter" or "histogram";
}

/// <summary>One row of <c>SHOW VARIABLES</c>.</summary>
public sealed record VariableRow(
    string Name,
    string? Value,
    string? Default,
    string? Source,
    string? Mutability,
    string? Scope);

/// <summary>
/// One entry of <c>SHOW SLOW QUERIES</c>. <see cref="Fingerprint"/> is computed by the agent
/// (<see cref="Analysis.SqlFingerprint"/>), so entries of one statement shape group together even
/// on a server without statement statistics.
/// </summary>
public sealed record SlowQueryRow(
    long Seq,
    long StartedAtMs,
    double DurationMs,
    string Database,
    string? User,
    string Kind,
    long RowsReturned,
    long RowsRead,
    bool FullScan,
    bool Spilled,
    string Outcome,
    string? ErrorCode,
    string Sql,
    string Fingerprint);

/// <summary>
/// One row of <c>SHOW STATEMENT STATS</c>, cumulative since the shape was first seen on the node.
/// </summary>
public sealed record StatementStatRow(
    string Database,
    string ShapeId,
    string Kind,
    string SampleSql,
    long Calls,
    long Errors,
    double TotalMs,
    double SumSqMs,
    double MinMs,
    double MaxMs,
    long RowsRead,
    long RowsReturned,
    long FullScans,
    long Spills,
    long Retries,
    long PlanChanges,
    string? LastPlan,
    long? FirstSeenMs,
    long? LastSeenMs)
{
    public string Key => $"{Database}|{ShapeId}";
}

/// <summary>
/// The change of one statement shape between two snapshots of one node. When a counter went
/// down the node restarted, and the new cumulative value is the whole change.
/// </summary>
public sealed record StatementDelta(
    string Database,
    string ShapeId,
    string Kind,
    string SampleSql,
    long Calls,
    long Errors,
    double TotalMs,
    double SumSqMs,
    long RowsRead,
    long RowsReturned,
    long FullScans,
    long Spills,
    long Retries,
    long PlanChanges,
    string? LastPlan,
    double MaxMs);

/// <summary>One row of <c>SHOW INDEX USAGE</c>.</summary>
public sealed record IndexUsageRow(
    string Database,
    string Table,
    string Index,
    bool Unique,
    long Reads,
    long ConstraintReads,
    long EntriesRead,
    long? LastReadAtMs,
    long Writes,
    long? TrackedSinceMs)
{
    public string Key => $"{Database}|{Table}|{Index}";
}

/// <summary>The change of one index's counters between two snapshots of one node.</summary>
public sealed record IndexUsageDelta(
    string Database,
    string Table,
    string Index,
    bool Unique,
    long Reads,
    long ConstraintReads,
    long EntriesRead,
    long Writes,
    bool Reset);

/// <summary>
/// The table-level row of <c>SHOW STATISTICS FOR</c> plus the index names of the table.
/// </summary>
public sealed record TableStatsRow(
    string Database,
    string Table,
    long? EstimatedRows,
    long? LastAnalyzedMs,
    long StaleMutations,
    IReadOnlyList<string> Indexes);

/// <summary>A statement that runs now, from <c>SHOW QUERIES</c>.</summary>
public sealed record RunningQueryRow(
    string QueryId,
    string? Database,
    string? TransactionId,
    string Kind,
    string Phase,
    double ElapsedMs,
    string Sql);

/// <summary>
/// One open explicit transaction, from <c>SHOW TRANSACTIONS</c>. Unlike <c>SHOW QUERIES</c>, the view
/// lists a transaction that waits for its client between two statements. Such a transaction runs
/// nothing and still holds every lock it took.
/// </summary>
public sealed record OpenTransactionRow(
    string TransactionId,
    string? Database,
    string? User,
    string? ClientAddress,
    string? Isolation,
    string? Locking,
    string? Mode,
    string State,
    double AgeMs,
    double IdleMs,
    long ModifiedKeys,
    bool HoldsDdlLock,
    string? LastSql)
{
    /// <summary>
    /// True when the transaction holds something that another transaction can need: a row it
    /// wrote, or the DDL lock of its database.
    /// </summary>
    public bool BlocksOthers => ModifiedKeys > 0 || HoldsDdlLock;
}

/// <summary>
/// One Raft partition as one node sees it, from <c>SHOW PARTITIONS</c>. The follower columns have a
/// value only on the node that leads the partition, so a null there means "not measured here", not
/// zero. A null <see cref="Leader"/> means that the node does not know the leader.
/// </summary>
public sealed record PartitionRow(
    long PartitionId,
    string Kind,
    string State,
    string? Leader,
    bool LeaderIsLocal,
    bool AwaitingPlacement,
    double? LogOpsPerSec,
    long? WalQueueDepth,
    double? CommitWaitMs,
    long? MaxFollowerLag,
    long? StalledFollowers);

/// <summary>The resource state of a node from the node stats call.</summary>
public sealed record NodeResources(
    long? DataTotalBytes,
    long? DataAvailableBytes,
    bool DataBelowWatermark,
    double? ProcessCpuPercent,
    int? ProcessorCount,
    double? LoadAverage1m,
    long? WorkingSetBytes,
    long? HostAvailableBytes,
    long? HostTotalBytes,
    long? UptimeSeconds,
    string? Version = null)
{
    public double? DataFreeFraction =>
        DataTotalBytes is > 0 && DataAvailableBytes is >= 0 ? (double)DataAvailableBytes / DataTotalBytes : null;

    public double? HostAvailableFraction =>
        HostTotalBytes is > 0 && HostAvailableBytes is >= 0 ? (double)HostAvailableBytes / HostTotalBytes : null;
}

/// <summary>
/// Everything one collection cycle read from one node. Lists are empty, not null, when the view
/// was read and had no rows; the matching <see cref="Capabilities"/> flag says whether it was read.
/// </summary>
public sealed class NodeSnapshot
{
    public required string Cluster { get; init; }

    public required string Node { get; init; }

    public required long TakenAtMs { get; init; }

    public bool Reachable { get; set; }

    public string? Error { get; set; }

    public Capabilities Capabilities { get; set; }

    /// <summary>Statements each view failed with, for the ones that are absent.</summary>
    public Dictionary<string, string> ViewErrors { get; } = new(StringComparer.Ordinal);

    public NodeResources? Resources { get; set; }

    public List<EngineMetric> EngineMetrics { get; } = [];

    public List<VariableRow> Variables { get; } = [];

    /// <summary>All entries the ring holds now; the store keeps only the ones it has not seen.</summary>
    public List<SlowQueryRow> SlowQueries { get; } = [];

    public List<StatementStatRow> StatementStats { get; } = [];

    public List<IndexUsageRow> IndexUsage { get; } = [];

    public List<RunningQueryRow> RunningQueries { get; } = [];

    public List<OpenTransactionRow> OpenTransactions { get; } = [];

    public List<PartitionRow> Partitions { get; } = [];

    /// <summary>Databases this node lists, after the include and exclude filters.</summary>
    public List<string> Databases { get; } = [];

    /// <summary>
    /// Databases with the experiment branch prefix that this node lists. The collector reads none of
    /// them, but a branch that is still there after its experiment is a leftover to report.
    /// </summary>
    public List<string> ExperimentBranches { get; } = [];

    public bool Has(Capabilities capability) => (Capabilities & capability) == capability;
}

/// <summary>One collection cycle over a whole cluster.</summary>
public sealed class ClusterSnapshot
{
    public required string Cluster { get; init; }

    public required long TakenAtMs { get; init; }

    public List<NodeSnapshot> Nodes { get; } = [];

    /// <summary>Table statistics, read from one reachable node on the cycles that read them.</summary>
    public List<TableStatsRow> TableStats { get; } = [];

    public bool TableStatsCollected { get; set; }
}
