/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

namespace CamusDB.Dba.Core.History;

/// <summary>
/// The three stores that the collector, the detectors, the tools and the report work on. This is the
/// one place that says which backend answers which question. Everything else receives the three
/// interfaces from here.
///
/// <para><b>A host application calls the constructor with its own stores.</b> This is a supported use
/// of the package. Nothing in this assembly then opens a file or reads
/// <see cref="Config.DbaConfig.StorePath"/>. The command-line program uses the SQLite store of the
/// package <c>CamusDB.Dba.Sqlite</c> for all three roles.</para>
///
/// <para>Each role can have a different backend. A composite <see cref="IHistoryReader"/> can route each
/// method to its source, and no detector, tool or report changes.</para>
/// </summary>
public sealed class DbaBackends : IDisposable
{
    private readonly IDisposable? owned;

    public IHistoryReader History { get; }

    /// <summary>Null when no backend needs the collector to write snapshots.</summary>
    public ISnapshotSink? Sink { get; }

    public IFindingStore Findings { get; }

    /// <summary>A short description of where each role is served from, for the startup log.</summary>
    public string Description { get; }

    /// <param name="history">What the detectors, the tools and the report read.</param>
    /// <param name="sink">What the collector writes, or null when <paramref name="history"/> has its own source.</param>
    /// <param name="findings">The findings, the recommendations and the agent runs.</param>
    /// <param name="description">Where the roles are served from, for a log.</param>
    /// <param name="owned">A resource that <see cref="Dispose"/> ends. The stores of a host normally belong to the host, so it gives none.</param>
    public DbaBackends(IHistoryReader history, ISnapshotSink? sink, IFindingStore findings, string description, IDisposable? owned = null)
    {
        History = history;
        Sink = sink;
        Findings = findings;
        Description = description;
        this.owned = owned;
    }

    public void Dispose() => owned?.Dispose();
}
