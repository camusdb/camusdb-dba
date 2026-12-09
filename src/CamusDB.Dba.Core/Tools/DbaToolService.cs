/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text.Json;
using System.Text.Json.Nodes;
using CamusDB.Dba.Core.Analysis;
using CamusDB.Dba.Core.Client;
using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.Experiments;
using CamusDB.Dba.Core.History;
using CamusDB.Dba.Core.Monitoring;
using CamusDB.Dba.Core.Safety;
using Monitor = CamusDB.Dba.Core.Monitoring.Monitor;

namespace CamusDB.Dba.Core.Tools;

/// <summary>
/// What the tools of the DBA agent do, with no tool protocol. The MCP server of the command-line
/// program calls it, and a host application calls it from its own agent runtime. Both then give the
/// coding agent the same answers.
///
/// <para><b>No method writes to a production database.</b> Live methods send only statements that
/// pass <see cref="StatementGuard.RequireReadOnly"/>, or <see cref="StatementGuard.RequireMetadataOnly"/>
/// when <see cref="DiagnosticsConfig.AllowSelect"/> is false. The one exception,
/// <see cref="WhatIfIndexAsync"/>, writes to a throwaway branch, is off unless the operator enables it,
/// and drops the branch when it ends. The methods that write — <see cref="RecordRecommendationAsync"/>,
/// <see cref="UpdateFindingStatusAsync"/>, <see cref="CollectNowAsync"/> — write the agent's own stores,
/// never the cluster.</para>
///
/// <para><b>History methods answer from the store; live methods ask a node.</b> The history methods are
/// cheap and are what the agent should reach for first. A live method costs the node a statement.</para>
///
/// <para>Every result is JSON text with snake_case keys, the same shape as the findings' evidence. A
/// method reports a bad request with an exception. <see cref="IsActionable"/> says which messages the
/// agent can act on.</para>
/// </summary>
public sealed class DbaToolService
{
    /// <summary>What <c>run_diagnostic_query</c> accepts, for the tool description, when a SELECT is allowed.</summary>
    public const string DiagnosticQueryDescription = "Run one read-only statement (SELECT, SHOW, DESCRIBE, EXPLAIN) on a live node, for example SHOW STATISTICS FOR t, SHOW CREATE TABLE t, SHOW INDEXES FROM t, SHOW TRIGGERS ON t, SHOW CLUSTER QUERIES, SHOW CLUSTER TRANSACTIONS, SHOW PARTITIONS, SHOW RANGES FROM TABLE t. Writes, locking reads, sequence calls and EXPLAIN (ANALYZE) are refused. A SELECT runs on production: keep it small.";

    /// <summary>The same when <see cref="DiagnosticsConfig.AllowSelect"/> is false.</summary>
    public const string MetadataQueryDescription = "Run one metadata statement (SHOW, DESCRIBE, plain EXPLAIN) on a live node, for example SHOW STATISTICS FOR t, SHOW CREATE TABLE t, SHOW INDEXES FROM t, SHOW TRIGGERS ON t, SHOW CLUSTER QUERIES, SHOW CLUSTER TRANSACTIONS, SHOW PARTITIONS, SHOW RANGES FROM TABLE t. The operator turned off reads of application rows: a SELECT, an EXPLAIN of a statement with a nested query, EXPLAIN (ANALYZE) and all writes are refused.";

    private readonly DbaConfig config;

    private readonly DbaBackends backends;

    private readonly IHistoryReader history;

    private readonly IFindingStore findings;

    private readonly INodeClientFactory clients;

    private readonly TimeProvider time;

    /// <param name="config">The clusters, the thresholds and the limits of the live tools.</param>
    /// <param name="backends">The stores that the methods read and write.</param>
    /// <param name="clients">Builds the node clients of the live methods.</param>
    /// <param name="time">The end of each "last N minutes" window. The system clock when null.</param>
    public DbaToolService(DbaConfig config, DbaBackends backends, INodeClientFactory clients, TimeProvider? time = null)
    {
        this.config = config;
        this.backends = backends;
        history = backends.History;
        findings = backends.Findings;
        this.clients = clients;
        this.time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// True for an error that the agent can act on: a refused statement, a bad argument, a CamusDB
    /// error code or a node that does not answer. Give its message to the agent. Any other exception is
    /// a bug or a fault of a store, and its message can carry details the agent should not depend on.
    /// </summary>
    public static bool IsActionable(Exception ex) =>
        ex is StatementRefusedException or ArgumentException or FormatException or CamusDB.Client.CamusException or HttpRequestException;

    /// <summary>The description of <c>run_diagnostic_query</c> that is true for <paramref name="config"/>.</summary>
    public static string DescribeDiagnosticQuery(DbaConfig config) =>
        config.Diagnostics.AllowSelect ? DiagnosticQueryDescription : MetadataQueryDescription;

    private static string Json(object value) => JsonSerializer.Serialize(value, DbaConfig.JsonOptions);

    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    private static string Iso(long ms) => DetectionContext.Iso(ms);

    private async Task<INodeClient> NodeAsync(ClusterConfig cluster, string? node, CancellationToken ct)
    {
        IReadOnlyList<INodeClient> nodes = clients.Create(cluster);

        if (node is null)
        {
            // Prefer a node that answered in the newest snapshot.
            IReadOnlyList<NodeStatus> status = await history.LatestNodeStatusAsync(cluster.Name, ct).ConfigureAwait(false);
            HashSet<string> reachable = new(status.Where(n => n.Reachable).Select(n => n.Node), StringComparer.Ordinal);
            return nodes.FirstOrDefault(n => reachable.Contains(n.Endpoint)) ?? nodes[0];
        }

        return nodes.FirstOrDefault(n => n.Endpoint == node)
            ?? throw new ArgumentException($"'{node}' is not a node of cluster '{cluster.Name}'. Nodes: {string.Join(", ", cluster.Nodes)}.");
    }

    // ---------------------------------------------------------------------------------------------
    // Findings and recommendations
    // ---------------------------------------------------------------------------------------------

    /// <summary>The tool <c>list_findings</c>: findings, most severe and most recent first.</summary>
    public async Task<string> ListFindingsAsync(
        string? cluster = null,
        string status = "open",
        string? minSeverity = null,
        int limit = 50,
        CancellationToken ct = default)
    {
        FindingStatus? s = status == "all" ? null : Enum.Parse<FindingStatus>(status, ignoreCase: true);
        Severity? sev = minSeverity is null ? null : Enum.Parse<Severity>(minSeverity, ignoreCase: true);
        string? clusterName = cluster ?? (config.Clusters.Count == 1 ? config.Clusters[0].Name : null);

        List<object> result = [];

        foreach (StoredFinding f in await findings.ListFindingsAsync(clusterName, s, sev, limit, ct).ConfigureAwait(false))
        {
            int recommendations = (await findings.ListRecommendationsAsync(f.Id, ct: ct).ConfigureAwait(false)).Count;

            result.Add(new
            {
                f.Id,
                f.Cluster,
                f.Detector,
                f.Category,
                severity = f.Severity.ToString().ToLowerInvariant(),
                status = f.Status.ToString().ToLowerInvariant(),
                f.Title,
                first_seen = Iso(f.FirstSeenMs),
                last_seen = Iso(f.LastSeenMs),
                f.Occurrences,
                last_agent_run = f.LastAgentRunMs is { } a ? Iso(a) : null,
                recommendations,
            });
        }

        return Json(result);
    }

    /// <summary>The tool <c>get_finding</c>: one finding with its evidence, its next steps and its recommendations.</summary>
    public async Task<string> GetFindingAsync(string id, CancellationToken ct = default)
    {
        StoredFinding f = await findings.GetFindingAsync(id, ct).ConfigureAwait(false) ?? throw new ArgumentException($"No finding with id '{id}'.");

        return Json(new
        {
            f.Id,
            f.Cluster,
            f.Detector,
            f.Category,
            f.Subject,
            severity = f.Severity.ToString().ToLowerInvariant(),
            status = f.Status.ToString().ToLowerInvariant(),
            f.Title,
            f.Summary,
            evidence = JsonNode.Parse(f.EvidenceJson),
            next_steps = f.NextSteps,
            first_seen = Iso(f.FirstSeenMs),
            last_seen = Iso(f.LastSeenMs),
            f.Occurrences,
            f.Note,
            recommendations = await findings.ListRecommendationsAsync(f.Id, ct: ct).ConfigureAwait(false),
        });
    }

    /// <summary>The tool <c>update_finding_status</c>: acknowledges, suppresses or reopens a finding.</summary>
    public async Task<string> UpdateFindingStatusAsync(
        string id,
        string status,
        string note,
        CancellationToken ct = default)
    {
        FindingStatus s = Enum.Parse<FindingStatus>(status, ignoreCase: true);

        if (s == FindingStatus.Resolved)
            throw new ArgumentException("Findings resolve on their own when the detector stops seeing them.");

        return await findings.SetFindingStatusAsync(id, s, note, ct).ConfigureAwait(false)
            ? Json(new { id, status = s.ToString().ToLowerInvariant() })
            : throw new ArgumentException($"No finding with id '{id}'.");
    }

    /// <summary>The tool <c>record_recommendation</c>: stores a recommendation for an operator to review. Applies nothing.</summary>
    public async Task<string> RecordRecommendationAsync(
        string findingId,
        string summary,
        string diagnosis,
        IReadOnlyList<RecommendedAction> actions,
        string evidence,
        string risk,
        string verification,
        string confidence,
        string author = "agent",
        CancellationToken ct = default)
    {
        if (actions.Count == 0)
            throw new ArgumentException("A recommendation needs at least one action. To record that no action is needed, use update_finding_status with a note.");

        long id = await findings.AddRecommendationAsync(
            findingId, author, summary, diagnosis, actions, evidence, risk, verification, confidence.ToLowerInvariant(), Now, ct).ConfigureAwait(false);

        return Json(new { recommendation_id = id, finding_id = findingId, status = "proposed" });
    }

    /// <summary>The tool <c>list_recommendations</c>: recommendations, newest first.</summary>
    public async Task<string> ListRecommendationsAsync(string? findingId = null, string? cluster = null, int limit = 50, CancellationToken ct = default) =>
        Json(await findings.ListRecommendationsAsync(findingId, cluster, limit, ct).ConfigureAwait(false));

    // ---------------------------------------------------------------------------------------------
    // History
    // ---------------------------------------------------------------------------------------------

    /// <summary>The tool <c>cluster_overview</c>: the newest state of every node, and how much history exists.</summary>
    public async Task<string> ClusterOverviewAsync(string? cluster = null, CancellationToken ct = default)
    {
        ClusterConfig c = config.GetCluster(cluster);
        long now = Now;
        IReadOnlyDictionary<string, long> restarts = await history.RestartsAsync(c.Name, now - 86_400_000, now + 1, ct).ConfigureAwait(false);

        return Json(new
        {
            cluster = c.Name,
            history_since = await history.HistoryStartMsAsync(c.Name, ct).ConfigureAwait(false) is { } first ? Iso(first) : null,
            nodes = (await history.LatestNodeStatusAsync(c.Name, ct).ConfigureAwait(false)).Select(n => new
            {
                n.Node,
                at = Iso(n.TakenAtMs),
                n.Reachable,
                n.Error,
                capabilities = n.Capabilities.ToString(),
                view_errors = n.ViewErrors,
                resources = n.Resources,
                restarts_last_24h = restarts.GetValueOrDefault(n.Node),
                running_over_1s = n.RunningQueries,
                open_transactions_over_1s = n.OpenTransactions,
                partitions = n.Capabilities.HasFlag(Capabilities.Partitions)
                    ? new
                    {
                        total = n.Partitions.Count,
                        led_by_this_node = n.Partitions.Count(p => p.LeaderIsLocal),
                        awaiting_placement = n.Partitions.Count(p => p.AwaitingPlacement),
                        // Only the leader measures its followers, so null means that no follower reported here.
                        max_follower_lag = n.Partitions.Max(p => p.MaxFollowerLag),
                        stalled_followers = n.Partitions.Sum(p => p.StalledFollowers ?? 0),
                        busiest = n.Partitions.Where(p => p.LeaderIsLocal).OrderByDescending(p => p.LogOpsPerSec ?? 0).Take(5),
                    }
                    : null,
            }),
            open_findings = (await findings.ListFindingsAsync(c.Name, FindingStatus.Open, null, 500, ct).ConfigureAwait(false))
                .GroupBy(f => f.Severity.ToString().ToLowerInvariant())
                .ToDictionary(g => g.Key, g => g.Count()),
            setting_changes_last_24h = (await history.VariableChangesAsync(c.Name, now - 86_400_000, now + 1, ct).ConfigureAwait(false))
                .Select(v => new { v.Node, v.Name, old_value = v.OldValue, new_value = v.NewValue, changed_at = Iso(v.ChangedMs) }),
        });
    }

    /// <summary>The tool <c>top_statements</c>: statement shapes summed over every node in a window, ranked.</summary>
    public async Task<string> TopStatementsAsync(
        string? cluster = null,
        int windowMinutes = 60,
        string orderBy = "total_ms",
        string? database = null,
        int limit = 20,
        CancellationToken ct = default)
    {
        ClusterConfig c = config.GetCluster(cluster);
        long now = Now;
        IReadOnlyList<StatementWindow> windows = await history
            .StatementWindowsAsync(c.Name, now - windowMinutes * 60_000L, now + 1, database, ct).ConfigureAwait(false);
        double total = Math.Max(1, windows.Sum(w => w.TotalMs));

        Func<StatementWindow, double> key = orderBy switch
        {
            "mean_ms" => w => w.MeanMs,
            "calls" => w => w.Calls,
            "rows_read" => w => w.RowsRead,
            "read_amplification" => w => w.ReadAmplification,
            "retries" => w => w.Retries,
            "errors" => w => w.Errors,
            "plan_changes" => w => w.PlanChanges,
            _ => w => w.TotalMs,
        };

        return Json(new
        {
            window_from = Iso(now - windowMinutes * 60_000L),
            window_to = Iso(now),
            statements = windows.OrderByDescending(key).Take(limit).Select(w => new
            {
                w.Database,
                w.ShapeId,
                w.Kind,
                w.SampleSql,
                w.Calls,
                share_of_time = Math.Round(w.TotalMs / total, 4),
                total_ms = Math.Round(w.TotalMs, 1),
                mean_ms = Math.Round(w.MeanMs, 2),
                stddev_ms = Math.Round(w.StddevMs, 2),
                max_ms = Math.Round(w.MaxMs, 1),
                w.RowsRead,
                w.RowsReturned,
                read_amplification = Math.Round(w.ReadAmplification, 1),
                full_scan_share = Math.Round(w.FullScanShare, 3),
                w.Spills,
                w.Errors,
                w.Retries,
                w.PlanChanges,
                w.Nodes,
            }),
        });
    }

    /// <summary>The tool <c>statement_history</c>: one statement shape over time in buckets.</summary>
    public async Task<string> StatementHistoryAsync(
        string database,
        string shapeId,
        string? cluster = null,
        int hours = 24,
        int bucketMinutes = 15,
        CancellationToken ct = default)
    {
        ClusterConfig c = config.GetCluster(cluster);
        long now = Now;

        return Json((await history
            .StatementSeriesAsync(c.Name, database, shapeId, now - hours * 3_600_000L, now + 1, bucketMinutes * 60_000L, ct).ConfigureAwait(false))
            .Select(b => new
            {
                bucket = Iso(b.BucketMs),
                calls = b.Calls,
                mean_ms = b.Calls > 0 ? Math.Round(b.TotalMs / b.Calls, 2) : 0,
                rows_read_per_call = b.Calls > 0 ? Math.Round((double)b.RowsRead / b.Calls, 1) : 0,
                full_scans = b.FullScans,
                plan_changes = b.PlanChanges,
            }));
    }

    /// <summary>The tool <c>slow_queries</c>: slow-log entries of every node, newest first or grouped by fingerprint.</summary>
    public async Task<string> SlowQueriesAsync(
        string? cluster = null,
        int minutes = 60,
        string? database = null,
        string? fingerprint = null,
        bool group = true,
        int limit = 50,
        CancellationToken ct = default)
    {
        ClusterConfig c = config.GetCluster(cluster);
        long now = Now;

        var rows = (await history.SlowQueriesAsync(c.Name, now - minutes * 60_000L, now + 1, ct: ct).ConfigureAwait(false))
            .Where(x => (database is null || x.Row.Database == database) && (fingerprint is null || x.Row.Fingerprint == fingerprint))
            .ToList();

        if (!group)
            return Json(rows.Take(limit).Select(x => new { node = x.Node, x.Row, started_at = Iso(x.Row.StartedAtMs) }));

        return Json(rows
            .GroupBy(x => (x.Row.Database, x.Row.Fingerprint))
            .Select(g => new
            {
                database = g.Key.Database,
                fingerprint = g.Key.Fingerprint,
                normalized = SqlFingerprint.Normalize(g.First().Row.Sql),
                sample_sql = g.First().Row.Sql,
                count = g.Count(),
                nodes = g.Select(x => x.Node).Distinct(),
                total_ms = Math.Round(g.Sum(x => x.Row.DurationMs), 1),
                max_ms = Math.Round(g.Max(x => x.Row.DurationMs), 1),
                rows_read = g.Sum(x => x.Row.RowsRead),
                rows_returned = g.Sum(x => x.Row.RowsReturned),
                full_scans = g.Count(x => x.Row.FullScan),
                spills = g.Count(x => x.Row.Spilled),
                outcomes = g.GroupBy(x => x.Row.Outcome).ToDictionary(o => o.Key, o => o.Count()),
                error_codes = g.Where(x => x.Row.ErrorCode is not null).GroupBy(x => x.Row.ErrorCode!).ToDictionary(o => o.Key, o => o.Count()),
                last = Iso(g.Max(x => x.Row.StartedAtMs)),
            })
            .OrderByDescending(x => x.total_ms)
            .Take(limit));
    }

    /// <summary>The tool <c>index_usage</c>: reads and writes of every index of a database in a window.</summary>
    public async Task<string> IndexUsageAsync(
        string database,
        string? table = null,
        string? cluster = null,
        int days = 7,
        CancellationToken ct = default)
    {
        ClusterConfig c = config.GetCluster(cluster);
        long now = Now;
        long from = now - days * 86_400_000L;

        return Json(new
        {
            window_from = Iso(from),
            window_to = Iso(now),
            indexes = (await history.IndexWindowsAsync(c.Name, from, now + 1, database, ct).ConfigureAwait(false))
                .Where(i => table is null || string.Equals(i.Table, table, StringComparison.OrdinalIgnoreCase))
                .OrderBy(i => i.Table).ThenBy(i => i.Index)
                .Select(i => new
                {
                    i.Table,
                    i.Index,
                    i.Unique,
                    i.Reads,
                    i.ConstraintReads,
                    i.EntriesRead,
                    i.Writes,
                    observed_since = Iso(i.ObservedSinceMs),
                    watched_for_whole_window = i.ObservedSinceMs <= from,
                    last_read_at = i.LastReadMs is { } lr ? Iso(lr) : null,
                    nodes_reporting = i.Nodes,
                    counter_resets = i.Resets,
                }),
        });
    }

    /// <summary>The tool <c>settings</c>: the settings of every node, with drift marked, and the changes of the last seven days.</summary>
    public async Task<string> SettingsAsync(
        string? like = null,
        bool onlyChanged = false,
        string? cluster = null,
        CancellationToken ct = default)
    {
        ClusterConfig c = config.GetCluster(cluster);
        long now = Now;

        var settings = (await history.VariablesAsync(c.Name, like, ct).ConfigureAwait(false))
            .GroupBy(v => v.Name)
            .Select(g => new
            {
                name = g.Key,
                values = g.ToDictionary(v => v.Node, v => v.Value),
                @default = g.First().Default,
                sources = g.Select(v => v.Source).Distinct(),
                mutability = g.First().Mutability,
                scope = g.First().Scope,
                drift = g.Select(v => v.Value).Distinct().Count() > 1,
                changed_from_default = g.Any(v => v.Value != v.Default),
            })
            .Where(s => !onlyChanged || s.drift || s.changed_from_default);

        return Json(new
        {
            settings,
            changes_last_7d = (await history.VariableChangesAsync(c.Name, now - 7 * 86_400_000L, now + 1, ct).ConfigureAwait(false))
                .Where(v => like is null || v.Name.Contains(like.Trim('%'), StringComparison.Ordinal))
                .Select(v => new { v.Node, v.Name, old_value = v.OldValue, new_value = v.NewValue, changed_at = Iso(v.ChangedMs) }),
        });
    }

    /// <summary>The tool <c>engine_metrics</c>: engine metric series per node over a window.</summary>
    public async Task<string> EngineMetricsAsync(
        string prefix,
        int minutes = 15,
        string? cluster = null,
        CancellationToken ct = default)
    {
        ClusterConfig c = config.GetCluster(cluster);
        long now = Now;

        return Json((await history.MetricWindowsAsync(c.Name, prefix, now - minutes * 60_000L, now + 1, ct).ConfigureAwait(false))
            .OrderBy(m => m.Metric).ThenBy(m => m.Node)
            .Select(m => new
            {
                m.Node,
                m.Metric,
                m.Tags,
                m.Kind,
                change_count = m.Kind == "gauge" ? (double?)null : m.DeltaCount,
                change_total = m.Kind == "gauge" ? (double?)null : m.DeltaTotal,
                window_mean = m.Kind == "histogram" && m.DeltaCount > 0 ? Math.Round(m.DeltaTotal / m.DeltaCount, 3) : (double?)null,
                max_since_start = m.Max,
                first = m.First,
                last = m.Last,
            }));
    }

    // ---------------------------------------------------------------------------------------------
    // Live, read-only
    // ---------------------------------------------------------------------------------------------

    /// <summary>The tool <c>explain_query</c>: plain EXPLAIN of a query on a live node.</summary>
    public async Task<string> ExplainQueryAsync(
        string database,
        string sql,
        string? cluster = null,
        string? node = null,
        CancellationToken ct = default)
    {
        string statement = StatementGuard.RequireReadOnly(sql);

        // Checked again with the keyword, because the placeholder rule applies to EXPLAIN only.
        if (!statement.StartsWith("EXPLAIN", StringComparison.OrdinalIgnoreCase))
            statement = StatementGuard.RequireReadOnly("EXPLAIN " + statement);

        if (!config.Diagnostics.AllowSelect)
            statement = StatementGuard.RequireMetadataOnly(statement);

        ClusterConfig c = config.GetCluster(cluster);
        INodeClient client = await NodeAsync(c, node, ct).ConfigureAwait(false);
        SqlResult result = await client.QueryAsync(database, statement, 500, ct).ConfigureAwait(false);
        ExplainPlan plan = ExplainPlan.From(result);

        return Json(new
        {
            plan = result.Rows.Select(r => r.Values),
            full_scan_tables = plan.FullScanTables,
            indexes_used = plan.IndexesUsed,
            residual_filters = plan.Filters,
            sorts_in_memory = plan.HasSort,
            candidate_indexes = plan.CandidateIndexes(),
        });
    }

    /// <summary>The tool <c>run_diagnostic_query</c>: one read-only statement on a live node.</summary>
    public async Task<string> RunDiagnosticQueryAsync(
        string sql,
        string? database = null,
        string? cluster = null,
        string? node = null,
        int maxRows = 200,
        CancellationToken ct = default)
    {
        string statement = config.Diagnostics.AllowSelect ? StatementGuard.RequireReadOnly(sql) : StatementGuard.RequireMetadataOnly(sql);
        ClusterConfig c = config.GetCluster(cluster);
        INodeClient client = await NodeAsync(c, node, ct).ConfigureAwait(false);
        SqlResult result = await client.QueryAsync(database, statement, Math.Clamp(maxRows, 1, 2000), ct).ConfigureAwait(false);

        return Json(new
        {
            node = client.Endpoint,
            columns = result.Columns,
            rows = result.Rows.Select(r => r.Values),
            truncated = result.Truncated,
        });
    }

    /// <summary>The tool <c>whatif_index</c>: measures a candidate index on a branch that it drops. Off unless the configuration allows it.</summary>
    public async Task<string> WhatIfIndexAsync(
        string database,
        string sql,
        IReadOnlyList<string> createIndexStatements,
        bool analyze = true,
        int runs = 3,
        string? cluster = null,
        CancellationToken ct = default)
    {
        ClusterConfig c = config.GetCluster(cluster);
        ExperimentResult result = await new BranchExperiment(config, time)
            .RunAsync(await NodeAsync(c, null, ct).ConfigureAwait(false), database, sql, createIndexStatements, analyze, runs, ct)
            .ConfigureAwait(false);

        return Json(new
        {
            result,
            rows_read_reduction = result.RowsReadBefore > 0 ? Math.Round(1 - (double)result.RowsReadAfter / result.RowsReadBefore, 4) : (double?)null,
            speedup = result.MedianBeforeMs is { } b && result.MedianAfterMs is { } a && a > 0 ? Math.Round(b / a, 2) : (double?)null,
        });
    }

    /// <summary>The tool <c>collect_now</c>: takes a snapshot now, stores it and runs the detectors. Starts no coding agent.</summary>
    public async Task<string> CollectNowAsync(
        string? cluster = null,
        bool includeTableStats = false,
        CancellationToken ct = default)
    {
        ClusterConfig c = config.GetCluster(cluster);
        Monitor monitor = new(config, backends, clients, time: time);
        CycleResult result = await monitor.RunClusterAsync(c, includeTableStats, runAgent: false, log: null, ct).ConfigureAwait(false);

        return Json(new { summary = Monitor.Describe(result), result.Detection });
    }
}
