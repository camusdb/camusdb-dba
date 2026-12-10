/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.Detection;

namespace CamusDB.Dba.Core.History;

/// <summary>
/// The agent's own state: the findings the detectors opened, the recommendations the coding agent
/// wrote, and the record of agent runs.
///
/// <para>Unlike <see cref="IHistoryReader"/>, this is not monitoring data that another system
/// already keeps; it has a life cycle (open, acknowledged, resolved, suppressed) that the agent
/// owns. Keep it outside the cluster being watched, so a sick cluster cannot lose the record of its
/// own problems.</para>
///
/// <para><b>Two detection runs can happen at once</b>: the collector in one process, and
/// <c>collect_now</c> in another. An implementation must make <see cref="UpsertFindingAsync"/> and
/// <see cref="MarkCleanRunsAsync"/> atomic. Exactly one of two runs opens a new finding, and the other
/// one updates it. Each clean run adds one to the count, and exactly one run resolves the finding.
/// Only the collector counts clean runs: <c>collect_now</c> runs the detectors without resolving
/// anything. The package <c>CamusDB.Dba.Testing</c> has scenarios for both.</para>
/// </summary>
public interface IFindingStore
{
    /// <summary>
    /// Records that a detector saw <paramref name="finding"/> now, and restarts its count of clean
    /// runs. A resolved finding reopens. An acknowledged one keeps its status. A suppressed one keeps
    /// its status too, refreshes its evidence, and the outcome is <see cref="UpsertOutcome.Ignored"/>.
    /// </summary>
    Task<UpsertOutcome> UpsertFindingAsync(Finding finding, long nowMs, CancellationToken ct = default);

    /// <summary>
    /// Counts one clean run for every open or acknowledged finding of <paramref name="detector"/> that
    /// the run did not report, and resolves those clean for <paramref name="resolveAfter"/> runs in a row.
    /// Returns how many it resolved. Never call it for a detector that skipped.
    /// </summary>
    Task<int> MarkCleanRunsAsync(string cluster, string detector, IReadOnlySet<string> reportedIds, int resolveAfter, long nowMs, CancellationToken ct = default);

    /// <summary>One finding, or null when the id is not known.</summary>
    Task<StoredFinding?> GetFindingAsync(string id, CancellationToken ct = default);

    /// <summary>Findings, most severe and most recent first.</summary>
    Task<IReadOnlyList<StoredFinding>> ListFindingsAsync(string? cluster, FindingStatus? status, Severity? minSeverity, int limit = 100, CancellationToken ct = default);

    /// <summary>
    /// Sets a finding's status and an operator note. A null note keeps the old one. False when the
    /// finding does not exist. Each change, with its own note, goes to <see cref="FindingEventsAsync"/>,
    /// with the time and the actor that made it.
    /// </summary>
    Task<bool> SetFindingStatusAsync(string id, FindingStatus status, string? note, long nowMs, Actor actor, CancellationToken ct = default);

    /// <summary>The status changes of a finding, oldest first.</summary>
    Task<IReadOnlyList<FindingEvent>> FindingEventsAsync(string findingId, CancellationToken ct = default);

    /// <summary>Records that an agent run started for these findings, for the cooldown.</summary>
    Task MarkAgentRunAsync(IEnumerable<string> findingIds, long nowMs, CancellationToken ct = default);

    /// <summary>
    /// Stores a recommendation with the status <c>proposed</c> and returns its id.
    /// </summary>
    /// <exception cref="ArgumentException">The finding does not exist.</exception>
    Task<long> AddRecommendationAsync(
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
        CancellationToken ct = default);

    /// <summary>Recommendations, newest first.</summary>
    Task<IReadOnlyList<Recommendation>> ListRecommendationsAsync(string? findingId, string? cluster = null, int limit = 100, CancellationToken ct = default);

    /// <summary>Sets the status of a recommendation. False when it does not exist.</summary>
    Task<bool> SetRecommendationStatusAsync(long id, string status, CancellationToken ct = default);

    /// <summary>Records the start of a run of the <see cref="Agent.AgentLauncher"/>, and returns its id.</summary>
    Task<long> StartAgentRunAsync(string cluster, string command, IEnumerable<string> findingIds, long nowMs, CancellationToken ct = default);

    /// <summary>When the newest agent run of <paramref name="cluster"/> started, or null when none did.</summary>
    Task<long?> LastAgentRunStartMsAsync(string cluster, CancellationToken ct = default);

    /// <summary>Records the end of a run, with its exit code and the end of its output.</summary>
    Task FinishAgentRunAsync(long id, int exitCode, string output, long nowMs, CancellationToken ct = default);
}
