/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text.Json;
using System.Text.Json.Nodes;
using CamusDB.Dba.Core.Client;
using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.Detection.Detectors;
using CamusDB.Dba.Core.History;

namespace CamusDB.Dba.Core.Detection;

/// <summary>
/// What one detector run produced. <see cref="Ran"/> false means the detector could not look —
/// a view it needs is absent on some node, or there is not enough history — and its open
/// findings must neither be refreshed nor resolved.
/// </summary>
public sealed class DetectorResult
{
    public bool Ran { get; private init; } = true;

    public string? SkipReason { get; private init; }

    public List<Finding> Findings { get; } = [];

    public static DetectorResult Skipped(string reason) => new() { Ran = false, SkipReason = reason };
}

/// <summary>
/// Everything a detector reads: the configuration, the history, the newest status of each node,
/// and clients for the few live statements a detector may send (plain <c>EXPLAIN</c> only).
///
/// <para>A detector reads the past only through <see cref="History"/>, an
/// <see cref="IHistoryReader"/>; it never sees the backend behind it, and it never writes. The
/// <see cref="DetectionEngine"/> files what the detectors report.</para>
/// </summary>
public sealed class DetectionContext
{
    public required ClusterConfig Cluster { get; init; }

    public required Thresholds Thresholds { get; init; }

    public required IHistoryReader History { get; init; }

    /// <summary>
    /// The time of this detection run, in Unix milliseconds. A detector reads no other clock, so a run
    /// over the same history at the same time gives the same findings. <see cref="Monitoring.Monitor"/>
    /// sets it from its <see cref="TimeProvider"/>.
    /// </summary>
    public required long NowMs { get; init; }

    public required IReadOnlyList<NodeStatus> Nodes { get; init; }

    /// <summary>Live clients, one per node. Empty when detection runs offline (tests, reports).</summary>
    public IReadOnlyList<INodeClient> Clients { get; init; } = [];

    public long MinutesAgo(double minutes) => NowMs - (long)(minutes * 60_000);

    public long HoursAgo(double hours) => NowMs - (long)(hours * 3_600_000);

    public IEnumerable<NodeStatus> ReachableNodes => Nodes.Where(n => n.Reachable);

    /// <summary>True when every reachable node has the view, and at least one node is reachable.</summary>
    public bool AllReachableHave(Capabilities capability) =>
        ReachableNodes.Any() && ReachableNodes.All(n => (n.Capabilities & capability) == capability);

    /// <summary>A client for a reachable node, or null when detection runs offline.</summary>
    public INodeClient? AnyClient()
    {
        foreach (NodeStatus node in ReachableNodes)
            if (Clients.FirstOrDefault(c => c.Endpoint == node.Node) is { } client)
                return client;

        return null;
    }

    /// <summary>Serializes an object into a finding's evidence with the store's JSON conventions.</summary>
    public static JsonObject Evidence(object value) => JsonSerializer.SerializeToNode(value, DbaConfig.JsonOptions)!.AsObject();

    /// <summary>Formats a time as ISO-8601 UTC for evidence.</summary>
    public static string Iso(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>A rule that reads the history and reports findings.</summary>
public interface IDetector
{
    /// <summary>The detector name, stored on every finding it opens.</summary>
    string Name { get; }

    Task<DetectorResult> RunAsync(DetectionContext context, CancellationToken ct);
}

/// <summary>The outcome of one detection pass over a cluster.</summary>
public sealed class DetectionSummary
{
    public required string Cluster { get; init; }

    public int Opened { get; set; }

    public int Updated { get; set; }

    public int Reopened { get; set; }

    public int Resolved { get; set; }

    public Dictionary<string, string> Skipped { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, string> Failed { get; } = new(StringComparer.Ordinal);

    /// <summary>Ids of findings that were opened or reopened in this pass.</summary>
    public List<string> NewFindingIds { get; } = [];
}

/// <summary>
/// Runs every detector over one cluster and files their findings in the <see cref="IFindingStore"/>.
///
/// <para><b>A detector that fails or skips does not touch its findings.</b> Resolving a finding
/// because the detector could not look would tell the operator a problem went away when nobody
/// checked. Only a detector that ran and did not report a finding counts a clean run for it.</para>
///
/// <para><b>Only the collector's own pass counts clean runs.</b> <c>collect_now</c> runs the
/// detectors with <c>countCleanRuns: false</c>: it opens and refreshes findings, but resolves
/// none. Otherwise a pass from the MCP server between two collector cycles would count as a clean
/// run of its own, and a finding would resolve after fewer cycles than the threshold says.</para>
/// </summary>
public sealed class DetectionEngine
{
    private readonly IFindingStore findings;

    private readonly IReadOnlyList<IDetector> detectors;

    public DetectionEngine(IFindingStore findings, IReadOnlyList<IDetector>? detectors = null)
    {
        this.findings = findings;
        this.detectors = detectors ?? Default();
    }

    public IReadOnlyList<IDetector> Detectors => detectors;

    public static IReadOnlyList<IDetector> Default() =>
    [
        new ObservabilityDetector(),
        new MissingIndexDetector(),
        new UnusedIndexDetector(),
        new LatencyDetector(),
        new StaleStatisticsDetector(),
        new ContentionDetector(),
        new ConfigurationDetector(),
        new ResourcesDetector(),
        new WorkloadChangeDetector(),
    ];

    public async Task<DetectionSummary> RunAsync(DetectionContext context, CancellationToken ct, bool countCleanRuns = true)
    {
        DetectionSummary summary = new() { Cluster = context.Cluster.Name };

        foreach (IDetector detector in detectors)
        {
            DetectorResult result;

            try
            {
                result = await detector.RunAsync(context, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                summary.Failed[detector.Name] = ex.Message;
                continue;
            }

            if (!result.Ran)
            {
                summary.Skipped[detector.Name] = result.SkipReason ?? "skipped";
                continue;
            }

            HashSet<string> reported = new(StringComparer.Ordinal);

            foreach (Finding finding in result.Findings)
            {
                if (!reported.Add(finding.Id))
                    continue;

                switch (await findings.UpsertFindingAsync(finding, context.NowMs, ct).ConfigureAwait(false))
                {
                    case UpsertOutcome.Opened:
                        summary.Opened++;
                        summary.NewFindingIds.Add(finding.Id);
                        break;

                    case UpsertOutcome.Reopened:
                        summary.Reopened++;
                        summary.NewFindingIds.Add(finding.Id);
                        break;

                    case UpsertOutcome.Updated:
                        summary.Updated++;
                        break;
                }
            }

            if (countCleanRuns)
                summary.Resolved += await findings
                    .MarkCleanRunsAsync(context.Cluster.Name, detector.Name, reported, context.Thresholds.ResolveAfterCleanRuns, context.NowMs, ct)
                    .ConfigureAwait(false);
        }

        return summary;
    }
}
