/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.History;

namespace CamusDB.Dba.Core.Detection.Detectors;

/// <summary>
/// Finds tables whose optimizer statistics no longer describe the data: never analyzed, or
/// changed by more than <see cref="Config.Thresholds.StaleStatsFraction"/> of their rows since the
/// last <c>ANALYZE</c>, for longer than automatic ANALYZE should need.
///
/// <para><b>Automatic ANALYZE is the default fix, so the detector asks why it did not run.</b>
/// CamusDB re-analyzes a table when its mutations reach 20% of its rows plus 500 (defaults). The
/// detector's threshold is higher and it waits <see cref="Config.Thresholds.StaleStatsMinHours"/>,
/// so a table it reports is one the background job skipped: the job is off, the table opted out
/// with <c>sql_stats_automatic_collection_enabled = false</c>, or the foreground load kept the job
/// paused. The evidence carries the job's settings so the coding agent can tell which.</para>
///
/// <para>Statistics are read on the cycles that read them (<c>table_stats_every_cycles</c>), from
/// one node. A node keeps its own cached copy, so another node may plan with older values; that is
/// a known CamusDB limitation the evidence notes rather than a separate finding.</para>
/// </summary>
public sealed class StaleStatisticsDetector : IDetector
{
    public string Name => "stale_statistics";

    private static readonly string[] AutoAnalyzeSettings =
    [
        "auto_analyze_enabled",
        "auto_analyze_fraction_stale_rows",
        "auto_analyze_min_stale_rows",
        "auto_analyze_check_interval_ms",
        "auto_analyze_load_pause_threshold",
        "auto_analyze_max_rows_per_second",
    ];

    public async Task<DetectorResult> RunAsync(DetectionContext context, CancellationToken ct)
    {
        Config.Thresholds t = context.Thresholds;
        long lookback = context.HoursAgo(Math.Max(24, t.StaleStatsMinHours * 4));
        IReadOnlyList<TableStatsHistory> tables = await context.History.LatestTableStatsAsync(context.Cluster.Name, lookback, ct).ConfigureAwait(false);

        if (tables.Count == 0)
            return DetectorResult.Skipped("no table statistics collected yet");

        Dictionary<string, string?> autoAnalyze = (await context.History.VariablesAsync(context.Cluster.Name, "auto_analyze%", ct).ConfigureAwait(false))
            .GroupBy(v => v.Name)
            .ToDictionary(g => g.Key, g => g.First().Value);

        object settings = AutoAnalyzeSettings.ToDictionary(s => s, s => autoAnalyze.GetValueOrDefault(s));
        bool autoAnalyzeOff = string.Equals(autoAnalyze.GetValueOrDefault("auto_analyze_enabled"), "false", StringComparison.OrdinalIgnoreCase);

        DetectorResult result = new();

        foreach (TableStatsHistory table in tables)
        {
            if (table.EstimatedRows is not { } rows || rows < t.StaleStatsMinRows)
                continue;

            double staleFraction = (double)table.StaleMutations / rows;
            long staleSince = table.BeforeMs ?? table.TakenAtMs;
            double staleHours = (context.NowMs - staleSince) / 3_600_000.0;

            bool never = table.LastAnalyzedMs is null;
            bool stale = staleFraction >= t.StaleStatsFraction;

            if (!never && !stale)
                continue;

            if (staleHours < t.StaleStatsMinHours)
                continue;

            string why = autoAnalyzeOff
                ? "auto_analyze_enabled is false, so only a manual ANALYZE refreshes it."
                : "Automatic ANALYZE is on but has not refreshed the table: the table may have opted out (sql_stats_automatic_collection_enabled = false), or foreground load above auto_analyze_load_pause_threshold kept the job paused.";

            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "statistics",
                Subject = $"{table.Database}.{table.Table}",
                Severity = never || staleFraction >= 1 ? Severity.Warning : Severity.Info,
                Title = never
                    ? $"{table.Database}.{table.Table} ({rows:N0} rows) was never analyzed"
                    : $"{table.Database}.{table.Table}: {table.StaleMutations:N0} mutations since the last ANALYZE ({staleFraction:P0} of its rows)",
                Summary = (never
                    ? "The optimizer prices every predicate on this table with fallback selectivities, so it may prefer a full scan over a good index, or pick the wrong join order. "
                    : $"The histograms and distinct counts describe the table as it was at {DetectionContext.Iso(table.LastAnalyzedMs!.Value)}. ")
                    + why,
                Evidence = DetectionContext.Evidence(new
                {
                    database = table.Database,
                    table = table.Table,
                    estimated_rows = rows,
                    last_analyzed = table.LastAnalyzedMs is { } la ? DetectionContext.Iso(la) : null,
                    stale_mutations = table.StaleMutations,
                    stale_fraction = Math.Round(staleFraction, 3),
                    stale_observed_since = DetectionContext.Iso(staleSince),
                    estimated_rows_at_that_time = table.EstimatedRowsBefore,
                    read_at = DetectionContext.Iso(table.TakenAtMs),
                    auto_analyze = settings,
                    note = "SHOW STATISTICS answers from one node's cache; another node may hold older statistics until it reloads.",
                }),
                NextSteps =
                [
                    $"Recommend ANALYZE {table.Table}; it publishes atomically and is safe online, but it reads the whole table.",
                    "Check the table's options in SHOW CREATE TABLE for sql_stats_automatic_collection_enabled = false.",
                    "Look for latency or missing-index findings on statements over this table; stale statistics are often their cause.",
                ],
            });
        }

        return result;
    }
}
