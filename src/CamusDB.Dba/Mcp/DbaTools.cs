/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using CamusDB.Dba.Core.Analysis;
using CamusDB.Dba.Core.Client;
using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.Experiments;
using CamusDB.Dba.Core.Monitoring;
using CamusDB.Dba.Core.Safety;
using CamusDB.Dba.Core.History;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace CamusDB.Dba.Mcp;

/// <summary>
/// The MCP tools the coding agent (Claude Code or Codex) uses to diagnose CamusDB.
///
/// <para><b>No tool writes to a production database.</b> Live tools send only statements that
/// pass <see cref="StatementGuard.RequireReadOnly"/>; the one exception, <c>whatif_index</c>,
/// writes to a throwaway branch, is off unless the operator enables it, and drops the branch when
/// it ends. The tools that write — <c>record_recommendation</c>, <c>update_finding_status</c>,
/// <c>collect_now</c> — write the agent's own history file, never the cluster.</para>
///
/// <para><b>History tools answer from the store; live tools ask a node.</b> The history tools are
/// cheap and are what the agent should reach for first. A live tool costs the node a statement.</para>
///
/// <para>Every result is JSON text with snake_case keys, the same shape as the findings' evidence.</para>
/// </summary>
[McpServerToolType]
public sealed class DbaTools
{
    private readonly DbaConfig config;

    private readonly DbaBackends backends;

    private readonly IHistoryReader history;

    private readonly IFindingStore findings;

    private readonly INodeClientFactory clients;

    public DbaTools(DbaConfig config, DbaBackends backends, INodeClientFactory clients)
    {
        this.config = config;
        this.backends = backends;
        history = backends.History;
        findings = backends.Findings;
        this.clients = clients;
    }

    /// <summary>
    /// Runs a tool body and turns the errors the agent can act on — a refused statement, a bad
    /// argument, a CamusDB error code — into an <see cref="McpException"/>, whose message the SDK
    /// passes to the client. Any other exception stays an opaque "error occurred": it is a bug in
    /// this server, and its message may carry details the agent should not depend on.
    /// </summary>
    private static string Safe(Func<string> body)
    {
        try
        {
            return body();
        }
        catch (Exception ex) when (IsActionable(ex))
        {
            throw new McpException(ex.Message, ex);
        }
    }

    /// <inheritdoc cref="Safe"/>
    private static async Task<string> SafeAsync(Func<Task<string>> body)
    {
        try
        {
            return await body().ConfigureAwait(false);
        }
        catch (Exception ex) when (IsActionable(ex))
        {
            throw new McpException(ex.Message, ex);
        }
    }

    private static bool IsActionable(Exception ex) =>
        ex is StatementRefusedException or ArgumentException or FormatException or CamusDB.Client.CamusException or HttpRequestException;

    private static string Json(object value) => JsonSerializer.Serialize(value, DbaConfig.JsonOptions);

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string Iso(long ms) => DetectionContext.Iso(ms);

    private INodeClient Node(ClusterConfig cluster, string? node)
    {
        IReadOnlyList<INodeClient> nodes = clients.Create(cluster);

        if (node is null)
        {
            // Prefer a node that answered in the newest snapshot.
            HashSet<string> reachable = new(history.LatestNodeStatus(cluster.Name).Where(n => n.Reachable).Select(n => n.Node), StringComparer.Ordinal);
            return nodes.FirstOrDefault(n => reachable.Contains(n.Endpoint)) ?? nodes[0];
        }

        return nodes.FirstOrDefault(n => n.Endpoint == node)
            ?? throw new ArgumentException($"'{node}' is not a node of cluster '{cluster.Name}'. Nodes: {string.Join(", ", cluster.Nodes)}.");
    }

    // ---------------------------------------------------------------------------------------------
    // Findings and recommendations
    // ---------------------------------------------------------------------------------------------

    [McpServerTool(Name = "list_findings", ReadOnly = true, Destructive = false)]
    [Description("List findings the detectors opened, most severe and most recent first. Start every diagnosis here.")]
    public string ListFindings(
        [Description("Cluster name; omit when the configuration has one cluster.")] string? cluster = null,
        [Description("open, acknowledged, resolved, suppressed, or 'all'. Default open.")] string status = "open",
        [Description("info, warning or critical: the lowest severity to list.")] string? min_severity = null,
        [Description("Maximum findings to return.")] int limit = 50)
        => Safe(() =>
        {
            FindingStatus? s = status == "all" ? null : Enum.Parse<FindingStatus>(status, ignoreCase: true);
            Severity? sev = min_severity is null ? null : Enum.Parse<Severity>(min_severity, ignoreCase: true);
            string? clusterName = cluster ?? (config.Clusters.Count == 1 ? config.Clusters[0].Name : null);

            return Json(findings.ListFindings(clusterName, s, sev, limit).Select(f => new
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
                recommendations = findings.ListRecommendations(f.Id).Count,
            }));
        });

    [McpServerTool(Name = "get_finding", ReadOnly = true, Destructive = false)]
    [Description("Get one finding with its full evidence, the detector's suggested next steps, and the recommendations already recorded for it.")]
    public string GetFinding([Description("Finding id from list_findings.")] string id)
        => Safe(() =>
        {
            StoredFinding f = findings.GetFinding(id) ?? throw new ArgumentException($"No finding with id '{id}'.");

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
                recommendations = findings.ListRecommendations(f.Id),
            });
        });

    [McpServerTool(Name = "update_finding_status", ReadOnly = false, Destructive = false)]
    [Description("Acknowledge, suppress or reopen a finding in the agent's history (not in the database). Use 'suppressed' only when the evidence shows it is not a problem, and say why in the note.")]
    public string UpdateFindingStatus(
        [Description("Finding id.")] string id,
        [Description("open, acknowledged or suppressed.")] string status,
        [Description("Why. Shown to the operator.")] string note)
        => Safe(() =>
        {
            FindingStatus s = Enum.Parse<FindingStatus>(status, ignoreCase: true);

            if (s == FindingStatus.Resolved)
                throw new ArgumentException("Findings resolve on their own when the detector stops seeing them.");

            return findings.SetFindingStatus(id, s, note) ? Json(new { id, status = s.ToString().ToLowerInvariant() }) : throw new ArgumentException($"No finding with id '{id}'.");
        });

    /// <summary>One action of a recommendation, as the agent sends it.</summary>
    public sealed class ActionInput
    {
        [Description("What the action does and why, in one or two sentences.")]
        public string Description { get; set; } = "";

        [Description("The exact SQL an operator would run, or null for a non-SQL action (application change, config change).")]
        public string? Sql { get; set; }

        [Description("How to undo the action, as SQL or as steps. Required for any DDL.")]
        public string? Rollback { get; set; }
    }

    [McpServerTool(Name = "record_recommendation", ReadOnly = false, Destructive = false)]
    [Description("Record the remediation you recommend for a finding. It is stored for an operator to review; nothing is applied. Every number in 'evidence' must come from a tool result.")]
    public string RecordRecommendation(
        [Description("Finding id.")] string finding_id,
        [Description("One-sentence recommendation.")] string summary,
        [Description("The root cause as you established it, and how you established it.")] string diagnosis,
        [Description("Ordered actions. Each has a description, the exact SQL when there is one, and the rollback.")] ActionInput[] actions,
        [Description("The measurements that support the diagnosis, each with its source tool and window.")] string evidence,
        [Description("What can go wrong when the actions are applied (locks, backfill load, write cost, behavior change).")] string risk,
        [Description("How the operator confirms the fix worked: which tool, which number, which threshold.")] string verification,
        [Description("high, medium or low, with the reason in diagnosis.")] string confidence,
        [Description("Who recommends it, for example claude-code or codex.")] string author = "agent")
        => Safe(() =>
        {
            if (actions.Length == 0)
                throw new ArgumentException("A recommendation needs at least one action. To record that no action is needed, use update_finding_status with a note.");

            long id = findings.AddRecommendation(
                finding_id, author, summary, diagnosis,
                [.. actions.Select(a => new RecommendedAction(a.Description, a.Sql, a.Rollback))],
                evidence, risk, verification, confidence.ToLowerInvariant(), Now);

            return Json(new { recommendation_id = id, finding_id, status = "proposed" });
        });

    [McpServerTool(Name = "list_recommendations", ReadOnly = true, Destructive = false)]
    [Description("List recorded recommendations, newest first.")]
    public string ListRecommendations(
        [Description("Only this finding's recommendations.")] string? finding_id = null,
        [Description("Cluster name.")] string? cluster = null,
        int limit = 50)
        => Safe(() => Json(findings.ListRecommendations(finding_id, cluster, limit)));

    // ---------------------------------------------------------------------------------------------
    // History
    // ---------------------------------------------------------------------------------------------

    [McpServerTool(Name = "cluster_overview", ReadOnly = true, Destructive = false)]
    [Description("The newest state of every node: reachability, which diagnostic views it has, resources, long-running statements, open explicit transactions (idle ones included), Raft partitions, restarts, and how much history the agent holds.")]
    public string ClusterOverview([Description("Cluster name.")] string? cluster = null)
        => Safe(() =>
        {
            ClusterConfig c = config.GetCluster(cluster);
            long now = Now;
            IReadOnlyDictionary<string, long> restarts = history.Restarts(c.Name, now - 86_400_000, now + 1);

            return Json(new
            {
                cluster = c.Name,
                history_since = history.HistoryStartMs(c.Name) is { } first ? Iso(first) : null,
                nodes = history.LatestNodeStatus(c.Name).Select(n => new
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
                open_findings = findings.ListFindings(c.Name, FindingStatus.Open, null, 500)
                    .GroupBy(f => f.Severity.ToString().ToLowerInvariant())
                    .ToDictionary(g => g.Key, g => g.Count()),
                setting_changes_last_24h = history.VariableChanges(c.Name, now - 86_400_000, now + 1)
                    .Select(v => new { v.Node, v.Name, old_value = v.OldValue, new_value = v.NewValue, changed_at = Iso(v.ChangedMs) }),
            });
        });

    [McpServerTool(Name = "top_statements", ReadOnly = true, Destructive = false)]
    [Description("Statement shapes summed over every node in a window, ranked. Needs SHOW STATEMENT STATS on the server.")]
    public string TopStatements(
        [Description("Cluster name.")] string? cluster = null,
        [Description("Window length in minutes, ending now.")] int window_minutes = 60,
        [Description("total_ms, mean_ms, calls, rows_read, read_amplification, retries, errors, or plan_changes.")] string order_by = "total_ms",
        [Description("Only this database.")] string? database = null,
        int limit = 20)
        => Safe(() =>
        {
            ClusterConfig c = config.GetCluster(cluster);
            long now = Now;
            IReadOnlyList<StatementWindow> windows = history.StatementWindows(c.Name, now - window_minutes * 60_000L, now + 1, database);
            double total = Math.Max(1, windows.Sum(w => w.TotalMs));

            Func<StatementWindow, double> key = order_by switch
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
                window_from = Iso(now - window_minutes * 60_000L),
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
        });

    [McpServerTool(Name = "statement_history", ReadOnly = true, Destructive = false)]
    [Description("One statement shape over time in buckets: calls, mean latency, rows read per call, full scans and plan changes. Use it to find when a regression started.")]
    public string StatementHistory(
        [Description("Database.")] string database,
        [Description("shape_id from a finding or from top_statements.")] string shape_id,
        [Description("Cluster name.")] string? cluster = null,
        int hours = 24,
        int bucket_minutes = 15)
        => Safe(() =>
        {
            ClusterConfig c = config.GetCluster(cluster);
            long now = Now;

            return Json(history.StatementSeries(c.Name, database, shape_id, now - hours * 3_600_000L, now + 1, bucket_minutes * 60_000L)
                .Select(b => new
                {
                    bucket = Iso(b.BucketMs),
                    calls = b.Calls,
                    mean_ms = b.Calls > 0 ? Math.Round(b.TotalMs / b.Calls, 2) : 0,
                    rows_read_per_call = b.Calls > 0 ? Math.Round((double)b.RowsRead / b.Calls, 1) : 0,
                    full_scans = b.FullScans,
                    plan_changes = b.PlanChanges,
                }));
        });

    [McpServerTool(Name = "slow_queries", ReadOnly = true, Destructive = false)]
    [Description("Slow-log entries the collector kept from every node, newest first, optionally grouped by statement fingerprint.")]
    public string SlowQueries(
        [Description("Cluster name.")] string? cluster = null,
        int minutes = 60,
        string? database = null,
        [Description("Only entries with this fingerprint.")] string? fingerprint = null,
        [Description("Group by fingerprint instead of listing entries.")] bool group = true,
        int limit = 50)
        => Safe(() =>
        {
            ClusterConfig c = config.GetCluster(cluster);
            long now = Now;

            var rows = history.SlowQueries(c.Name, now - minutes * 60_000L, now + 1)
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
        });

    [McpServerTool(Name = "index_usage", ReadOnly = true, Destructive = false)]
    [Description("Reads and writes of every index of a database summed over all nodes for a window, with when the agent started watching each index. Needs SHOW INDEX USAGE on the server.")]
    public string IndexUsage(
        [Description("Database.")] string database,
        [Description("Only this table.")] string? table = null,
        [Description("Cluster name.")] string? cluster = null,
        int days = 7)
        => Safe(() =>
        {
            ClusterConfig c = config.GetCluster(cluster);
            long now = Now;
            long from = now - days * 86_400_000L;

            return Json(new
            {
                window_from = Iso(from),
                window_to = Iso(now),
                indexes = history.IndexWindows(c.Name, from, now + 1, database)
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
        });

    [McpServerTool(Name = "settings", ReadOnly = true, Destructive = false)]
    [Description("Settings of every node as SHOW VARIABLES resolved them, with drift between nodes marked, and the setting changes the collector saw.")]
    public string Settings(
        [Description("SQL LIKE pattern on the setting name, for example 'auto_analyze%'.")] string? like = null,
        [Description("Only settings that differ between nodes or from their default.")] bool only_changed = false,
        [Description("Cluster name.")] string? cluster = null)
        => Safe(() =>
        {
            ClusterConfig c = config.GetCluster(cluster);
            long now = Now;

            var settings = history.Variables(c.Name, like)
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
                .Where(s => !only_changed || s.drift || s.changed_from_default);

            return Json(new
            {
                settings,
                changes_last_7d = history.VariableChanges(c.Name, now - 7 * 86_400_000L, now + 1)
                    .Where(v => like is null || v.Name.Contains(like.Trim('%'), StringComparison.Ordinal))
                    .Select(v => new { v.Node, v.Name, old_value = v.OldValue, new_value = v.NewValue, changed_at = Iso(v.ChangedMs) }),
            });
        });

    [McpServerTool(Name = "engine_metrics", ReadOnly = true, Destructive = false)]
    [Description("SHOW ENGINE STATS series per node over a window: counters and histograms as their change in the window (with the mean for histograms), gauges as their first and last value. Some gauges count since the node started (for example kahuna.tx_admission.rejected_queue_full); for those, compare first with last.")]
    public string EngineMetrics(
        [Description("Metric name prefix, for example 'raft.executor' or 'kahuna.tx_admission'.")] string prefix,
        int minutes = 15,
        [Description("Cluster name.")] string? cluster = null)
        => Safe(() =>
        {
            ClusterConfig c = config.GetCluster(cluster);
            long now = Now;

            return Json(history.MetricWindows(c.Name, prefix, now - minutes * 60_000L, now + 1)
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
        });

    // ---------------------------------------------------------------------------------------------
    // Live, read-only
    // ---------------------------------------------------------------------------------------------

    [McpServerTool(Name = "explain_query", ReadOnly = true, Destructive = false)]
    [Description("Plain EXPLAIN of a SELECT on a live node: the plan without reading rows. EXPLAIN (ANALYZE) is refused because it executes the statement; use whatif_index for a measured run on a branch. A statement with a @placeholder is refused, because the server plans it as a table scan whatever indexes exist: put a literal in its place. Returns the plan rows, the fully scanned tables, the indexes used and candidate indexes. A join row shows its left input only, so full_scan_tables can miss the right table.")]
    public Task<string> ExplainQuery(
        [Description("Database.")] string database,
        [Description("The SELECT to explain (with or without the EXPLAIN keyword).")] string sql,
        [Description("Cluster name.")] string? cluster = null,
        [Description("Node endpoint; omit for any reachable node.")] string? node = null,
        CancellationToken ct = default)
        => SafeAsync(async () =>
        {
            string statement = StatementGuard.RequireReadOnly(sql);

            // Checked again with the keyword, because the placeholder rule applies to EXPLAIN only.
            if (!statement.StartsWith("EXPLAIN", StringComparison.OrdinalIgnoreCase))
                statement = StatementGuard.RequireReadOnly("EXPLAIN " + statement);

            ClusterConfig c = config.GetCluster(cluster);
            SqlResult result = await Node(c, node).QueryAsync(database, statement, 500, ct).ConfigureAwait(false);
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
        });

    [McpServerTool(Name = "run_diagnostic_query", ReadOnly = true, Destructive = false)]
    [Description("Run one read-only statement (SELECT, SHOW, DESCRIBE, EXPLAIN) on a live node, for example SHOW STATISTICS FOR t, SHOW CREATE TABLE t, SHOW INDEXES FROM t, SHOW TRIGGERS ON t, SHOW CLUSTER QUERIES, SHOW CLUSTER TRANSACTIONS, SHOW PARTITIONS, SHOW RANGES FROM TABLE t. Writes, locking reads, sequence calls and EXPLAIN (ANALYZE) are refused. A SELECT runs on production: keep it small.")]
    public Task<string> RunDiagnosticQuery(
        [Description("The statement.")] string sql,
        [Description("Database; omit for server-level statements.")] string? database = null,
        [Description("Cluster name.")] string? cluster = null,
        [Description("Node endpoint; omit for any reachable node. Node-local views (SHOW SLOW QUERIES, SHOW ENGINE STATS, SHOW VARIABLES, SHOW PARTITIONS, SHOW TRANSACTIONS) answer for this node only.")] string? node = null,
        int max_rows = 200,
        CancellationToken ct = default)
        => SafeAsync(async () =>
        {
            string statement = StatementGuard.RequireReadOnly(sql);
            ClusterConfig c = config.GetCluster(cluster);
            INodeClient client = Node(c, node);
            SqlResult result = await client.QueryAsync(database, statement, Math.Clamp(max_rows, 1, 2000), ct).ConfigureAwait(false);

            return Json(new
            {
                node = client.Endpoint,
                columns = result.Columns,
                rows = result.Rows.Select(r => r.Values),
                truncated = result.Truncated,
            });
        });

    [McpServerTool(Name = "whatif_index", ReadOnly = false, Destructive = false)]
    [Description("Prove a candidate index on a copy-on-write branch: create a branch of the database, run EXPLAIN (ANALYZE) of the SELECT, build the index(es) on the branch, optionally ANALYZE, run it again, and drop the branch. Production data and plans are never changed, but building the index reads the table from production storage. Off unless the operator set experiments.allow_branch_experiments.")]
    public Task<string> WhatIfIndex(
        [Description("Database to branch.")] string database,
        [Description("The SELECT under test (for an UPDATE/DELETE, its equivalent SELECT * FROM t WHERE …).")] string sql,
        [Description("CREATE INDEX … ON t (…) or ALTER TABLE t ADD INDEX … statements to apply on the branch. Expression indexes (lower(c)), INCLUDE (…) and USING GIN (jsonb_column) are accepted.")] string[] create_index_statements,
        [Description("Run ANALYZE on the tables after building the indexes, so the planner has statistics for them.")] bool analyze = true,
        [Description("Runs per side, 1 to 5; the median time is reported.")] int runs = 3,
        [Description("Cluster name.")] string? cluster = null,
        CancellationToken ct = default)
        => SafeAsync(async () =>
        {
            ClusterConfig c = config.GetCluster(cluster);
            ExperimentResult result = await new BranchExperiment(config)
                .RunAsync(Node(c, null), database, sql, create_index_statements, analyze, runs, ct)
                .ConfigureAwait(false);

            return Json(new
            {
                result,
                rows_read_reduction = result.RowsReadBefore > 0 ? Math.Round(1 - (double)result.RowsReadAfter / result.RowsReadBefore, 4) : (double?)null,
                speedup = result.MedianBeforeMs is { } b && result.MedianAfterMs is { } a && a > 0 ? Math.Round(b / a, 2) : (double?)null,
            });
        });

    [McpServerTool(Name = "collect_now", ReadOnly = false, Destructive = false)]
    [Description("Take a snapshot of the cluster now, store it in the agent's history and run the detectors. Reads the cluster only. Use it after a change to see fresh numbers without waiting for the collector.")]
    public Task<string> CollectNow(
        [Description("Cluster name.")] string? cluster = null,
        [Description("Also read SHOW STATISTICS for every table (one statement per table).")] bool include_table_stats = false,
        CancellationToken ct = default)
        => SafeAsync(async () =>
        {
            ClusterConfig c = config.GetCluster(cluster);
            Core.Monitoring.Monitor monitor = new(config, backends, clients);
            CycleResult result = await monitor.RunClusterAsync(c, include_table_stats, runAgent: false, log: null, ct).ConfigureAwait(false);

            return Json(new { summary = Core.Monitoring.Monitor.Describe(result), result.Detection });
        });
}
