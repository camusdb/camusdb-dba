/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.History;

namespace CamusDB.Dba.Core.Detection.Detectors;

/// <summary>
/// Finds nodes short of disk, memory or CPU, and Raft or storage signals of a node that cannot
/// keep up: leadership churn, a slow heartbeat, refused proposals, a stalled Raft log, a closed
/// persistence backlog gate, and followers that fall behind their leader. It also reports hash joins
/// that ran as nested loops because their build side did not fit in memory.
///
/// <para>These explain query symptoms that no plan change can: when every statement on a node got
/// slower at once, the cause is usually here, and the latency findings point the coding agent at
/// this detector before it blames a plan.</para>
/// </summary>
public sealed class ResourcesDetector : IDetector
{
    /// <summary>Mean heartbeat delay, in milliseconds, above which the leader is starved of CPU.</summary>
    public const double HeartbeatDelayMs = 250;

    public string Name => "resources";

    public async Task<DetectorResult> RunAsync(DetectionContext context, CancellationToken ct)
    {
        DetectorResult result = new();

        foreach (NodeStatus node in context.ReachableNodes)
            AddNodeResources(context, result, node);

        if (context.AllReachableHave(Capabilities.EngineStats))
        {
            await AddRaftSignalsAsync(context, result, ct).ConfigureAwait(false);
            await AddJoinFallbacksAsync(context, result, ct).ConfigureAwait(false);
        }

        if (context.AllReachableHave(Capabilities.Partitions))
            AddPartitions(context, result);

        return result;
    }

    private void AddNodeResources(DetectionContext context, DetectorResult result, NodeStatus node)
    {
        if (node.Resources is not { } r)
            return;

        if (r.DataBelowWatermark || r.DataFreeFraction is { } free && free < context.Thresholds.DiskFreeFraction)
        {
            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "resources",
                Subject = $"disk:{node.Node}",
                Severity = r.DataBelowWatermark ? Severity.Critical : Severity.Warning,
                Title = r.DataBelowWatermark
                    ? $"The data volume of {node.Node} is below its free-space watermark"
                    : $"The data volume of {node.Node} has {r.DataFreeFraction:P0} free",
                Summary = "Below min_free_disk_bytes the node refuses writes with CADB0536. Free space also has to cover the compaction of the storage engine, which needs extra room for a time.",
                Evidence = DetectionContext.Evidence(new
                {
                    node = node.Node,
                    total_bytes = r.DataTotalBytes,
                    available_bytes = r.DataAvailableBytes,
                    free_fraction = r.DataFreeFraction is { } f ? Math.Round(f, 4) : (double?)null,
                    below_watermark = r.DataBelowWatermark,
                    threshold = context.Thresholds.DiskFreeFraction,
                }),
                NextSteps =
                [
                    "Check SHOW ORPHAN TABLES / SHOW ORPHAN DATABASES: dropped objects keep their data until the retention window ends.",
                    "Check MVCC history retention and old branches (SHOW BRANCHES FROM <db>) that pin old revisions.",
                    "Grow the volume before it fills; do not delete files under the data directory by hand.",
                ],
            });
        }

        if (r.HostAvailableFraction is { } memory && memory < 0.1)
        {
            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "resources",
                Subject = $"memory:{node.Node}",
                Severity = memory < 0.05 ? Severity.Critical : Severity.Warning,
                Title = $"{node.Node} has {memory:P0} of host memory available",
                Summary = "Low host memory makes the GC run hard and risks the process being killed. Large sorts and hash joins that do not spill hold their rows in memory.",
                Evidence = DetectionContext.Evidence(new
                {
                    node = node.Node,
                    host_available_bytes = r.HostAvailableBytes,
                    host_total_bytes = r.HostTotalBytes,
                    process_working_set_bytes = r.WorkingSetBytes,
                }),
                NextSteps =
                [
                    "Check spill_enabled and spill_threshold_rows in SHOW VARIABLES; with spill off, a large sort or hash join holds all its rows in memory.",
                    "Check the slow-query log for statements with huge rows_read and no spill.",
                ],
            });
        }

        if (r.LoadAverage1m is { } load && r.ProcessorCount is { } cpus && load > cpus * 2)
        {
            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "resources",
                Subject = $"cpu:{node.Node}",
                Severity = Severity.Warning,
                Title = $"Load average on {node.Node} is {load:N1} on {cpus} CPUs",
                Summary = "The run queue is more than twice the CPU count. Raft heartbeats and commits compete with query work, which raises latency for every statement.",
                Evidence = DetectionContext.Evidence(new
                {
                    node = node.Node,
                    load_average_1m = load,
                    processors = cpus,
                    process_cpu_percent = r.ProcessCpuPercent,
                }),
                NextSteps = ["Find the expensive statements of the window (top_statements by total time) before adding capacity."],
            });
        }
    }

    private async Task AddRaftSignalsAsync(DetectionContext context, DetectorResult result, CancellationToken ct)
    {
        long from = context.MinutesAgo(context.Thresholds.RecentWindowMinutes);
        long to = context.NowMs + 1;

        List<MetricWindow> metrics =
        [
            .. await context.History.MetricWindowsAsync(context.Cluster.Name, "raft.elections_started_total", from, to, ct).ConfigureAwait(false),
            .. await context.History.MetricWindowsAsync(context.Cluster.Name, "raft.executor.rejections_total", from, to, ct).ConfigureAwait(false),
            .. await context.History.MetricWindowsAsync(context.Cluster.Name, "raft.heartbeat_delay_ms", from, to, ct).ConfigureAwait(false),
            .. await context.History.MetricWindowsAsync(context.Cluster.Name, "raft.wal.write_stalled", from, to, ct).ConfigureAwait(false),
            .. await context.History.MetricWindowsAsync(context.Cluster.Name, "raft.wal.delayed_write_rate", from, to, ct).ConfigureAwait(false),
            .. await context.History.MetricWindowsAsync(context.Cluster.Name, "kahuna.persistence.backlog_gate_closed", from, to, ct).ConfigureAwait(false),
        ];

        foreach (IGrouping<string, MetricWindow> node in metrics.GroupBy(m => m.Node))
        {
            double elections = node.Where(m => m.Metric == "raft.elections_started_total").Sum(m => m.DeltaCount);
            double rejections = node.Where(m => m.Metric == "raft.executor.rejections_total").Sum(m => m.DeltaCount);
            double gateClosed = node.Where(m => m.Metric == "kahuna.persistence.backlog_gate_closed").Sum(m => m.Last ?? 0);

            double walStalled = node.Where(m => m.Metric == "raft.wal.write_stalled").Sum(m => m.Last ?? 0);
            double walDelayedRate = node.Where(m => m.Metric == "raft.wal.delayed_write_rate").Sum(m => m.Last ?? 0);

            List<MetricWindow> heartbeat = [.. node.Where(m => m.Metric == "raft.heartbeat_delay_ms")];
            double hbCount = heartbeat.Sum(m => m.DeltaCount);
            double hbMean = hbCount > 0 ? heartbeat.Sum(m => m.DeltaTotal) / hbCount : 0;

            List<string> problems = [];
            if (elections > 0) problems.Add($"{elections:N0} leader election(s) started");
            if (rejections > 0) problems.Add($"{rejections:N0} proposal(s) refused because a partition queue was full");
            if (hbMean > HeartbeatDelayMs) problems.Add($"mean heartbeat delay {hbMean:N0} ms");
            if (walStalled > 0) problems.Add("the storage engine stopped writes to the Raft log");
            else if (walDelayedRate > 0) problems.Add($"the storage engine limits writes to the Raft log to {walDelayedRate:N0} bytes/s");
            if (gateClosed > 0) problems.Add("the persistence backlog gate is closed (writes are throttled until the store catches up)");

            if (problems.Count == 0)
                continue;

            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "resources",
                Subject = $"raft:{node.Key}",
                Severity = gateClosed > 0 || rejections > 0 || walStalled > 0 ? Severity.Critical : Severity.Warning,
                Title = $"Raft/storage pressure on {node.Key}: {string.Join("; ", problems)}",
                Summary = $"Over the last {context.Thresholds.RecentWindowMinutes} min. Leadership churn moves partitions and fails in-flight transactions with retryable codes; refused proposals and a closed backlog gate mean the node cannot absorb its write load.",
                Evidence = DetectionContext.Evidence(new
                {
                    node = node.Key,
                    window_from = DetectionContext.Iso(from),
                    elections_started = elections,
                    executor_rejections = rejections,
                    heartbeat_delay_mean_ms = Math.Round(hbMean, 1),
                    heartbeat_observations = hbCount,
                    backlog_gate_closed = gateClosed,
                    wal_write_stalled = walStalled,
                    wal_delayed_write_rate_bytes_per_second = walDelayedRate,
                    series = node.Select(m => new { m.Metric, m.Tags, m.DeltaCount, m.Last }),
                }),
                NextSteps =
                [
                    "Check the node's CPU and disk findings first: heartbeat delay is usually CPU starvation; a closed backlog gate or a stalled Raft log is usually disk throughput.",
                    "Compare with other nodes: one slow node points at its host; all nodes point at the workload.",
                    "Read SHOW ENGINE STATS LIKE 'raft.executor%' twice a minute apart to separate a periodic stall from sustained pressure (docs/engine-stats.md).",
                ],
            });
        }
    }

    /// <summary>
    /// Reports hash joins that the engine ran as nested loops, because the build side passed its
    /// memory limit while spilling was off. Such a join takes time in proportion to the product of
    /// its two sides. With <c>spill_enabled</c> on, the build goes to disk and the fallback does not run.
    /// </summary>
    private async Task AddJoinFallbacksAsync(DetectionContext context, DetectorResult result, CancellationToken ct)
    {
        long from = context.MinutesAgo(context.Thresholds.RecentWindowMinutes);

        foreach (IGrouping<string, MetricWindow> node in (await context.History
            .MetricWindowsAsync(context.Cluster.Name, "join.nested_loop_fallbacks", from, context.NowMs + 1, ct).ConfigureAwait(false))
            .GroupBy(m => m.Node))
        {
            double fallbacks = node.Sum(m => m.DeltaCount);

            if (fallbacks <= 0)
                continue;

            string? spill = (await context.History.VariablesAsync(context.Cluster.Name, "spill_enabled", ct).ConfigureAwait(false))
                .FirstOrDefault(v => v.Node == node.Key)?.Value;

            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "resources",
                Subject = $"join_fallback:{node.Key}",
                Severity = Severity.Warning,
                Title = $"{fallbacks:N0} hash join(s) on {node.Key} ran as nested loops",
                Summary = $"In the last {context.Thresholds.RecentWindowMinutes} min, the build side of these joins passed its memory limit with spilling off. A nested loop takes time in proportion to the product of the two sides.",
                Evidence = DetectionContext.Evidence(new
                {
                    node = node.Key,
                    window_from = DetectionContext.Iso(from),
                    window_to = DetectionContext.Iso(context.NowMs),
                    nested_loop_fallbacks = fallbacks,
                    spill_enabled = spill,
                }),
                NextSteps =
                [
                    "Read spill_enabled with the settings tool. With spilling on, a large build goes to disk and the join stays a hash join.",
                    "Find the statement: slow_queries grouped, for joins with a high rows_read. EXPLAIN (ANALYZE) on a branch shows ran=nested-loop-fallback.",
                ],
            });
        }
    }

    /// <summary>
    /// Reports partitions whose followers stall or lag, and partitions that wait for a replica set.
    ///
    /// <para>Only the leader measures its followers, so each node reports the partitions that it leads.
    /// Every node has the same partition map, so a partition that waits for placement is reported once
    /// for the cluster.</para>
    /// </summary>
    private void AddPartitions(DetectionContext context, DetectorResult result)
    {
        long maxLag = context.Thresholds.FollowerLagEntries;

        foreach (NodeStatus node in context.ReachableNodes)
        {
            List<PartitionRow> behind = [.. node.Partitions
                .Where(p => p.LeaderIsLocal && (p.StalledFollowers > 0 || p.MaxFollowerLag >= maxLag))
                .OrderByDescending(p => p.MaxFollowerLag ?? 0)];

            if (behind.Count == 0)
                continue;

            int stalled = behind.Count(p => p.StalledFollowers > 0);
            long worstLag = behind.Max(p => p.MaxFollowerLag ?? 0);

            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "resources",
                Subject = $"followers:{node.Node}",
                Severity = Severity.Warning,
                Title = $"{behind.Count} partition(s) led by {node.Node} have a follower that does not keep up",
                Summary = $"The largest lag is {worstLag:N0} committed entries, and {stalled} partition(s) have a follower whose disk stalls. Until the follower catches up, the partition tolerates fewer failures than its replica count says.",
                Evidence = DetectionContext.Evidence(new
                {
                    node = node.Node,
                    at = DetectionContext.Iso(node.TakenAtMs),
                    partitions_behind = behind.Count,
                    partitions_with_stalled_followers = stalled,
                    max_follower_lag = worstLag,
                    threshold_lag_entries = maxLag,
                    partitions = behind.Take(20),
                }),
                NextSteps =
                [
                    "Take a second reading with collect_now: a follower that restarted reports a large lag for a short time.",
                    "Find the slow follower: compare the disk, CPU and Raft findings of the other nodes. One slow node points at its host.",
                    "SHOW PARTITIONS on the leader gives voters and learners. SHOW RANGES FROM TABLE t maps a table to its partitions.",
                ],
            });
        }

        NodeStatus? reporter = context.ReachableNodes.OrderByDescending(n => n.Partitions.Count).FirstOrDefault();
        List<long> waiting = [.. reporter?.Partitions.Where(p => p.AwaitingPlacement).Select(p => p.PartitionId) ?? []];

        if (reporter is not null && waiting.Count > 0)
            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "resources",
                Subject = "partitions_awaiting_placement",
                Severity = Severity.Info,
                Title = $"{waiting.Count} partition(s) wait for a replica set",
                Summary = "The replication factor asks for a replica set that the partitions do not have yet. Every voter hosts them until the placement pass assigns one, so they cost more disk and more replication traffic than configured.",
                Evidence = DetectionContext.Evidence(new
                {
                    reported_by = reporter.Node,
                    at = DetectionContext.Iso(reporter.TakenAtMs),
                    partitions_awaiting_placement = waiting.Count,
                    partition_ids = waiting.Take(50),
                }),
                NextSteps = ["A new partition waits for a short time, and that is normal. If the finding stays open, check that enough nodes are members for the replication factor (GET /v1/cluster/placement)."],
            });
    }
}
