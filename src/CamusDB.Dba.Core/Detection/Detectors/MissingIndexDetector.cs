/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text.RegularExpressions;
using CamusDB.Dba.Core.Analysis;
using CamusDB.Dba.Core.Client;
using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.History;
using CamusDB.Dba.Core.Safety;

namespace CamusDB.Dba.Core.Detection.Detectors;

/// <summary>
/// Finds statements that read far more rows than they return through full scans — the
/// signature of a predicate no index serves — and proposes the index from the plan.
///
/// <para><b>Two sources.</b> With <c>SHOW STATEMENT STATS</c> on every node the detector ranks
/// shapes by total time over a one-hour window, which catches a fast statement that runs a
/// million times as well as a slow one. Without it, the detector falls back to the slow query log,
/// which sees only statements over the threshold and says so in the evidence.</para>
///
/// <para><b>The plan is read live, and only with plain <c>EXPLAIN</c>.</b> Plain <c>EXPLAIN</c>
/// plans without reading rows, so it is safe on production. A sample statement with a subquery
/// is not explained: CamusDB's bind stage runs an uncorrelated subquery to fold it into a literal,
/// so even a plain EXPLAIN of it reads data. A statement with a placeholder is not explained
/// either: the server plans an unbound placeholder as a table scan whatever indexes exist. An
/// UPDATE or DELETE is explained through the equivalent <c>SELECT * FROM t WHERE …</c>, because
/// EXPLAIN accepts a query only.</para>
///
/// <para>The proposed index is a hypothesis built from the residual filter. The coding agent
/// confirms it, and a branch experiment proves it, before anyone builds it on production.</para>
/// </summary>
public sealed partial class MissingIndexDetector : IDetector
{
    /// <summary>Window the shapes are summed over.</summary>
    public const int WindowMinutes = 60;

    /// <summary>
    /// Share of the cluster's statement time at or above which a shape qualifies even when each
    /// call is fast: a 3 ms full scan that runs a million times an hour costs more than one slow report.
    /// </summary>
    public const double MinShareOfTime = 0.05;

    /// <summary>Most findings one run reports; the rest are the long tail of the same problem.</summary>
    public const int MaxFindings = 10;

    public string Name => "missing_index";

    public async Task<DetectorResult> RunAsync(DetectionContext context, CancellationToken ct)
    {
        bool haveStatementStats = context.AllReachableHave(Capabilities.StatementStats);
        bool haveSlowLog = context.AllReachableHave(Capabilities.SlowQueries);

        if (!haveStatementStats && !haveSlowLog)
            return DetectorResult.Skipped("neither SHOW STATEMENT STATS nor SHOW SLOW QUERIES is available on every reachable node");

        long from = context.MinutesAgo(WindowMinutes);
        List<Candidate> candidates = haveStatementStats
            ? await FromStatementStatsAsync(context, from, ct).ConfigureAwait(false)
            : await FromSlowLogAsync(context, from, ct).ConfigureAwait(false);

        DetectorResult result = new();
        INodeClient? client = context.AnyClient();

        foreach (Candidate candidate in candidates.OrderByDescending(c => c.TotalMs).Take(MaxFindings))
        {
            PlanEvidence plan = client is null
                ? new PlanEvidence(null, [], [], "no live node client (offline run)")
                : await ExplainAsync(client, candidate.Database, candidate.SampleSql, context.NowMs, ct).ConfigureAwait(false);

            result.Findings.Add(ToFinding(context, candidate, plan, haveStatementStats, from));
        }

        return result;
    }

    private sealed record Candidate(
        string Database,
        string Key,
        string Kind,
        string SampleSql,
        long Calls,
        double TotalMs,
        double MeanMs,
        long RowsRead,
        long RowsReturned,
        double FullScanShare,
        double ShareOfTime,
        string Source);

    private sealed record PlanEvidence(string? Explained, IReadOnlyList<string> FullScanTables, IReadOnlyList<CandidateIndex> Indexes, string? Error)
    {
        public IReadOnlyList<string> Filters { get; init; } = [];
    }

    private static async Task<List<Candidate>> FromStatementStatsAsync(DetectionContext context, long from, CancellationToken ct)
    {
        Config.Thresholds t = context.Thresholds;
        IReadOnlyList<StatementWindow> windows = await context.History.StatementWindowsAsync(context.Cluster.Name, from, context.NowMs + 1, ct: ct).ConfigureAwait(false);
        double clusterTime = Math.Max(1, windows.Sum(w => w.TotalMs));

        return [.. windows
            .Where(w => w.Kind is "select" or "update" or "delete")
            .Where(w => w.Calls >= t.MissingIndexMinCalls
                && w.FullScanShare >= t.MissingIndexFullScanShare
                && w.ReadAmplification >= t.MissingIndexReadAmplification
                && (w.MeanMs >= t.MissingIndexMinMeanMs || w.TotalMs / clusterTime >= MinShareOfTime))
            .Select(w => new Candidate(
                w.Database, $"shape:{w.Database}:{w.ShapeId}", w.Kind, w.SampleSql, w.Calls, w.TotalMs, w.MeanMs,
                w.RowsRead, w.RowsReturned, w.FullScanShare, w.TotalMs / clusterTime, "statement_stats"))];
    }

    private static async Task<List<Candidate>> FromSlowLogAsync(DetectionContext context, long from, CancellationToken ct)
    {
        Config.Thresholds t = context.Thresholds;
        List<SlowQueryRow> rows = [.. (await context.History.SlowQueriesAsync(context.Cluster.Name, from, context.NowMs + 1, ct: ct).ConfigureAwait(false)).Select(x => x.Row)];
        double logTime = Math.Max(1, rows.Sum(r => r.DurationMs));

        return [.. rows
            .Where(r => r.Kind is "select" or "update" or "delete" && r.Outcome != "failed")
            .GroupBy(r => (r.Database, r.Fingerprint))
            .Select(g => new
            {
                g.Key.Database,
                g.Key.Fingerprint,
                Rows = g.ToList(),
                Calls = g.Count(),
                TotalMs = g.Sum(r => r.DurationMs),
                RowsRead = g.Sum(r => r.RowsRead),
                RowsReturned = g.Sum(r => r.RowsReturned),
                FullScans = g.Count(r => r.FullScan),
            })
            .Where(g => g.Calls >= Math.Min(3, t.MissingIndexMinCalls)
                && (double)g.FullScans / g.Calls >= t.MissingIndexFullScanShare
                && (double)g.RowsRead / Math.Max(1, g.RowsReturned) >= t.MissingIndexReadAmplification)
            .Select(g => new Candidate(
                g.Database, $"slowlog:{g.Database}:{g.Fingerprint}", g.Rows[0].Kind, g.Rows[0].Sql, g.Calls, g.TotalMs, g.TotalMs / g.Calls,
                g.RowsRead, g.RowsReturned, (double)g.FullScans / g.Calls, g.TotalMs / logTime, "slow_query_log"))];
    }

    [GeneratedRegex(@"^UPDATE\s+(?<target>[`\w]+(\s+(AS\s+)?[`\w]+)?)\s+SET\s+(?<set>.+?)\s+WHERE\s+(?<where>.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex UpdateStatement();

    [GeneratedRegex(@"^DELETE\s+FROM\s+(?<target>[`\w]+(\s+(AS\s+)?[`\w]+)?)\s+WHERE\s+(?<where>.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex DeleteStatement();

    [GeneratedRegex(@"\bFROM\b", RegexOptions.IgnoreCase)]
    private static partial Regex FromKeyword();

    [GeneratedRegex(@"\s+RETURNING\b.*$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Returning();

    [GeneratedRegex(@"\s+FOR\s+(UPDATE|SHARE|NO\s+KEY\s+UPDATE|KEY\s+SHARE)\b.*$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex LockingClause();

    [GeneratedRegex(@"\bselect\b", RegexOptions.IgnoreCase)]
    private static partial Regex SelectKeyword();

    /// <summary>
    /// The SELECT whose plan shows how a statement finds its rows: the statement itself for a
    /// SELECT, without its locking clause, and the equivalent <c>SELECT * FROM t WHERE …</c> for a
    /// single-table UPDATE or DELETE. Null for anything else: a statement with a subquery or a
    /// placeholder (see the class summary), and <c>UPDATE … FROM</c> or <c>DELETE … USING</c>, whose
    /// rows come from a join that the WHERE clause alone does not name.
    /// </summary>
    public static string? ProbeSelect(string sql)
    {
        SqlText parsed = SqlText.Parse(sql);
        string structure = parsed.Structure;

        if (parsed.Text.Length == 0 || !parsed.Terminated || structure.Contains('$') || StatementGuard.HasPlaceholder(parsed))
            return null;

        if (SelectKeyword().Matches(structure).Count > 1)
            return null;

        // Each pattern runs on the structure, where literals are blank, and the result is cut from
        // the text at the same positions.
        if (structure.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            return parsed.Text[..(LockingClause().Match(structure) is { Success: true } locking ? locking.Index : parsed.Text.Length)];

        Match match = UpdateStatement().Match(structure);

        if (match.Success && FromKeyword().IsMatch(match.Groups["set"].Value))
            return null;

        if (!match.Success)
            match = DeleteStatement().Match(structure);

        if (!match.Success)
            return null;

        Group target = match.Groups["target"];
        Group where = match.Groups["where"];
        int end = Returning().Match(structure, where.Index) is { Success: true } returning ? returning.Index : structure.Length;

        return $"SELECT * FROM {parsed.Text.Substring(target.Index, target.Length)} WHERE {parsed.Text[where.Index..end]}";
    }

    private static async Task<PlanEvidence> ExplainAsync(INodeClient client, string database, string sql, long nowMs, CancellationToken ct)
    {
        string? probe = ProbeSelect(sql);

        if (probe is null)
            return new PlanEvidence(null, [], [], "the sample statement was not explained: it has a subquery or a placeholder, or it is not a single-table SELECT, UPDATE or DELETE. For a placeholder, put a literal of the column's type in its place and call explain_query");

        try
        {
            // The probe is cut from statement text that the cluster recorded, so it goes through every
            // layer of the guard, the read-only transaction included.
            SqlResult rows = await GuardedQuery.RunAsync(client, database, "EXPLAIN " + probe, 200, nowMs, ct).ConfigureAwait(false);
            ExplainPlan plan = ExplainPlan.From(rows);
            string rendered = string.Join("\n", plan.Nodes.Select(n => $"{n.Node}  {n.Detail}  est_rows={n.EstimatedRows?.ToString() ?? "-"}"));

            return new PlanEvidence(rendered, plan.FullScanTables, plan.CandidateIndexes(), null) { Filters = plan.Filters };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new PlanEvidence(null, [], [], ex.Message);
        }
    }

    private Finding ToFinding(DetectionContext context, Candidate c, PlanEvidence plan, bool haveStatementStats, long from)
    {
        double amplification = (double)c.RowsRead / Math.Max(1, c.RowsReturned);
        bool critical = c.ShareOfTime >= 0.2 && c.MeanMs >= 100;
        string table = plan.FullScanTables.Count == 1 ? plan.FullScanTables[0] : "a table";

        List<string> nextSteps =
        [
            "Read the plan with explain_query and confirm the full scan and the residual filter.",
            "Check the table's existing indexes (run_diagnostic_query: SHOW INDEXES FROM) — an index may exist that the planner does not choose, which points at statistics, not at a missing index.",
        ];

        if (plan.Indexes.Count > 0)
            nextSteps.Add($"Prove the candidate on a branch: whatif_index with \"{plan.Indexes[0].CreateStatement}\". Compare rows_read and actual_time_ms before and after.");

        nextSteps.Add("Consider the write cost: every index adds one KV write per row mutation of the table. Check the table's write rate in statement statistics.");

        return new Finding
        {
            Cluster = context.Cluster.Name,
            Detector = Name,
            Category = "index",
            Subject = c.Key,
            Severity = critical ? Severity.Critical : Severity.Warning,
            Title = $"{c.Kind.ToUpperInvariant()} on {table} in {c.Database} reads {amplification:N0} rows per row returned",
            Summary = $"{c.Calls:N0} executions in the last {WindowMinutes} min, mean {c.MeanMs:N1} ms, {c.FullScanShare:P0} full scans, {c.ShareOfTime:P1} of the statement time in the window"
                + (haveStatementStats ? "." : " (slow query log only: statements under the threshold are not counted).")
                + (plan.Indexes.Count > 0 ? $" Candidate: {string.Join(", ", plan.Indexes[0].Columns)}." : ""),
            Evidence = DetectionContext.Evidence(new
            {
                source = c.Source,
                window_from = DetectionContext.Iso(from),
                window_to = DetectionContext.Iso(context.NowMs),
                database = c.Database,
                kind = c.Kind,
                sample_sql = c.SampleSql,
                calls = c.Calls,
                mean_ms = Math.Round(c.MeanMs, 2),
                total_ms = Math.Round(c.TotalMs, 1),
                share_of_time = Math.Round(c.ShareOfTime, 4),
                rows_read = c.RowsRead,
                rows_returned = c.RowsReturned,
                read_amplification = Math.Round(amplification, 1),
                full_scan_share = Math.Round(c.FullScanShare, 3),
                plan = plan.Explained,
                plan_error = plan.Error,
                full_scan_tables = plan.FullScanTables,
                residual_filters = plan.Filters,
                candidate_indexes = plan.Indexes.Select(i => new { table = i.Table, columns = i.Columns, create = i.CreateStatement }),
                thresholds = new
                {
                    min_calls = context.Thresholds.MissingIndexMinCalls,
                    read_amplification = context.Thresholds.MissingIndexReadAmplification,
                    full_scan_share = context.Thresholds.MissingIndexFullScanShare,
                    min_mean_ms = context.Thresholds.MissingIndexMinMeanMs,
                },
            }),
            NextSteps = nextSteps,
        };
    }
}
