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
/// Compares the recent window with the baseline before it, and reports two things: a statement
/// shape whose mean latency rose, and a burst of slow-log entries.
///
/// <para><b>A regression is reported with what moved alongside it.</b> The evidence carries the
/// rows read per call and the plan changes in both windows, because those decide the diagnosis: a
/// plan change points at statistics or a new index, more rows per call point at data growth, and
/// neither points at contention or a resource problem on the node.</para>
///
/// <para>The comparison uses the means, not percentiles: the engine keeps sums, not distributions.
/// The evidence also carries the standard deviation of both windows; a high one in the recent
/// window means the statement has two modes, and a mean hides which one is new.</para>
/// </summary>
public sealed class LatencyDetector : IDetector
{
    public string Name => "latency";

    public async Task<DetectorResult> RunAsync(DetectionContext context, CancellationToken ct)
    {
        Config.Thresholds t = context.Thresholds;
        long recentFrom = context.MinutesAgo(t.RecentWindowMinutes);
        long baselineFrom = recentFrom - (long)(t.BaselineHours * 3_600_000);

        long? firstSnapshot = await context.History.HistoryStartMsAsync(context.Cluster.Name, ct).ConfigureAwait(false);

        if (firstSnapshot is null || firstSnapshot > recentFrom - t.RecentWindowMinutes * 60_000L)
            return DetectorResult.Skipped("not enough history for a baseline yet");

        DetectorResult result = new();

        if (context.AllReachableHave(Capabilities.StatementStats))
            await AddRegressionsAsync(context, result, recentFrom, baselineFrom, ct).ConfigureAwait(false);

        if (context.AllReachableHave(Capabilities.SlowQueries))
            await AddSlowLogSpikeAsync(context, result, recentFrom, baselineFrom, ct).ConfigureAwait(false);

        return result;
    }

    private async Task AddRegressionsAsync(DetectionContext context, DetectorResult result, long recentFrom, long baselineFrom, CancellationToken ct)
    {
        Config.Thresholds t = context.Thresholds;

        Dictionary<(string, string), StatementWindow> baseline = (await context.History
            .StatementWindowsAsync(context.Cluster.Name, baselineFrom, recentFrom, ct: ct).ConfigureAwait(false))
            .ToDictionary(w => (w.Database, w.ShapeId));

        foreach (StatementWindow recent in await context.History.StatementWindowsAsync(context.Cluster.Name, recentFrom, context.NowMs + 1, ct: ct).ConfigureAwait(false))
        {
            if (!baseline.TryGetValue((recent.Database, recent.ShapeId), out StatementWindow? before))
                continue;

            if (recent.Calls < t.LatencyRegressionMinCalls || before.Calls < t.LatencyRegressionMinCalls)
                continue;

            double ratio = recent.MeanMs / Math.Max(0.001, before.MeanMs);

            if (ratio < t.LatencyRegressionRatio || recent.MeanMs - before.MeanMs < t.LatencyRegressionMinDeltaMs)
                continue;

            double rowsPerCallBefore = (double)before.RowsRead / before.Calls;
            double rowsPerCallNow = (double)recent.RowsRead / recent.Calls;
            bool planChanged = recent.PlanChanges > 0;
            bool moreRows = rowsPerCallNow >= rowsPerCallBefore * 1.5 && rowsPerCallNow - rowsPerCallBefore >= 100;

            string likely = planChanged
                ? "The plan changed in the recent window: check statistics freshness and recent index changes first."
                : moreRows
                    ? "Each call reads more rows than before with the same plan: the data grew or the predicate selects more rows."
                    : "Same plan and same rows per call: look at contention (retries, lock waits) and at the node's resources.";

            bool critical = ratio >= t.LatencyRegressionRatio * 2 || recent.MeanMs >= 1000;

            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "query",
                Subject = $"regression:{recent.Database}:{recent.ShapeId}",
                Severity = critical ? Severity.Critical : Severity.Warning,
                Title = $"{recent.Kind.ToUpperInvariant()} in {recent.Database} is {ratio:N1}x slower than its baseline",
                Summary = $"Mean {recent.MeanMs:N1} ms over the last {t.RecentWindowMinutes} min against {before.MeanMs:N1} ms over the {t.BaselineHours} h before. {likely}",
                Evidence = DetectionContext.Evidence(new
                {
                    database = recent.Database,
                    shape_id = recent.ShapeId,
                    kind = recent.Kind,
                    sample_sql = recent.SampleSql,
                    recent = Window(recent, recentFrom, context.NowMs),
                    baseline = Window(before, baselineFrom, recentFrom),
                    latency_ratio = Math.Round(ratio, 2),
                    rows_read_per_call_before = Math.Round(rowsPerCallBefore, 1),
                    rows_read_per_call_now = Math.Round(rowsPerCallNow, 1),
                    plan_changed = planChanged,
                }),
                NextSteps =
                [
                    "Open statement_history for the shape to see when the change started, and line it up with variable changes and node restarts (cluster_overview).",
                    planChanged
                        ? "Compare the current EXPLAIN with what the old plan must have been; check SHOW STATISTICS FOR each table (last_analyzed, stale_mutations)."
                        : "Run explain_query on the sample to confirm the plan is still the expected one.",
                    "Check the contention and resources findings for the same window before blaming the plan.",
                ],
            });
        }
    }

    private static object Window(StatementWindow w, long from, long to) => new
    {
        from = DetectionContext.Iso(from),
        to = DetectionContext.Iso(to),
        calls = w.Calls,
        mean_ms = Math.Round(w.MeanMs, 2),
        stddev_ms = Math.Round(w.StddevMs, 2),
        max_ms = Math.Round(w.MaxMs, 1),
        rows_read = w.RowsRead,
        rows_returned = w.RowsReturned,
        full_scans = w.FullScans,
        errors = w.Errors,
        retries = w.Retries,
        plan_changes = w.PlanChanges,
    };

    private async Task AddSlowLogSpikeAsync(DetectionContext context, DetectorResult result, long recentFrom, long baselineFrom, CancellationToken ct)
    {
        Config.Thresholds t = context.Thresholds;

        List<SlowQueryRow> recent = [.. (await context.History.SlowQueriesAsync(context.Cluster.Name, recentFrom, context.NowMs + 1, ct: ct).ConfigureAwait(false))
            .Select(x => x.Row).Where(r => !r.Kind.StartsWith("show", StringComparison.Ordinal))];

        if (recent.Count < t.SlowLogSpikeMinEntries)
            return;

        long baselineCount = (await context.History.SlowQueriesAsync(context.Cluster.Name, baselineFrom, recentFrom, int.MaxValue, ct).ConfigureAwait(false))
            .Count(x => !x.Row.Kind.StartsWith("show", StringComparison.Ordinal));

        double recentMinutes = (context.NowMs - recentFrom) / 60_000.0;
        double baselineMinutes = (recentFrom - baselineFrom) / 60_000.0;
        double recentRate = recent.Count / recentMinutes;
        double baselineRate = baselineCount / baselineMinutes;

        // A baseline of zero makes any count an infinite ratio; require the absolute minimum only.
        if (baselineRate > 0 && recentRate / baselineRate < t.SlowLogSpikeRatio)
            return;

        var top = recent
            .GroupBy(r => (r.Database, r.Fingerprint))
            .Select(g => new
            {
                database = g.Key.Database,
                count = g.Count(),
                total_ms = Math.Round(g.Sum(r => r.DurationMs), 1),
                full_scans = g.Count(r => r.FullScan),
                spills = g.Count(r => r.Spilled),
                failed = g.Count(r => r.Outcome == "failed"),
                error_codes = g.Where(r => r.ErrorCode is not null).Select(r => r.ErrorCode).Distinct(),
                sample_sql = g.First().Sql,
            })
            .OrderByDescending(x => x.total_ms)
            .Take(5)
            .ToList();

        result.Findings.Add(new Finding
        {
            Cluster = context.Cluster.Name,
            Detector = Name,
            Category = "query",
            Subject = "slow_log_spike",
            Severity = recentRate >= baselineRate * t.SlowLogSpikeRatio * 3 && recent.Count >= t.SlowLogSpikeMinEntries * 4 ? Severity.Critical : Severity.Warning,
            Title = $"{recent.Count} slow statements in the last {t.RecentWindowMinutes} min ({recentRate:N1}/min against {baselineRate:N2}/min before)",
            Summary = $"The slow query log filled faster than its baseline. The top statement by time accounts for {top[0].total_ms:N0} ms.",
            Evidence = DetectionContext.Evidence(new
            {
                recent_from = DetectionContext.Iso(recentFrom),
                recent_entries = recent.Count,
                recent_per_minute = Math.Round(recentRate, 2),
                baseline_from = DetectionContext.Iso(baselineFrom),
                baseline_entries = baselineCount,
                baseline_per_minute = Math.Round(baselineRate, 3),
                full_scans = recent.Count(r => r.FullScan),
                spills = recent.Count(r => r.Spilled),
                failed = recent.Count(r => r.Outcome == "failed"),
                top_statements = top,
            }),
            NextSteps =
            [
                "Group the recent entries by statement (slow_queries tool) and check whether one statement or the whole node got slower.",
                "One statement: treat it as a query problem (explain_query). All statements: check contention, resources, and Raft health findings.",
            ],
        });
    }
}
