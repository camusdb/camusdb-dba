/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.History;

namespace CamusDB.Dba.Testing;

/// <summary>
/// An <see cref="IFindingStore"/> in memory, for the tests of a host. One lock around each method makes
/// each call atomic, as the interface demands.
/// </summary>
public sealed class InMemoryFindingStore : IFindingStore
{
    /// <summary>One run of the coding agent. <see cref="ExitCode"/> is null while it runs.</summary>
    public sealed record AgentRun(long Id, string Cluster, string Command, IReadOnlyList<string> FindingIds, long StartedMs, long? FinishedMs = null, int? ExitCode = null, string? Output = null);

    private readonly Lock gate = new();

    private readonly Dictionary<string, (StoredFinding Finding, int CleanRuns)> findings = new(StringComparer.Ordinal);

    private readonly List<Recommendation> recommendations = [];

    private readonly List<AgentRun> agentRuns = [];

    private readonly List<FindingEvent> events = [];

    /// <summary>The recorded runs, oldest first.</summary>
    public IReadOnlyList<AgentRun> AgentRuns
    {
        get
        {
            lock (gate)
                return [.. agentRuns];
        }
    }

    private Task<T> Do<T>(Func<T> body, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<T>(ct);

        try
        {
            lock (gate)
                return Task.FromResult(body());
        }
        catch (Exception ex)
        {
            return Task.FromException<T>(ex);
        }
    }

    /// <inheritdoc/>
    public Task<UpsertOutcome> UpsertFindingAsync(Finding finding, long nowMs, CancellationToken ct = default) =>
        Do(() =>
        {
            string evidence = finding.Evidence.ToJsonString();

            if (!findings.TryGetValue(finding.Id, out (StoredFinding Finding, int CleanRuns) known))
            {
                findings[finding.Id] = (new StoredFinding(
                    finding.Id, finding.Cluster, finding.Detector, finding.Category, finding.Subject, finding.Severity, FindingStatus.Open,
                    finding.Title, finding.Summary, evidence, [.. finding.NextSteps], nowMs, nowMs, 1, null, null, null), 0);
                return UpsertOutcome.Opened;
            }

            FindingStatus status = known.Finding.Status == FindingStatus.Resolved ? FindingStatus.Open : known.Finding.Status;

            findings[finding.Id] = (known.Finding with
            {
                Severity = finding.Severity,
                Status = status,
                Title = finding.Title,
                Summary = finding.Summary,
                EvidenceJson = evidence,
                NextSteps = [.. finding.NextSteps],
                LastSeenMs = nowMs,
                Occurrences = known.Finding.Occurrences + 1,
                ResolvedMs = status == FindingStatus.Open ? null : known.Finding.ResolvedMs,
            }, 0);

            return known.Finding.Status switch
            {
                FindingStatus.Resolved => UpsertOutcome.Reopened,
                FindingStatus.Suppressed => UpsertOutcome.Ignored,
                _ => UpsertOutcome.Updated,
            };
        }, ct);

    /// <inheritdoc/>
    public Task<int> MarkCleanRunsAsync(string cluster, string detector, IReadOnlySet<string> reportedIds, int resolveAfter, long nowMs, CancellationToken ct = default) =>
        Do(() =>
        {
            int resolved = 0;

            foreach ((StoredFinding finding, int cleanRuns) in findings.Values
                .Where(f => f.Finding.Cluster == cluster && f.Finding.Detector == detector && !reportedIds.Contains(f.Finding.Id))
                .Where(f => f.Finding.Status is FindingStatus.Open or FindingStatus.Acknowledged)
                .ToList())
            {
                bool resolve = cleanRuns + 1 >= resolveAfter;
                findings[finding.Id] = (resolve ? finding with { Status = FindingStatus.Resolved, ResolvedMs = nowMs } : finding, cleanRuns + 1);
                resolved += resolve ? 1 : 0;
            }

            return resolved;
        }, ct);

    /// <inheritdoc/>
    public Task<StoredFinding?> GetFindingAsync(string id, CancellationToken ct = default) =>
        Do(() => findings.TryGetValue(id, out (StoredFinding Finding, int) known) ? known.Finding : null, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<StoredFinding>> ListFindingsAsync(string? cluster, FindingStatus? status, Severity? minSeverity, int limit = 100, CancellationToken ct = default) =>
        Do<IReadOnlyList<StoredFinding>>(() =>
        [.. findings.Values
            .Select(f => f.Finding)
            .Where(f => (cluster is null || f.Cluster == cluster) && (status is null || f.Status == status) && (minSeverity is null || f.Severity >= minSeverity))
            .OrderByDescending(f => f.Severity)
            .ThenByDescending(f => f.LastSeenMs)
            .Take(limit)], ct);

    /// <inheritdoc/>
    public Task<bool> SetFindingStatusAsync(string id, FindingStatus status, string? note, long nowMs, Actor actor, CancellationToken ct = default) =>
        Do(() =>
        {
            if (!findings.TryGetValue(id, out (StoredFinding Finding, int CleanRuns) known))
                return false;

            findings[id] = (known.Finding with { Status = status, Note = note ?? known.Finding.Note }, known.CleanRuns);
            events.Add(new FindingEvent(
                id, nowMs, actor.ToString(), actor.AgentRunId, known.Finding.Status.ToString().ToLowerInvariant(), status.ToString().ToLowerInvariant(), note));
            return true;
        }, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<FindingEvent>> FindingEventsAsync(string findingId, CancellationToken ct = default) =>
        Do<IReadOnlyList<FindingEvent>>(() => [.. events.Where(e => e.FindingId == findingId).OrderBy(e => e.AtMs)], ct);

    /// <inheritdoc/>
    public Task MarkAgentRunAsync(IEnumerable<string> findingIds, long nowMs, CancellationToken ct = default) =>
        Do(() =>
        {
            foreach (string id in findingIds)
                if (findings.TryGetValue(id, out (StoredFinding Finding, int CleanRuns) known))
                    findings[id] = (known.Finding with { LastAgentRunMs = nowMs }, known.CleanRuns);

            return true;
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
        Do(() =>
        {
            if (!findings.ContainsKey(findingId))
                throw new ArgumentException($"No finding with id '{findingId}'.");

            long id = recommendations.Count + 1;
            recommendations.Add(new Recommendation(
                id, findingId, nowMs, author, summary, diagnosis, [.. actions], evidence, risk, verification, confidence, "proposed", actor.ToString(), actor.AgentRunId));
            return id;
        }, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<Recommendation>> ListRecommendationsAsync(string? findingId, string? cluster = null, int limit = 100, CancellationToken ct = default) =>
        Do<IReadOnlyList<Recommendation>>(() =>
        [.. recommendations
            .Where(r => (findingId is null || r.FindingId == findingId) && (cluster is null || findings[r.FindingId].Finding.Cluster == cluster))
            .OrderByDescending(r => r.CreatedMs)
            .Take(limit)], ct);

    /// <inheritdoc/>
    public Task<bool> SetRecommendationStatusAsync(long id, string status, CancellationToken ct = default) =>
        Do(() =>
        {
            int index = recommendations.FindIndex(r => r.Id == id);

            if (index >= 0)
                recommendations[index] = recommendations[index] with { Status = status };

            return index >= 0;
        }, ct);

    /// <inheritdoc/>
    public Task<long> StartAgentRunAsync(string cluster, string command, IEnumerable<string> findingIds, long nowMs, CancellationToken ct = default) =>
        Do<long>(() =>
        {
            agentRuns.Add(new AgentRun(agentRuns.Count + 1, cluster, command, [.. findingIds], nowMs));
            return agentRuns.Count;
        }, ct);

    /// <inheritdoc/>
    public Task<long?> LastAgentRunStartMsAsync(string cluster, CancellationToken ct = default) =>
        Do(() => agentRuns.Where(r => r.Cluster == cluster).Select(r => (long?)r.StartedMs).Max(), ct);

    /// <inheritdoc/>
    public Task FinishAgentRunAsync(long id, int exitCode, string output, long nowMs, CancellationToken ct = default) =>
        Do(() =>
        {
            int index = agentRuns.FindIndex(r => r.Id == id);

            if (index >= 0)
                agentRuns[index] = agentRuns[index] with { FinishedMs = nowMs, ExitCode = exitCode, Output = output };

            return true;
        }, ct);
}
