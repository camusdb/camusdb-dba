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
/// Finds transactions that fight over the same keys or ranges.
///
/// <para>CamusDB is serializable by default with pessimistic locking and wait-die. A transaction
/// that is older than the holder of a row lock, or that holds nothing yet, waits for the lock up to
/// <c>lock_wait_deadline_ms</c>. A younger one that holds locks fails at once. The failure is a
/// retryable code (<c>CADB0502</c>, <c>CADB0504</c>, <c>CADB0505</c>): the server retries an autocommit
/// statement a few times, and the client replays an explicit transaction from BEGIN. Contention
/// therefore shows up as retries and as short waits, not as long blocked queues. The detector reads
/// it from five places:</para>
/// <list type="number">
///   <item>Per statement shape: <c>retries</c> over <c>calls</c> from statement statistics.</item>
///   <item>Per node: lock-conflict and retry-wait counters from <c>SHOW ENGINE STATS</c>.</item>
///   <item>Per node: the transaction admission gate (<c>kahuna.tx_admission.queued</c>).</item>
///   <item>Per statement text: failed slow-log entries with a retryable code.</item>
///   <item>Per node: explicit transactions that wait for their client and hold locks
///   (<c>SHOW TRANSACTIONS</c>). They run no statement, so <c>SHOW QUERIES</c> cannot show them.</item>
/// </list>
/// <para>It also reports writes that have run for more than 30 seconds: a long write holds its
/// locks for its whole duration and is the usual root of a contention storm.</para>
/// </summary>
public sealed class ContentionDetector : IDetector
{
    public static readonly HashSet<string> RetryableCodes = new(StringComparer.Ordinal) { "CADB0502", "CADB0504", "CADB0505" };

    public const double LongWriteMs = 30_000;

    public string Name => "contention";

    public async Task<DetectorResult> RunAsync(DetectionContext context, CancellationToken ct)
    {
        Config.Thresholds t = context.Thresholds;
        long from = context.MinutesAgo(t.RecentWindowMinutes);
        DetectorResult result = new();

        if (context.AllReachableHave(Capabilities.StatementStats))
            await AddShapeRetriesAsync(context, result, from, ct).ConfigureAwait(false);

        if (context.AllReachableHave(Capabilities.EngineStats))
            await AddNodeCountersAsync(context, result, from, ct).ConfigureAwait(false);

        if (context.AllReachableHave(Capabilities.SlowQueries))
            await AddFailedSlowQueriesAsync(context, result, from, ct).ConfigureAwait(false);

        if (context.AllReachableHave(Capabilities.RunningQueries))
            AddLongWrites(context, result);

        if (context.AllReachableHave(Capabilities.Transactions))
            await AddIdleTransactionsAsync(context, result, ct).ConfigureAwait(false);

        return result;
    }

    private async Task AddShapeRetriesAsync(DetectionContext context, DetectorResult result, long from, CancellationToken ct)
    {
        foreach (StatementWindow w in await context.History.StatementWindowsAsync(context.Cluster.Name, from, context.NowMs + 1, ct: ct).ConfigureAwait(false))
        {
            if (w.Retries < 5 || (double)w.Retries / Math.Max(1, w.Calls) < context.Thresholds.ContentionRetryShare)
                continue;

            double share = (double)w.Retries / Math.Max(1, w.Calls);

            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "contention",
                Subject = $"shape:{w.Database}:{w.ShapeId}",
                Severity = share >= 0.25 ? Severity.Critical : Severity.Warning,
                Title = $"{share:P0} of {w.Kind.ToUpperInvariant()} executions in {w.Database} fail with a retryable conflict",
                Summary = $"{w.Retries:N0} retryable failures in {w.Calls:N0} executions over the last {context.Thresholds.RecentWindowMinutes} min. Each one is work the client repeats from BEGIN.",
                Evidence = DetectionContext.Evidence(new
                {
                    database = w.Database,
                    shape_id = w.ShapeId,
                    kind = w.Kind,
                    sample_sql = w.SampleSql,
                    window_from = DetectionContext.Iso(from),
                    calls = w.Calls,
                    errors = w.Errors,
                    retries = w.Retries,
                    retry_share = Math.Round(share, 3),
                    mean_ms = Math.Round(w.MeanMs, 2),
                    rows_read = w.RowsRead,
                    full_scans = w.FullScans,
                }),
                NextSteps =
                [
                    w.FullScans > 0
                        ? "The statement does full scans: under serializable isolation with pessimistic locking, a scan takes a range lock over the whole table, so an index that narrows the scan also narrows the lock. Check missing_index findings for it."
                        : "Find the hot key: look for a counter row, a sequence-like column, or a 'latest' row that every transaction updates.",
                    "Check whether the transactions are long (several statements, or a client round trip inside the transaction): SHOW CLUSTER TRANSACTIONS lists them with age_ms, idle_ms and modified_keys.",
                    "Consider SET TRANSACTION LOCKING OPTIMISTIC for read-mostly transactions, or READ COMMITTED where serializability is not needed — both are behavior changes the application owner must approve.",
                ],
            });
        }
    }

    private async Task AddNodeCountersAsync(DetectionContext context, DetectorResult result, long from, CancellationToken ct)
    {
        double minutes = Math.Max(1, (context.NowMs - from) / 60_000.0);

        IReadOnlyList<MetricWindow> conflicts = await context.History.MetricWindowsAsync(context.Cluster.Name, "kahuna.transactions.range_lock_acquire_intent_conflicts", from, context.NowMs + 1, ct).ConfigureAwait(false);
        IReadOnlyList<MetricWindow> retryWaits = await context.History.MetricWindowsAsync(context.Cluster.Name, "kahuna.kv.retry_waits", from, context.NowMs + 1, ct).ConfigureAwait(false);
        IReadOnlyList<MetricWindow> admission = await context.History.MetricWindowsAsync(context.Cluster.Name, "kahuna.tx_admission.", from, context.NowMs + 1, ct).ConfigureAwait(false);

        foreach (IGrouping<string, MetricWindow> node in conflicts.Concat(retryWaits).Concat(admission).GroupBy(m => m.Node))
        {
            double conflictCount = node.Where(m => m.Metric.EndsWith("intent_conflicts", StringComparison.Ordinal)).Sum(m => m.DeltaCount);
            double retryWaitCount = node.Where(m => m.Metric == "kahuna.kv.retry_waits").Sum(m => m.DeltaCount);
            double queued = node.Where(m => m.Metric == "kahuna.tx_admission.queued").Sum(m => m.Last ?? 0);
            // A gauge that counts since the node started: its value stays above zero for good after one
            // rejection, so only its growth in the window is a problem that exists now.
            double rejected = node.Where(m => m.Metric == "kahuna.tx_admission.rejected_queue_full").Sum(m => m.RunningTotalGrowth);

            double perMinute = conflictCount / minutes;
            bool conflictsHigh = perMinute >= context.Thresholds.ContentionConflictsPerMinute;
            bool gateBinding = queued > 0 || rejected > 0;

            if (!conflictsHigh && !gateBinding)
                continue;

            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "contention",
                Subject = $"node:{node.Key}",
                Severity = rejected > 0 || perMinute >= context.Thresholds.ContentionConflictsPerMinute * 5 ? Severity.Critical : Severity.Warning,
                Title = conflictsHigh
                    ? $"{perMinute:N0} lock conflicts per minute on {node.Key}"
                    : $"The transaction admission gate on {node.Key} is queueing work",
                Summary = (conflictsHigh ? $"{conflictCount:N0} range-lock/intent conflicts and {retryWaitCount:N0} KV retry waits in the last {minutes:N0} min. " : "")
                    + (gateBinding ? $"{queued:N0} transactions wait at the admission gate and {rejected:N0} were rejected in the last {minutes:N0} min: kahuna.max_concurrent_sessions is binding." : ""),
                Evidence = DetectionContext.Evidence(new
                {
                    node = node.Key,
                    window_from = DetectionContext.Iso(from),
                    range_lock_intent_conflicts = conflictCount,
                    conflicts_per_minute = Math.Round(perMinute, 1),
                    kv_retry_waits = retryWaitCount,
                    tx_admission_queued = queued,
                    tx_admission_rejected_queue_full = rejected,
                    series = node.Select(m => new { m.Metric, m.Tags, m.DeltaCount, m.First, m.Last }),
                }),
                NextSteps =
                [
                    "Find the statements behind it: contention findings per shape, and failed slow-log entries with CADB0502/CADB0504.",
                    gateBinding
                        ? "The admission gate is a ceiling on concurrent work, not a fix: raise kahuna.max_concurrent_sessions only if the node has CPU headroom (see resources findings). It is a node setting that needs a restart."
                        : "Check whether the conflicts sit on one table (SHOW RANGES FROM TABLE t) and whether its key design makes every writer touch the same range.",
                ],
            });
        }
    }

    private async Task AddFailedSlowQueriesAsync(DetectionContext context, DetectorResult result, long from, CancellationToken ct)
    {
        var groups = (await context.History.SlowQueriesAsync(context.Cluster.Name, from, context.NowMs + 1, ct: ct).ConfigureAwait(false))
            .Select(x => x.Row)
            .Where(r => r.Outcome == "failed" && r.ErrorCode is not null && RetryableCodes.Contains(r.ErrorCode))
            .GroupBy(r => (r.Database, r.Fingerprint))
            .Where(g => g.Count() >= 3);

        foreach (var g in groups)
        {
            SlowQueryRow first = g.First();

            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "contention",
                Subject = $"slowlog:{g.Key.Database}:{g.Key.Fingerprint}",
                Severity = Severity.Warning,
                Title = $"{g.Count()} slow {first.Kind.ToUpperInvariant()} statements in {g.Key.Database} failed with a lock conflict",
                Summary = $"Each waited up to the lock deadline before it failed ({string.Join(", ", g.Select(r => r.ErrorCode).Distinct())}). A slow failure is a statement that blocked, then lost.",
                Evidence = DetectionContext.Evidence(new
                {
                    database = g.Key.Database,
                    fingerprint = g.Key.Fingerprint,
                    sample_sql = first.Sql,
                    failures = g.Count(),
                    error_codes = g.GroupBy(r => r.ErrorCode).ToDictionary(x => x.Key!, x => x.Count()),
                    mean_duration_ms = Math.Round(g.Average(r => r.DurationMs), 1),
                    window_from = DetectionContext.Iso(from),
                }),
                NextSteps =
                [
                    "Compare lock_wait_deadline_ms (SHOW VARIABLES) with the durations: failures at the deadline mean the holder runs longer than the deadline.",
                    "Find the holder: long-running writes in SHOW CLUSTER QUERIES, or explicit transactions that are idle between statements in SHOW CLUSTER TRANSACTIONS (state idle, modified_keys above 0).",
                ],
            });
        }
    }

    private void AddLongWrites(DetectionContext context, DetectorResult result)
    {
        foreach (NodeStatus node in context.ReachableNodes)
        {
            List<RunningQueryRow> longWrites = [.. node.RunningQueries
                .Where(q => q.Kind is "insert" or "update" or "delete" && q.ElapsedMs >= LongWriteMs)];

            if (longWrites.Count == 0)
                continue;

            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "contention",
                Subject = $"long_writes:{node.Node}",
                Severity = Severity.Warning,
                Title = $"{longWrites.Count} write statement(s) on {node.Node} running for more than {LongWriteMs / 1000:N0} s",
                Summary = "A write holds its locks until it commits or rolls back, and CANCEL QUERY cannot stop a write. Every other writer on the same rows or ranges waits or retries meanwhile. KILL TRANSACTION rolls back an explicit transaction at its next batch of writes; it does not apply to an autocommit statement.",
                Evidence = DetectionContext.Evidence(new
                {
                    node = node.Node,
                    at = DetectionContext.Iso(node.TakenAtMs),
                    statements = longWrites.Select(q => new { q.QueryId, q.Database, q.TransactionId, q.Kind, elapsed_ms = Math.Round(q.ElapsedMs), q.Sql }),
                }),
                NextSteps =
                [
                    "Check whether the write is a bulk operation that should run in batches (DELETE … WHERE … LIMIT n in a loop, or row-level TTL for expiry).",
                    "Check its plan: a full-scan UPDATE or DELETE locks the whole table range.",
                    "Check SHOW TRIGGERS ON the table: a trigger runs once per row, inside the statement.",
                ],
            });
        }
    }

    /// <summary>
    /// Reports explicit transactions that wait for their client and hold a lock. The idle reaper of
    /// the server ends one after <c>transaction_idle_timeout_ms</c>, but each statement restarts that
    /// time, so a client that sends one statement a minute can hold its locks for hours. The age
    /// decides the severity for that reason.
    /// </summary>
    private async Task AddIdleTransactionsAsync(DetectionContext context, DetectorResult result, CancellationToken ct)
    {
        double minIdleMs = context.Thresholds.IdleTransactionMinSeconds * 1000;

        foreach (NodeStatus node in context.ReachableNodes)
        {
            List<OpenTransactionRow> idle = [.. node.OpenTransactions
                .Where(t => t.State == "idle" && t.BlocksOthers && t.IdleMs >= minIdleMs)
                .OrderByDescending(t => t.IdleMs)];

            if (idle.Count == 0)
                continue;

            bool ddl = idle.Any(t => t.HoldsDdlLock);
            double oldestSeconds = Math.Round(idle.Max(t => t.AgeMs) / 1000);
            long keys = idle.Sum(t => t.ModifiedKeys);

            string? timeout = (await context.History.VariablesAsync(context.Cluster.Name, "transaction_idle_timeout_ms", ct).ConfigureAwait(false))
                .FirstOrDefault(v => v.Node == node.Node)?.Value;

            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "contention",
                Subject = $"idle_transactions:{node.Node}",
                Severity = ddl || oldestSeconds >= 600 ? Severity.Critical : Severity.Warning,
                Title = $"{idle.Count} idle transaction(s) on {node.Node} hold locks",
                Summary = $"The oldest is open for {oldestSeconds:N0} s. Together they wrote {keys:N0} keys, and no other transaction can write those rows until they end."
                    + (ddl ? " One of them holds the DDL lock of its database, so every other schema change there waits." : ""),
                Evidence = DetectionContext.Evidence(new
                {
                    node = node.Node,
                    at = DetectionContext.Iso(node.TakenAtMs),
                    idle_transactions = idle.Count,
                    oldest_age_seconds = oldestSeconds,
                    modified_keys = keys,
                    threshold_idle_seconds = context.Thresholds.IdleTransactionMinSeconds,
                    transaction_idle_timeout_ms = timeout,
                    transactions = idle.Take(20).Select(t => new
                    {
                        t.TransactionId,
                        t.Database,
                        t.User,
                        t.ClientAddress,
                        t.Isolation,
                        t.Locking,
                        age_ms = Math.Round(t.AgeMs),
                        idle_ms = Math.Round(t.IdleMs),
                        t.ModifiedKeys,
                        t.HoldsDdlLock,
                        t.LastSql,
                    }),
                }),
                NextSteps =
                [
                    "Confirm that the transaction is still open: SHOW CLUSTER TRANSACTIONS.",
                    "Find the client from user, client_address and last_sql. The usual cause is a code path that returns or throws without COMMIT or ROLLBACK, or a slow external call inside the transaction.",
                    "Recommend KILL TRANSACTION '<transaction_id>' only as an action for the operator: it rolls back the client's work, and the client's next statement fails with CADB0565.",
                    "Recommend the fix in the application. A lower transaction_idle_timeout_ms limits the damage, but it does not remove the cause.",
                ],
            });
        }
    }
}
