/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.Detection.Detectors;
using static CamusDB.Dba.Tests.TestHistory;

namespace CamusDB.Dba.Tests;

public class TestDetectors
{
    // ---------------------------------------------------------------------------------------------
    // Missing index
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task MissingIndexFromStatementStatsWithLivePlan()
    {
        using TestHistory h = new();

        NodeSnapshot a = Node("n1", Minutes(0)); a.StatementStats.Add(Stmt("hot", 0, 0));
        NodeSnapshot b = Node("n1", Minutes(30)); b.StatementStats.Add(Stmt("hot", 100, 8_000, rowsRead: 2_000_000, rowsReturned: 1_000, fullScans: 100));
        await h.Add(Minutes(0), a);
        await h.Add(Minutes(30), b);

        FakeNode node = new("n1")
        {
            Respond = (_, sql) => FakeNode.Table(
            [
                [("node", "filter"), ("detail", "region = 'x'")],
                [("node", "table-scan"), ("detail", "table=orders")],
            ]),
        };

        DetectionContext context = new()
        {
            Cluster = h.ClusterConfig,
            Thresholds = h.Thresholds,
            History = h.Store,
            NowMs = Minutes(31),
            Nodes = await h.Store.LatestNodeStatusAsync(Cluster),
            Clients = [node],
        };

        DetectorResult result = await new MissingIndexDetector().RunAsync(context, CancellationToken.None);
        Finding f = result.Findings.Single();

        Assert.That(f.Subject, Is.EqualTo("shape:shop:hot"));
        Assert.That(f.Evidence["read_amplification"]!.GetValue<double>(), Is.EqualTo(2000));
        Assert.That(f.Evidence["candidate_indexes"]![0]!["create"]!.GetValue<string>(), Is.EqualTo("CREATE INDEX dba_orders_region ON orders (region)"));
        Assert.That(node.Calls.Single(c => c.StartsWith("query", StringComparison.Ordinal)), Does.StartWith("query-ro shop: EXPLAIN SELECT"),
            "only a plain EXPLAIN is sent, in a read-only transaction");
    }

    [Test]
    public async Task MissingIndexIgnoresSelectiveStatements()
    {
        using TestHistory h = new();

        NodeSnapshot a = Node("n1", Minutes(0)); a.StatementStats.Add(Stmt("ok", 0, 0));
        NodeSnapshot b = Node("n1", Minutes(30)); b.StatementStats.Add(Stmt("ok", 1000, 80_000, rowsRead: 1000, rowsReturned: 1000));
        await h.Add(Minutes(0), a);
        await h.Add(Minutes(30), b);

        Assert.That((await h.Run(new MissingIndexDetector(), Minutes(31))).Findings, Is.Empty);
    }

    [Test]
    public async Task MissingIndexCatchesAFastStatementThatRunsVeryOften()
    {
        using TestHistory h = new();

        NodeSnapshot a = Node("n1", Minutes(0));
        a.StatementStats.Add(Stmt("fast", 0, 0));
        a.StatementStats.Add(Stmt("other", 0, 0, sql: "SELECT * FROM t WHERE id = 1"));
        NodeSnapshot b = Node("n1", Minutes(30));
        b.StatementStats.Add(Stmt("fast", 100_000, 300_000, rowsRead: 50_000_000, rowsReturned: 100_000, fullScans: 100_000));
        b.StatementStats.Add(Stmt("other", 100_000, 1_000_000, rowsRead: 100_000, rowsReturned: 100_000));
        await h.Add(Minutes(0), a);
        await h.Add(Minutes(30), b);

        Finding f = (await h.Run(new MissingIndexDetector(), Minutes(31))).Findings.Single();
        Assert.That(f.Subject, Is.EqualTo("shape:shop:fast"), "3 ms per call, but 23% of the statement time");
    }

    [Test]
    public async Task MissingIndexFallsBackToTheSlowLog()
    {
        using TestHistory h = new();
        const Capabilities NoStatementStats = AllViews & ~Capabilities.StatementStats;

        NodeSnapshot a = Node("n1", Minutes(10), NoStatementStats);

        for (int i = 1; i <= 4; i++)
            a.SlowQueries.Add(new SlowQueryRow(i, Minutes(i), 4000, "shop", null, "select", 12, 2_400_000, true, false, "completed", null,
                $"SELECT * FROM orders WHERE region = 'r{i}'", Core.Analysis.SqlFingerprint.Of($"SELECT * FROM orders WHERE region = 'r{i}'")));

        await h.Add(Minutes(10), a);

        Finding f = (await h.Run(new MissingIndexDetector(), Minutes(11))).Findings.Single();
        Assert.That(f.Evidence["source"]!.GetValue<string>(), Is.EqualTo("slow_query_log"));
        Assert.That(f.Evidence["calls"]!.GetValue<long>(), Is.EqualTo(4));
    }

    // ---------------------------------------------------------------------------------------------
    // Unused index
    // ---------------------------------------------------------------------------------------------

    private static async Task IndexHistory(TestHistory h, Func<string, int, IndexUsageRow[]> rowsPerNodeAndDay, int days = 9)
    {
        for (int day = 0; day <= days; day++)
        {
            long at = T0 + day * 86_400_000L;
            NodeSnapshot n1 = Node("n1", at);
            NodeSnapshot n2 = Node("n2", at);
            n1.IndexUsage.AddRange(rowsPerNodeAndDay("n1", day));
            n2.IndexUsage.AddRange(rowsPerNodeAndDay("n2", day));
            await h.Add(at, n1, n2);
        }
    }

    [Test]
    public async Task UnusedIndexNeedsZeroReadsOnEveryNodeForTheWholeWindow()
    {
        using TestHistory h = new();

        await IndexHistory(h, (node, day) =>
        [
            Idx("ix_unused", reads: 5, writes: 100 * day),                                    // reads stopped before the agent watched
            Idx("ix_used_on_n2", reads: node == "n2" ? day : 0, writes: 100 * day),           // read on one node only
            Idx("ix_unique", reads: 0, writes: 100 * day, unique: true),
            Idx("~pk", reads: 0, writes: 100 * day, unique: true),
            Idx("~fk_orders_customer", reads: 0, writes: 100 * day),                          // made by the engine for a foreign key
            Idx("ix_fk", reads: 0, writes: 100 * day, constraintReads: day),
        ]);

        DetectorResult result = await h.Run(new UnusedIndexDetector(), T0 + 9 * 86_400_000L + 60_000);

        Finding f = result.Findings.Single();
        Assert.That(f.Subject, Is.EqualTo("shop.orders.ix_unused"));
        Assert.That(f.Severity, Is.EqualTo(Severity.Warning), "it takes writes");
        Assert.That(f.Evidence["index_entries_written"]!.GetValue<long>(), Is.EqualTo(2 * 100 * 7), "seven daily snapshots fall inside the seven-day window, on two nodes");
    }

    [Test]
    public async Task UnusedIndexWaitsForAFullWindowOfObservation()
    {
        using TestHistory h = new();

        await IndexHistory(h, (_, day) => [Idx("ix", reads: 0, writes: day)], days: 3);

        Assert.That((await h.Run(new UnusedIndexDetector(), T0 + 3 * 86_400_000L + 60_000)).Findings, Is.Empty);
    }

    [Test]
    public async Task UnusedIndexSkipsWhenAViewIsMissing()
    {
        using TestHistory h = new();
        await h.Add(Minutes(0), Node("n1", Minutes(0)), Node("n2", Minutes(0), AllViews & ~Capabilities.IndexUsage));

        DetectorResult result = await h.Run(new UnusedIndexDetector(), Minutes(1));
        Assert.That(result.Ran, Is.False);
    }

    // ---------------------------------------------------------------------------------------------
    // Latency
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task LatencyRegressionWithPlanChange()
    {
        using TestHistory h = new();

        // Baseline: 10 ms per call for 24 h; then 60 ms per call with a plan change.
        long calls = 0;
        double total = 0;
        long planChanges = 0;

        for (int minute = 0; minute <= 24 * 60 + 15; minute += 5)
        {
            bool recent = minute > 24 * 60;
            calls += 50;
            total += 50 * (recent ? 60 : 10);
            if (minute == 24 * 60 + 5) planChanges++;

            NodeSnapshot n = Node("n1", Minutes(minute));
            n.StatementStats.Add(Stmt("q", calls, total, rowsRead: calls * 10, rowsReturned: calls, planChanges: planChanges));
            await h.Add(Minutes(minute), n);
        }

        DetectorResult result = await h.Run(new LatencyDetector(), Minutes(24 * 60 + 16));
        Finding f = result.Findings.Single(x => x.Subject.StartsWith("regression:", StringComparison.Ordinal));

        Assert.That(f.Evidence["latency_ratio"]!.GetValue<double>(), Is.GreaterThan(4));
        Assert.That(f.Evidence["plan_changed"]!.GetValue<bool>(), Is.True);
    }

    [Test]
    public async Task LatencySkipsWithoutABaseline()
    {
        using TestHistory h = new();
        await h.Add(Minutes(0), Node("n1", Minutes(0)));

        Assert.That((await h.Run(new LatencyDetector(), Minutes(5))).Ran, Is.False);
    }

    // ---------------------------------------------------------------------------------------------
    // Statistics, contention, configuration, resources
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task StaleStatisticsAfterTheGracePeriod()
    {
        using TestHistory h = new();

        TableStatsRow Table(long stale) => new("shop", "orders", 10_000, T0 - 86_400_000, stale, ["~pk"]);
        TableStatsRow Never = new("shop", "events", 50_000, null, 50_000, ["~pk"]);
        TableStatsRow Small = new("shop", "tiny", 10, null, 10, ["~pk"]);

        await h.Add(Minutes(0), [Table(8_000), Never, Small], Node("n1", Minutes(0)));
        await h.Add(Minutes(60 * 3), [Table(9_000), Never, Small], Node("n1", Minutes(60 * 3)));

        DetectorResult result = await h.Run(new StaleStatisticsDetector(), Minutes(60 * 3 + 1));

        Assert.That(result.Findings.Select(f => f.Subject), Is.EquivalentTo(new[] { "shop.orders", "shop.events" }));
    }

    [Test]
    public async Task ContentionFromRetriesAndAdmissionGate()
    {
        using TestHistory h = new();

        NodeSnapshot a = Node("n1", Minutes(0));
        a.StatementStats.Add(Stmt("upd", 0, 0, kind: "update"));
        a.EngineMetrics.Add(new EngineMetric("kahuna", "kahuna.transactions.range_lock_acquire_intent_conflicts", "", "counter", 0, 0, null, null, null));

        NodeSnapshot b = Node("n1", Minutes(10));
        b.StatementStats.Add(Stmt("upd", 200, 2_000, retries: 40, errors: 40, kind: "update"));
        b.EngineMetrics.Add(new EngineMetric("kahuna", "kahuna.transactions.range_lock_acquire_intent_conflicts", "", "counter", 5_000, 5_000, null, null, null));
        b.EngineMetrics.Add(new EngineMetric("kahuna", "kahuna.tx_admission.queued", "priority=normal", "gauge", 1, null, null, null, 3));

        await h.Add(Minutes(0), a);
        await h.Add(Minutes(10), b);

        DetectorResult result = await h.Run(new ContentionDetector(), Minutes(11));

        Assert.That(result.Findings.Select(f => f.Subject), Is.EquivalentTo(new[] { "shape:shop:upd", "node:n1" }));
        Assert.That(result.Findings.Single(f => f.Subject == "shape:shop:upd").Severity, Is.EqualTo(Severity.Warning));
    }

    /// <summary>
    /// The engine reports the rejections as a gauge with a running total, so the value stays above
    /// zero until the node restarts. Only growth in the window is a problem that exists now.
    /// </summary>
    [TestCase(7, 7, false)]
    [TestCase(7, 9, true)]
    public async Task OldAdmissionRejectionsAreNotReportedAgain(double before, double after, bool reported)
    {
        using TestHistory h = new();

        foreach ((double minute, double total) in new[] { (0.0, before), (10.0, after) })
        {
            NodeSnapshot n = Node("n1", Minutes(minute));
            n.EngineMetrics.Add(new EngineMetric("kahuna", "kahuna.tx_admission.rejected_queue_full", "gate=session,priority=Normal", "gauge", 1, null, null, null, total));
            await h.Add(Minutes(minute), n);
        }

        DetectorResult result = await h.Run(new ContentionDetector(), Minutes(11));

        Assert.That(result.Findings.Select(f => f.Subject), Is.EqualTo(reported ? new[] { "node:n1" } : []));

        if (reported)
            Assert.That(result.Findings[0].Evidence["tx_admission_rejected_queue_full"]!.GetValue<double>(), Is.EqualTo(after - before));
    }

    [Test]
    public async Task IdleTransactionsThatHoldLocksAreReported()
    {
        using TestHistory h = new();
        NodeSnapshot n = Node("n1", Minutes(0));
        n.OpenTransactions.Add(Tx("a-t1.0", idleMs: 45_000, modifiedKeys: 3, ageMs: 120_000));
        n.OpenTransactions.Add(Tx("a-t2.0", idleMs: 90_000, modifiedKeys: 0));                  // holds nothing
        n.OpenTransactions.Add(Tx("a-t3.0", idleMs: 2_000, modifiedKeys: 5));                   // a normal pause
        n.OpenTransactions.Add(Tx("a-t4.0", idleMs: 0, modifiedKeys: 5, ageMs: 90_000, state: "running"));
        await h.Add(Minutes(0), n);

        Finding f = (await h.Run(new ContentionDetector(), Minutes(1))).Findings.Single();

        Assert.That(f.Subject, Is.EqualTo("idle_transactions:n1"));
        Assert.That(f.Severity, Is.EqualTo(Severity.Warning));
        Assert.That(f.Evidence["transactions"]!.AsArray(), Has.Count.EqualTo(1));
        Assert.That(f.Evidence["transactions"]![0]!["transaction_id"]!.GetValue<string>(), Is.EqualTo("a-t1.0"));
        Assert.That(f.Evidence["oldest_age_seconds"]!.GetValue<double>(), Is.EqualTo(120));
    }

    [Test]
    public async Task AnIdleTransactionWithTheDdlLockIsCritical()
    {
        using TestHistory h = new();
        NodeSnapshot n = Node("n1", Minutes(0));
        n.OpenTransactions.Add(Tx("a-t1.0", idleMs: 45_000, modifiedKeys: 0, holdsDdlLock: true));
        await h.Add(Minutes(0), n);

        Assert.That((await h.Run(new ContentionDetector(), Minutes(1))).Findings.Single().Severity, Is.EqualTo(Severity.Critical));
    }

    [Test]
    public async Task FollowersThatDoNotKeepUpAreReportedByTheirLeader()
    {
        using TestHistory h = new();

        static PartitionRow P(long id, bool local, long? lag, long? stalled, bool awaiting = false) =>
            new(id, "data", "active", "n1", local, awaiting, 10, 0, 1, lag, stalled);

        NodeSnapshot n1 = Node("n1", Minutes(0));
        n1.Partitions.AddRange([P(1, true, 50, 0), P(2, true, 25_000, 0), P(3, true, null, 1), P(4, false, null, null, awaiting: true)]);
        NodeSnapshot n2 = Node("n2", Minutes(0));
        n2.Partitions.AddRange([P(1, false, null, null), P(2, false, null, null), P(3, false, null, null), P(4, true, 0, 0, awaiting: true)]);
        await h.Add(Minutes(0), n1, n2);

        DetectorResult result = await h.Run(new ResourcesDetector(), Minutes(1));
        Finding followers = result.Findings.Single(f => f.Subject == "followers:n1");

        Assert.That(result.Findings.Select(f => f.Subject), Is.EquivalentTo(new[] { "followers:n1", "partitions_awaiting_placement" }));
        Assert.That(followers.Evidence["partitions_behind"]!.GetValue<int>(), Is.EqualTo(2));
        Assert.That(followers.Evidence["max_follower_lag"]!.GetValue<long>(), Is.EqualTo(25_000));
    }

    [Test]
    public async Task AStalledRaftLogAndJoinFallbacksAreReported()
    {
        using TestHistory h = new();

        NodeSnapshot a = Node("n1", Minutes(0));
        a.EngineMetrics.Add(new EngineMetric("kommander", "raft.wal.write_stalled", "", "gauge", 1, null, null, null, 0));
        NodeSnapshot b = Node("n1", Minutes(10));
        b.EngineMetrics.Add(new EngineMetric("kommander", "raft.wal.write_stalled", "", "gauge", 1, null, null, null, 1));
        b.EngineMetrics.Add(new EngineMetric("camusdb", "join.nested_loop_fallbacks", "", "counter", 4, 4, null, null, null));
        b.Variables.Add(new VariableRow("spill_enabled", "false", "true", "config", "runtime", "node"));
        await h.Add(Minutes(0), a);
        await h.Add(Minutes(10), b);

        DetectorResult result = await h.Run(new ResourcesDetector(), Minutes(11));

        Assert.That(result.Findings.Single(f => f.Subject == "raft:n1").Severity, Is.EqualTo(Severity.Critical));

        Finding join = result.Findings.Single(f => f.Subject == "join_fallback:n1");
        Assert.That(join.Evidence["nested_loop_fallbacks"]!.GetValue<double>(), Is.EqualTo(4));
        Assert.That(join.Evidence["spill_enabled"]!.GetValue<string>(), Is.EqualTo("false"));
    }

    [Test]
    public async Task ASettingThatChangedWithARestartIsInEffect()
    {
        using TestHistory h = new();

        NodeSnapshot Snap(double minute, string value, long uptimeSeconds)
        {
            NodeSnapshot s = Node("n1", Minutes(minute));
            s.Variables.Add(new VariableRow("kahuna.wal_shards", value, "8", "default", "restart", "node"));
            s.Resources = new NodeResources(100, 50, false, null, null, null, null, null, null, uptimeSeconds);
            return s;
        }

        await h.Add(Minutes(0), Snap(0, "4", 3600));
        await h.Add(Minutes(10), Snap(10, "8", 120));

        Assert.That((await h.Run(new ConfigurationDetector(), Minutes(11))).Findings, Is.Empty, "the node restarted 8 minutes after the first snapshot and read the new value then");
    }

    [Test]
    public async Task ConfigurationDriftAndPendingRestart()
    {
        using TestHistory h = new();

        NodeSnapshot Snap(string node, long at, string isolation, string spill)
        {
            NodeSnapshot s = Node(node, at);
            s.Variables.Add(new VariableRow("default_isolation_level", isolation, "serializable", "config", "runtime", "cluster"));
            s.Variables.Add(new VariableRow("spill_threshold_rows", spill, "500000", "config", "restart", "node"));
            s.Resources = new NodeResources(100, 50, false, null, null, null, null, null, null, UptimeSeconds: 3600);
            return s;
        }

        await h.Add(Minutes(0), Snap("n1", Minutes(0), "serializable", "500000"), Snap("n2", Minutes(0), "serializable", "500000"));
        await h.Add(Minutes(10), Snap("n1", Minutes(10), "serializable", "100000"), Snap("n2", Minutes(10), "read_committed", "500000"));

        DetectorResult result = await h.Run(new ConfigurationDetector(), Minutes(11));
        string[] subjects = [.. result.Findings.Select(f => f.Subject)];

        Assert.That(subjects, Does.Contain("drift:default_isolation_level"));
        Assert.That(subjects, Does.Contain("pending_restart:n1"));
        Assert.That(subjects, Does.Not.Contain("pending_restart:n2"));
    }

    [Test]
    public async Task DiskBelowWatermarkIsCritical()
    {
        using TestHistory h = new();
        NodeSnapshot n = Node("n1", Minutes(0));
        n.Resources = new NodeResources(1000, 30, true, null, null, null, null, null, null, null);
        await h.Add(Minutes(0), n);

        Finding f = (await h.Run(new ResourcesDetector(), Minutes(1))).Findings.Single();
        Assert.That(f.Severity, Is.EqualTo(Severity.Critical));
    }

    [Test]
    public async Task ObservabilityReportsUnreachableNodesAndMissingViews()
    {
        using TestHistory h = new();

        NodeSnapshot ok = Node("n1", Minutes(0), AllViews & ~Capabilities.IndexUsage);
        ok.ViewErrors["SHOW INDEX USAGE"] = "CADB0406: (line 1, col 12) Syntax error";
        NodeSnapshot down = new() { Cluster = Cluster, Node = "n2", TakenAtMs = Minutes(0), Reachable = false, Error = "connection refused" };
        await h.Add(Minutes(0), ok, down);

        DetectorResult result = await h.Run(new ObservabilityDetector(), Minutes(1));

        Assert.That(result.Findings.Select(f => f.Subject), Is.EquivalentTo(new[] { "unreachable:n2", "view:SHOW INDEX USAGE:n1" }));
    }

    /// <summary>
    /// The client and a node that requires TLS both answer CADB0519, and the fixes differ: only the client's
    /// refusal goes away with allow_insecure_credentials. The client refuses only plain http to another host
    /// with the option off, so every other case is the node.
    /// </summary>
    [TestCase("http://10.142.0.2:5096", false, "client", "The collector refuses to send credentials to http://10.142.0.2:5096 over http (CADB0519)")]
    [TestCase("http://10.142.0.2:5096", true, "node", "Node http://10.142.0.2:5096 requires TLS for a login (CADB0519)")]
    [TestCase("https://db.example:7141", false, "node", "Node https://db.example:7141 requires TLS for a login (CADB0519)")]
    public async Task ObservabilityNamesWhichSideRefusedTheCredentials(string endpoint, bool allow, string refusedBy, string title)
    {
        using TestHistory h = new();
        h.ClusterConfig.AllowInsecureCredentials = allow;

        string error = refusedBy == "client"
            ? "CADB0519: This connection string configures credentials against the Endpoint, which is neither https nor loopback."
            : "CADB0519: Authentication is enabled and requires a TLS (HTTPS) connection";
        await h.Add(Minutes(0), new NodeSnapshot { Cluster = Cluster, Node = endpoint, TakenAtMs = Minutes(0), Reachable = false, Error = error });

        Finding f = (await h.Run(new ObservabilityDetector(), Minutes(1))).Findings.Single();

        Assert.That(f.Subject, Is.EqualTo($"credentials_refused:{endpoint}"));
        Assert.That(f.Title, Is.EqualTo(title));
        Assert.That((string?)f.Evidence["refused_by"], Is.EqualTo(refusedBy));
        Assert.That((bool?)f.Evidence["allow_insecure_credentials"], Is.EqualTo(allow));
        Assert.That((string?)f.Evidence["at"], Is.EqualTo(DetectionContext.Iso(Minutes(0))), "the time in the summary is in the evidence");
    }

    [Test]
    public async Task ObservabilityReportsAFullStatementStatsTable()
    {
        using TestHistory h = new();

        NodeSnapshot a = Node("n1", Minutes(0));
        a.EngineMetrics.Add(new EngineMetric("camusdb", "statement_stats.dropped", "", "counter", 0, 0, null, null, null));
        NodeSnapshot b = Node("n1", Minutes(5));
        b.EngineMetrics.Add(new EngineMetric("camusdb", "statement_stats.dropped", "", "counter", 12, 12, null, null, null));
        await h.Add(Minutes(0), a);
        await h.Add(Minutes(5), b);

        DetectorResult result = await h.Run(new ObservabilityDetector(), Minutes(6));
        Finding f = result.Findings.Single(x => x.Subject == "statement_stats_full:n1");
        Assert.That(f.Evidence["shapes_refused"]!.GetValue<double>(), Is.EqualTo(12));
    }

    // ---------------------------------------------------------------------------------------------
    // Engine
    // ---------------------------------------------------------------------------------------------

    private sealed class ScriptedDetector(string name, Func<DetectorResult> run) : IDetector
    {
        public string Name { get; } = name;

        public Task<DetectorResult> RunAsync(DetectionContext context, CancellationToken ct) => Task.FromResult(run());
    }

    [Test]
    public async Task ASkippedDetectorNeverResolvesItsFindings()
    {
        using TestHistory h = new();
        bool skip = false;

        ScriptedDetector detector = new("scripted", () =>
        {
            if (skip)
                return DetectorResult.Skipped("view missing");

            DetectorResult r = new();
            r.Findings.Add(new Finding { Cluster = Cluster, Detector = "scripted", Category = "index", Subject = "x", Severity = Severity.Warning, Title = "t", Summary = "s" });
            return r;
        });

        DetectionEngine engine = new(h.Store, [detector]);
        h.Thresholds.ResolveAfterCleanRuns = 1;

        DetectionSummary first = await engine.RunAsync(await h.Context(Minutes(0)), CancellationToken.None);
        Assert.That(first.Opened, Is.EqualTo(1));

        skip = true;
        for (int i = 1; i <= 5; i++)
            await engine.RunAsync(await h.Context(Minutes(i)), CancellationToken.None);

        Assert.That(await h.Store.ListFindingsAsync(Cluster, FindingStatus.Open, null), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AFailingDetectorDoesNotStopTheOthers()
    {
        using TestHistory h = new();

        DetectionEngine engine = new(h.Store,
        [
            new ScriptedDetector("broken", () => throw new InvalidOperationException("bug")),
            new ScriptedDetector("fine", () =>
            {
                DetectorResult r = new();
                r.Findings.Add(new Finding { Cluster = Cluster, Detector = "fine", Category = "index", Subject = "y", Severity = Severity.Info, Title = "t", Summary = "s" });
                return r;
            }),
        ]);

        DetectionSummary summary = await engine.RunAsync(await h.Context(Minutes(0)), CancellationToken.None);

        Assert.That(summary.Failed.Keys, Is.EqualTo(new[] { "broken" }));
        Assert.That(summary.Opened, Is.EqualTo(1));
    }
}
