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
/// Finds secondary indexes that no statement read, on any node, for
/// <see cref="Config.Thresholds.UnusedIndexMinDays"/> days of continuous observation.
///
/// <para><b>"Unused" is a claim about the whole cluster and the whole window.</b> A node answers
/// <c>SHOW INDEX USAGE</c> for its own statements only, so an index read on one node and not on
/// another is in use. The detector therefore requires that every reachable node has the view now,
/// that the index was seen on every node that reports indexes, and that the agent has watched it
/// for the whole window. Reads the server counted before the agent first saw the index are not in
/// the deltas, which is why the window starts at the first sighting, not at <c>tracked_since</c>.</para>
///
/// <para><b>What is never reported.</b> An index that the engine made for a constraint: its name
/// starts with <c>~</c>, which is <c>~pk</c> for the primary key and <c>~fk_name</c> for a foreign key.
/// The engine reads a <c>~fk_</c> index only when a parent row is deleted or its key changes, so zero
/// reads is its normal state, and no <c>DROP INDEX</c> statement can name it. Also every unique index (it
/// enforces a constraint whatever its read count), and an index with constraint reads (a
/// foreign-key check uses it). The evidence still asks the coding agent to check for a foreign key and for a job
/// that runs less often than the window — a monthly report reads its index twelve times a year.</para>
/// </summary>
public sealed class UnusedIndexDetector : IDetector
{
    public string Name => "unused_index";

    public async Task<DetectorResult> RunAsync(DetectionContext context, CancellationToken ct)
    {
        if (!context.AllReachableHave(Capabilities.IndexUsage))
            return DetectorResult.Skipped("SHOW INDEX USAGE is not available on every reachable node");

        int windowDays = context.Thresholds.UnusedIndexMinDays;
        long from = context.HoursAgo(windowDays * 24.0);
        int reachable = context.ReachableNodes.Count();

        Dictionary<(string, string), TableStatsHistory> tables = (await context.History
            .LatestTableStatsAsync(context.Cluster.Name, from, ct).ConfigureAwait(false))
            .ToDictionary(t => (t.Database, t.Table));

        IReadOnlyDictionary<string, long> restarts = await context.History.RestartsAsync(context.Cluster.Name, from, context.NowMs + 1, ct).ConfigureAwait(false);

        DetectorResult result = new();

        foreach (IndexWindow index in await context.History.IndexWindowsAsync(context.Cluster.Name, from, context.NowMs + 1, ct: ct).ConfigureAwait(false))
        {
            if (index.Index.StartsWith('~') || index.Unique)
                continue;

            if (index.Reads > 0 || index.ConstraintReads > 0)
                continue;

            if (index.LastReadMs is { } lastRead && lastRead >= from)
                continue;

            // Seen recently on fewer nodes than answer now: dropped, or not yet observed everywhere.
            if (index.Nodes < reachable || index.LastSeenMs < context.MinutesAgo(30))
                continue;

            if (index.ObservedSinceMs > from)
                continue;

            tables.TryGetValue((index.Database, index.Table), out TableStatsHistory? table);

            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "index",
                Subject = $"{index.Database}.{index.Table}.{index.Index}",
                Severity = index.Writes > 0 ? Severity.Warning : Severity.Info,
                Title = $"Index {index.Index} on {index.Database}.{index.Table} had no reads in {windowDays} days",
                Summary = index.Writes > 0
                    ? $"No statement read the index on any of {index.Nodes} node(s) since {DetectionContext.Iso(from)}, while DML wrote {index.Writes:N0} index entries. It costs a KV write per row change and gives nothing back in this window."
                    : $"No statement read the index on any of {index.Nodes} node(s) since {DetectionContext.Iso(from)}. The table took no writes either, so the index costs storage only.",
                Evidence = DetectionContext.Evidence(new
                {
                    database = index.Database,
                    table = index.Table,
                    index = index.Index,
                    window_from = DetectionContext.Iso(from),
                    window_to = DetectionContext.Iso(context.NowMs),
                    observed_since = DetectionContext.Iso(index.ObservedSinceMs),
                    nodes_reporting = index.Nodes,
                    reads = index.Reads,
                    constraint_reads = index.ConstraintReads,
                    index_entries_written = index.Writes,
                    counter_resets_in_window = index.Resets,
                    node_restarts_in_window = restarts.Values.Sum(),
                    last_read_at = index.LastReadMs is { } lr ? DetectionContext.Iso(lr) : null,
                    table_estimated_rows = table?.EstimatedRows,
                    table_indexes = table?.Indexes,
                }),
                NextSteps =
                [
                    $"Read SHOW CREATE TABLE {index.Table}: if a FOREIGN KEY names the index's columns, the index can serve the constraint — keep it. The server refuses to drop an index that a foreign key needs.",
                    "Search the application for jobs that run less often than the window (monthly reports, year-end closes, admin screens).",
                    "Check whether another index has the same leading columns; a redundant prefix index is the safest one to drop.",
                    $"If it is unused, recommend DROP INDEX {index.Index} ON {index.Table}. The rollback is a CREATE INDEX with the key list from the Key column of SHOW INDEXES FROM {index.Table}, and with its Include list.",
                ],
            });
        }

        return result;
    }
}
