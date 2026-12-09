/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Client;
using CamusDB.Dba.Core.Client;
using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.Monitoring;
using CamusDB.Dba.Core.History;
using CamusDB.Dba.Sqlite;

namespace CamusDB.Dba.Tests;

public class TestCollector
{
    private static SqlResult Answer(string? database, string sql) => sql switch
    {
        "SHOW DATABASES" => FakeNode.Table([[("Database", "shop")], [("Database", "dba_whatif_x")], [("Database", "skip")]]),
        "SHOW STATEMENT STATS" => throw new CamusException("CADB0400", "Expected: SHOW ENGINE STATS ..."),
        "SHOW SLOW QUERIES" => FakeNode.Rows(("seq", 1L), ("started_at", "2026-10-01T00:00:00Z"), ("duration_ms", 1500.0), ("database", "shop"),
            ("kind", "select"), ("rows_returned", 1L), ("rows_read", 100L), ("full_scan", true), ("spilled", false), ("outcome", "completed"),
            ("sql", "SELECT * FROM orders WHERE a = 1")),
        "SHOW INDEX USAGE" => FakeNode.Rows(("database", database), ("table", "orders"), ("index", "ix_a"), ("unique", false), ("reads", 3L),
            ("constraint_reads", 0L), ("entries_read", 30L), ("writes", 9L), ("tracked_since", "2026-10-01T00:00:00Z")),
        "SHOW TRANSACTIONS" => FakeNode.Table(
        [
            [("transaction_id", "a-t1.0"), ("database_name", "shop"), ("state", "idle"), ("age_ms", 60_000.0), ("idle_ms", 55_000.0), ("modified_keys", 2L), ("holds_ddl_lock", false)],
            [("transaction_id", "a-t2.0"), ("database_name", "shop"), ("state", "idle"), ("age_ms", 12.0), ("idle_ms", 3.0), ("modified_keys", 1L), ("holds_ddl_lock", false)],
        ]),
        "SHOW PARTITIONS" => FakeNode.Rows(("partition_id", 1L), ("kind", "data"), ("state", "active"), ("leader", null), ("leader_is_local", false),
            ("awaiting_placement", false), ("max_follower_lag", null), ("stalled_followers", null)),
        _ => SqlResult.Empty,
    };

    [Test]
    public async Task OneRejectedViewDoesNotHideTheOthers()
    {
        DbaConfig config = DbaConfig.Default();
        ClusterConfig cluster = new() { Name = "c", Nodes = ["n1"], ExcludeDatabases = ["skip"] };
        FakeNode node = new("n1") { Respond = Answer };

        ClusterSnapshot snapshot = await new SnapshotCollector(config, new FakeFactory(node)).CollectAsync(cluster, false, CancellationToken.None);
        NodeSnapshot n = snapshot.Nodes.Single();

        Assert.That(n.Reachable, Is.True);
        Assert.That(n.Databases, Is.EqualTo(new[] { "shop" }), "experiment branches and excluded databases are never watched");
        Assert.That(n.Has(Capabilities.StatementStats), Is.False);
        Assert.That(n.ViewErrors, Does.ContainKey("SHOW STATEMENT STATS"));
        Assert.That(n.Has(Capabilities.SlowQueries | Capabilities.IndexUsage | Capabilities.EngineStats), Is.True);
        Assert.That(n.IndexUsage.Single().Reads, Is.EqualTo(3));
        Assert.That(n.SlowQueries.Single().FullScan, Is.True);
        Assert.That(n.OpenTransactions.Single().TransactionId, Is.EqualTo("a-t1.0"), "a transaction younger than a second is normal traffic");
        Assert.That(n.Partitions.Single().StalledFollowers, Is.Null, "only the leader measures its followers");
        Assert.That(node.Calls.Where(c => c.StartsWith("query", StringComparison.Ordinal)).All(c => c.Contains(": SHOW ", StringComparison.Ordinal)), Is.True,
            "the collector sends only SHOW statements");
    }

    [Test]
    public async Task AnUnreachableNodeIsRecordedNotThrown()
    {
        FakeNode node = new("n1") { Respond = (_, _) => throw new HttpRequestException("connection refused") };
        ClusterConfig cluster = new() { Name = "c", Nodes = ["n1"] };

        ClusterSnapshot snapshot = await new SnapshotCollector(DbaConfig.Default(), new FakeFactory(node)).CollectAsync(cluster, false, CancellationToken.None);

        Assert.That(snapshot.Nodes.Single().Reachable, Is.False);
        Assert.That(snapshot.Nodes.Single().Error, Does.Contain("connection refused"));
    }

    /// <summary>
    /// Runs one real cycle against a CamusDB node at <c>CAMUS_DBA_TEST_ENDPOINT</c>
    /// (default <c>http://localhost:5095</c>), and skips when no node answers.
    /// </summary>
    [Test]
    public async Task LiveCycleAgainstALocalNode()
    {
        string endpoint = Environment.GetEnvironmentVariable("CAMUS_DBA_TEST_ENDPOINT") ?? "http://localhost:5095";

        DbaConfig config = DbaConfig.Default();
        config.Clusters[0].Nodes = [endpoint];
        CamusNodeClientFactory clients = new(config);

        try
        {
            await clients.Create(config.Clusters[0])[0].QueryAsync(null, "SHOW DATABASES", 1, CancellationToken.None);
        }
        catch (Exception)
        {
            Assert.Ignore($"No CamusDB node answers at {endpoint}.");
        }

        using DbaBackends backends = SqliteBackends.Open(":memory:");
        Core.Monitoring.Monitor monitor = new(config, backends, clients);

        CycleResult result = await monitor.RunClusterAsync(config.Clusters[0], tableStats: true, runAgent: false, log: null, CancellationToken.None);

        Assert.That(result.NodesReachable, Is.EqualTo(1));
        Assert.That(result.Detection.Failed, Is.Empty, string.Join("; ", result.Detection.Failed.Select(kv => $"{kv.Key}: {kv.Value}")));

        NodeStatus status = (await backends.History.LatestNodeStatusAsync("local")).Single();
        Assert.That(status.ViewErrors, Is.Empty, "a current server has every view");
        Assert.That(status.Capabilities, Is.EqualTo(TestHistory.AllViews));
        Assert.That(status.Partitions, Is.Not.Empty);
    }
}
