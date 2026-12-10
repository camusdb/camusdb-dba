/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.History;
using static CamusDB.Dba.Testing.ScenarioData;

namespace CamusDB.Dba.Testing;

/// <summary>
/// The rules that an <see cref="IFindingStore"/> must keep: the life cycle of a finding, also when two
/// detection runs happen at once. See <see cref="StoreScenarios"/> for the way to run them.
/// </summary>
public static class FindingScenarios
{
    private const string Detector = "scenario";

    private const int Rounds = 20;

    private static readonly HashSet<string> NothingReported = [];

    internal static Finding Sample(ScenarioData d, string subject, Severity severity = Severity.Warning, string detector = Detector, string title = "title", int reading = 1) => new()
    {
        Cluster = d.Cluster,
        Detector = detector,
        Category = "index",
        Subject = subject,
        Severity = severity,
        Title = title,
        Summary = "summary",
        Evidence = new() { ["reading"] = reading, ["text"] = "it's \"quoted\"" },
        NextSteps = ["first", "second"],
    };

    private static async Task<StoredFinding> Get(DbaBackends b, string id, CancellationToken ct) =>
        await b.Findings.GetFindingAsync(id, ct).ConfigureAwait(false) ?? throw new ScenarioFailedException($"GetFindingAsync gives a stored finding. The store has no finding '{id}'.");

    /// <summary>The first sighting opens the finding. A later one updates it, and replaces the evidence.</summary>
    public static async Task AFindingOpensOnce(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);
        Finding finding = Sample(d, "a");

        Equal(null, await b.Findings.GetFindingAsync(finding.Id, ct).ConfigureAwait(false), "An unknown finding is null");
        Equal(UpsertOutcome.Opened, await b.Findings.UpsertFindingAsync(finding, d.Minute(1), ct).ConfigureAwait(false), "The first sighting opens the finding");

        StoredFinding stored = await Get(b, finding.Id, ct).ConfigureAwait(false);
        Equal(
            (finding.Id, d.Cluster, Detector, "index", "a", Severity.Warning, FindingStatus.Open),
            (stored.Id, stored.Cluster, stored.Detector, stored.Category, stored.Subject, stored.Severity, stored.Status),
            "A new finding comes back with its identity, and it is open");
        Equal(("title", "summary", d.Minute(1), d.Minute(1), 1L), (stored.Title, stored.Summary, stored.FirstSeenMs, stored.LastSeenMs, stored.Occurrences), "A new finding has its text and its first sighting");
        Equal(((long?)null, (long?)null, (string?)null), (stored.ResolvedMs, stored.LastAgentRunMs, stored.Note), "A new finding has no end, no agent run and no note");
        Sequence(["first", "second"], stored.NextSteps, "The next steps keep their order");
        Equal("it's \"quoted\"", System.Text.Json.Nodes.JsonNode.Parse(stored.EvidenceJson)?["text"]?.GetValue<string>(), "The evidence is the same JSON");

        Equal(UpsertOutcome.Updated, await b.Findings.UpsertFindingAsync(Sample(d, "a", Severity.Critical, title: "worse", reading: 2), d.Minute(2), ct).ConfigureAwait(false), "The second sighting updates the finding");

        stored = await Get(b, finding.Id, ct).ConfigureAwait(false);
        Equal((Severity.Critical, "worse", d.Minute(1), d.Minute(2), 2L), (stored.Severity, stored.Title, stored.FirstSeenMs, stored.LastSeenMs, stored.Occurrences), "An update replaces the text, and keeps the first sighting");
        Equal(2, System.Text.Json.Nodes.JsonNode.Parse(stored.EvidenceJson)?["reading"]?.GetValue<int>(), "An update replaces the evidence");
    }

    /// <summary>A finding resolves after N clean runs in a row, and not before. Other findings do not move.</summary>
    public static async Task AFindingResolvesAfterCleanRuns(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        ScenarioData other = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);

        Finding gone = Sample(d, "gone");
        Finding still = Sample(d, "still");
        Finding otherDetector = Sample(d, "gone", detector: "another");
        Finding otherCluster = Sample(other, "gone");

        foreach (Finding f in (Finding[])[gone, still, otherDetector, otherCluster])
            await b.Findings.UpsertFindingAsync(f, d.Minute(0), ct).ConfigureAwait(false);

        for (int run = 1; run <= 3; run++)
        {
            int resolved = await b.Findings.MarkCleanRunsAsync(d.Cluster, Detector, new HashSet<string> { still.Id }, 3, d.Minute(run), ct).ConfigureAwait(false);
            Equal(run == 3 ? 1 : 0, resolved, $"MarkCleanRunsAsync returns the number of findings that it resolved (run {run} of 3)");
            Equal(run == 3 ? FindingStatus.Resolved : FindingStatus.Open, (await Get(b, gone.Id, ct).ConfigureAwait(false)).Status, $"A finding resolves after 3 clean runs (run {run})");
        }

        Equal(d.Minute(3), (await Get(b, gone.Id, ct).ConfigureAwait(false)).ResolvedMs, "A resolved finding has the time of the run that resolved it");
        Equal(0, await b.Findings.MarkCleanRunsAsync(d.Cluster, Detector, new HashSet<string> { still.Id }, 3, d.Minute(4), ct).ConfigureAwait(false), "A resolved finding does not resolve again");

        foreach (Finding f in (Finding[])[still, otherDetector, otherCluster])
            Equal(FindingStatus.Open, (await Get(b, f.Id, ct).ConfigureAwait(false)).Status, "A clean run does not count for a reported finding, another detector or another cluster");
    }

    /// <summary>The clean runs must be in a row. A sighting between them starts the count again.</summary>
    public static async Task ASightingRestartsTheCleanCount(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);
        Finding finding = Sample(d, "flaps");

        await b.Findings.UpsertFindingAsync(finding, d.Minute(0), ct).ConfigureAwait(false);
        await b.Findings.MarkCleanRunsAsync(d.Cluster, Detector, NothingReported, 2, d.Minute(1), ct).ConfigureAwait(false);
        await b.Findings.UpsertFindingAsync(finding, d.Minute(2), ct).ConfigureAwait(false);

        Equal(0, await b.Findings.MarkCleanRunsAsync(d.Cluster, Detector, NothingReported, 2, d.Minute(3), ct).ConfigureAwait(false), "A sighting starts the count of clean runs again");
        Equal(1, await b.Findings.MarkCleanRunsAsync(d.Cluster, Detector, NothingReported, 2, d.Minute(4), ct).ConfigureAwait(false), "The count then continues from the sighting");
    }

    /// <summary>A resolved finding that returns is the same finding. It keeps its history and its first sighting.</summary>
    public static async Task AResolvedFindingReopens(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);
        Finding finding = Sample(d, "back");

        await b.Findings.UpsertFindingAsync(finding, d.Minute(0), ct).ConfigureAwait(false);
        await b.Findings.MarkCleanRunsAsync(d.Cluster, Detector, NothingReported, 1, d.Minute(1), ct).ConfigureAwait(false);
        Equal(UpsertOutcome.Reopened, await b.Findings.UpsertFindingAsync(finding, d.Minute(2), ct).ConfigureAwait(false), "A sighting of a resolved finding reopens it");

        StoredFinding stored = await Get(b, finding.Id, ct).ConfigureAwait(false);
        Equal((FindingStatus.Open, (long?)null, d.Minute(0), 2L), (stored.Status, stored.ResolvedMs, stored.FirstSeenMs, stored.Occurrences), "A reopened finding is open, has no end, and keeps its first sighting");
        Equal(UpsertOutcome.Updated, await b.Findings.UpsertFindingAsync(finding, d.Minute(3), ct).ConfigureAwait(false), "A finding reopens once");
    }

    /// <summary>An operator decided that a suppressed finding is not a problem. No run changes that.</summary>
    public static async Task ASuppressedFindingStaysSuppressed(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);
        Finding finding = Sample(d, "intended");

        await b.Findings.UpsertFindingAsync(finding, d.Minute(0), ct).ConfigureAwait(false);
        True(await b.Findings.SetFindingStatusAsync(finding.Id, FindingStatus.Suppressed, "intended", d.Minute(0), Actor.Operator, ct).ConfigureAwait(false), "SetFindingStatusAsync is true for a known finding");
        Equal(UpsertOutcome.Ignored, await b.Findings.UpsertFindingAsync(Sample(d, "intended", reading: 2), d.Minute(1), ct).ConfigureAwait(false), "A sighting of a suppressed finding is ignored");
        Equal(0, await b.Findings.MarkCleanRunsAsync(d.Cluster, Detector, NothingReported, 1, d.Minute(2), ct).ConfigureAwait(false), "A suppressed finding does not resolve");

        StoredFinding stored = await Get(b, finding.Id, ct).ConfigureAwait(false);
        Equal((FindingStatus.Suppressed, (string?)"intended", d.Minute(1)), (stored.Status, stored.Note, stored.LastSeenMs), "A suppressed finding keeps its status and its note, and it has the new sighting");
        Equal(2, System.Text.Json.Nodes.JsonNode.Parse(stored.EvidenceJson)?["reading"]?.GetValue<int>(), "A suppressed finding has the new evidence");
    }

    /// <summary>An acknowledged finding keeps its status while the problem exists, and resolves when it ends.</summary>
    public static async Task AnAcknowledgedFindingStaysAndResolves(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);
        Finding finding = Sample(d, "known");

        await b.Findings.UpsertFindingAsync(finding, d.Minute(0), ct).ConfigureAwait(false);
        await b.Findings.SetFindingStatusAsync(finding.Id, FindingStatus.Acknowledged, "ticket 1", d.Minute(0), Actor.Operator, ct).ConfigureAwait(false);
        Equal(UpsertOutcome.Updated, await b.Findings.UpsertFindingAsync(finding, d.Minute(1), ct).ConfigureAwait(false), "A sighting updates an acknowledged finding");
        Equal(FindingStatus.Acknowledged, (await Get(b, finding.Id, ct).ConfigureAwait(false)).Status, "A sighting keeps the status acknowledged");
        Equal(1, await b.Findings.MarkCleanRunsAsync(d.Cluster, Detector, NothingReported, 1, d.Minute(2), ct).ConfigureAwait(false), "An acknowledged finding resolves after the clean runs");
    }

    /// <summary>
    /// Two detection runs that see a new problem at the same time open one finding. The run that comes second
    /// updates it. A store that reads and then inserts opens it twice, or fails on the key.
    /// </summary>
    public static async Task TwoRunsAtOnceOpenOneFinding(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends first = await open(ct).ConfigureAwait(false);
        using DbaBackends second = await open(ct).ConfigureAwait(false);

        for (int round = 0; round < Rounds; round++)
        {
            Finding finding = Sample(d, $"race-{round}");
            UpsertOutcome[] outcomes = await AtOnce(first, second, b => b.Findings.UpsertFindingAsync(finding, d.Minute(round), ct)).ConfigureAwait(false);

            Equivalent([UpsertOutcome.Opened, UpsertOutcome.Updated, UpsertOutcome.Updated, UpsertOutcome.Updated], outcomes, "Of several runs at once, exactly one opens the finding");
            Equal(4, (await Get(first, finding.Id, ct).ConfigureAwait(false)).Occurrences, "Each run at once counts as one sighting");
        }

        Equal(Rounds, (await second.Findings.ListFindingsAsync(d.Cluster, null, null, 1_000, ct).ConfigureAwait(false)).Count, "The runs at once left one finding per problem");
    }

    /// <summary>Two detection runs that see a resolved problem again at the same time reopen it once.</summary>
    public static async Task TwoRunsAtOnceReopenOnce(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends first = await open(ct).ConfigureAwait(false);
        using DbaBackends second = await open(ct).ConfigureAwait(false);

        for (int round = 0; round < Rounds; round++)
        {
            Finding finding = Sample(d, $"race-{round}");
            await first.Findings.UpsertFindingAsync(finding, d.Minute(0), ct).ConfigureAwait(false);
            await first.Findings.MarkCleanRunsAsync(d.Cluster, Detector, NothingReported, 1, d.Minute(1), ct).ConfigureAwait(false);

            UpsertOutcome[] outcomes = await AtOnce(first, second, b => b.Findings.UpsertFindingAsync(finding, d.Minute(2), ct)).ConfigureAwait(false);
            Equivalent([UpsertOutcome.Updated, UpsertOutcome.Updated, UpsertOutcome.Updated, UpsertOutcome.Reopened], outcomes, "Of several runs at once, exactly one reopens the finding");
        }
    }

    /// <summary>
    /// Clean runs at the same time each add one to the count, and exactly one of them reports the resolution.
    /// </summary>
    public static async Task CleanRunsAtOnceEachCountOnce(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends first = await open(ct).ConfigureAwait(false);
        using DbaBackends second = await open(ct).ConfigureAwait(false);

        for (int round = 0; round < Rounds; round++)
        {
            Finding finding = Sample(d, $"race-{round}");
            await first.Findings.UpsertFindingAsync(finding, d.Minute(0), ct).ConfigureAwait(false);

            // Five are necessary, so four at once must not resolve it, and the next one must.
            int[] early = await AtOnce(first, second, b => b.Findings.MarkCleanRunsAsync(d.Cluster, Detector, NothingReported, 5, d.Minute(1), ct)).ConfigureAwait(false);
            Equal(0, early.Sum(), "Four clean runs at once do not resolve a finding that needs five");

            int[] late = await AtOnce(first, second, b => b.Findings.MarkCleanRunsAsync(d.Cluster, Detector, NothingReported, 5, d.Minute(2), ct)).ConfigureAwait(false);
            Equal(1, late.Sum(), "Each of the clean runs at once counts, and exactly one reports the resolution");
        }
    }

    /// <summary>
    /// Runs <paramref name="call"/> four times at the same time, two times per process. A store can complete its
    /// tasks at once, so each call needs a thread of its own.
    /// </summary>
    private static async Task<T[]> AtOnce<T>(DbaBackends first, DbaBackends second, Func<DbaBackends, Task<T>> call)
    {
        TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<T>[] runs = [.. ((DbaBackends[])[first, second, first, second]).Select(b => Task.Run(async () =>
        {
            await start.Task.ConfigureAwait(false);
            return await call(b).ConfigureAwait(false);
        }))];

        start.SetResult();
        return await Task.WhenAll(runs).ConfigureAwait(false);
    }

    /// <summary>The list is most severe first, then most recent first, and the filters apply before the limit.</summary>
    public static async Task TheListIsOrderedAndFiltered(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        ScenarioData other = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);

        (string Subject, Severity Severity, int Minute)[] samples =
        [
            ("info", Severity.Info, 9), ("warning-old", Severity.Warning, 1), ("critical-old", Severity.Critical, 2),
            ("warning-new", Severity.Warning, 5), ("critical-new", Severity.Critical, 3),
        ];

        foreach ((string subject, Severity severity, int minute) in samples)
            await b.Findings.UpsertFindingAsync(Sample(d, subject, severity), d.Minute(minute), ct).ConfigureAwait(false);

        await b.Findings.UpsertFindingAsync(Sample(other, "elsewhere", Severity.Critical), d.Minute(99), ct).ConfigureAwait(false);
        await b.Findings.SetFindingStatusAsync(Sample(d, "critical-old").Id, FindingStatus.Acknowledged, null, d.Minute(0), Actor.Operator, ct).ConfigureAwait(false);

        async Task Check(FindingStatus? status, Severity? min, int limit, string[] expected, string rule) =>
            Sequence(expected, (await b.Findings.ListFindingsAsync(d.Cluster, status, min, limit, ct).ConfigureAwait(false)).Select(f => f.Subject), rule);

        await Check(null, null, 100, ["critical-new", "critical-old", "warning-new", "warning-old", "info"], "The list is most severe first, then most recent first").ConfigureAwait(false);
        await Check(FindingStatus.Open, null, 100, ["critical-new", "warning-new", "warning-old", "info"], "The status filters the list").ConfigureAwait(false);
        await Check(null, Severity.Warning, 100, ["critical-new", "critical-old", "warning-new", "warning-old"], "The lowest severity filters the list").ConfigureAwait(false);
        await Check(FindingStatus.Open, Severity.Warning, 2, ["critical-new", "warning-new"], "The limit applies after the order and the filters").ConfigureAwait(false);

        IReadOnlyList<StoredFinding> all = await b.Findings.ListFindingsAsync(null, null, null, int.MaxValue, ct).ConfigureAwait(false);
        True(all.Any(f => f.Cluster == d.Cluster) && all.Any(f => f.Cluster == other.Cluster), "Without a cluster, the list has the findings of each cluster");
    }

    /// <summary>A null note keeps the old note, and an unknown id is false and not an error.</summary>
    public static async Task AStatusChangeKeepsTheNote(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);
        Finding finding = Sample(d, "noted");

        Equal(false, await b.Findings.SetFindingStatusAsync(finding.Id, FindingStatus.Acknowledged, "x", d.Minute(0), Actor.Operator, ct).ConfigureAwait(false), "SetFindingStatusAsync is false for an unknown finding");
        Equal(null, await b.Findings.GetFindingAsync(finding.Id, ct).ConfigureAwait(false), "SetFindingStatusAsync does not make a finding");

        await b.Findings.UpsertFindingAsync(finding, d.Minute(0), ct).ConfigureAwait(false);
        await b.Findings.SetFindingStatusAsync(finding.Id, FindingStatus.Acknowledged, "ticket 1", d.Minute(0), Actor.Operator, ct).ConfigureAwait(false);
        await b.Findings.SetFindingStatusAsync(finding.Id, FindingStatus.Open, null, d.Minute(1), Actor.Operator, ct).ConfigureAwait(false);

        StoredFinding stored = await Get(b, finding.Id, ct).ConfigureAwait(false);
        Equal((FindingStatus.Open, (string?)"ticket 1"), (stored.Status, stored.Note), "A status change without a note keeps the old note");
    }

    /// <summary>A recommendation comes back with each field. One for an unknown finding is an <see cref="ArgumentException"/>.</summary>
    public static async Task RecommendationsComeBack(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);
        Finding finding = Sample(d, "a");
        Finding second = Sample(d, "b");
        RecommendedAction[] actions = [new("Create the index", "CREATE INDEX ix ON t (a)", "DROP INDEX ix ON t"), new("Tell the owner", null, null)];

        Task<long> Add(string findingId, int minute) =>
            b.Findings.AddRecommendationAsync(findingId, "claude-code", "summary", "diagnosis", actions, "evidence", "risk", "verification", "high", d.Minute(minute), Actor.InteractiveSession, ct);

        await Throws<ArgumentException>(() => Add(finding.Id, 0), "A recommendation for an unknown finding is refused").ConfigureAwait(false);

        await b.Findings.UpsertFindingAsync(finding, d.Minute(0), ct).ConfigureAwait(false);
        await b.Findings.UpsertFindingAsync(second, d.Minute(0), ct).ConfigureAwait(false);
        long older = await Add(finding.Id, 1).ConfigureAwait(false);
        long newer = await Add(finding.Id, 2).ConfigureAwait(false);
        long elsewhere = await Add(second.Id, 3).ConfigureAwait(false);
        Equal(3, new HashSet<long> { older, newer, elsewhere }.Count, "Each recommendation has its own id");

        IReadOnlyList<Recommendation> stored = await b.Findings.ListRecommendationsAsync(finding.Id, ct: ct).ConfigureAwait(false);
        Sequence([newer, older], stored.Select(r => r.Id), "The recommendations of a finding are newest first");
        Sequence(actions, stored[0].Actions, "The actions keep their order, and a null SQL text stays null");
        Equal(
            (finding.Id, d.Minute(2), "claude-code", "summary", "diagnosis", "evidence", "risk"),
            (stored[0].FindingId, stored[0].CreatedMs, stored[0].Author, stored[0].Summary, stored[0].Diagnosis, stored[0].Evidence, stored[0].Risk),
            "A recommendation comes back with each field");
        Equal(("verification", "high", "proposed"), (stored[0].Verification, stored[0].Confidence, stored[0].Status), "A new recommendation is proposed");
        Equal(("interactive session", (long?)null), (stored[0].RecordedBy, stored[0].AgentRunId), "A recommendation comes back with the actor that recorded it");

        Sequence([elsewhere, newer], (await b.Findings.ListRecommendationsAsync(null, d.Cluster, 2, ct).ConfigureAwait(false)).Select(r => r.Id), "The cluster filters the list, and the limit keeps the newest");

        Equal(true, await b.Findings.SetRecommendationStatusAsync(older, "applied", ct).ConfigureAwait(false), "SetRecommendationStatusAsync is true for a known recommendation");
        Equal("applied", (await b.Findings.ListRecommendationsAsync(finding.Id, ct: ct).ConfigureAwait(false)).Single(r => r.Id == older).Status, "The new status comes back");
        Equal(false, await b.Findings.SetRecommendationStatusAsync(long.MaxValue, "applied", ct).ConfigureAwait(false), "SetRecommendationStatusAsync is false for an unknown recommendation");
    }

    /// <summary>The time of the last agent run is on each finding of the run, for the cooldown.</summary>
    public static async Task AgentRunsAreRecorded(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);
        Finding handed = Sample(d, "handed");
        Finding kept = Sample(d, "kept");
        await b.Findings.UpsertFindingAsync(handed, d.Minute(0), ct).ConfigureAwait(false);
        await b.Findings.UpsertFindingAsync(kept, d.Minute(0), ct).ConfigureAwait(false);

        long first = await b.Findings.StartAgentRunAsync(d.Cluster, "claude -p", [handed.Id], d.Minute(1), ct).ConfigureAwait(false);
        await b.Findings.MarkAgentRunAsync([handed.Id, "unknown"], d.Minute(1), ct).ConfigureAwait(false);
        await b.Findings.FinishAgentRunAsync(first, 0, "done", d.Minute(2), ct).ConfigureAwait(false);
        long second = await b.Findings.StartAgentRunAsync(d.Cluster, "claude -p", [], d.Minute(3), ct).ConfigureAwait(false);

        True(first != second, "Each agent run has its own id");
        Equal(d.Minute(1), (await Get(b, handed.Id, ct).ConfigureAwait(false)).LastAgentRunMs, "A finding has the time of its last agent run");
        Equal(null, (await Get(b, kept.Id, ct).ConfigureAwait(false)).LastAgentRunMs, "A finding that was not part of the run has no run");

        await b.Findings.UpsertFindingAsync(handed, d.Minute(5), ct).ConfigureAwait(false);
        Equal(d.Minute(1), (await Get(b, handed.Id, ct).ConfigureAwait(false)).LastAgentRunMs, "A sighting keeps the time of the last agent run");
    }

    /// <summary>
    /// Each status change is kept with who made it, so an operator can see who silenced a finding. The
    /// change keeps its own note, also when the finding keeps the older one.
    /// </summary>
    public static async Task StatusChangesAreLogged(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);
        Finding finding = Sample(d, "logged");

        await b.Findings.SetFindingStatusAsync(finding.Id, FindingStatus.Acknowledged, "x", d.Minute(0), Actor.Operator, ct).ConfigureAwait(false);
        Equal(0, (await b.Findings.FindingEventsAsync(finding.Id, ct).ConfigureAwait(false)).Count, "A status change of an unknown finding is not logged");

        await b.Findings.UpsertFindingAsync(finding, d.Minute(0), ct).ConfigureAwait(false);
        await b.Findings.SetFindingStatusAsync(finding.Id, FindingStatus.Acknowledged, "ticket 1", d.Minute(1), Actor.AgentRun(7), ct).ConfigureAwait(false);
        await b.Findings.SetFindingStatusAsync(finding.Id, FindingStatus.Suppressed, null, d.Minute(2), Actor.Operator, ct).ConfigureAwait(false);

        IReadOnlyList<FindingEvent> events = await b.Findings.FindingEventsAsync(finding.Id, ct).ConfigureAwait(false);
        Sequence(
            [
                new FindingEvent(finding.Id, d.Minute(1), "agent run 7", 7, "open", "acknowledged", "ticket 1"),
                new FindingEvent(finding.Id, d.Minute(2), "operator", null, "acknowledged", "suppressed", null),
            ],
            events,
            "Each change comes back oldest first, with its time, its actor, its run, both statuses and its own note");
        Equal(0, (await b.Findings.FindingEventsAsync(Sample(d, "other").Id, ct).ConfigureAwait(false)).Count, "The log of a finding has only its own changes");
    }

    /// <summary>A recommendation of a headless agent run names the run.</summary>
    public static async Task RecommendationsNameTheAgentRun(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);
        Finding finding = Sample(d, "run");

        await b.Findings.UpsertFindingAsync(finding, d.Minute(0), ct).ConfigureAwait(false);
        await b.Findings.AddRecommendationAsync(
            finding.Id, "codex", "summary", "diagnosis", [new("Tell the owner", null, null)], "evidence", "risk", "verification", "low", d.Minute(1), Actor.AgentRun(12), ct).ConfigureAwait(false);

        Recommendation stored = (await b.Findings.ListRecommendationsAsync(finding.Id, ct: ct).ConfigureAwait(false)).Single();
        Equal(("agent run 12", (long?)12, "codex"), (stored.RecordedBy, stored.AgentRunId, stored.Author), "The store records the actor apart from the author that the agent gives");
    }

    /// <summary>The start of the newest agent run of a cluster, for the shortest time between two runs.</summary>
    public static async Task TheLastAgentRunStartComesBack(StoreFactory open, CancellationToken ct = default)
    {
        ScenarioData d = new();
        ScenarioData other = new();
        using DbaBackends b = await open(ct).ConfigureAwait(false);

        Equal(null, await b.Findings.LastAgentRunStartMsAsync(d.Cluster, ct).ConfigureAwait(false), "A cluster without an agent run has no last run");

        long first = await b.Findings.StartAgentRunAsync(d.Cluster, "claude -p", [], d.Minute(1), ct).ConfigureAwait(false);
        await b.Findings.FinishAgentRunAsync(first, 0, "done", d.Minute(2), ct).ConfigureAwait(false);
        await b.Findings.StartAgentRunAsync(d.Cluster, "claude -p", [], d.Minute(4), ct).ConfigureAwait(false);
        await b.Findings.StartAgentRunAsync(other.Cluster, "claude -p", [], d.Minute(9), ct).ConfigureAwait(false);

        Equal(d.Minute(4), await b.Findings.LastAgentRunStartMsAsync(d.Cluster, ct).ConfigureAwait(false), "The last run is the newest start of the cluster, finished or not");
    }
}
