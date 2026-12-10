/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using CamusDB.Client;
using CamusDB.Dba.Core.Client;

namespace CamusDB.Dba.Core.Safety;

/// <summary>
/// The one way to send a statement that the agent did not write itself: text from the coding agent
/// (<c>run_diagnostic_query</c>, <c>explain_query</c>), and text from the cluster (the sample
/// statement that the missing-index detector explains). Three layers, each enough on its own for
/// what it covers:
/// <list type="number">
///   <item><see cref="StatementGuard.RequireReadOnly"/> refuses anything that is not a read.</item>
///   <item><see cref="ServerVersionGate"/> refuses a node older than the first CamusDB release whose
///   lexer refuses unknown characters and whose read-only transactions refuse writes, DDL and
///   sequence draws.</item>
///   <item>A statement that can evaluate an expression runs in a transaction that the client
///   declares read-only (<see cref="INodeClient.ReadOnlyQueryAsync"/>). A guard mistake then gives
///   the error <c>CADB0849</c> instead of a write.</item>
/// </list>
/// </summary>
public static class GuardedQuery
{
    /// <param name="nowMs">The time of the call, for the cache of <see cref="ServerVersionGate"/>.</param>
    public static async Task<SqlResult> RunAsync(INodeClient node, string? database, string sql, int cap, long nowMs, CancellationToken ct, bool allowExplainAnalyze = false)
    {
        string statement = StatementGuard.RequireReadOnly(sql, allowExplainAnalyze);

        await ServerVersionGate.RequireAsync(node, nowMs, ct).ConfigureAwait(false);

        if (!StatementGuard.NeedsReadOnlyTransaction(statement))
            return await node.QueryAsync(database, statement, cap, ct).ConfigureAwait(false);

        if (string.IsNullOrEmpty(database))
            throw new StatementRefusedException("Name a database. A statement that can evaluate an expression runs in a read-only transaction, and a transaction needs a database.");

        return await node.ReadOnlyQueryAsync(database, statement, cap, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Refuses live statements on a node older than <see cref="Minimum"/>, CamusDB 0.18.5. Two server
/// changes make the other layers of <see cref="GuardedQuery"/> hold:
/// <list type="bullet">
///   <item>0.17.2: the lexer refuses a character that no rule matches. Before it, the lexer dropped
///   the character, so <c>next&lt;U+200B&gt;val(</c> ran as <c>nextval(</c> and a guard that
///   matches names by spelling could not see it.</item>
///   <item>0.18.5: a transaction that the client declares read-only refuses <c>INSERT</c>,
///   <c>UPDATE</c>, <c>DELETE</c>, schema DDL, <c>nextval()</c> and <c>setval()</c>.</item>
/// </list>
/// The version comes from the node's own stats and is kept for ten minutes per endpoint.
/// </summary>
public static partial class ServerVersionGate
{
    public static readonly Version Minimum = new(0, 18, 5);

    private const long RecheckAfterMs = 10 * 60_000;

    private static readonly ConcurrentDictionary<string, (Version? Version, string Reported, long CheckedMs)> Known = new(StringComparer.Ordinal);

    [GeneratedRegex(@"^\s*v?(\d+)\.(\d+)\.(\d+)")]
    private static partial Regex VersionPrefix();

    /// <summary>Reads <c>0.19.1+ae94bfb</c> as 0.19.1. Null when the text has no version.</summary>
    public static Version? Parse(string? reported)
    {
        Match match = VersionPrefix().Match(reported ?? "");

        return match.Success
            ? new Version(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture))
            : null;
    }

    /// <param name="nowMs">The time of the call. A version read more than ten minutes before it is read again.</param>
    public static async Task RequireAsync(INodeClient node, long nowMs, CancellationToken ct)
    {
        long now = nowMs;

        if (!Known.TryGetValue(node.Endpoint, out (Version? Version, string Reported, long CheckedMs) known) || now - known.CheckedMs > RecheckAfterMs || now < known.CheckedMs)
        {
            CamusNodeStats stats = await node.GetNodeStatsAsync(ct).ConfigureAwait(false);
            string reported = stats.Node?.Version ?? "";
            known = (Parse(reported), reported, now);
            Known[node.Endpoint] = known;
        }

        if (known.Version is null)
            throw new StatementRefusedException($"{node.Endpoint} reports no CamusDB version ('{known.Reported}'). Live statements need CamusDB {Minimum} or later, so they are refused.");

        if (known.Version < Minimum)
            throw new StatementRefusedException($"{node.Endpoint} runs CamusDB {known.Reported}. Live statements need {Minimum} or later: an older lexer drops characters it does not know, and an older read-only transaction does not refuse writes, DDL or sequence draws. Upgrade the node, or use the history tools.");
    }

    /// <summary>Forgets every version read so far. For tests.</summary>
    internal static void Forget() => Known.Clear();
}
