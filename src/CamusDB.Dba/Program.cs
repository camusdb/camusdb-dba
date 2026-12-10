/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text.Json;
using CamusDB.Dba.Core.Agent;
using CamusDB.Dba.Core.Client;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.Monitoring;
using CamusDB.Dba.Core.Reporting;
using CamusDB.Dba.Core.History;
using CamusDB.Dba.Core.Safety;
using CamusDB.Dba.Mcp;
using CamusDB.Dba.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

const string Usage = """
    camusdb-dba — continuous DBA monitoring for CamusDB

    Usage: camusdb-dba <command> [--config <path>] [options]

    Commands:
      collect [--once] [--agent]   Collect snapshots, run the detectors, and (with --agent and
                                   agent.enabled) hand new findings to the coding agent.
                                   Without --once it runs every collect_interval_seconds.
      detect                       Run the detectors over the stored history only.
      findings [--all] [--json]    List open findings (or all with --all).
      set-status <id> <status> [--note <text>]
                                   Set a finding to open, acknowledged or suppressed, as the
                                   operator. Only an operator can suppress a finding that a
                                   headless agent run sees.
      report [--out <file>] [--raw-sql]
                                   Write a Markdown report of the open findings. Statement text
                                   is normalized unless --raw-sql is given.
      agent [--cluster <name>]     Run the coding agent now for the eligible findings.
      mcp                          Serve the MCP tools over stdio (for Claude Code and Codex).
      init [--out <file>]          Write an example configuration file.

    The configuration is read from --config, else $CAMUS_DBA_CONFIG, else camusdb-dba.json next to
    the binary. A file in the current directory is read only when one of the first two names it.
    With no file, one unauthenticated cluster at http://localhost:5095 is watched, with a warning.
    The configuration path, the endpoints and the names of the credential variables are printed to
    stderr at startup.
    """;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine(Usage);
    return 0;
}

string command = args[0];
string? Option(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
bool Flag(string name) => args.Contains(name);

if (command == "init")
{
    string path = Option("--out") ?? "camusdb-dba.json";

    if (File.Exists(path))
    {
        Console.Error.WriteLine($"{path} already exists; not overwriting it.");
        return 1;
    }

    File.WriteAllText(path, JsonSerializer.Serialize(DbaConfig.Default(), DbaConfig.JsonOptions));
    Console.WriteLine($"Wrote {path}. Edit the clusters, then run: camusdb-dba collect --once --config {path}");
    return 0;
}

// A headless agent run hands the MCP server a run file: the configuration the collector read, the
// run id, and the credentials of the cluster under diagnosis (see AgentRunFile).
AgentRunFile? run = null;
DbaConfig config;

try
{
    if (command == "mcp")
        run = AgentRunFile.FromEnvironment();

    // The run file's configuration comes before $CAMUS_DBA_CONFIG: scripts/mcp.sh sets that
    // variable to the repository's file, and Codex does not pass the collector's value through.
    config = DbaConfig.Load(Option("--config") ?? run?.Config);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Configuration error: {ex.Message}");
    return 2;
}

// stderr, so stdout stays clean for the MCP protocol, findings --json and the report.
foreach (string line in config.Describe())
    Console.Error.WriteLine(line);

// The credentials of a headless run come from its run file, not from the environment.
foreach (string warning in config.Warnings(credentialsFromEnvironment: run is null))
    Console.Error.WriteLine($"warning: {warning}");

if (command == "mcp")
{
    HostApplicationBuilder builder = Host.CreateApplicationBuilder([]);

    // stdout carries the MCP protocol; anything else written there breaks it. The SDK logs a tool
    // that fails with its stack trace, and the coding agent keeps stderr in its logs, so each event
    // is written as one line without the stack trace.
    builder.Logging.ClearProviders();
    builder.Logging.AddProvider(new StderrLoggerProvider());
    builder.Logging.SetMinimumLevel(LogLevel.Warning);

    if (run is not null)
        Console.Error.WriteLine($"serving headless agent run {run.AgentRunId} for cluster '{run.Cluster}'");

    builder.Services
        .AddMcpServer()
        .WithStdioServerTransport()
        .WithDbaTools(
            config,
            () => SqliteBackends.FromConfig(config),
            new CamusNodeClientFactory(config, run?.CredentialSource()),
            run is null ? Actor.InteractiveSession : Actor.AgentRun(run.AgentRunId));

    await builder.Build().RunAsync();
    return 0;
}

using DbaBackends backends = SqliteBackends.FromConfig(config);
CamusNodeClientFactory clients = new(config);
using CancellationTokenSource cts = new();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

void Log(string line) => Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {line}");

switch (command)
{
    case "collect":
    {
        CamusDB.Dba.Core.Monitoring.Monitor monitor = new(config, backends, clients);
        bool runAgent = Flag("--agent");

        if (runAgent && !config.Agent.Enabled)
            Log("--agent given but agent.enabled is false in the configuration; findings are only stored.");

        try
        {
            if (Flag("--once"))
                await monitor.RunCycleAsync(runAgent, Log, cts.Token);
            else
            {
                Log($"collecting every {config.CollectIntervalSeconds}s; {backends.Description}; Ctrl+C stops");
                await monitor.RunForeverAsync(runAgent, Log, cts.Token);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Log("stopped");
        }

        return 0;
    }

    case "detect":
    {
        DetectionEngine engine = new(backends.Findings);

        foreach (ClusterConfig cluster in config.Clusters)
        {
            DetectionContext context = new()
            {
                Cluster = cluster,
                Thresholds = config.Thresholds,
                History = backends.History,
                NowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Nodes = await backends.History.LatestNodeStatusAsync(cluster.Name, cts.Token),
                Clients = clients.Create(cluster),
            };

            DetectionSummary summary = await engine.RunAsync(context, cts.Token);
            Log($"[{cluster.Name}] +{summary.Opened} new, {summary.Reopened} reopened, {summary.Updated} updated, {summary.Resolved} resolved"
                + (summary.Skipped.Count > 0 ? $"; skipped: {string.Join("; ", summary.Skipped.Select(kv => $"{kv.Key} ({kv.Value})"))}" : "")
                + (summary.Failed.Count > 0 ? $"; failed: {string.Join("; ", summary.Failed.Select(kv => $"{kv.Key} ({kv.Value})"))}" : ""));
        }

        return 0;
    }

    case "findings":
    {
        IReadOnlyList<StoredFinding> findings = await backends.Findings.ListFindingsAsync(Option("--cluster"), Flag("--all") ? null : FindingStatus.Open, null, 500, cts.Token);

        if (Flag("--json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(findings, DbaConfig.JsonOptions));
            return 0;
        }

        if (findings.Count == 0)
            Console.WriteLine("No findings.");

        foreach (StoredFinding f in findings)
            Console.WriteLine($"{f.Severity,-8} {f.Id,-28} {f.Status.ToString().ToLowerInvariant(),-12} {f.Title}");

        return 0;
    }

    case "set-status":
    {
        if (args.Length < 3 || args[1].StartsWith("--", StringComparison.Ordinal) || args[2].StartsWith("--", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("Usage: camusdb-dba set-status <finding id> <open|acknowledged|suppressed> [--note <text>]");
            return 2;
        }

        if (!Enum.TryParse(args[2], ignoreCase: true, out FindingStatus status) || status == FindingStatus.Resolved)
        {
            Console.Error.WriteLine($"'{args[2]}' is not open, acknowledged or suppressed. A finding resolves on its own when the detector stops seeing it.");
            return 2;
        }

        if (!await backends.Findings.SetFindingStatusAsync(args[1], status, Option("--note"), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Actor.Operator, cts.Token))
        {
            Console.Error.WriteLine($"No finding with id '{args[1]}'.");
            return 1;
        }

        Log($"{args[1]} is now {status.ToString().ToLowerInvariant()}");
        return 0;
    }

    case "report":
    {
        List<string> reports = [];

        foreach (ClusterConfig cluster in config.Clusters)
            reports.Add(await MarkdownReport.RenderAsync(backends.History, backends.Findings, cluster.Name, Flag("--all"), includeRawSql: Flag("--raw-sql"), ct: cts.Token));

        string text = string.Join("\n\n---\n\n", reports);
        string? path = Option("--out");

        if (path is null)
            Console.WriteLine(text);
        else
        {
            File.WriteAllText(path, text);
            Log($"wrote {path}");
        }

        return 0;
    }

    case "agent":
    {
        AgentLauncher launcher = new(config, backends.Findings);
        ClusterConfig cluster = config.GetCluster(Option("--cluster"));
        List<StoredFinding> eligible = await launcher.EligibleAsync(cluster.Name, cts.Token);

        if (eligible.Count == 0)
        {
            Log($"[{cluster.Name}] no open findings at or above {config.Agent.MinSeverity} outside the cooldown");
            return 0;
        }

        Log($"[{cluster.Name}] running {config.Agent.Command} for {eligible.Count} finding(s)");
        int code = await launcher.RunAsync(cluster.Name, eligible, cts.Token);
        Log($"[{cluster.Name}] exit code {code}");
        return code;
    }

    default:
        Console.Error.WriteLine($"Unknown command '{command}'.\n");
        Console.Error.WriteLine(Usage);
        return 2;
}
