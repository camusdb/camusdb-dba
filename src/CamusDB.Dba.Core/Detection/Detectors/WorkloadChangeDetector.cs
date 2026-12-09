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
/// Finds a change in what the clients ask of a database: a different call rate, new statement
/// shapes that take a large share of the time, or a shift between reads and writes.
///
/// <para>A workload change is not a fault. It is reported because it explains the other findings
/// — a new deploy that brings a statement no index serves, a batch job that turns a read-mostly
/// database write-heavy and makes its locks contend — and because the indexes and the settings
/// were chosen for the old workload. Every finding here is <see cref="Severity.Info"/> or
/// <see cref="Severity.Warning"/>.</para>
///
/// <para>The recent window is one hour, compared with the baseline hours before it per minute, so
/// the comparison is of rates and does not depend on the window lengths.</para>
/// </summary>
public sealed class WorkloadChangeDetector : IDetector
{
    public const int RecentMinutes = 60;

    /// <summary>A database needs this many calls in the baseline before its rate means anything.</summary>
    public const long MinBaselineCalls = 200;

    public string Name => "workload_change";

    public async Task<DetectorResult> RunAsync(DetectionContext context, CancellationToken ct)
    {
        if (!context.AllReachableHave(Capabilities.StatementStats))
            return DetectorResult.Skipped("SHOW STATEMENT STATS is not available on every reachable node");

        Config.Thresholds t = context.Thresholds;
        long recentFrom = context.MinutesAgo(RecentMinutes);
        long baselineFrom = recentFrom - (long)(t.BaselineHours * 3_600_000);

        long? first = await context.History.HistoryStartMsAsync(context.Cluster.Name, ct).ConfigureAwait(false);
        if (first is null || first > recentFrom - (long)(t.BaselineHours * 3_600_000 / 2))
            return DetectorResult.Skipped("less than half a baseline of history");

        double baselineMinutes = (recentFrom - Math.Max(baselineFrom, first.Value)) / 60_000.0;
        double recentMinutes = RecentMinutes;

        IReadOnlyList<StatementWindow> recent = await context.History.StatementWindowsAsync(context.Cluster.Name, recentFrom, context.NowMs + 1, ct: ct).ConfigureAwait(false);
        IReadOnlyList<StatementWindow> baseline = await context.History.StatementWindowsAsync(context.Cluster.Name, baselineFrom, recentFrom, ct: ct).ConfigureAwait(false);

        DetectorResult result = new();

        foreach (string database in recent.Select(w => w.Database).Union(baseline.Select(w => w.Database)).Distinct())
        {
            List<StatementWindow> r = [.. recent.Where(w => w.Database == database)];
            List<StatementWindow> b = [.. baseline.Where(w => w.Database == database)];

            long recentCalls = r.Sum(w => w.Calls);
            long baselineCalls = b.Sum(w => w.Calls);

            if (baselineCalls < MinBaselineCalls)
                continue;

            double recentRate = recentCalls / recentMinutes;
            double baselineRate = baselineCalls / baselineMinutes;
            double ratio = recentRate / Math.Max(1e-9, baselineRate);

            if (ratio >= t.WorkloadRateChangeRatio || ratio <= 1 / t.WorkloadRateChangeRatio)
                result.Findings.Add(RateFinding(context, database, recentRate, baselineRate, ratio, r, b, recentFrom, baselineFrom));

            HashSet<string> knownShapes = new(b.Select(w => w.ShapeId), StringComparer.Ordinal);
            double recentTime = Math.Max(1, r.Sum(w => w.TotalMs));
            List<StatementWindow> newShapes = [.. r.Where(w => !knownShapes.Contains(w.ShapeId) && w.FirstSeenMs >= recentFrom).OrderByDescending(w => w.TotalMs)];
            double newShare = newShapes.Sum(w => w.TotalMs) / recentTime;

            if (newShapes.Count > 0 && newShare >= t.WorkloadNewShapeTimeShare)
                result.Findings.Add(NewShapesFinding(context, database, newShapes, newShare, recentFrom));

            double recentWriteShare = recentCalls > 0 ? (double)r.Where(w => w.IsWrite).Sum(w => w.Calls) / recentCalls : 0;
            double baselineWriteShare = (double)b.Where(w => w.IsWrite).Sum(w => w.Calls) / baselineCalls;

            if (recentCalls >= 50 && Math.Abs(recentWriteShare - baselineWriteShare) >= t.WorkloadWriteShareShift)
                result.Findings.Add(MixFinding(context, database, recentWriteShare, baselineWriteShare, recentFrom));
        }

        return result;
    }

    private Finding RateFinding(DetectionContext context, string database, double recentRate, double baselineRate, double ratio,
        List<StatementWindow> recent, List<StatementWindow> baseline, long recentFrom, long baselineFrom)
    {
        Dictionary<string, double> baselineByShape = baseline.ToDictionary(w => w.ShapeId, w => (double)w.Calls);

        var movers = recent
            .Select(w => new { w.ShapeId, w.Kind, w.SampleSql, recent_calls = w.Calls, baseline_calls = baselineByShape.GetValueOrDefault(w.ShapeId) })
            .OrderByDescending(x => Math.Abs(x.recent_calls - x.baseline_calls))
            .Take(5);

        return new Finding
        {
            Cluster = context.Cluster.Name,
            Detector = Name,
            Category = "workload",
            Subject = $"rate:{database}",
            Severity = ratio >= context.Thresholds.WorkloadRateChangeRatio * 2 ? Severity.Warning : Severity.Info,
            Title = $"Statement rate in {database} is {ratio:N1}x its baseline ({recentRate:N0}/min against {baselineRate:N0}/min)",
            Summary = ratio > 1
                ? "The database receives much more work than in the baseline. Check whether the indexes, the admission settings and the node capacity were sized for it."
                : "The database receives much less work than in the baseline. A client may be failing or routed elsewhere.",
            Evidence = DetectionContext.Evidence(new
            {
                database,
                recent_from = DetectionContext.Iso(recentFrom),
                baseline_from = DetectionContext.Iso(baselineFrom),
                recent_calls_per_minute = Math.Round(recentRate, 1),
                baseline_calls_per_minute = Math.Round(baselineRate, 1),
                ratio = Math.Round(ratio, 2),
                biggest_movers = movers,
            }),
            NextSteps =
            [
                "Ask whether a deploy, a batch job or a traffic event explains the change.",
                ratio > 1 ? "Check resources and contention findings for the same window." : "Check the client applications' error logs and the cluster's reachability.",
            ],
        };
    }

    private Finding NewShapesFinding(DetectionContext context, string database, List<StatementWindow> shapes, double share, long recentFrom) => new()
    {
        Cluster = context.Cluster.Name,
        Detector = Name,
        Category = "workload",
        Subject = $"new_shapes:{database}",
        Severity = shapes.Any(s => s.FullScanShare >= 0.5 && s.ReadAmplification >= 100) ? Severity.Warning : Severity.Info,
        Title = $"{shapes.Count} new statement shape(s) take {share:P0} of the time in {database}",
        Summary = "Statements never seen in the baseline now take a large share of the database's time. New statements arrive without index review; check them first.",
        Evidence = DetectionContext.Evidence(new
        {
            database,
            recent_from = DetectionContext.Iso(recentFrom),
            share_of_time = Math.Round(share, 3),
            shapes = shapes.Take(10).Select(s => new
            {
                s.ShapeId,
                s.Kind,
                s.SampleSql,
                s.Calls,
                mean_ms = Math.Round(s.MeanMs, 2),
                full_scan_share = Math.Round(s.FullScanShare, 2),
                read_amplification = Math.Round(s.ReadAmplification, 1),
                first_seen = DetectionContext.Iso(s.FirstSeenMs),
            }),
        }),
        NextSteps =
        [
            "Run explain_query on each new shape with a full-scan share above 0.",
            "Find the deploy that introduced them; the application owner can confirm the expected rate.",
        ],
    };

    private Finding MixFinding(DetectionContext context, string database, double recentWriteShare, double baselineWriteShare, long recentFrom) => new()
    {
        Cluster = context.Cluster.Name,
        Detector = Name,
        Category = "workload",
        Subject = $"mix:{database}",
        Severity = Severity.Info,
        Title = $"Write share in {database} moved from {baselineWriteShare:P0} to {recentWriteShare:P0}",
        Summary = "The balance between reads and writes changed. More writes raise the cost of every index and the chance of lock conflicts; fewer writes make more indexes affordable.",
        Evidence = DetectionContext.Evidence(new
        {
            database,
            recent_from = DetectionContext.Iso(recentFrom),
            recent_write_share = Math.Round(recentWriteShare, 3),
            baseline_write_share = Math.Round(baselineWriteShare, 3),
        }),
        NextSteps = ["Re-check unused_index findings and contention findings in the light of the new mix."],
    };
}
