/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace CamusDB.Dba.Core.Detection;

/// <summary>How urgent a finding is. Ordered, so a threshold can compare.</summary>
public enum Severity
{
    /// <summary>Worth knowing; no action needed now. A disabled diagnostic, a small unused index.</summary>
    Info = 0,

    /// <summary>Costs performance now or will soon. A missing index on a hot statement.</summary>
    Warning = 1,

    /// <summary>Hurts the service now. A latency regression on a busy statement, a disk under its watermark.</summary>
    Critical = 2,
}

/// <summary>The life cycle of a finding.</summary>
public enum FindingStatus
{
    /// <summary>The detector saw the problem in its latest run.</summary>
    Open,

    /// <summary>The detector did not see it for <c>resolve_after_clean_runs</c> runs in a row.</summary>
    Resolved,

    /// <summary>An operator saw it and chose to keep it open without new agent runs.</summary>
    Acknowledged,

    /// <summary>An operator decided it is not a problem. The detector updates it but never reopens it.</summary>
    Suppressed,
}

/// <summary>
/// One problem a detector found, with the evidence that shows it.
///
/// <para><b>Identity is the subject, not the numbers.</b> <see cref="Id"/> is a hash of the
/// cluster, the detector and the <see cref="Subject"/> (for example
/// <c>camusshop.orders.ix_status</c>), so the same problem seen in the next run updates the same
/// finding instead of opening a new one. The evidence is replaced on every run with the latest
/// measurement.</para>
///
/// <para><b>Evidence is data, not prose.</b> Every number a finding's title or summary states must
/// also be in <see cref="Evidence"/>, with the window it was measured over, so the coding agent
/// and the operator can check the claim instead of trusting it.</para>
/// </summary>
public sealed class Finding
{
    public required string Cluster { get; init; }

    /// <summary>The detector name, for example <c>missing_index</c>.</summary>
    public required string Detector { get; init; }

    /// <summary>
    /// One of <c>index</c>, <c>query</c>, <c>statistics</c>, <c>contention</c>,
    /// <c>configuration</c>, <c>workload</c>, <c>resources</c>, <c>observability</c>.
    /// </summary>
    public required string Category { get; init; }

    /// <summary>What the finding is about, stable across runs.</summary>
    public required string Subject { get; init; }

    public required Severity Severity { get; init; }

    public required string Title { get; init; }

    public required string Summary { get; init; }

    public JsonObject Evidence { get; init; } = [];

    /// <summary>What the coding agent should check or try first, in order.</summary>
    public List<string> NextSteps { get; init; } = [];

    public string Id => IdFor(Cluster, Detector, Subject);

    public static string IdFor(string cluster, string detector, string subject)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{cluster}\n{detector}\n{subject}"));
        return $"{detector}-{Convert.ToHexStringLower(hash.AsSpan(0, 5))}";
    }
}

/// <summary>A finding as the store holds it, with its life-cycle fields.</summary>
public sealed record StoredFinding(
    string Id,
    string Cluster,
    string Detector,
    string Category,
    string Subject,
    Severity Severity,
    FindingStatus Status,
    string Title,
    string Summary,
    string EvidenceJson,
    IReadOnlyList<string> NextSteps,
    long FirstSeenMs,
    long LastSeenMs,
    long Occurrences,
    long? ResolvedMs,
    long? LastAgentRunMs,
    string? Note);

/// <summary>One action a recommendation proposes.</summary>
public sealed record RecommendedAction(
    string Description,
    string? Sql,
    string? Rollback);

/// <summary>
/// A remediation the coding agent proposes for a finding. The agent never applies it; an
/// operator reads it, and applies it or rejects it.
/// </summary>
public sealed record Recommendation(
    long Id,
    string FindingId,
    long CreatedMs,
    string Author,
    string Summary,
    string Diagnosis,
    IReadOnlyList<RecommendedAction> Actions,
    string Evidence,
    string Risk,
    string Verification,
    string Confidence,
    string Status,
    string RecordedBy = Recommendation.UnknownRecorder,
    long? AgentRunId = null)
{
    /// <summary>
    /// <see cref="RecordedBy"/> of a recommendation that a store kept from before it recorded who
    /// stored each one.
    /// </summary>
    public const string UnknownRecorder = "unknown (recorded before the store kept this)";
}

/// <summary>
/// Who changed the agent's state. The coding agent fills in the <c>author</c> of a recommendation
/// itself, so that text proves nothing; this is set by the process that stores the change.
/// </summary>
public sealed record Actor(string Kind, long? AgentRunId)
{
    /// <summary>A person, through the command line.</summary>
    public static readonly Actor Operator = new("operator", null);

    /// <summary>A coding agent in an interactive session, where a person can see and approve its tool calls.</summary>
    public static readonly Actor InteractiveSession = new("interactive session", null);

    /// <summary>A headless agent run that the collector started; nobody approves its tool calls.</summary>
    public static Actor AgentRun(long id) => new("agent run", id);

    public bool IsHeadless => AgentRunId is not null;

    public override string ToString() => AgentRunId is { } id ? $"{Kind} {id}" : Kind;
}

/// <summary>One change of a finding's status, kept so an operator can see who silenced what, and when.</summary>
public sealed record FindingEvent(string FindingId, long AtMs, string Actor, long? AgentRunId, string? OldStatus, string NewStatus, string? Note);

/// <summary>What happened to a finding when a detector run reported it.</summary>
public enum UpsertOutcome
{
    Opened,
    Updated,
    Reopened,
    Ignored,
}
