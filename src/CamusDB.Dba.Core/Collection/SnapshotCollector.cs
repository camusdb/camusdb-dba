/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text.RegularExpressions;
using CamusDB.Client;
using CamusDB.Dba.Core.Analysis;
using CamusDB.Dba.Core.Client;
using CamusDB.Dba.Core.Config;

namespace CamusDB.Dba.Core.Collection;

/// <summary>
/// Reads every diagnostic view of every node of a cluster once, and returns the result as a
/// <see cref="ClusterSnapshot"/>. It only reads: every statement it sends is a <c>SHOW</c>.
///
/// <para><b>Each view fails on its own.</b> A node that rejects one statement — an older server
/// without <c>SHOW STATEMENT STATS</c>, or an account without the superuser bar for
/// <c>SHOW ENGINE STATS</c> — still gives every other view. The rejected view is recorded in
/// <see cref="NodeSnapshot.ViewErrors"/> and its capability flag stays clear, so a detector can
/// say "this cannot be checked" instead of reading an empty list as a healthy node.</para>
///
/// <para><b>Nodes are read in parallel, views in sequence.</b> The views of one node run one after
/// another, so the collector adds at most one statement at a time to a node that may already be
/// in trouble. Different nodes do not share that budget.</para>
///
/// <para><b>Reading the views does not change them.</b> CamusDB never records
/// <c>SHOW SLOW QUERIES</c> or <c>SHOW STATEMENT STATS</c> in themselves. The other <c>SHOW</c>
/// statements can appear in the slow query log when its threshold is <c>0</c>; the detectors drop
/// <c>show_*</c> kinds for that reason.</para>
///
/// <para><b>The database filters apply to every view.</b> The node-local views answer for every
/// database, so the collector drops each row of a database that <see cref="DbaConfig.Watches"/>
/// refuses before anything is stored: an excluded database's statement text never reaches the
/// history, the coding agent or a report.</para>
///
/// <para><b>Settings whose name says they are secret are masked</b> before they are stored, as a
/// second line behind the server, which already masks its own secret settings.</para>
/// </summary>
public sealed partial class SnapshotCollector
{
    /// <summary>The value stored in place of a setting that <see cref="SecretSetting"/> matches.</summary>
    public const string Masked = "********";

    // The last word of the name: node_secret, bootstrap_superuser_password, access_token_server_key.
    // Not access_token_ttl or password_hash_iterations, which are numbers the configuration detector
    // compares between nodes.
    [GeneratedRegex(@"(^|[_.])(password|passwd|secret|token|credentials?|key)$", RegexOptions.IgnoreCase)]
    private static partial Regex SecretSetting();

    /// <summary>True for a setting whose name says that its value is a secret.</summary>
    public static bool IsSecretSetting(string name) => SecretSetting().IsMatch(name);

    /// <summary><see cref="Masked"/> for a secret setting with a value; otherwise the value.</summary>
    public static string? MaskSetting(string name, string? value) => IsSecretSetting(name) ? Mask(value) : value;

    /// <summary>Statements and open transactions younger than this are not stored; they are normal traffic.</summary>
    public const double RunningQueryMinElapsedMs = 1000;

    private readonly DbaConfig config;

    private readonly INodeClientFactory clients;

    private readonly TimeProvider time;

    /// <param name="config">The database filters and the prefix of the experiment branches.</param>
    /// <param name="clients">Builds one client per node.</param>
    /// <param name="time">The clock that stamps a snapshot. The system clock when null.</param>
    public SnapshotCollector(DbaConfig config, INodeClientFactory clients, TimeProvider? time = null)
    {
        this.config = config;
        this.clients = clients;
        this.time = time ?? TimeProvider.System;
    }

    /// <summary>Reads one snapshot of <paramref name="cluster"/>.</summary>
    /// <param name="includeTableStats">
    /// True on the cycles that also read <c>SHOW STATISTICS FOR</c> for every table; see
    /// <see cref="DbaConfig.TableStatsEveryCycles"/>.
    /// </param>
    public async Task<ClusterSnapshot> CollectAsync(ClusterConfig cluster, bool includeTableStats, CancellationToken ct)
    {
        long now = time.GetUtcNow().ToUnixTimeMilliseconds();
        ClusterSnapshot snapshot = new() { Cluster = cluster.Name, TakenAtMs = now };

        IReadOnlyList<INodeClient> nodes = clients.Create(cluster);

        NodeSnapshot[] results = await Task.WhenAll(nodes.Select(node => CollectNodeAsync(cluster, node, now, ct))).ConfigureAwait(false);
        snapshot.Nodes.AddRange(results);

        if (includeTableStats)
        {
            int reachable = Array.FindIndex(results, r => r.Reachable);

            if (reachable >= 0)
            {
                await CollectTableStatsAsync(nodes[reachable], results[reachable].Databases, snapshot.TableStats, ct).ConfigureAwait(false);
                snapshot.TableStatsCollected = true;
            }
        }

        return snapshot;
    }

    private async Task<NodeSnapshot> CollectNodeAsync(ClusterConfig cluster, INodeClient node, long now, CancellationToken ct)
    {
        NodeSnapshot snapshot = new() { Cluster = cluster.Name, Node = node.Endpoint, TakenAtMs = now };

        // The database list doubles as the reachability probe: every account may run it, and a
        // node that cannot answer it cannot answer anything else.
        try
        {
            SqlResult databases = await node.QueryAsync(null, "SHOW DATABASES", 0, ct).ConfigureAwait(false);
            snapshot.Reachable = true;

            List<string> names = [.. databases.Rows.Select(r => r.GetString(databases.Columns[0]) ?? "")];
            snapshot.Databases.AddRange(FilterDatabases(cluster, names));
            snapshot.ExperimentBranches.AddRange(names.Where(n => n.StartsWith(config.Experiments.BranchPrefix, StringComparison.Ordinal)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            snapshot.Reachable = false;
            snapshot.Error = Describe(ex);
            return snapshot;
        }

        await ReadView(snapshot, Capabilities.EngineStats, "SHOW ENGINE STATS", () => ReadEngineStats(node, snapshot, ct)).ConfigureAwait(false);
        await ReadView(snapshot, Capabilities.Variables, "SHOW VARIABLES", () => ReadVariables(node, snapshot, ct)).ConfigureAwait(false);
        await ReadView(snapshot, Capabilities.SlowQueries, "SHOW SLOW QUERIES", () => ReadSlowQueries(node, snapshot, ct)).ConfigureAwait(false);
        await ReadView(snapshot, Capabilities.StatementStats, "SHOW STATEMENT STATS", () => ReadStatementStats(node, snapshot, ct)).ConfigureAwait(false);
        await ReadView(snapshot, Capabilities.RunningQueries, "SHOW QUERIES", () => ReadRunningQueries(node, snapshot, ct)).ConfigureAwait(false);
        await ReadView(snapshot, Capabilities.Transactions, "SHOW TRANSACTIONS", () => ReadTransactions(node, snapshot, ct)).ConfigureAwait(false);
        await ReadView(snapshot, Capabilities.Partitions, "SHOW PARTITIONS", () => ReadPartitions(node, snapshot, ct)).ConfigureAwait(false);
        await ReadView(snapshot, Capabilities.NodeStats, "node stats", () => ReadNodeStats(node, snapshot, ct)).ConfigureAwait(false);
        await ReadView(snapshot, Capabilities.IndexUsage, "SHOW INDEX USAGE", () => ReadIndexUsage(node, snapshot, ct)).ConfigureAwait(false);

        DropUnwatched(cluster, snapshot);
        return snapshot;
    }

    /// <summary>Drops every row of a database the configuration does not watch, from every view that has a database.</summary>
    private void DropUnwatched(ClusterConfig cluster, NodeSnapshot snapshot)
    {
        snapshot.SlowQueries.RemoveAll(q => !config.Watches(cluster, q.Database));
        snapshot.StatementStats.RemoveAll(s => !config.Watches(cluster, s.Database));
        snapshot.RunningQueries.RemoveAll(q => !config.Watches(cluster, q.Database));
        snapshot.OpenTransactions.RemoveAll(t => !config.Watches(cluster, t.Database));
        snapshot.IndexUsage.RemoveAll(i => !config.Watches(cluster, i.Database));
    }

    /// <summary>
    /// Applies the include and exclude lists, and always drops the branches the agent's own
    /// experiments create: their counters describe an experiment, not the workload.
    /// </summary>
    public IEnumerable<string> FilterDatabases(ClusterConfig cluster, IEnumerable<string> names) =>
        names.Where(n => n.Length > 0 && config.Watches(cluster, n));

    private static async Task ReadView(NodeSnapshot snapshot, Capabilities capability, string name, Func<Task> read)
    {
        try
        {
            await read().ConfigureAwait(false);
            snapshot.Capabilities |= capability;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            snapshot.ViewErrors[name] = Describe(ex);
        }
    }

    private static string Describe(Exception ex) => ex is CamusException camus ? $"{camus.Code}: {camus.Message}" : ex.Message;

    private static async Task ReadEngineStats(INodeClient node, NodeSnapshot snapshot, CancellationToken ct)
    {
        SqlResult result = await node.QueryAsync(null, "SHOW ENGINE STATS", 0, ct).ConfigureAwait(false);

        foreach (SqlRow row in result.Rows)
            snapshot.EngineMetrics.Add(new EngineMetric(
                row.GetString("source") ?? "",
                row.GetString("metric") ?? "",
                row.GetString("tags") ?? "",
                row.GetString("kind") ?? "",
                row.GetDouble("count"),
                row.GetDouble("total"),
                row.GetDouble("min"),
                row.GetDouble("max"),
                row.GetDouble("last")));
    }

    private static async Task ReadVariables(INodeClient node, NodeSnapshot snapshot, CancellationToken ct)
    {
        SqlResult result = await node.QueryAsync(null, "SHOW VARIABLES", 0, ct).ConfigureAwait(false);

        foreach (SqlRow row in result.Rows)
        {
            string name = row.GetString("variable") ?? "";
            bool secret = SecretSetting().IsMatch(name);

            snapshot.Variables.Add(new VariableRow(
                name,
                secret ? Mask(row.GetString("value")) : row.GetString("value"),
                secret ? Mask(row.GetString("default")) : row.GetString("default"),
                row.GetString("source"),
                row.GetString("mutability"),
                row.GetString("scope")));
        }
    }

    /// <summary>An empty value stays empty, so "not set" still reads as not set.</summary>
    private static string? Mask(string? value) => string.IsNullOrEmpty(value) ? value : Masked;

    private static async Task ReadSlowQueries(INodeClient node, NodeSnapshot snapshot, CancellationToken ct)
    {
        SqlResult result = await node.QueryAsync(null, "SHOW SLOW QUERIES", 0, ct).ConfigureAwait(false);

        foreach (SqlRow row in result.Rows)
        {
            string sql = row.GetString("sql") ?? "";

            snapshot.SlowQueries.Add(new SlowQueryRow(
                row.GetLong("seq") ?? 0,
                row.GetTimestampMs("started_at") ?? 0,
                row.GetDouble("duration_ms") ?? 0,
                row.GetString("database") ?? "",
                row.GetString("user"),
                row.GetString("kind") ?? "unknown",
                row.GetLong("rows_returned") ?? 0,
                row.GetLong("rows_read") ?? 0,
                row.GetBool("full_scan") ?? false,
                row.GetBool("spilled") ?? false,
                row.GetString("outcome") ?? "",
                row.GetString("error_code"),
                sql,
                SqlFingerprint.Of(sql)));
        }
    }

    private static async Task ReadStatementStats(INodeClient node, NodeSnapshot snapshot, CancellationToken ct)
    {
        SqlResult result = await node.QueryAsync(null, "SHOW STATEMENT STATS", 0, ct).ConfigureAwait(false);

        foreach (SqlRow row in result.Rows)
            snapshot.StatementStats.Add(new StatementStatRow(
                row.GetString("database") ?? "",
                row.GetString("shape_id") ?? "",
                row.GetString("kind") ?? "",
                row.GetString("sample_sql") ?? "",
                row.GetLong("calls") ?? 0,
                row.GetLong("errors") ?? 0,
                row.GetDouble("total_ms") ?? 0,
                row.GetDouble("sum_sq_ms") ?? 0,
                row.GetDouble("min_ms") ?? 0,
                row.GetDouble("max_ms") ?? 0,
                row.GetLong("rows_read") ?? 0,
                row.GetLong("rows_returned") ?? 0,
                row.GetLong("full_scans") ?? 0,
                row.GetLong("spills") ?? 0,
                row.GetLong("retries") ?? 0,
                row.GetLong("plan_changes") ?? 0,
                row.GetString("last_plan"),
                row.GetTimestampMs("first_seen_at"),
                row.GetTimestampMs("last_seen_at")));
    }

    private static async Task ReadRunningQueries(INodeClient node, NodeSnapshot snapshot, CancellationToken ct)
    {
        SqlResult result = await node.QueryAsync(null, "SHOW QUERIES", 0, ct).ConfigureAwait(false);

        foreach (SqlRow row in result.Rows)
        {
            string kind = row.GetString("kind") ?? "";
            double elapsed = row.GetDouble("elapsed_ms") ?? 0;

            // The collector's own SHOW statements are always in the list; they are never the problem.
            if (elapsed < RunningQueryMinElapsedMs || kind.StartsWith("show", StringComparison.Ordinal))
                continue;

            snapshot.RunningQueries.Add(new RunningQueryRow(
                row.GetString("query_id") ?? "",
                row.GetString("database_name"),
                row.GetString("transaction_id"),
                kind,
                row.GetString("phase") ?? "",
                elapsed,
                row.GetString("sql") ?? ""));
        }
    }

    /// <summary>
    /// Reads the node-local form, not <c>SHOW CLUSTER TRANSACTIONS</c>: the collector asks every node
    /// itself, and the cluster form would make each node ask all the others again.
    /// </summary>
    private static async Task ReadTransactions(INodeClient node, NodeSnapshot snapshot, CancellationToken ct)
    {
        SqlResult result = await node.QueryAsync(null, "SHOW TRANSACTIONS", 0, ct).ConfigureAwait(false);

        foreach (SqlRow row in result.Rows)
        {
            double age = row.GetDouble("age_ms") ?? 0;

            if (age < RunningQueryMinElapsedMs)
                continue;

            snapshot.OpenTransactions.Add(new OpenTransactionRow(
                row.GetString("transaction_id") ?? "",
                row.GetString("database_name"),
                row.GetString("user_name"),
                row.GetString("client_address"),
                row.GetString("isolation"),
                row.GetString("locking"),
                row.GetString("mode"),
                row.GetString("state") ?? "",
                age,
                row.GetDouble("idle_ms") ?? 0,
                row.GetLong("modified_keys") ?? 0,
                row.GetBool("holds_ddl_lock") ?? false,
                row.GetString("last_sql")));
        }
    }

    private static async Task ReadPartitions(INodeClient node, NodeSnapshot snapshot, CancellationToken ct)
    {
        SqlResult result = await node.QueryAsync(null, "SHOW PARTITIONS", 0, ct).ConfigureAwait(false);

        foreach (SqlRow row in result.Rows)
            snapshot.Partitions.Add(new PartitionRow(
                row.GetLong("partition_id") ?? 0,
                row.GetString("kind") ?? "",
                row.GetString("state") ?? "",
                row.GetString("leader"),
                row.GetBool("leader_is_local") ?? false,
                row.GetBool("awaiting_placement") ?? false,
                row.GetDouble("log_ops_per_sec"),
                row.GetLong("wal_queue_depth"),
                row.GetDouble("commit_wait_ms"),
                row.GetLong("max_follower_lag"),
                row.GetLong("stalled_followers")));
    }

    private static async Task ReadNodeStats(INodeClient node, NodeSnapshot snapshot, CancellationToken ct)
    {
        CamusNodeStats stats = await node.GetNodeStatsAsync(ct).ConfigureAwait(false);
        CamusDiskVolumeStats? data = stats.DataVolume;

        snapshot.Resources = new NodeResources(
            data?.TotalBytes >= 0 ? data.TotalBytes : null,
            data?.AvailableBytes >= 0 ? data.AvailableBytes : null,
            data?.BelowWatermark ?? false,
            stats.Cpu.ProcessCpuPercent >= 0 ? stats.Cpu.ProcessCpuPercent : null,
            stats.Cpu.ProcessorCount > 0 ? stats.Cpu.ProcessorCount : null,
            stats.Cpu.LoadAverage1m >= 0 ? stats.Cpu.LoadAverage1m : null,
            stats.Memory.ProcessWorkingSetBytes >= 0 ? stats.Memory.ProcessWorkingSetBytes : null,
            stats.Memory.HostAvailableBytes >= 0 ? stats.Memory.HostAvailableBytes : null,
            stats.Memory.HostTotalBytes > 0 ? stats.Memory.HostTotalBytes : null,
            stats.Node.UptimeSeconds >= 0 ? stats.Node.UptimeSeconds : null,
            string.IsNullOrEmpty(stats.Node.Version) ? null : stats.Node.Version);
    }

    /// <summary>
    /// Reads <c>SHOW INDEX USAGE</c> in every database. When the first database rejects the
    /// statement, the loop ends and the view is marked absent: the node does not have the view,
    /// and asking every other database repeats the answer. After one database succeeds, a later
    /// failure (a database dropped since <c>SHOW DATABASES</c>) skips that database only.
    /// </summary>
    private static async Task ReadIndexUsage(INodeClient node, NodeSnapshot snapshot, CancellationToken ct)
    {
        bool anySucceeded = false;

        foreach (string database in snapshot.Databases)
        {
            SqlResult result;

            try
            {
                result = await node.QueryAsync(database, "SHOW INDEX USAGE", 0, ct).ConfigureAwait(false);
                anySucceeded = true;
            }
            catch (CamusException) when (anySucceeded)
            {
                continue;
            }

            foreach (SqlRow row in result.Rows)
                snapshot.IndexUsage.Add(new IndexUsageRow(
                    row.GetString("database") ?? database,
                    row.GetString("table") ?? "",
                    row.GetString("index") ?? "",
                    row.GetBool("unique") ?? false,
                    row.GetLong("reads") ?? 0,
                    row.GetLong("constraint_reads") ?? 0,
                    row.GetLong("entries_read") ?? 0,
                    row.GetTimestampMs("last_read_at"),
                    row.GetLong("writes") ?? 0,
                    row.GetTimestampMs("tracked_since")));
        }
    }

    /// <summary>
    /// Reads the table-level statistics row and the index names of every table. A table that
    /// fails (dropped between the two statements, or no privilege) is skipped, not fatal.
    /// </summary>
    private static async Task CollectTableStatsAsync(INodeClient node, IReadOnlyList<string> databases, List<TableStatsRow> into, CancellationToken ct)
    {
        foreach (string database in databases)
        {
            SqlResult tables;

            try
            {
                tables = await node.QueryAsync(database, "SHOW TABLES", 0, ct).ConfigureAwait(false);
            }
            catch (CamusException)
            {
                continue;
            }

            foreach (SqlRow tableRow in tables.Rows)
            {
                string? table = tableRow.GetString(tables.Columns[0]);

                if (string.IsNullOrEmpty(table))
                    continue;

                try
                {
                    SqlResult stats = await node.QueryAsync(database, $"SHOW STATISTICS FOR {Quote(table)}", 0, ct).ConfigureAwait(false);
                    SqlRow? tableLevel = stats.Rows.FirstOrDefault(r => r.GetString("kind") == "table");

                    List<string> indexes = [.. stats.Rows
                        .Where(r => r.GetString("kind") == "index")
                        .Select(r => r.GetString("target") ?? "")
                        .Where(n => n.Length > 0)];

                    into.Add(new TableStatsRow(
                        database,
                        table,
                        tableLevel?.GetLong("estimated_rows"),
                        tableLevel?.GetTimestampMs("last_analyzed"),
                        tableLevel?.GetLong("stale_mutations") ?? 0,
                        indexes));
                }
                catch (CamusException)
                {
                    // A table dropped between SHOW TABLES and SHOW STATISTICS, or one the account
                    // cannot read. Neither is a fault of the node.
                }
            }
        }
    }

    /// <summary>Quotes an identifier with backticks, the form CamusDB accepts for any name.</summary>
    public static string Quote(string identifier) => $"`{identifier.Replace("`", "``", StringComparison.Ordinal)}`";
}
