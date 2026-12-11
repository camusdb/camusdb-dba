/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Globalization;
using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.History;

namespace CamusDB.Dba.Core.Detection.Detectors;

/// <summary>
/// Reports what keeps the agent from seeing the cluster: a node it cannot reach, a login that the
/// rule against credentials over plain http stops (<c>CADB0519</c>), a view a node
/// rejects, a diagnostic that is switched off, a slow query log that overwrites entries faster
/// than the collector reads them, and an experiment branch that its experiment did not drop.
///
/// <para>These come first because every other detector is only as good as its input. A silent
/// gap is worse than a reported one: with <c>statement_stats_enabled</c> off, "no missing index
/// found" means "not checked", and the operator must know that.</para>
/// </summary>
public sealed class ObservabilityDetector : IDetector
{
    public string Name => "observability";

    /// <summary>The settings that switch on the views the detectors depend on, and what each one unlocks.</summary>
    private static readonly (string Setting, string Unlocks)[] DiagnosticSwitches =
    [
        ("slow_query_log_enabled", "the slow query log: full scans, spills and failed statements over the threshold"),
        ("statement_stats_enabled", "statement statistics: missing-index, latency-regression, contention and workload-change detection"),
        ("index_usage_enabled", "index usage counters: unused-index detection"),
        ("engine_metrics_enabled", "engine metrics: contention and Raft health detection"),
    ];

    public async Task<DetectorResult> RunAsync(DetectionContext context, CancellationToken ct)
    {
        DetectorResult result = new();
        string cluster = context.Cluster.Name;

        foreach (NodeStatus node in context.Nodes)
        {
            if (!node.Reachable && node.Error?.StartsWith(InsecureTransport, StringComparison.Ordinal) == true)
            {
                result.Findings.Add(CredentialsRefused(context.Cluster, node));
                continue;
            }

            if (!node.Reachable)
            {
                result.Findings.Add(new Finding
                {
                    Cluster = cluster,
                    Detector = Name,
                    Category = "observability",
                    Subject = $"unreachable:{node.Node}",
                    Severity = Severity.Critical,
                    Title = $"Node {node.Node} does not answer",
                    Summary = $"The collector could not run SHOW DATABASES on {node.Node} at {DetectionContext.Iso(node.TakenAtMs)}. Nothing on this node is monitored until it answers.",
                    Evidence = DetectionContext.Evidence(new { node = node.Node, error = node.Error, at = DetectionContext.Iso(node.TakenAtMs) }),
                    NextSteps =
                    [
                        "Check the process and the HTTP port of the node (GET /health).",
                        "Check /v1/cluster/health on another node to see whether the cluster still counts this node as a member.",
                    ],
                });
                continue;
            }

            foreach ((string view, string error) in node.ViewErrors)
            {
                bool notSupported = error.Contains("Syntax error", StringComparison.OrdinalIgnoreCase)
                    || error.Contains("Expected:", StringComparison.Ordinal);
                bool denied = error.Contains("CADB0517", StringComparison.Ordinal);

                result.Findings.Add(new Finding
                {
                    Cluster = cluster,
                    Detector = Name,
                    Category = "observability",
                    Subject = $"view:{view}:{node.Node}",
                    Severity = Severity.Info,
                    Title = $"{view} is not available on {node.Node}",
                    Summary = notSupported
                        ? $"The server on {node.Node} does not have {view}. The detectors that depend on it are skipped for this node."
                        : denied
                            ? $"The agent's account may not run {view} on {node.Node}. It needs the superuser attribute."
                            : $"{view} failed on {node.Node}: {error}",
                    Evidence = DetectionContext.Evidence(new { node = node.Node, view, error }),
                    NextSteps = notSupported
                        ? ["Upgrade the node to a CamusDB version that has the view."]
                        : denied
                            ? ["Run the agent with a superuser account, or GRANT MONITOR for node stats only."]
                            : ["Run the statement by hand on the node and read the error."],
                });
            }
        }

        await AddDisabledDiagnosticsAsync(context, result, ct).ConfigureAwait(false);
        await AddSlowLogLossAsync(context, result, ct).ConfigureAwait(false);
        AddLeftoverBranches(context, result);
        await AddStatementStatsOverflowAsync(context, result, ct).ConfigureAwait(false);

        return result;
    }

    /// <summary>The code of a refusal to carry a credential over plain http, from the client or from the node.</summary>
    private const string InsecureTransport = "CADB0519";

    /// <summary>
    /// Reports a login that the transport rule stopped. The node can be up: the configuration of the
    /// collector keeps it out, so "does not answer" would send the operator to the wrong host.
    ///
    /// <para>Two sides raise <c>CADB0519</c>, and the fixes differ. <c>CamusDB.Client</c> raises it itself,
    /// before it sends anything, for plain http to another host when
    /// <see cref="ClusterConfig.AllowInsecureCredentials"/> is off. A node that requires TLS for a login
    /// raises it for any connection that reaches it as plain http, and the option does not change that.
    /// The client cannot refuse in any other case, so the configuration tells the two apart.</para>
    /// </summary>
    private Finding CredentialsRefused(ClusterConfig cluster, NodeStatus node)
    {
        bool byClient = !cluster.AllowInsecureCredentials && ClusterConfig.IsPlainHttpToAnotherHost(node.Node);
        string at = DetectionContext.Iso(node.TakenAtMs);

        return new Finding
        {
            Cluster = cluster.Name,
            Detector = Name,
            Category = "observability",
            Subject = $"credentials_refused:{node.Node}",
            Severity = Severity.Critical,
            Title = byClient
                ? $"The collector refuses to send credentials to {node.Node} over http ({InsecureTransport})"
                : $"Node {node.Node} requires TLS for a login ({InsecureTransport})",
            Summary = byClient
                ? $"CamusDB.Client refuses to send a password or a token to an endpoint that is neither https nor loopback, so the collector sent nothing to {node.Node} at {at}. The node itself can be up. Nothing on this node is monitored until the configuration changes."
                : $"{node.Node} refused the collector's login at {at}: authentication is on, and the node accepts a credential only over TLS, but the connection reached it as plain http. Nothing on this node is monitored until the collector connects over https.",
            Evidence = DetectionContext.Evidence(new
            {
                node = node.Node,
                code = InsecureTransport,
                refused_by = byClient ? "client" : "node",
                allow_insecure_credentials = cluster.AllowInsecureCredentials,
                error = node.Error,
                at,
            }),
            NextSteps = byClient
                ?
                [
                    "Give the https endpoint of the node in the cluster's nodes.",
                    "Or, when the link to the node protects the credentials (a private network, a VPN, a tunnel), set allow_insecure_credentials to true for the cluster (ClusterConfig.AllowInsecureCredentials in a host).",
                ]
                :
                [
                    "Give the https endpoint of the node in the cluster's nodes. allow_insecure_credentials does not help: it changes only the client's rule.",
                    "If a proxy ends TLS in front of the node, the node sees plain http. Connect to the node's own TLS port.",
                ],
        };
    }

    private async Task AddDisabledDiagnosticsAsync(DetectionContext context, DetectorResult result, CancellationToken ct)
    {
        IReadOnlyList<StoredVariable> variables = await context.History.VariablesAsync(context.Cluster.Name, ct: ct).ConfigureAwait(false);

        foreach ((string setting, string unlocks) in DiagnosticSwitches)
        {
            List<string> offOn = [.. variables
                .Where(v => v.Name == setting && string.Equals(v.Value, "false", StringComparison.OrdinalIgnoreCase))
                .Select(v => v.Node)];

            if (offOn.Count == 0)
                continue;

            StoredVariable sample = variables.First(v => v.Name == setting);

            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "observability",
                Subject = $"disabled:{setting}",
                Severity = Severity.Info,
                Title = $"{setting} is off on {offOn.Count} node(s)",
                Summary = $"Without {setting}, the agent cannot see {unlocks}.",
                Evidence = DetectionContext.Evidence(new { setting, nodes = offOn, mutability = sample.Mutability, scope = sample.Scope }),
                NextSteps =
                [
                    sample.Mutability == "restart"
                        ? $"Set {setting}: true in config.yml and restart the node (the setting is restart-class)."
                        : $"SET CLUSTER SETTING {setting} = true; (runtime-mutable, no restart).",
                ],
            });
        }
    }

    /// <summary>
    /// Reports a full statement-statistics table. The engine stops admitting new shapes when the
    /// table holds <c>statement_stats_max_shapes</c>, and counts each refused shape in the counter
    /// <c>statement_stats.dropped</c> (source <c>camusdb</c>). A new statement that arrives then is
    /// invisible to every detector that reads statement statistics, which is exactly when a new
    /// deploy's missing index should be caught.
    /// </summary>
    private async Task AddStatementStatsOverflowAsync(DetectionContext context, DetectorResult result, CancellationToken ct)
    {
        long from = context.MinutesAgo(context.Thresholds.RecentWindowMinutes * 4);
        IReadOnlyList<StoredVariable> variables = await context.History.VariablesAsync(context.Cluster.Name, "statement_stats_max_shapes", ct).ConfigureAwait(false);

        foreach (MetricWindow dropped in (await context.History.MetricWindowsAsync(context.Cluster.Name, "statement_stats.dropped", from, context.NowMs + 1, ct).ConfigureAwait(false))
                     .Where(m => m.Metric == "statement_stats.dropped" && m.DeltaCount > 0))
        {
            string? capacity = variables.FirstOrDefault(v => v.Node == dropped.Node)?.Value;

            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "observability",
                Subject = $"statement_stats_full:{dropped.Node}",
                Severity = Severity.Warning,
                Title = $"Statement statistics on {dropped.Node} refused {dropped.DeltaCount:N0} new statement shapes",
                Summary = $"The table holds {capacity ?? "?"} shapes and is full. Statements with a new shape are not counted, so the missing-index, latency and workload detectors cannot see them on this node.",
                Evidence = DetectionContext.Evidence(new
                {
                    node = dropped.Node,
                    window_from = DetectionContext.Iso(from),
                    shapes_refused = dropped.DeltaCount,
                    statement_stats_max_shapes = capacity,
                }),
                NextSteps =
                [
                    "Raise statement_stats_max_shapes (restart-class) in config.yml and restart the node.",
                    "Check whether the application builds SQL text with inlined values that vary in structure (for example IN lists of many sizes), which creates a new shape per variant.",
                ],
            });
        }
    }

    private async Task AddSlowLogLossAsync(DetectionContext context, DetectorResult result, CancellationToken ct)
    {
        long from = context.MinutesAgo(context.Thresholds.RecentWindowMinutes * 4);
        IReadOnlyDictionary<string, long> lost = await context.History.SlowLogLostAsync(context.Cluster.Name, from, context.NowMs + 1, ct).ConfigureAwait(false);
        IReadOnlyList<StoredVariable> variables = await context.History.VariablesAsync(context.Cluster.Name, "slow_query_log%", ct).ConfigureAwait(false);

        foreach ((string node, long count) in lost.Where(kv => kv.Value > 0))
        {
            string? threshold = variables.FirstOrDefault(v => v.Node == node && v.Name == "slow_query_log_threshold_ms")?.Value;
            string? capacity = variables.FirstOrDefault(v => v.Node == node && v.Name == "slow_query_log_max_entries")?.Value;

            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "observability",
                Subject = $"slow_log_overflow:{node}",
                Severity = Severity.Warning,
                Title = $"The slow query log on {node} overwrote {count} entries before they were read",
                Summary = $"The ring holds {capacity ?? "?"} entries and the threshold is {threshold ?? "?"} ms. Statements over the threshold arrive faster than one collection interval drains them, so the slow-query evidence for this node is a sample, not a full record.",
                Evidence = DetectionContext.Evidence(new
                {
                    node,
                    lost_entries = count,
                    window_from = DetectionContext.Iso(from),
                    slow_query_log_threshold_ms = threshold,
                    slow_query_log_max_entries = capacity,
                }),
                NextSteps =
                [
                    "Raise slow_query_log_threshold_ms (runtime) so only genuinely slow statements qualify.",
                    "Or raise slow_query_log_max_entries (restart-class), or shorten collect_interval_seconds.",
                ],
            });
        }
    }

    /// <summary>A branch older than this is not the branch of an experiment that is still running.</summary>
    public const int LeftoverBranchMinutes = 60;

    /// <summary>
    /// Reports an experiment branch that is still on the cluster an hour after its experiment
    /// started. <c>whatif_index</c> drops its branch when it ends, also after an error, but a hard
    /// kill of the MCP server leaves it there. The collector never reads such a database, so without
    /// this report nobody would see it. The agent does not drop it itself: the collector sends only
    /// SHOW statements, so the drop is an action for the operator.
    /// </summary>
    private static void AddLeftoverBranches(DetectionContext context, DetectorResult result)
    {
        foreach (string branch in context.ReachableNodes.SelectMany(n => n.ExperimentBranches).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            long? createdMs = BranchCreatedMs(branch);

            if (createdMs is { } created && context.NowMs - created < LeftoverBranchMinutes * 60_000L)
                continue;

            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = "observability",
                Category = "observability",
                Subject = $"leftover_branch:{branch}",
                Severity = Severity.Warning,
                Title = $"Experiment branch {branch} was not dropped",
                Summary = "A what-if experiment creates this copy-on-write branch and drops it when it ends. It is still on the cluster, so the experiment's process stopped before the drop. The branch keeps the index it built, and its storage, until someone drops it.",
                Evidence = DetectionContext.Evidence(new
                {
                    branch,
                    created_at = createdMs is { } ms ? DetectionContext.Iso(ms) : null,
                    nodes = context.ReachableNodes.Where(n => n.ExperimentBranches.Contains(branch)).Select(n => n.Node),
                }),
                NextSteps =
                [
                    "Confirm that no whatif_index experiment runs now.",
                    $"Recommend DROP DATABASE `{branch}` to the operator. Do not run it: the agent never changes the cluster.",
                ],
            });
        }
    }

    /// <summary>The time in a branch name that <c>BranchExperiment</c> generated (<c>prefix + yyyyMMddHHmmss + _ + 6 hex</c>).</summary>
    public static long? BranchCreatedMs(string branch)
    {
        int underscore = branch.LastIndexOf('_');

        if (underscore < 14)
            return null;

        string stamp = branch.Substring(underscore - 14, 14);

        return DateTime.TryParseExact(stamp, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime created)
            ? new DateTimeOffset(created, TimeSpan.Zero).ToUnixTimeMilliseconds()
            : null;
    }
}
