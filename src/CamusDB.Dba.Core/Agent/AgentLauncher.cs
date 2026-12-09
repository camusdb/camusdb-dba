/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Diagnostics;
using System.Text;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.History;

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
/// regression) and one agent that sees all of them can say so.</para>
/// </summary>
public sealed class AgentLauncher
{
    private readonly DbaConfig config;

    private readonly IFindingStore store;

    private readonly TimeProvider time;

    /// <summary>
    /// Keeps the arguments and does nothing else. A host that never starts a run reads no prompt file
    /// and needs no working directory.
    /// </summary>
    public AgentLauncher(DbaConfig config, IFindingStore store, TimeProvider? time = null)
    {
        this.config = config;
        this.store = store;
        this.time = time ?? TimeProvider.System;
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

        StringBuilder list = new();
        foreach (StoredFinding f in findings)
            list.AppendLine($"- {f.Id} [{f.Severity.ToString().ToLowerInvariant()}] {f.Title}");

        return template
            .Replace("{cluster}", cluster, StringComparison.Ordinal)
            .Replace("{finding_ids}", string.Join(", ", findings.Select(f => f.Id)), StringComparison.Ordinal)
            .Replace("{finding_list}", list.ToString().TrimEnd(), StringComparison.Ordinal);
    }

    /// <summary>
    /// The directory the agent runs in: <see cref="AgentConfig.WorkingDirectory"/>, or the current
    /// directory. It must hold AGENTS.md, the prompts and the MCP configuration, so the collector is
    /// normally started from the repository root.
    /// </summary>
    public string WorkingDirectory() =>
        DbaConfig.ResolvePath(config.Agent.WorkingDirectory ?? Environment.CurrentDirectory);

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
        string prompt = BuildPrompt(cluster, findings);
        string workdir = WorkingDirectory();
        string promptFile = Path.Combine(Path.GetTempPath(), $"camusdb-dba-prompt-{Guid.NewGuid():N}.md");
        await File.WriteAllTextAsync(promptFile, prompt, ct).ConfigureAwait(false);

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
                .Replace("{workdir}", workdir, StringComparison.Ordinal));

        start.Environment["CAMUS_DBA_CLUSTER"] = cluster;

        string commandLine = $"{config.Agent.Command} {string.Join(' ', config.Agent.Args)}";
        long runId = await store.StartAgentRunAsync(cluster, commandLine, findings.Select(f => f.Id), now, ct).ConfigureAwait(false);
        await store.MarkAgentRunAsync(findings.Select(f => f.Id), now, ct).ConfigureAwait(false);

        StringBuilder output = new();

        try
        {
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
            File.Delete(promptFile);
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
