/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Diagnostics;
using System.Text;
using CamusDB.Dba.Core.Client;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.History;
using CamusDB.Dba.Core.Safety;

namespace CamusDB.Dba.Core.Agent;

/// <summary>
/// Starts a coding agent (Claude Code or Codex) in headless mode to diagnose open findings, and
/// records the run.
///
/// <para><b>The agent decides nothing on its own authority.</b> It reads the findings and the
/// history through the read-only MCP tools, may run a branch experiment when the operator allowed
/// them, and writes a recommendation with <c>record_recommendation</c>. It never applies a change:
/// the MCP server has no tool that writes to a production database, and AGENTS.md tells the agent
/// so. The launcher only chooses when to start it.</para>
///
/// <para><b>When it starts.</b> Only for findings at or above
/// <see cref="AgentConfig.MinSeverity"/> that are open, and not diagnosed within
/// <see cref="AgentConfig.CooldownMinutes"/>. All qualifying findings of one cluster go to one run,
/// because they often share a cause (a stale table behind a missing-index finding and a latency
/// regression) and one agent that sees all of them can say so. The collector also waits
/// <see cref="AgentConfig.MinMinutesBetweenRuns"/> between two runs of a cluster.</para>
///
/// <para><b>What the agent receives.</b> The prompt names each finding by id, severity and
/// detector, never by title: a title quotes cluster data, and the prompt is the one text the agent
/// reads as its instructions. The agent's environment has no <c>CAMUS_DBA_*</c> variable except the
/// cluster name and the path of the <see cref="AgentRunFile"/>, which holds the credentials for the
/// MCP server. A run does not start when the working directory has no AGENTS.md: the agent would
/// run without its rules.</para>
/// </summary>
public sealed class AgentLauncher
{
    private readonly DbaConfig config;

    private readonly IFindingStore store;

    private readonly TimeProvider time;

    private readonly NodeCredentialSource? credentials;

    /// <summary>
    /// Keeps the arguments and does nothing else. A host that never starts a run reads no prompt file
    /// and needs no working directory.
    /// </summary>
    /// <param name="credentials">Where the credentials that the run file hands to the MCP server come from; null for the environment.</param>
    public AgentLauncher(DbaConfig config, IFindingStore store, TimeProvider? time = null, NodeCredentialSource? credentials = null)
    {
        this.config = config;
        this.store = store;
        this.time = time ?? TimeProvider.System;
        this.credentials = credentials;
    }

    private long NowMs => time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>The findings of <paramref name="cluster"/> that a run should diagnose now.</summary>
    public async Task<List<StoredFinding>> EligibleAsync(string cluster, CancellationToken ct)
    {
        long nowMs = NowMs;
        long cooldown = config.Agent.CooldownMinutes * 60_000L;

        return [.. (await store.ListFindingsAsync(cluster, FindingStatus.Open, config.Agent.MinSeverity, 50, ct).ConfigureAwait(false))
            .Where(f => f.LastAgentRunMs is null || nowMs - f.LastAgentRunMs >= cooldown)];
    }

    /// <summary>The prompt that starts a run: the template in <c>prompts/diagnose.md</c> with the ids filled in.</summary>
    public string BuildPrompt(string cluster, IReadOnlyList<StoredFinding> findings)
    {
        string workdir = WorkingDirectory();
        string templatePath = Path.Combine(workdir, "prompts", "diagnose.md");

        string template = File.Exists(templatePath)
            ? File.ReadAllText(templatePath)
            : "Diagnose the open findings {finding_ids} on cluster {cluster}. Follow AGENTS.md. Record one recommendation per finding with record_recommendation. Do not apply any change.";

        // Ids, severities and detector names come from the agent's own code. The title quotes
        // statement text and names from the cluster, so the agent reads it with get_finding, where
        // it is tool output and not part of the instructions.
        StringBuilder list = new();
        foreach (StoredFinding f in findings)
            list.AppendLine($"- {f.Id} [{f.Severity.ToString().ToLowerInvariant()}] detector {f.Detector}");

        return template
            .Replace("{cluster}", cluster, StringComparison.Ordinal)
            .Replace("{finding_ids}", string.Join(", ", findings.Select(f => f.Id)), StringComparison.Ordinal)
            .Replace("{finding_list}", list.ToString().TrimEnd(), StringComparison.Ordinal);
    }

    /// <summary>
    /// The directory the agent runs in: <see cref="AgentConfig.WorkingDirectory"/>, or the directory
    /// of the configuration file. Never the current directory: a run started elsewhere would load that
    /// directory's MCP configuration and instructions. It must hold AGENTS.md, the prompts and the MCP
    /// configuration.
    /// </summary>
    public string WorkingDirectory()
    {
        if (config.Agent.WorkingDirectory is { Length: > 0 } configured)
            return DbaConfig.ResolvePath(configured);

        if (config.SourcePath is not null && Path.GetDirectoryName(config.SourcePath) is { Length: > 0 } directory)
            return directory;

        throw new InvalidOperationException("Set agent.working_directory, or read the configuration from a file: the agent does not run in the current directory.");
    }

    /// <summary>
    /// False when the collector started a run for <paramref name="cluster"/> less than
    /// <see cref="AgentConfig.MinMinutesBetweenRuns"/> ago.
    /// </summary>
    public async Task<bool> RunAllowedNowAsync(string cluster, CancellationToken ct) =>
        await store.LastAgentRunStartMsAsync(cluster, ct).ConfigureAwait(false) is not { } last
        || NowMs - last >= config.Agent.MinMinutesBetweenRuns * 60_000L;

    /// <summary>
    /// The environment of the agent process: the collector's own, without any <c>CAMUS_DBA_*</c>
    /// variable and without the credential variables the configuration names, plus the cluster name,
    /// the run file and the configuration path.
    /// </summary>
    public static void PrepareEnvironment(IDictionary<string, string?> environment, DbaConfig config, string cluster, string runFile)
    {
        HashSet<string> credentials = new(config.Clusters.SelectMany(c => c.CredentialVariables().Select(v => v.Variable)), StringComparer.Ordinal);

        foreach (string name in environment.Keys.ToList())
            if (name.StartsWith(ClusterConfig.CredentialPrefix, StringComparison.OrdinalIgnoreCase) || credentials.Contains(name))
                environment.Remove(name);

        environment["CAMUS_DBA_CLUSTER"] = cluster;
        environment[AgentRunFile.Variable] = runFile;

        if (config.SourcePath is not null)
            environment["CAMUS_DBA_CONFIG"] = config.SourcePath;
    }

    /// <summary>
    /// Runs the agent once for <paramref name="findings"/> and waits for it, up to
    /// <see cref="AgentConfig.TimeoutMinutes"/>. Returns the exit code; a timeout kills the process
    /// tree and returns -1.
    /// </summary>
    public async Task<int> RunAsync(string cluster, IReadOnlyList<StoredFinding> findings, CancellationToken ct)
    {
        if (findings.Count == 0)
            return 0;

        long now = NowMs;
        string commandLine = $"{config.Agent.Command} {string.Join(' ', config.Agent.Args)}";
        long runId = await store.StartAgentRunAsync(cluster, commandLine, findings.Select(f => f.Id), now, ct).ConfigureAwait(false);
        await store.MarkAgentRunAsync(findings.Select(f => f.Id), now, ct).ConfigureAwait(false);

        StringBuilder output = new();
        DirectoryInfo? privateDirectory = null;

        try
        {
            string workdir = WorkingDirectory();

            if (!File.Exists(Path.Combine(workdir, "AGENTS.md")))
                throw new InvalidOperationException($"{Path.Combine(workdir, "AGENTS.md")} does not exist. The agent would run without its rules, so the run did not start.");

            string prompt = BuildPrompt(cluster, findings);

            // The prompt and the credentials go to a directory only this user can open, and both
            // files are 0600. The directory is deleted when the run ends.
            privateDirectory = PrivateFiles.CreateTempDirectory("camusdb-dba-run-");
            string promptFile = Path.Combine(privateDirectory.FullName, "prompt.md");
            string runFile = Path.Combine(privateDirectory.FullName, "run.json");

            PrivateFiles.Write(promptFile, prompt);
            NodeCredentials login = await NodeCredentials.ResolveAsync(config.GetCluster(cluster), credentials, ct).ConfigureAwait(false);
            new AgentRunFile(config.SourcePath, runId, cluster, login).Write(runFile);

            ProcessStartInfo start = new(config.Agent.Command)
            {
                WorkingDirectory = workdir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
            };

            foreach (string arg in config.Agent.Args)
                start.ArgumentList.Add(arg
                    .Replace("{prompt}", prompt, StringComparison.Ordinal)
                    .Replace("{prompt_file}", promptFile, StringComparison.Ordinal)
                    .Replace("{run_file}", runFile, StringComparison.Ordinal)
                    .Replace("{workdir}", workdir, StringComparison.Ordinal));

            PrepareEnvironment(start.Environment, config, cluster, runFile);

            using Process process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start '{config.Agent.Command}'.");
            process.StandardInput.Close();

            Task stdout = PumpAsync(process.StandardOutput, output);
            Task stderr = PumpAsync(process.StandardError, output);

            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(config.Agent.TimeoutMinutes));

            int exitCode;

            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
                exitCode = process.ExitCode;
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                output.AppendLine(ct.IsCancellationRequested ? "[cancelled]" : $"[killed after {config.Agent.TimeoutMinutes} min]");
                exitCode = -1;
            }

            // Not with ct: a cancelled run also needs its end recorded.
            await store.FinishAgentRunAsync(runId, exitCode, output.ToString(), NowMs, CancellationToken.None).ConfigureAwait(false);
            return exitCode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await store.FinishAgentRunAsync(runId, -2, output + ex.Message, NowMs, CancellationToken.None).ConfigureAwait(false);
            return -2;
        }
        finally
        {
            if (privateDirectory is not null)
            {
                try
                {
                    privateDirectory.Delete(recursive: true);
                }
                catch (IOException)
                {
                    // Gone already, or a file is still open; the system temp cleanup removes it.
                }
            }
        }
    }

    private static async Task PumpAsync(StreamReader reader, StringBuilder into)
    {
        string? line;
        while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) is not null)
            lock (into)
                into.AppendLine(line);
    }
}
