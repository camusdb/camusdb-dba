/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Client;
using CamusDB.Dba.Core.Client;
using CamusDB.Dba.Core.Config;

namespace CamusDB.Dba.Tests;

/// <summary>A scripted node: records every call and answers queries with <see cref="Respond"/>.</summary>
internal sealed class FakeNode(string endpoint) : INodeClient
{
    public string Endpoint { get; } = endpoint;

    public List<string> Calls { get; } = [];

    public Func<string?, string, SqlResult> Respond { get; set; } = (_, _) => SqlResult.Empty;

    /// <summary>The version the node reports in its stats; the version gate reads it.</summary>
    public string? Version { get; set; } = "0.20.0";

    public static SqlResult Rows(params (string Column, object? Value)[] row) => Table([row]);

    public static SqlResult Table(IEnumerable<(string Column, object? Value)[]> rows)
    {
        List<SqlRow> list = [.. rows.Select(r => new SqlRow(r.ToDictionary(c => c.Column, c => c.Value, StringComparer.OrdinalIgnoreCase)))];
        IReadOnlyList<string> columns = list.Count > 0 ? [.. list[0].Values.Keys] : [];
        return new SqlResult(columns, list, false);
    }

    public Task<SqlResult> QueryAsync(string? database, string sql, int cap, CancellationToken ct)
    {
        Calls.Add($"query {database}: {sql}");
        return Task.FromResult(Respond(database, sql));
    }

    /// <summary>Recorded as <c>query-ro</c>, so a test can tell that the statement ran in a read-only transaction.</summary>
    public Task<SqlResult> ReadOnlyQueryAsync(string database, string sql, int cap, CancellationToken ct)
    {
        Calls.Add($"query-ro {database}: {sql}");
        return Task.FromResult(Respond(database, sql));
    }

    public Task<CamusNodeStats> GetNodeStatsAsync(CancellationToken ct)
    {
        Calls.Add("node-stats");
        return Task.FromResult(new CamusNodeStats { Node = new CamusNodeIdentity { Version = Version ?? "" } });
    }

    public Task ExecuteNonQueryAsync(string database, string sql, CancellationToken ct)
    {
        Calls.Add($"exec {database}: {sql}");
        Respond(database, sql);
        return Task.CompletedTask;
    }

    public Task CreateBranchAsync(string branch, string source, CancellationToken ct)
    {
        Calls.Add($"create-branch {branch} from {source}");
        return Task.CompletedTask;
    }

    public Task DropDatabaseAsync(string database, CancellationToken ct)
    {
        Calls.Add($"drop {database}");
        return Task.CompletedTask;
    }
}

internal sealed class FakeFactory(params FakeNode[] nodes) : INodeClientFactory
{
    public IReadOnlyList<INodeClient> Create(ClusterConfig cluster) => nodes;
}
