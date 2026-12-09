/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Globalization;
using System.Text.RegularExpressions;
using CamusDB.Dba.Core.Client;

namespace CamusDB.Dba.Core.Analysis;

/// <summary>
/// One row of an <c>EXPLAIN</c> result. <see cref="Depth"/> is the level in the plan tree, with the
/// root at 0. It is null on the informational rows after the plan, on the span rows of a
/// distributed plan, and on every row of a server that does not have the column.
/// </summary>
public sealed record PlanNode(
    string Node,
    string Detail,
    long? EstimatedRows,
    double? EstimatedCost,
    long? ActualRows,
    long? RowsRead,
    double? ActualTimeMs,
    int? Depth = null);

/// <summary>
/// A column a scan could seek on instead of reading the whole table, with the predicate kind
/// that makes it a candidate. Equality columns go first in a composite index and a range column
/// last, which is the order <see cref="ExplainPlan.CandidateIndexes"/> builds.
/// </summary>
public sealed record CandidateColumn(string Column, bool Equality);

/// <summary>
/// A suggested index: the table, the column order, and the <c>CREATE INDEX</c> statement for a
/// branch experiment. It is a hypothesis from the plan text, never a verdict; the experiment or
/// the agent's review decides.
/// </summary>
public sealed record CandidateIndex(string Table, IReadOnlyList<string> Columns, string CreateStatement);

/// <summary>
/// Reads the rows of <c>EXPLAIN</c> and <c>EXPLAIN (ANALYZE)</c> (see <c>docs/explain.md</c> in
/// the CamusDB repository). The node names and the <c>key=value</c> detail format are the
/// engine's documented output, so this parser keys on them and ignores anything it does not know.
///
/// <para><b>A join row hides its right side.</b> The rows are in depth-first order, and the
/// <c>depth</c> column gives the tree. A join has one child row, its left input; the right table is
/// named only in the join's detail, by alias. <see cref="FullScanTables"/> is therefore the tables
/// that the plan shows as fully scanned, and it is not complete for a join. With
/// <c>EXPLAIN (ANALYZE)</c>, the <c>rows_read</c> of the join row counts the right side.</para>
/// </summary>
public sealed partial class ExplainPlan
{
    public IReadOnlyList<PlanNode> Nodes { get; }

    public ExplainPlan(IReadOnlyList<PlanNode> nodes) => Nodes = nodes;

    public static ExplainPlan From(SqlResult result) =>
        new([.. result.Rows.Select(row => new PlanNode(
            row.GetString("node") ?? "",
            row.GetString("detail") ?? "",
            row.GetLong("estimated_rows"),
            row.GetDouble("estimated_cost"),
            row.GetLong("actual_rows"),
            row.GetLong("rows_read"),
            row.GetDouble("actual_time_ms"),
            (int?)row.GetLong("depth")))]);

    [GeneratedRegex(@"\btable=([A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex TableKey();

    [GeneratedRegex(@"\bindex=([~A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex IndexKey();

    [GeneratedRegex(@"\bforced-index=([~A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex ForcedIndexKey();

    // Join rows name the index of their right side under these keys. `range-seek=ix(bounds)` adds the bounds.
    [GeneratedRegex(@"\b(?:right-in-list|range-seek)=([~A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex JoinIndexKey();

    [GeneratedRegex(@"\brows_shipped=(\d+)")]
    private static partial Regex RowsShippedKey();

    // A column compared with a literal, a placeholder, or another column: `a = 1`, `t.a >= ?`,
    // `a IN (...)`, `a BETWEEN`. The column may carry a table alias, which is dropped. The column
    // can also be the argument of lower() or upper(), which an expression index serves.
    [GeneratedRegex(@"(?:\b(?<fn>lower|upper)\(\s*)?(?:(?<alias>[A-Za-z_][A-Za-z0-9_]*)\.)?(?<col>[A-Za-z_][A-Za-z0-9_]*)(?(fn)\s*\))\s*(?<op>=|==|<>|!=|<=|>=|<|>|\bIN\b|\bBETWEEN\b|\bIS\b|\bLIKE\b)", RegexOptions.IgnoreCase)]
    private static partial Regex Comparison();

    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "and", "or", "not", "null", "true", "false", "in", "between", "is", "like", "ilike", "select", "from", "where",
    };

    /// <summary>Tables read with a full <c>table-scan</c> that no index forced.</summary>
    public IReadOnlyList<string> FullScanTables =>
        [.. Nodes.Select(FullScanTable).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)];

    private static string? FullScanTable(PlanNode node) =>
        node.Node == "table-scan" && !ForcedIndexKey().IsMatch(node.Detail) && TableKey().Match(node.Detail) is { Success: true } table
            ? table.Groups[1].Value
            : null;

    /// <summary>Indexes the plan reads, by name, including forced-index scans.</summary>
    public IReadOnlyList<string> IndexesUsed =>
        [.. Nodes
            .SelectMany(n => IndexKey().Matches(n.Detail).Concat(ForcedIndexKey().Matches(n.Detail)).Concat(JoinIndexKey().Matches(n.Detail)))
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>The detail text of every residual <c>filter</c> row.</summary>
    public IReadOnlyList<string> Filters => [.. Nodes.Where(n => n.Node == "filter").Select(n => n.Detail)];

    /// <summary>True when the plan sorts in memory instead of reading in index order.</summary>
    public bool HasSort => Nodes.Any(n => n.Node == "sort");

    /// <summary>Total plan time from the root row of <c>EXPLAIN (ANALYZE)</c>; null for plain EXPLAIN.</summary>
    public double? ActualTimeMs => Nodes.Select(n => n.ActualTimeMs).FirstOrDefault(t => t is not null);

    /// <summary>
    /// Rows that the plan read from storage under <c>EXPLAIN (ANALYZE)</c>, on every node. An
    /// operator counts the rows that this node decoded, and that includes the rows a peer shipped.
    /// The span row of that peer counts all the rows the peer scanned, so only the scanned rows that
    /// it did not ship are added. A plain sum would count the shipped rows twice.
    /// </summary>
    public long RowsRead => Nodes.Sum(n => IsSpan(n)
        ? Math.Max(0, (n.RowsRead ?? 0) - (RowsShippedKey().Match(n.Detail) is { Success: true } m ? long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0))
        : n.RowsRead ?? 0);

    private static bool IsSpan(PlanNode node) => node.Node is "gather-span" or "broadcast-span";

    /// <summary>
    /// Columns that a residual filter compares, equality first. A comparison of
    /// <c>lower(c)</c> or <c>upper(c)</c> gives the expression, because only an index on the
    /// expression serves it. The filter must belong to one table, which is the rule that
    /// <see cref="CandidateIndexes"/> applies.
    /// </summary>
    public static IReadOnlyList<CandidateColumn> FilterColumns(string filter)
    {
        Dictionary<string, bool> columns = new(StringComparer.OrdinalIgnoreCase);

        // Matched on the structure, so text such as 'x = 1' inside a literal proposes no column.
        SqlText parsed = SqlText.Parse(filter);

        foreach (Match match in Comparison().Matches(parsed.Structure))
        {
            string column = match.Groups["col"].Value;

            if (Keywords.Contains(column))
                continue;

            if (match.Groups["fn"].Success)
                column = $"{match.Groups["fn"].Value.ToLowerInvariant()}({column})";

            string op = match.Groups["op"].Value.ToUpperInvariant();
            bool equality = op is "=" or "==" or "IN" or "IS";

            // `<>`/`!=` and leading-wildcard LIKE cannot drive a seek, so they never propose a column.
            if (op is "<>" or "!=")
                continue;

            if (op == "LIKE" && parsed.Text[(match.Index + match.Length)..].TrimStart().StartsWith("'%", StringComparison.Ordinal))
                continue;

            columns[column] = columns.TryGetValue(column, out bool seenEquality) ? seenEquality || equality : equality;
        }

        return [.. columns
            .OrderByDescending(c => c.Value)
            .Select(c => new CandidateColumn(c.Key, c.Value))];
    }

    /// <summary>
    /// Proposes one index per fully scanned table whose residual filter compares columns: equality
    /// columns first (in filter order), then at most one range column.
    ///
    /// <para>With the <c>depth</c> column, a filter belongs to the <c>table-scan</c> directly below
    /// it, so a plan with two full scans gives a candidate for each one. Without the column, the
    /// filters can only be attributed when the plan has one full scan and no join.</para>
    /// </summary>
    public IReadOnlyList<CandidateIndex> CandidateIndexes()
    {
        Dictionary<string, List<string>> filtersByTable = new(StringComparer.OrdinalIgnoreCase);

        if (Nodes.Any(n => n.Depth is not null))
        {
            for (int i = 0; i < Nodes.Count; i++)
            {
                if (Nodes[i].Node != "filter")
                    continue;

                int child = i + 1;
                while (child < Nodes.Count && Nodes[child].Node == "filter" && Nodes[child].Depth == Nodes[child - 1].Depth + 1)
                    child++;

                if (child >= Nodes.Count || Nodes[child].Depth != Nodes[child - 1].Depth + 1 || FullScanTable(Nodes[child]) is not { } scanned)
                    continue;

                if (!filtersByTable.TryGetValue(scanned, out List<string>? filters))
                    filtersByTable[scanned] = filters = [];

                filters.Add(Nodes[i].Detail);
            }
        }
        else if (FullScanTables is [string only] && !Nodes.Any(n => n.Node.EndsWith("join", StringComparison.Ordinal)))
        {
            filtersByTable[only] = [.. Filters];
        }

        return [.. filtersByTable.Select(t => Propose(t.Key, t.Value)).OfType<CandidateIndex>()];
    }

    private static CandidateIndex? Propose(string table, IEnumerable<string> filters)
    {
        List<CandidateColumn> columns = [.. filters.SelectMany(FilterColumns)
            .GroupBy(c => c.Column, StringComparer.OrdinalIgnoreCase)
            .Select(g => new CandidateColumn(g.Key, g.Any(c => c.Equality)))];

        List<string> ordered = [.. columns.Where(c => c.Equality).Select(c => c.Column)];

        if (columns.FirstOrDefault(c => !c.Equality) is { } range)
            ordered.Add(range.Column);

        if (ordered.Count == 0)
            return null;

        // lower(email) becomes lower_email in the name.
        string name = $"dba_{table}_{string.Join("_", ordered)}".ToLowerInvariant().Replace('(', '_').Replace(")", "", StringComparison.Ordinal);

        if (name.Length > 60)
            name = name[..60];

        return new CandidateIndex(table, ordered, $"CREATE INDEX {name} ON {table} ({string.Join(", ", ordered)})");
    }
}
