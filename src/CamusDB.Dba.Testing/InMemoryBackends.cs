/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.History;

namespace CamusDB.Dba.Testing;

/// <summary>Builds <see cref="DbaBackends"/> with every role in memory.</summary>
public static class InMemoryBackends
{
    /// <summary>New, empty stores.</summary>
    public static DbaBackends Create() => Over(new InMemoryHistoryStore(), new InMemoryFindingStore());

    /// <summary>The given stores. Two results over the same stores act as two processes on one storage.</summary>
    public static DbaBackends Over(InMemoryHistoryStore history, InMemoryFindingStore findings) =>
        new(history, history, findings, "history, snapshots and findings in memory");
}
