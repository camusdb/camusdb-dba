/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.History;

namespace CamusDB.Dba.Sqlite;

/// <summary>Builds <see cref="DbaBackends"/> with every role in one SQLite file.</summary>
public static class SqliteBackends
{
    /// <summary>Every role in the file that <see cref="DbaConfig.StorePath"/> names.</summary>
    public static DbaBackends FromConfig(DbaConfig config) => Open(config.StorePath);

    /// <summary>Every role in one SQLite file (or <c>:memory:</c>). The result owns the store.</summary>
    public static DbaBackends Open(string path)
    {
        SqliteHistoryStore store = new(path);
        return new DbaBackends(store, store, store, $"history, snapshots and findings in SQLite at {store.Path}", store);
    }
}
