/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text.Json;
using System.Text.Json.Serialization;

namespace CamusDB.Dba.Core.Config;

/// <summary>
/// The whole configuration of the DBA agent. The command-line program reads it from one JSON file with
/// snake_case keys. A host application builds it in code, calls <see cref="Validate"/>, and needs no
/// file, no environment variable and no working directory.
///
/// <para><b>Credentials never live here.</b> A cluster names the environment variables that
/// hold its user, password or token (<see cref="ClusterConfig.UserEnv"/> and the others), so the
/// file can be committed and shared while secrets stay in the process environment. A host can give
/// them with a <see cref="Client.NodeCredentialSource"/> instead.</para>
///
/// <para>Every threshold has a default that is safe on a busy production node. The defaults are
/// deliberately conservative: a detector that fires too often teaches the operator to ignore it,
/// which is worse than a detector that misses a marginal case.</para>
/// </summary>
public sealed class DbaConfig
{
    /// <summary>The JSON options used for the file and for every JSON column the store writes.</summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    /// <summary>
    /// Path of the SQLite history store. A leading <c>~</c> expands to the home directory. Only the
    /// package <c>CamusDB.Dba.Sqlite</c> reads it, so it has no effect when a host supplies its stores.
    /// </summary>
    public string StorePath { get; set; } = "~/.camusdb-dba/history.db";

    /// <summary>The clusters to watch. Each one is a set of nodes that answer node-local statements.</summary>
    public List<ClusterConfig> Clusters { get; set; } = [];

    /// <summary>Seconds between two collection cycles.</summary>
    public int CollectIntervalSeconds { get; set; } = 60;

    /// <summary>
    /// Table statistics are read every this many cycles, not every cycle: <c>SHOW STATISTICS</c>
    /// runs once per table, and staleness changes on a scale of minutes, not seconds.
    /// </summary>
    public int TableStatsEveryCycles { get; set; } = 10;

    /// <summary>Days of history kept in the store. Older snapshots and their rows are deleted.</summary>
    public int RetentionDays { get; set; } = 30;

    /// <summary>Per-statement timeout for every diagnostic statement the agent sends.</summary>
    public int StatementTimeoutSeconds { get; set; } = 15;

    public Thresholds Thresholds { get; set; } = new();

    public DiagnosticsConfig Diagnostics { get; set; } = new();

    public ExperimentConfig Experiments { get; set; } = new();

    public AgentConfig Agent { get; set; } = new();

    /// <summary>
    /// Loads the configuration from <paramref name="path"/>, or returns a configuration with one
    /// local cluster at <c>http://localhost:5095</c> when the file does not exist. The fallback is
    /// what lets <c>camusdb-dba collect --once</c> work on a developer machine with no setup.
    /// </summary>
    public static DbaConfig Load(string? path)
    {
        string resolved = ResolvePath(path ?? Environment.GetEnvironmentVariable("CAMUS_DBA_CONFIG") ?? "camusdb-dba.json");

        if (!File.Exists(resolved))
        {
            if (path is not null)
                throw new FileNotFoundException($"Configuration file '{resolved}' does not exist.", resolved);

            return Default();
        }

        DbaConfig config = JsonSerializer.Deserialize<DbaConfig>(File.ReadAllText(resolved), JsonOptions)
            ?? throw new InvalidDataException($"Configuration file '{resolved}' is empty.");

        config.Validate();
        return config;
    }

    /// <summary>A configuration with one unauthenticated local cluster and default thresholds.</summary>
    public static DbaConfig Default()
    {
        DbaConfig config = new();
        config.Clusters.Add(new ClusterConfig { Name = "local", Nodes = ["http://localhost:5095"] });
        return config;
    }

    /// <summary>Rejects a configuration that would make the collector or a detector misbehave.</summary>
    public void Validate()
    {
        if (Clusters.Count == 0)
            throw new InvalidDataException("The configuration names no cluster.");

        HashSet<string> names = new(StringComparer.Ordinal);

        foreach (ClusterConfig cluster in Clusters)
        {
            if (string.IsNullOrWhiteSpace(cluster.Name))
                throw new InvalidDataException("A cluster has no name.");

            if (!names.Add(cluster.Name))
                throw new InvalidDataException($"Cluster name '{cluster.Name}' appears twice.");

            if (cluster.Nodes.Count == 0)
                throw new InvalidDataException($"Cluster '{cluster.Name}' has no nodes.");
        }

        if (CollectIntervalSeconds < 5)
            throw new InvalidDataException("collect_interval_seconds must be at least 5.");

        if (TableStatsEveryCycles < 1)
            throw new InvalidDataException("table_stats_every_cycles must be at least 1.");

        if (!Experiments.BranchPrefix.StartsWith("dba_", StringComparison.Ordinal))
            throw new InvalidDataException("experiments.branch_prefix must start with 'dba_', so a branch the agent made is never mistaken for a user database.");
    }

    /// <summary>Finds a cluster by name, or the only cluster when <paramref name="name"/> is null.</summary>
    public ClusterConfig GetCluster(string? name)
    {
        if (name is null)
        {
            if (Clusters.Count == 1)
                return Clusters[0];

            throw new ArgumentException($"Name a cluster; the configuration has {Clusters.Count}: {string.Join(", ", Clusters.Select(c => c.Name))}.");
        }

        return Clusters.Find(c => c.Name == name)
            ?? throw new ArgumentException($"No cluster named '{name}'. Known: {string.Join(", ", Clusters.Select(c => c.Name))}.");
    }

    /// <summary>Expands a leading <c>~</c> to the home directory and returns a full path.</summary>
    public static string ResolvePath(string path)
    {
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.Length > 2 ? path[2..] : "");

        return Path.GetFullPath(path);
    }
}

/// <summary>
/// One CamusDB cluster. Every node is listed, because the views the agent reads
/// (<c>SHOW SLOW QUERIES</c>, <c>SHOW ENGINE STATS</c>, <c>SHOW STATEMENT STATS</c>,
/// <c>SHOW INDEX USAGE</c>, <c>SHOW VARIABLES</c>) are node-local and never gather from peers.
/// </summary>
public sealed class ClusterConfig
{
    public string Name { get; set; } = "";

    /// <summary>The client endpoint of each node, for example <c>http://10.0.0.1:5095</c>.</summary>
    public List<string> Nodes { get; set; } = [];

    /// <summary>Databases to watch. Empty means every database the node lists.</summary>
    public List<string> Databases { get; set; } = [];

    /// <summary>
    /// Databases never watched. Branches the agent itself creates for experiments are always
    /// excluded, whatever this list says.
    /// </summary>
    public List<string> ExcludeDatabases { get; set; } = [];

    /// <summary><c>Rest</c> or <c>Grpc</c>, passed to the client connection string.</summary>
    public string Protocol { get; set; } = "Rest";

    /// <summary>Environment variable that holds the user name. Unset when authentication is off.</summary>
    public string? UserEnv { get; set; }

    /// <summary>Environment variable that holds the password.</summary>
    public string? PasswordEnv { get; set; }

    /// <summary>Environment variable that holds a bearer token minted elsewhere.</summary>
    public string? AccessTokenEnv { get; set; }
}

/// <summary>
/// Detector thresholds. Each value names the evidence it gates, so a finding can quote the
/// threshold it crossed.
/// </summary>
public sealed class Thresholds
{
    /// <summary>Minutes in the "recent" window that latency and workload detectors compare.</summary>
    public int RecentWindowMinutes { get; set; } = 15;

    /// <summary>Hours of history before the recent window that form the baseline.</summary>
    public int BaselineHours { get; set; } = 24;

    // Missing index

    /// <summary>A shape needs at least this many calls in the window before its ratios mean anything.</summary>
    public int MissingIndexMinCalls { get; set; } = 10;

    /// <summary>
    /// Rows read per row returned at or above which a statement reads far more than it needs.
    /// 20 means the statement keeps 5% or less of what it reads; below about that selectivity an
    /// index seek usually beats a full scan.
    /// </summary>
    public double MissingIndexReadAmplification { get; set; } = 20;

    /// <summary>Share of the shape's executions that must be full scans.</summary>
    public double MissingIndexFullScanShare { get; set; } = 0.5;

    /// <summary>Minimum mean latency in milliseconds; a fast full scan of a tiny table is not a problem.</summary>
    public double MissingIndexMinMeanMs { get; set; } = 20;

    // Unused index

    /// <summary>Days of continuous observation with zero reads before an index is reported as unused.</summary>
    public int UnusedIndexMinDays { get; set; } = 7;

    // Latency

    /// <summary>Recent mean over baseline mean at or above which a shape has regressed.</summary>
    public double LatencyRegressionRatio { get; set; } = 2.0;

    /// <summary>Minimum absolute growth of the mean, in milliseconds, so 0.1 ms to 0.3 ms is not news.</summary>
    public double LatencyRegressionMinDeltaMs { get; set; } = 10;

    /// <summary>Calls the shape needs in both windows.</summary>
    public int LatencyRegressionMinCalls { get; set; } = 20;

    /// <summary>Recent slow-log entries per minute over the baseline rate at or above which a spike is reported.</summary>
    public double SlowLogSpikeRatio { get; set; } = 3.0;

    /// <summary>Minimum slow-log entries in the recent window for a spike.</summary>
    public int SlowLogSpikeMinEntries { get; set; } = 5;

    // Statistics

    /// <summary>Tables smaller than this are never reported for stale statistics.</summary>
    public long StaleStatsMinRows { get; set; } = 1000;

    /// <summary>Mutations since ANALYZE over estimated rows at or above which statistics are stale.</summary>
    public double StaleStatsFraction { get; set; } = 0.5;

    /// <summary>Hours a table must stay stale before it is reported, so automatic ANALYZE gets a chance.</summary>
    public double StaleStatsMinHours { get; set; } = 2;

    // Contention

    /// <summary>Retryable failures per call of one shape at or above which it is contended.</summary>
    public double ContentionRetryShare { get; set; } = 0.05;

    /// <summary>Lock conflicts per minute on one node at or above which the node is contended.</summary>
    public double ContentionConflictsPerMinute { get; set; } = 30;

    /// <summary>
    /// Seconds that an explicit transaction must wait for its client, while it holds locks, before it
    /// is reported. A normal round trip between two statements takes milliseconds.
    /// </summary>
    public double IdleTransactionMinSeconds { get; set; } = 30;

    // Workload

    /// <summary>Recent call rate over baseline rate (or its inverse) at or above which the workload changed.</summary>
    public double WorkloadRateChangeRatio { get; set; } = 2.0;

    /// <summary>Share of recent statement time spent in shapes never seen in the baseline.</summary>
    public double WorkloadNewShapeTimeShare { get; set; } = 0.2;

    /// <summary>Change of the write share of calls, in fraction points (0.2 = 20 points).</summary>
    public double WorkloadWriteShareShift { get; set; } = 0.2;

    // Node resources

    /// <summary>Free fraction of the data volume below which a node is reported.</summary>
    public double DiskFreeFraction { get; set; } = 0.15;

    /// <summary>
    /// Committed entries that a follower can be behind its leader before the partition is reported.
    /// A short lag is normal under load, so the default is far above one batch of writes.
    /// </summary>
    public long FollowerLagEntries { get; set; } = 10_000;

    /// <summary>Runs in a row a finding must be absent before it is resolved.</summary>
    public int ResolveAfterCleanRuns { get; set; } = 3;
}

/// <summary>What the live tools can read from a node.</summary>
public sealed class DiagnosticsConfig
{
    /// <summary>
    /// When false, the live tools accept only statements that return metadata, and refuse a
    /// <c>SELECT</c> (<see cref="Safety.StatementGuard.RequireMetadataOnly"/>). The account of the agent
    /// can read each database on the node, and the result of a tool goes to the model provider. Turn it
    /// off when application rows must not leave the cluster that way. Some column values still pass:
    /// the method above lists them.
    /// </summary>
    public bool AllowSelect { get; set; } = true;
}

/// <summary>
/// What-if experiments run on a copy-on-write branch of a production database. Off by default:
/// an experiment creates a database on the cluster, builds an index there, and executes the
/// statement under test. All three consume the cluster's resources, so an operator must opt in.
/// </summary>
public sealed class ExperimentConfig
{
    public bool AllowBranchExperiments { get; set; }

    /// <summary>Prefix of every branch the agent creates. It must start with <c>dba_</c>.</summary>
    public string BranchPrefix { get; set; } = "dba_whatif_";

    /// <summary>Largest table, by estimated rows, on which an experiment may build an index.</summary>
    public long MaxTableRows { get; set; } = 5_000_000;
}

/// <summary>
/// How the collector hands open findings to a coding agent (Claude Code or Codex) for diagnosis.
/// </summary>
public sealed class AgentConfig
{
    /// <summary>When false, findings are only stored; run the agent by hand.</summary>
    public bool Enabled { get; set; }

    /// <summary>The executable, for example <c>claude</c> or <c>codex</c>.</summary>
    public string Command { get; set; } = "claude";

    /// <summary>
    /// Arguments. <c>{prompt}</c> is replaced with the prompt text, <c>{prompt_file}</c> with a
    /// file that holds it, and <c>{workdir}</c> with the repository directory.
    /// </summary>
    /// <remarks>
    /// The default runs Claude Code headless with only this repository's MCP server, and allows
    /// every tool of that server and nothing else. For Codex, see <c>examples/</c>.
    /// </remarks>
    public List<string> Args { get; set; } =
    [
        "-p", "{prompt}",
        "--mcp-config", ".mcp.json",
        "--strict-mcp-config",
        "--allowedTools", "mcp__camusdb-dba",
        "--output-format", "text",
    ];

    /// <summary>Directory the agent runs in; it must hold the AGENTS.md and the MCP configuration.</summary>
    public string? WorkingDirectory { get; set; }

    /// <summary>Lowest severity that triggers a run.</summary>
    public Detection.Severity MinSeverity { get; set; } = Detection.Severity.Warning;

    /// <summary>Minutes before the same finding can trigger another run.</summary>
    public int CooldownMinutes { get; set; } = 240;

    /// <summary>Hard limit on one agent run.</summary>
    public int TimeoutMinutes { get; set; } = 20;
}
