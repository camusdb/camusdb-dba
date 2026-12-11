/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Net;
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
/// file can be committed and shared while secrets stay in the process environment. Each name must
/// start with <c>CAMUS_DBA_</c>: a file from someone else cannot send an unrelated secret, such as
/// <c>AWS_SECRET_ACCESS_KEY</c>, to the endpoints it lists. A host can give the credentials with a
/// <see cref="Client.NodeCredentialSource"/> instead.</para>
///
/// <para><b>Which file is read.</b> The one that <c>--config</c> names, else the one that
/// <c>$CAMUS_DBA_CONFIG</c> names, else <c>camusdb-dba.json</c> next to the binary. A file in the
/// current directory is never read unless one of those names it: the file chooses the endpoints
/// that receive the credentials and the command that <c>collect --agent</c> runs.</para>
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
    /// Live statements (<c>explain_query</c>, <c>run_diagnostic_query</c>, <c>whatif_index</c>) that
    /// one MCP server sends per minute, over all clusters. They run one at a time.
    /// </summary>
    public int LiveStatementsPerMinute { get; set; } = 30;

    /// <summary>The file name looked for next to the binary.</summary>
    public const string FileName = "camusdb-dba.json";

    /// <summary>The file this configuration was read from; null for the built-in fallback.</summary>
    [JsonIgnore]
    public string? SourcePath { get; private set; }

    /// <summary>
    /// A <see cref="FileName"/> in the current directory that <see cref="Load"/> did not read,
    /// because nothing named it. <see cref="Warnings"/> reports it.
    /// </summary>
    [JsonIgnore]
    public string? IgnoredLocalFile { get; private set; }

    /// <summary>
    /// Loads the configuration from <paramref name="path"/>, else from <c>$CAMUS_DBA_CONFIG</c>, else
    /// from <see cref="FileName"/> next to the binary. A file that the first two name must exist.
    /// With none of them, returns one unauthenticated local cluster at <c>http://localhost:5095</c>,
    /// so <c>camusdb-dba collect --once</c> works on a developer machine; <see cref="Warnings"/> says
    /// so.
    /// </summary>
    public static DbaConfig Load(string? path)
    {
        string? named = path ?? (Environment.GetEnvironmentVariable("CAMUS_DBA_CONFIG") is { Length: > 0 } fromEnv ? fromEnv : null);
        string resolved = named is not null ? ResolvePath(named) : Path.Combine(AppContext.BaseDirectory, FileName);

        if (!File.Exists(resolved))
        {
            if (named is not null)
                throw new FileNotFoundException($"Configuration file '{resolved}' does not exist.", resolved);

            DbaConfig fallback = Default();
            string local = Path.GetFullPath(FileName);
            fallback.IgnoredLocalFile = File.Exists(local) ? local : null;
            return fallback;
        }

        DbaConfig config = JsonSerializer.Deserialize<DbaConfig>(File.ReadAllText(resolved), JsonOptions)
            ?? throw new InvalidDataException($"Configuration file '{resolved}' is empty.");

        config.SourcePath = resolved;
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

        foreach (ClusterConfig cluster in Clusters)
            foreach ((string key, string variable) in cluster.CredentialVariables())
                if (!variable.StartsWith(ClusterConfig.CredentialPrefix, StringComparison.Ordinal) || variable.Length == ClusterConfig.CredentialPrefix.Length)
                    throw new InvalidDataException($"Cluster '{cluster.Name}': {key} is '{variable}'. A credential variable must start with {ClusterConfig.CredentialPrefix}, so the file cannot send another secret of the environment to its endpoints.");

        if (LiveStatementsPerMinute < 1)
            throw new InvalidDataException("live_statements_per_minute must be at least 1.");

        if (Agent.MinMinutesBetweenRuns < 0)
            throw new InvalidDataException("agent.min_minutes_between_runs cannot be negative.");
    }

    /// <summary>
    /// What an operator should know before the process sends anything: the built-in fallback, a
    /// configuration file in the current directory that was not read, plain HTTP to another host, and
    /// credential variables that have no value.
    /// </summary>
    /// <param name="credentialsFromEnvironment">
    /// False when something other than the environment gives the credentials (a run file, a host's
    /// <see cref="Client.NodeCredentialSource"/>), so an unset variable is not a problem.
    /// </param>
    public IReadOnlyList<string> Warnings(bool credentialsFromEnvironment = true)
    {
        List<string> warnings = [];

        if (SourcePath is null)
            warnings.Add("No configuration file was read (--config, $CAMUS_DBA_CONFIG, or camusdb-dba.json next to the binary): watching one unauthenticated cluster at http://localhost:5095.");

        if (IgnoredLocalFile is not null)
            warnings.Add($"{IgnoredLocalFile} exists but was not read. A file in the current directory is read only when --config or $CAMUS_DBA_CONFIG names it.");

        foreach (ClusterConfig cluster in Clusters)
        {
            foreach (string node in cluster.Nodes.Where(ClusterConfig.IsPlainHttpToAnotherHost))
                warnings.Add(cluster.AllowInsecureCredentials
                    ? $"Cluster '{cluster.Name}': {node} is plain HTTP to another host. Statement text and results cross the network unencrypted, and allow_insecure_credentials lets the client send the password or the token over it. Use it only on a link that protects them."
                    : $"Cluster '{cluster.Name}': {node} is plain HTTP to another host. Statement text and results cross the network unencrypted, and the client sends no credential over it: a login fails with CADB0519 unless allow_insecure_credentials is true.");

            foreach ((string key, string variable) in cluster.CredentialVariables())
                if (credentialsFromEnvironment && string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable)))
                    warnings.Add($"Cluster '{cluster.Name}': {key} names {variable}, which is not set. Every connection to the cluster fails until it is.");
        }

        return warnings;
    }

    /// <summary>One line per cluster: its nodes and the names (never the values) of its credential variables.</summary>
    public IEnumerable<string> Describe()
    {
        yield return $"configuration: {SourcePath ?? "(built-in fallback)"}";

        foreach (ClusterConfig cluster in Clusters)
        {
            string credentials = string.Join(", ", cluster.CredentialVariables().Select(c => $"{c.Key}={c.Variable}"));
            yield return $"cluster '{cluster.Name}': {string.Join(", ", cluster.Nodes)}; credentials: {(credentials.Length == 0 ? "none" : credentials)}";
        }
    }

    /// <summary>
    /// True when the agent may read <paramref name="database"/> of <paramref name="cluster"/>: it is
    /// not an experiment branch, not excluded, and included when the cluster lists databases. A row
    /// with no database (a server-level statement) belongs to no database, so no filter can name it,
    /// and it is kept.
    /// </summary>
    public bool Watches(ClusterConfig cluster, string? database)
    {
        if (string.IsNullOrEmpty(database))
            return true;

        return !database.StartsWith(Experiments.BranchPrefix, StringComparison.Ordinal)
            && !cluster.ExcludeDatabases.Contains(database, StringComparer.Ordinal)
            && (cluster.Databases.Count == 0 || cluster.Databases.Contains(database, StringComparer.Ordinal));
    }

    /// <summary>Throws when <see cref="Watches"/> is false, for the tools that take a database argument.</summary>
    public void RequireWatched(ClusterConfig cluster, string? database)
    {
        if (!Watches(cluster, database))
            throw new ArgumentException($"Database '{database}' is outside the databases this agent watches on cluster '{cluster.Name}' (databases, exclude_databases, or an experiment branch).");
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

    /// <summary>
    /// Lets the client send the password or the token to a node over plain <c>http</c> to another host.
    /// Off by default.
    ///
    /// <para><b>Why the option exists.</b> <c>CamusDB.Client</c> refuses credentials for an endpoint
    /// that is neither <c>https</c> nor loopback (<c>CADB0519</c>), before anything leaves the process,
    /// because both would cross the network in clear text. A deployment that reaches its nodes over a
    /// link that protects them (a private network, a VPN, a tunnel that ends TLS elsewhere) turns it
    /// on, and the collector then puts <c>AllowInsecureCredentials=true</c> in each connection string.
    /// The option is a key of its own and not a part of the endpoint text, because the endpoint is also
    /// the node's name in every finding and every tool lookup.</para>
    ///
    /// <para>It changes only the client's rule. A node that requires TLS for a login refuses plain
    /// <c>http</c> also with this option on.</para>
    /// </summary>
    public bool AllowInsecureCredentials { get; set; }

    /// <summary>
    /// True when <paramref name="endpoint"/> is plain <c>http</c> to a host that is not loopback. The
    /// client sends no credential to such an endpoint unless <see cref="AllowInsecureCredentials"/> is on.
    /// </summary>
    internal static bool IsPlainHttpToAnotherHost(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri)
        && uri.Scheme == Uri.UriSchemeHttp
        && !uri.IsLoopback
        && !(IPAddress.TryParse(uri.Host.Trim('[', ']'), out IPAddress? address) && IPAddress.IsLoopback(address));

    /// <summary>The prefix that every credential variable name must have.</summary>
    public const string CredentialPrefix = "CAMUS_DBA_";

    /// <summary>The credential variables this cluster names, with the configuration key of each.</summary>
    public IEnumerable<(string Key, string Variable)> CredentialVariables()
    {
        if (UserEnv is not null)
            yield return ("user_env", UserEnv);

        if (PasswordEnv is not null)
            yield return ("password_env", PasswordEnv);

        if (AccessTokenEnv is not null)
            yield return ("access_token_env", AccessTokenEnv);
    }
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
    /// file that holds it, <c>{workdir}</c> with the working directory, and <c>{run_file}</c> with
    /// the run file that the MCP server reads (see <see cref="Agent.AgentRunFile"/>).
    /// </summary>
    /// <remarks>
    /// The default runs Claude Code headless with only this repository's MCP server, and allows
    /// every tool of that server and nothing else. It appends AGENTS.md to the system prompt, so the
    /// run has its rules whatever instruction files Claude Code loads by itself. For Codex, see
    /// <c>examples/</c>.
    /// </remarks>
    public List<string> Args { get; set; } =
    [
        "-p", "{prompt}",
        "--append-system-prompt-file", "{workdir}/AGENTS.md",
        "--mcp-config", ".mcp.json",
        "--strict-mcp-config",
        "--allowedTools", "mcp__camusdb-dba",
        "--output-format", "text",
    ];

    /// <summary>
    /// Directory the agent runs in; it must hold AGENTS.md, the prompts and the MCP configuration.
    /// Null means the directory of the configuration file.
    /// </summary>
    public string? WorkingDirectory { get; set; }

    /// <summary>Lowest severity that triggers a run.</summary>
    public Detection.Severity MinSeverity { get; set; } = Detection.Severity.Warning;

    /// <summary>Minutes before the same finding can trigger another run.</summary>
    public int CooldownMinutes { get; set; } = 240;

    /// <summary>Hard limit on one agent run.</summary>
    public int TimeoutMinutes { get; set; } = 20;

    /// <summary>
    /// Minutes between the starts of two runs of the collector for one cluster, so a workload that
    /// keeps opening new findings does not keep an agent running. <c>camusdb-dba agent</c>, which an
    /// operator starts by hand, ignores it.
    /// </summary>
    public int MinMinutesBetweenRuns { get; set; } = 30;
}
