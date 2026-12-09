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
/// owns. It lives in SQLite today and is meant to move to a CamusDB database — preferably on a
/// cluster other than the one being watched, so a sick cluster cannot lose the record of its own
/// problems.</para>
///
/// <para>An implementation must make <see cref="UpsertFinding"/> and <see cref="MarkCleanRuns"/>
/// safe against two detection runs at once: each finding opens once, and a clean run is counted
/// once.</para>
/// </summary>
public interface IFindingStore
{
    /// <summary>
    /// Records that a detector saw <paramref name="finding"/> now. A resolved finding reopens; a
    /// suppressed one keeps its status and only refreshes its evidence.
    /// </summary>
    UpsertOutcome UpsertFinding(Finding finding, long nowMs);

    /// <summary>
    /// Counts one clean run for every open finding of <paramref name="detector"/> that the run did
    /// not report, and resolves those clean for <paramref name="resolveAfter"/> runs in a row.
    /// Returns how many it resolved. Never call it for a detector that skipped.
    /// </summary>
    int MarkCleanRuns(string cluster, string detector, IReadOnlySet<string> reportedIds, int resolveAfter, long nowMs);

    StoredFinding? GetFinding(string id);

    /// <summary>Findings, most severe and most recent first.</summary>
    IReadOnlyList<StoredFinding> ListFindings(string? cluster, FindingStatus? status, Severity? minSeverity, int limit = 100);

    /// <summary>Sets a finding's status and an operator note. False when the finding does not exist.</summary>
    bool SetFindingStatus(string id, FindingStatus status, string? note);

    /// <summary>Records that an agent run started for these findings, for the cooldown.</summary>
    void MarkAgentRun(IEnumerable<string> findingIds, long nowMs);

    /// <summary>Stores a recommendation and returns its id. Throws when the finding does not exist.</summary>
    long AddRecommendation(
        string findingId,
        string author,
        string summary,
        string diagnosis,
        IReadOnlyList<RecommendedAction> actions,
        string evidence,
        string risk,
        string verification,
        string confidence,
        long nowMs);

    /// <summary>Recommendations, newest first.</summary>
    IReadOnlyList<Recommendation> ListRecommendations(string? findingId, string? cluster = null, int limit = 100);

    bool SetRecommendationStatus(long id, string status);

    long StartAgentRun(string cluster, string command, IEnumerable<string> findingIds, long nowMs);

    void FinishAgentRun(long id, int exitCode, string output, long nowMs);
}
