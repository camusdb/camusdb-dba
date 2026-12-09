/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.Agent;
using CamusDB.Dba.Core.Client;
using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.History;

namespace CamusDB.Dba.Core.Monitoring;

/// <summary>The outcome of one cycle over one cluster, for the log line and the tools.</summary>
public sealed record CycleResult(
    string Cluster,
    long TakenAtMs,
    int NodesReachable,
    int NodesTotal,
    bool TableStatsRead,
    DetectionSummary Detection);

/// <summary>
/// The continuous loop: every <see cref="DbaConfig.CollectIntervalSeconds"/> it collects a snapshot
/// of each cluster, stores it, runs the detectors, and, when enabled, hands new findings to the
/// coding agent.
///
/// <para><b>The agent run does not block collection.</b> A diagnosis can take minutes; the loop
/// starts it in the background and keeps collecting, so the history has no gap while the agent
/// works. At most one agent run per cluster is in flight.</para>
///
/// <para><b>One failing cluster does not stop the others.</b> Each cluster's cycle catches its own
/// errors and reports them in its log line.</para>
/// </summary>
public sealed class Monitor
{
    private readonly DbaConfig config;

    private readonly DbaBackends backends;

    private readonly INodeClientFactory clients;

    private readonly SnapshotCollector collector;

    private readonly DetectionEngine engine;

    private readonly AgentLauncher launcher;

    private readonly Dictionary<string, Task> agentRuns = new(StringComparer.Ordinal);

    private long cycle;

    private long lastPruneMs;

    public Monitor(DbaConfig config, DbaBackends backends, INodeClientFactory clients, DetectionEngine? engine = null)
    {
        if (backends.Sink is null)
            throw new ArgumentException("The configured backends need no collector: they read history from its source. Run detection instead of collection.", nameof(backends));

        this.config = config;
        this.backends = backends;
        this.clients = clients;
        collector = new SnapshotCollector(config, clients);
        this.engine = engine ?? new DetectionEngine(backends.Findings);
        launcher = new AgentLauncher(config, backends.Findings);
    }

    /// <summary>Runs one collection and detection cycle over every cluster.</summary>
    public async Task<IReadOnlyList<CycleResult>> RunCycleAsync(bool runAgent, Action<string>? log, CancellationToken ct)
    {
        bool tableStats = cycle % config.TableStatsEveryCycles == 0;
        cycle++;

        List<CycleResult> results = [];

        foreach (ClusterConfig cluster in config.Clusters)
        {
            try
            {
                results.Add(await RunClusterAsync(cluster, tableStats, runAgent, log, ct).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                log?.Invoke($"[{cluster.Name}] cycle failed: {ex.Message}");
            }
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (now - lastPruneMs > 3_600_000)
        {
            backends.Sink!.Prune(now - config.RetentionDays * 86_400_000L);
            lastPruneMs = now;
        }

        return results;
    }

    /// <summary>Collects, stores and detects for one cluster.</summary>
    public async Task<CycleResult> RunClusterAsync(ClusterConfig cluster, bool tableStats, bool runAgent, Action<string>? log, CancellationToken ct)
    {
        ClusterSnapshot snapshot = await collector.CollectAsync(cluster, tableStats, ct).ConfigureAwait(false);
        backends.Sink!.Store(snapshot);

        DetectionContext context = new()
        {
            Cluster = cluster,
            Thresholds = config.Thresholds,
            History = backends.History,
            NowMs = snapshot.TakenAtMs,
            Nodes = backends.History.LatestNodeStatus(cluster.Name),
            Clients = clients.Create(cluster),
        };

        DetectionSummary detection = await engine.RunAsync(context, ct).ConfigureAwait(false);

        if (runAgent && config.Agent.Enabled)
            StartAgentIfNeeded(cluster.Name, log, ct);

        CycleResult result = new(
            cluster.Name,
            snapshot.TakenAtMs,
            snapshot.Nodes.Count(n => n.Reachable),
            snapshot.Nodes.Count,
            snapshot.TableStatsCollected,
            detection);

        log?.Invoke(Describe(result));
        return result;
    }

    private void StartAgentIfNeeded(string cluster, Action<string>? log, CancellationToken ct)
    {
        lock (agentRuns)
        {
            if (agentRuns.TryGetValue(cluster, out Task? running) && !running.IsCompleted)
                return;

            List<StoredFinding> eligible = launcher.Eligible(cluster, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

            if (eligible.Count == 0)
                return;

            log?.Invoke($"[{cluster}] starting {config.Agent.Command} for {eligible.Count} finding(s): {string.Join(", ", eligible.Select(f => f.Id))}");

            agentRuns[cluster] = Task.Run(async () =>
            {
                int code = await launcher.RunAsync(cluster, eligible, ct).ConfigureAwait(false);
                log?.Invoke($"[{cluster}] agent run finished with exit code {code}");
            }, ct);
        }
    }

    /// <summary>Runs cycles until <paramref name="ct"/> is cancelled.</summary>
    public async Task RunForeverAsync(bool runAgent, Action<string>? log, CancellationToken ct)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(config.CollectIntervalSeconds));

        do
        {
            await RunCycleAsync(runAgent, log, ct).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    public static string Describe(CycleResult r)
    {
        DetectionSummary d = r.Detection;
        string skipped = d.Skipped.Count == 0 ? "" : $" skipped=[{string.Join(", ", d.Skipped.Keys)}]";
        string failed = d.Failed.Count == 0 ? "" : $" failed=[{string.Join("; ", d.Failed.Select(kv => $"{kv.Key}: {kv.Value}"))}]";

        return $"[{r.Cluster}] {DetectionContext.Iso(r.TakenAtMs)} nodes {r.NodesReachable}/{r.NodesTotal}"
            + (r.TableStatsRead ? " +table-stats" : "")
            + $" findings: +{d.Opened} new, {d.Reopened} reopened, {d.Updated} updated, {d.Resolved} resolved{skipped}{failed}";
    }
}
