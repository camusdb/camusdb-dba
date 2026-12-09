/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.History.Sqlite;

namespace CamusDB.Dba.Core.History;

/// <summary>
/// The one place that decides which backend answers which question. Everything else receives the
/// three interfaces from here.
///
/// <para>Today one <see cref="SqliteHistoryStore"/> serves all three roles. When a Prometheus or a
/// CamusDB backend arrives, it is chosen here from the configuration, and a composite
/// <see cref="IHistoryReader"/> routes each method to its source; no detector, tool or report
/// changes.</para>
/// </summary>
public sealed class DbaBackends : IDisposable
{
    private readonly List<IDisposable> owned = [];

    public IHistoryReader History { get; }

    /// <summary>Null when no backend needs the collector to write snapshots.</summary>
    public ISnapshotSink? Sink { get; }

    public IFindingStore Findings { get; }

    /// <summary>A short description of where each role is served from, for the startup log.</summary>
    public string Description { get; }

    public DbaBackends(IHistoryReader history, ISnapshotSink? sink, IFindingStore findings, string description)
    {
        History = history;
        Sink = sink;
        Findings = findings;
        Description = description;
    }

    /// <summary>Builds the backends the configuration asks for.</summary>
    public static DbaBackends FromConfig(DbaConfig config) => Sqlite(config.StorePath);

    /// <summary>Every role in one SQLite file (or <c>:memory:</c>).</summary>
    public static DbaBackends Sqlite(string path)
    {
        SqliteHistoryStore store = new(path);
        DbaBackends backends = new(store, store, store, $"history, snapshots and findings in SQLite at {store.Path}");
        backends.owned.Add(store);
        return backends;
    }

    public void Dispose()
    {
        foreach (IDisposable resource in owned)
            resource.Dispose();
    }
}
