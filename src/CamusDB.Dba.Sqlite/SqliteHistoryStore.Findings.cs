/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text.Json;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.History;
using Microsoft.Data.Sqlite;

namespace CamusDB.Dba.Sqlite;

public sealed partial class SqliteHistoryStore
{
    private const string FindingColumns =
        "id, cluster, detector, category, subject, severity, status, title, summary, evidence, next_steps, first_seen_ms, last_seen_ms, occurrences, resolved_ms, last_agent_run_ms, note";

    private static StoredFinding ReadFinding(SqliteDataReader r) => new(
        r.GetString(0),
        r.GetString(1),
        r.GetString(2),
        r.GetString(3),
        r.GetString(4),
        Enum.Parse<Severity>(r.GetString(5), ignoreCase: true),
        Enum.Parse<FindingStatus>(r.GetString(6), ignoreCase: true),
        r.GetString(7),
        r.GetString(8),
        r.GetString(9),
        JsonSerializer.Deserialize<List<string>>(r.GetString(10)) ?? [],
        r.GetInt64(11),
        r.GetInt64(12),
        r.GetInt64(13),
        NullableLong(r, 14),
        NullableLong(r, 15),
        NullableString(r, 16));

    /// <summary>
    /// Records that a detector saw <paramref name="finding"/> now. A resolved finding reopens; a
    /// suppressed one keeps its status and only refreshes its evidence, because an operator
    /// already decided it is not a problem.
    /// </summary>
    public Task<UpsertOutcome> UpsertFindingAsync(Finding finding, long nowMs, CancellationToken ct = default) =>
        Complete(() => InTransaction(() => UpsertFinding(finding, nowMs)), ct);

    private UpsertOutcome UpsertFinding(Finding finding, long nowMs)
    {
        StoredFinding? existing = GetFinding(finding.Id);
        string evidence = finding.Evidence.ToJsonString();
        string nextSteps = JsonSerializer.Serialize(finding.NextSteps);

        if (existing is null)
        {
            Execute($"INSERT INTO findings ({FindingColumns}, clean_runs) VALUES ($id, $c, $d, $cat, $s, $sev, 'open', $ti, $su, $e, $ns, $t, $t, 1, NULL, NULL, NULL, 0)",
                ("$id", finding.Id), ("$c", finding.Cluster), ("$d", finding.Detector), ("$cat", finding.Category), ("$s", finding.Subject),
                ("$sev", finding.Severity.ToString().ToLowerInvariant()), ("$ti", finding.Title), ("$su", finding.Summary), ("$e", evidence),
                ("$ns", nextSteps), ("$t", nowMs));
            return UpsertOutcome.Opened;
        }

        string status = existing.Status switch
        {
            FindingStatus.Resolved => "open",
            _ => existing.Status.ToString().ToLowerInvariant(),
        };

        Execute("""
            UPDATE findings SET severity = $sev, status = $st, title = $ti, summary = $su, evidence = $e, next_steps = $ns,
                last_seen_ms = $t, occurrences = occurrences + 1, clean_runs = 0,
                resolved_ms = CASE WHEN $st = 'open' THEN NULL ELSE resolved_ms END
            WHERE id = $id
            """,
            ("$id", finding.Id), ("$sev", finding.Severity.ToString().ToLowerInvariant()), ("$st", status), ("$ti", finding.Title),
            ("$su", finding.Summary), ("$e", evidence), ("$ns", nextSteps), ("$t", nowMs));

        return existing.Status switch
        {
            FindingStatus.Resolved => UpsertOutcome.Reopened,
            FindingStatus.Suppressed => UpsertOutcome.Ignored,
            _ => UpsertOutcome.Updated,
        };
    }

    /// <summary>
    /// Counts one clean run for every open finding of <paramref name="detector"/> that the run did
    /// not report, and resolves the ones clean for <paramref name="resolveAfter"/> runs in a row.
    /// A detector that could not run (its view is absent) must not call this, or its findings would
    /// resolve because nobody looked.
    /// </summary>
    public Task<int> MarkCleanRunsAsync(string cluster, string detector, IReadOnlySet<string> reportedIds, int resolveAfter, long nowMs, CancellationToken ct = default) =>
        Complete(() => InTransaction(() => MarkCleanRuns(cluster, detector, reportedIds, resolveAfter, nowMs)), ct);

    private int MarkCleanRuns(string cluster, string detector, IReadOnlySet<string> reportedIds, int resolveAfter, long nowMs)
    {
        List<string> open = Query("SELECT id FROM findings WHERE cluster = $c AND detector = $d AND status IN ('open', 'acknowledged')",
            r => r.GetString(0), ("$c", cluster), ("$d", detector));

        int resolved = 0;

        foreach (string id in open.Where(id => !reportedIds.Contains(id)))
        {
            Execute("UPDATE findings SET clean_runs = clean_runs + 1 WHERE id = $id", ("$id", id));
            long clean = Scalar<long>("SELECT clean_runs FROM findings WHERE id = $id", ("$id", id));

            if (clean >= resolveAfter)
            {
                Execute("UPDATE findings SET status = 'resolved', resolved_ms = $t WHERE id = $id", ("$id", id), ("$t", nowMs));
                resolved++;
            }
        }

        return resolved;
    }

    public Task<StoredFinding?> GetFindingAsync(string id, CancellationToken ct = default) => Complete(() => GetFinding(id), ct);

    private StoredFinding? GetFinding(string id) =>
        Query($"SELECT {FindingColumns} FROM findings WHERE id = $id", ReadFinding, ("$id", id)).FirstOrDefault();

    /// <summary>Lists findings, most severe and most recent first.</summary>
    public Task<IReadOnlyList<StoredFinding>> ListFindingsAsync(string? cluster, FindingStatus? status, Severity? minSeverity, int limit = 100, CancellationToken ct = default) =>
        Complete<IReadOnlyList<StoredFinding>>(() =>
        {
            List<StoredFinding> all = Query($"""
                SELECT {FindingColumns} FROM findings
                WHERE ($c IS NULL OR cluster = $c) AND ($s IS NULL OR status = $s)
                ORDER BY last_seen_ms DESC
                """, ReadFinding, ("$c", cluster), ("$s", status?.ToString().ToLowerInvariant()));

            return [.. all
                .Where(f => minSeverity is null || f.Severity >= minSeverity)
                .OrderByDescending(f => f.Severity)
                .ThenByDescending(f => f.LastSeenMs)
                .Take(limit)];
        }, ct);

    /// <inheritdoc/>
    public Task<bool> SetFindingStatusAsync(string id, FindingStatus status, string? note, long nowMs, Actor actor, CancellationToken ct = default) =>
        Complete(() => InTransaction(() =>
        {
            StoredFinding? finding = GetFinding(id);

            if (finding is null)
                return false;

            string newStatus = status.ToString().ToLowerInvariant();

            Execute("UPDATE findings SET status = $s, note = COALESCE($n, note) WHERE id = $id",
                ("$id", id), ("$s", newStatus), ("$n", note));
            Execute("INSERT INTO finding_events (finding_id, at_ms, actor, agent_run_id, old_status, new_status, note) VALUES ($id, $t, $a, $r, $o, $s, $n)",
                ("$id", id), ("$t", nowMs), ("$a", actor.ToString()), ("$r", actor.AgentRunId), ("$o", finding.Status.ToString().ToLowerInvariant()),
                ("$s", newStatus), ("$n", note));
            return true;
        }), ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<FindingEvent>> FindingEventsAsync(string findingId, CancellationToken ct = default) =>
        QueryAsync("SELECT finding_id, at_ms, actor, agent_run_id, old_status, new_status, note FROM finding_events WHERE finding_id = $id ORDER BY at_ms, rowid",
            r => new FindingEvent(r.GetString(0), r.GetInt64(1), r.GetString(2), NullableLong(r, 3), NullableString(r, 4), r.GetString(5), NullableString(r, 6)),
            ct, ("$id", findingId));

    /// <inheritdoc/>
    public Task MarkAgentRunAsync(IEnumerable<string> findingIds, long nowMs, CancellationToken ct = default) =>
        Complete(() =>
        {
            foreach (string id in findingIds)
                Execute("UPDATE findings SET last_agent_run_ms = $t WHERE id = $id", ("$id", id), ("$t", nowMs));
        }, ct);

    /// <inheritdoc/>
    public Task<long> AddRecommendationAsync(
        string findingId,
        string author,
        string summary,
        string diagnosis,
        IReadOnlyList<RecommendedAction> actions,
        string evidence,
        string risk,
        string verification,
        string confidence,
        long nowMs,
        Actor actor,
        CancellationToken ct = default) =>
        Complete(() =>
        {
            if (GetFinding(findingId) is null)
                throw new ArgumentException($"No finding with id '{findingId}'.");

            return Query("""
                INSERT INTO recommendations (finding_id, created_ms, author, summary, diagnosis, actions, evidence, risk, verification, confidence, status, recorded_by, agent_run_id)
                VALUES ($f, $t, $a, $s, $d, $ac, $e, $r, $v, $c, 'proposed', $by, $run) RETURNING id
                """, r => r.GetInt64(0),
                ("$f", findingId), ("$t", nowMs), ("$a", author), ("$s", summary), ("$d", diagnosis),
                ("$ac", JsonSerializer.Serialize(actions, DbaConfig.JsonOptions)), ("$e", evidence), ("$r", risk), ("$v", verification),
                ("$c", confidence), ("$by", actor.ToString()), ("$run", actor.AgentRunId))[0];
        }, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<Recommendation>> ListRecommendationsAsync(string? findingId, string? cluster = null, int limit = 100, CancellationToken ct = default) =>
        QueryAsync("""
            SELECT r.id, r.finding_id, r.created_ms, r.author, r.summary, r.diagnosis, r.actions, r.evidence, r.risk, r.verification, r.confidence, r.status,
                   r.recorded_by, r.agent_run_id
            FROM recommendations r JOIN findings f ON f.id = r.finding_id
            WHERE ($f IS NULL OR r.finding_id = $f) AND ($c IS NULL OR f.cluster = $c)
            ORDER BY r.created_ms DESC LIMIT $l
            """, r => new Recommendation(
                r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetString(3), r.GetString(4), r.GetString(5),
                JsonSerializer.Deserialize<List<RecommendedAction>>(r.GetString(6), DbaConfig.JsonOptions) ?? [],
                r.GetString(7), r.GetString(8), r.GetString(9), r.GetString(10), r.GetString(11),
                NullableString(r, 12) ?? Recommendation.UnknownRecorder, NullableLong(r, 13)),
            ct, ("$f", findingId), ("$c", cluster), ("$l", limit));

    /// <inheritdoc/>
    public Task<bool> SetRecommendationStatusAsync(long id, string status, CancellationToken ct = default) =>
        Complete(() =>
        {
            if (Scalar<long?>("SELECT id FROM recommendations WHERE id = $id", ("$id", id)) is null)
                return false;

            Execute("UPDATE recommendations SET status = $s WHERE id = $id", ("$id", id), ("$s", status));
            return true;
        }, ct);

    /// <inheritdoc/>
    public Task<long> StartAgentRunAsync(string cluster, string command, IEnumerable<string> findingIds, long nowMs, CancellationToken ct = default) =>
        Complete(() => Query("INSERT INTO agent_runs (cluster, started_ms, command, finding_ids) VALUES ($c, $t, $cmd, $f) RETURNING id",
            r => r.GetInt64(0), ("$c", cluster), ("$t", nowMs), ("$cmd", command), ("$f", JsonSerializer.Serialize(findingIds)))[0], ct);

    /// <inheritdoc/>
    public Task<long?> LastAgentRunStartMsAsync(string cluster, CancellationToken ct = default) =>
        Complete(() => Scalar<long?>("SELECT MAX(started_ms) FROM agent_runs WHERE cluster = $c", ("$c", cluster)), ct);

    /// <inheritdoc/>
    public Task FinishAgentRunAsync(long id, int exitCode, string output, long nowMs, CancellationToken ct = default) =>
        Complete(() => Execute("UPDATE agent_runs SET finished_ms = $t, exit_code = $e, output = $o WHERE id = $id",
            ("$id", id), ("$t", nowMs), ("$e", exitCode), ("$o", output.Length > 20000 ? output[^20000..] : output)), ct);
}
