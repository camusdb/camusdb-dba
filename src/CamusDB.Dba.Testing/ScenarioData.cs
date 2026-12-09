/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.History;

namespace CamusDB.Dba.Testing;

/// <summary>What every scenario needs: a cluster name of its own, times, sample rows and checks.</summary>
internal sealed class ScenarioData
{
    public const Capabilities AllViews =
        Capabilities.EngineStats | Capabilities.Variables | Capabilities.SlowQueries | Capabilities.StatementStats
        | Capabilities.IndexUsage | Capabilities.NodeStats | Capabilities.RunningQueries
        | Capabilities.Transactions | Capabilities.Partitions;

    public string Cluster { get; } = $"scenario-{Guid.NewGuid():N}";

    /// <summary>
    /// A whole hour, two days ago. Close to now, because a store with a TTL deletes old rows at once. A
    /// whole hour, because buckets start at a multiple of their length.
    /// </summary>
    public long Start { get; } = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 3_600_000 - 48) * 3_600_000;

    public long Minute(double minutes) => Start + (long)(minutes * 60_000);

    public NodeSnapshot Node(string node, double minute, Capabilities capabilities = AllViews) =>
        new() { Cluster = Cluster, Node = node, TakenAtMs = Minute(minute), Reachable = true, Capabilities = capabilities };

    /// <summary>Stores one snapshot of the cluster through the sink, as the collector does.</summary>
    public async Task StoreAsync(DbaBackends backends, double minute, CancellationToken ct, params NodeSnapshot[] nodes) =>
        await StoreAsync(backends, minute, null, ct, nodes).ConfigureAwait(false);

    public async Task StoreAsync(DbaBackends backends, double minute, TableStatsRow[]? tables, CancellationToken ct, params NodeSnapshot[] nodes)
    {
        ISnapshotSink sink = backends.Sink ?? throw new ScenarioFailedException("A history scenario writes snapshots, so DbaBackends.Sink must not be null.");
        ClusterSnapshot snapshot = new() { Cluster = Cluster, TakenAtMs = Minute(minute), TableStatsCollected = tables is not null };
        snapshot.Nodes.AddRange(nodes);
        snapshot.TableStats.AddRange(tables ?? []);

        IReadOnlyDictionary<string, long> ids = await sink.StoreAsync(snapshot, ct).ConfigureAwait(false);
        Equivalent(nodes.Select(n => n.Node), ids.Keys, "StoreAsync returns an id for each node of the snapshot");
    }

    /// <summary>A shape that the node saw for the first time at <see cref="Start"/>, unless <paramref name="firstSeenMs"/> says otherwise.</summary>
    public StatementStatRow Statement(string shape, long calls, double totalMs, string database = "shop", long? firstSeenMs = null) =>
        new(database, shape, "select", $"SELECT * FROM orders WHERE region = '{shape}'", calls, calls / 10, totalMs, totalMs * 2, 1, 50,
            calls * 100, calls * 2, calls / 2, calls / 5, calls / 4, calls / 3, "p1", firstSeenMs ?? Start, null);

    public IndexUsageRow Index(string index, long reads, long writes, long? trackedSinceMs = null, string database = "shop") =>
        new(database, "orders", index, false, reads, reads / 2, reads * 10, reads == 0 ? null : Start, writes, trackedSinceMs ?? Start - 30L * 86_400_000);

    public static EngineMetric Counter(string metric, double value, string tags = "") => new("raft", metric, tags, "counter", value, value, null, null, null);

    public static EngineMetric Gauge(string metric, double value) => new("raft", metric, "", "gauge", 1, null, null, null, value);

    public SlowQueryRow Slow(long seq, double minute, string database = "shop") =>
        new(seq, Minute(minute), 1_500 + seq, database, null, "select", 1, 1_000, true, false, "completed", null, $"SELECT {seq}", "fp");

    // ---------------------------------------------------------------------------------------------
    // Checks
    // ---------------------------------------------------------------------------------------------

    public static void Equal<T>(T expected, T actual, string rule)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new ScenarioFailedException($"{rule}. Expected {Show(expected)}, but the store gave {Show(actual)}.");
    }

    public static void True(bool condition, string rule)
    {
        if (!condition)
            throw new ScenarioFailedException($"{rule}. The store broke this rule.");
    }

    /// <summary>The same items in the same order.</summary>
    public static void Sequence<T>(IEnumerable<T> expected, IEnumerable<T> actual, string rule)
    {
        List<T> want = [.. expected];
        List<T> have = [.. actual];

        if (!want.SequenceEqual(have))
            throw new ScenarioFailedException($"{rule}. Expected {Show(want)}, but the store gave {Show(have)}.");
    }

    /// <summary>The same items in any order.</summary>
    public static void Equivalent<T>(IEnumerable<T> expected, IEnumerable<T> actual, string rule) =>
        Sequence(expected.Order(), actual.Order(), rule);

    public static void Empty<T>(IEnumerable<T> actual, string rule) => Sequence([], actual, rule);

    /// <summary>The only item, or a failure that names the rule.</summary>
    public static T One<T>(IEnumerable<T> actual, string rule)
    {
        List<T> have = [.. actual];
        Equal(1, have.Count, $"{rule}: one row");
        return have[0];
    }

    /// <summary>The task must end with <typeparamref name="TException"/>.</summary>
    public static async Task Throws<TException>(Func<Task> call, string rule, [CallerArgumentExpression(nameof(call))] string expression = "") where TException : Exception
    {
        try
        {
            await call().ConfigureAwait(false);
        }
        catch (TException)
        {
            return;
        }

        throw new ScenarioFailedException($"{rule}. Expected {typeof(TException).Name} from {expression}, but the call completed.");
    }

    private static string Show(object? value) => value switch
    {
        null => "null",
        string text => $"'{text}'",
        IEnumerable items => $"[{string.Join(", ", items.Cast<object?>().Select(Show))}]",
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "null",
    };
}
