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
/// Finds configuration that is inconsistent or not in effect, from <c>SHOW VARIABLES</c> on every
/// node.
///
/// <list type="bullet">
///   <item><b>Drift.</b> A <c>cluster</c>-scope setting with different values on different nodes.
///   CamusDB marks a setting cluster-scope when a per-node disagreement changes user-visible
///   transaction behavior, so drift there is a correctness risk, not only a tuning one.</item>
///   <item><b>Pending restart.</b> A <c>restart</c>-class setting that changed after the node
///   started. <c>SHOW VARIABLES</c> shows the new value, but the node still obeys the old one. A
///   change that the collector first saw together with a restart came with that restart (an edited
///   <c>config.yml</c>, or an upgrade that changed a default), so it is in effect and not reported.</item>
///   <item><b>Risky values.</b> Automatic ANALYZE off, a slow-log threshold of 0, a non-default
///   isolation level. Each is legitimate in some deployment, so each is reported once as a
///   question for the operator, not as an error.</item>
/// </list>
/// </summary>
public sealed class ConfigurationDetector : IDetector
{
    public string Name => "configuration";

    public async Task<DetectorResult> RunAsync(DetectionContext context, CancellationToken ct)
    {
        if (!context.AllReachableHave(Capabilities.Variables))
            return DetectorResult.Skipped("SHOW VARIABLES is not available on every reachable node");

        IReadOnlyList<StoredVariable> variables = await context.History.VariablesAsync(context.Cluster.Name, ct: ct).ConfigureAwait(false);
        HashSet<string> reachable = new(context.ReachableNodes.Select(n => n.Node), StringComparer.Ordinal);
        variables = [.. variables.Where(v => reachable.Contains(v.Node))];

        DetectorResult result = new();

        AddDrift(context, result, variables);
        await AddPendingRestartsAsync(context, result, variables, ct).ConfigureAwait(false);
        AddRiskyValues(context, result, variables);

        return result;
    }

    private void AddDrift(DetectionContext context, DetectorResult result, IReadOnlyList<StoredVariable> variables)
    {
        if (ReachableCount(context) < 2)
            return;

        foreach (IGrouping<string, StoredVariable> setting in variables.Where(v => v.Scope == "cluster").GroupBy(v => v.Name))
        {
            List<IGrouping<string?, StoredVariable>> values = [.. setting.GroupBy(v => v.Value)];

            if (values.Count < 2)
                continue;

            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "configuration",
                Subject = $"drift:{setting.Key}",
                Severity = Severity.Warning,
                Title = $"Cluster-scope setting {setting.Key} differs between nodes",
                Summary = $"{values.Count} different values across {setting.Count()} nodes. CamusDB requires the fleet to agree on cluster-scope settings; a statement can behave differently depending on the node that serves it.",
                Evidence = DetectionContext.Evidence(new
                {
                    setting = setting.Key,
                    values = values.ToDictionary(g => g.Key ?? "NULL", g => g.Select(v => new { v.Node, v.Source })),
                    mutability = setting.First().Mutability,
                }),
                NextSteps =
                [
                    $"Read the 'source' of each value: a 'config' or 'env' source on one node means a local file or environment differs from the rest.",
                    $"Align with SET CLUSTER SETTING {setting.Key} = <value>; and remove the local override, or fix config.yml on the odd node.",
                ],
            });
        }
    }

    private static int ReachableCount(DetectionContext context) => context.ReachableNodes.Count();

    private async Task AddPendingRestartsAsync(DetectionContext context, DetectorResult result, IReadOnlyList<StoredVariable> variables, CancellationToken ct)
    {
        Dictionary<string, string?> mutability = variables
            .GroupBy(v => v.Name)
            .ToDictionary(g => g.Key, g => g.First().Mutability);

        IReadOnlyList<VariableChange> changes =
            await context.History.VariableChangesAsync(context.Cluster.Name, context.HoursAgo(24 * 30), context.NowMs + 1, ct).ConfigureAwait(false);

        foreach (NodeStatus node in context.ReachableNodes)
        {
            if (node.Resources?.UptimeSeconds is not { } uptime)
                continue;

            long startedMs = node.TakenAtMs - uptime * 1000;

            // The newest change of each setting that did not come together with a restart.
            List<VariableChange> pending = [];

            foreach (VariableChange change in changes
                .Where(c => c.Node == node.Node && c.ChangedMs > startedMs && mutability.GetValueOrDefault(c.Name) == "restart"))
            {
                if (pending.Exists(p => p.Name == change.Name))
                    continue;

                IReadOnlyDictionary<string, long> restarts =
                    await context.History.RestartsAsync(context.Cluster.Name, change.ChangedMs, change.ChangedMs + 1, ct).ConfigureAwait(false);

                if (restarts.GetValueOrDefault(change.Node) == 0)
                    pending.Add(change);
            }

            if (pending.Count == 0)
                continue;

            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = "configuration",
                Subject = $"pending_restart:{node.Node}",
                Severity = Severity.Warning,
                Title = $"{pending.Count} restart-class setting(s) changed on {node.Node} since it started",
                Summary = "SHOW VARIABLES reports the new values, but the component that reads them latched the old ones at startup. The node behaves as configured only after a restart.",
                Evidence = DetectionContext.Evidence(new
                {
                    node = node.Node,
                    node_started = DetectionContext.Iso(startedMs),
                    settings = pending.Select(p => new { p.Name, old_value = p.OldValue, new_value = p.NewValue, changed_at = DetectionContext.Iso(p.ChangedMs) }),
                }),
                NextSteps = ["Plan a rolling restart of the node, or revert the change with RESET CLUSTER SETTING if it was a mistake."],
            });
        }
    }

    private void AddRiskyValues(DetectionContext context, DetectorResult result, IReadOnlyList<StoredVariable> variables)
    {
        void Check(string setting, Func<string?, bool> risky, Severity severity, string category, string title, string summary, string[] nextSteps)
        {
            List<StoredVariable> hits = [.. variables.Where(v => v.Name == setting && risky(v.Value))];

            if (hits.Count == 0)
                return;

            result.Findings.Add(new Finding
            {
                Cluster = context.Cluster.Name,
                Detector = Name,
                Category = category,
                Subject = $"value:{setting}",
                Severity = severity,
                Title = title,
                Summary = summary,
                Evidence = DetectionContext.Evidence(new
                {
                    setting,
                    nodes = hits.Select(h => new { h.Node, h.Value, h.Default, h.Source }),
                }),
                NextSteps = [.. nextSteps],
            });
        }

        Check("auto_analyze_enabled", v => v == "false", Severity.Warning, "statistics",
            "Automatic ANALYZE is off",
            "Statistics refresh only when someone runs ANALYZE by hand. As tables change, the optimizer prices plans from data that no longer exists, which shows up later as plan regressions and missed indexes.",
            ["SET CLUSTER SETTING auto_analyze_enabled = true; (the job is throttled and lock-free), or schedule ANALYZE for the tables that change."]);

        Check("slow_query_log_threshold_ms", v => v == "0", Severity.Info, "observability",
            "The slow query log records every statement",
            "A threshold of 0 records fast statements too. On a busy node the ring turns over in seconds and evicts the slow statement the log exists to keep.",
            ["SET CLUSTER SETTING slow_query_log_threshold_ms = 1000; (runtime) unless a reproduction on an idle node needs 0."]);

        Check("default_isolation_level", v => v is not null && v != "serializable", Severity.Info, "configuration",
            "The default isolation level is not serializable",
            "Transactions that do not state an isolation level run with weaker guarantees than CamusDB's default. That trades anomalies for fewer conflicts; the application owner must know it.",
            ["Confirm with the application owner that read committed is intended for every transaction that does not set its own level."]);
    }
}
