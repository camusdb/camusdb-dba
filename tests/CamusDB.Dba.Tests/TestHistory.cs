/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.History;
using CamusDB.Dba.Sqlite;

namespace CamusDB.Dba.Tests;

/// <summary>
/// Builds a history in an in-memory store from snapshots at chosen times, so a detector can be
/// tested against a known sequence of cumulative counters without a server.
/// </summary>
internal sealed class TestHistory : IDisposable
{
    public const string Cluster = "test";

    public const Capabilities AllViews =
        Capabilities.EngineStats | Capabilities.Variables | Capabilities.SlowQueries | Capabilities.StatementStats
        | Capabilities.IndexUsage | Capabilities.NodeStats | Capabilities.RunningQueries
        | Capabilities.Transactions | Capabilities.Partitions;

    public static readonly long T0 = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    public SqliteHistoryStore Store { get; } = new(":memory:");

    public Thresholds Thresholds { get; } = new();

    public ClusterConfig ClusterConfig { get; } = new() { Name = Cluster, Nodes = ["n1", "n2"] };

    public void Dispose() => Store.Dispose();

    public static long Minutes(double m) => T0 + (long)(m * 60_000);

    public static NodeSnapshot Node(string node, long at, Capabilities capabilities = AllViews) =>
        new() { Cluster = Cluster, Node = node, TakenAtMs = at, Reachable = true, Capabilities = capabilities };

    /// <summary>Stores one cluster snapshot made of <paramref name="nodes"/>, all taken at <paramref name="at"/>.</summary>
    public Task Add(long at, params NodeSnapshot[] nodes) => Add(at, null, nodes);

    public async Task Add(long at, IEnumerable<TableStatsRow>? tables, params NodeSnapshot[] nodes)
    {
        ClusterSnapshot snapshot = new() { Cluster = Cluster, TakenAtMs = at };
        snapshot.Nodes.AddRange(nodes);

        if (tables is not null)
        {
            snapshot.TableStats.AddRange(tables);
            snapshot.TableStatsCollected = true;
        }

        await Store.StoreAsync(snapshot);
    }

    public static StatementStatRow Stmt(
        string shape,
        long calls,
        double totalMs,
        long rowsRead = 0,
        long rowsReturned = 0,
        long fullScans = 0,
        long retries = 0,
        long errors = 0,
        long planChanges = 0,
        string kind = "select",
        string database = "shop",
        string? sql = null,
        long? firstSeen = null) =>
        new(database, shape, kind, sql ?? $"SELECT * FROM orders WHERE region = 'x' /* {shape} */", calls, errors, totalMs,
            calls == 0 ? 0 : totalMs * totalMs / calls, 0, totalMs, rowsRead, rowsReturned, fullScans, 0, retries, planChanges, "p1",
            firstSeen ?? T0, null);

    public static IndexUsageRow Idx(string index, long reads, long writes, bool unique = false, long constraintReads = 0, long? trackedSince = null, string table = "orders") =>
        new("shop", table, index, unique, reads, constraintReads, reads * 10, null, writes, trackedSince ?? T0 - 86_400_000);

    public static OpenTransactionRow Tx(string id, double idleMs, long modifiedKeys, double? ageMs = null, bool holdsDdlLock = false, string state = "idle") =>
        new(id, "shop", "app", "10.0.0.7", "Serializable", "Pessimistic", "ReadWrite", state, ageMs ?? idleMs, idleMs, modifiedKeys, holdsDdlLock, "UPDATE orders SET note = 'x' WHERE id = 1");

    public async Task<DetectionContext> Context(long now) => new()
    {
        Cluster = ClusterConfig,
        Thresholds = Thresholds,
        History = Store,
        NowMs = now,
        Nodes = await Store.LatestNodeStatusAsync(Cluster),
    };

    public async Task<DetectorResult> Run(IDetector detector, long now) => await detector.RunAsync(await Context(now), CancellationToken.None);
}
