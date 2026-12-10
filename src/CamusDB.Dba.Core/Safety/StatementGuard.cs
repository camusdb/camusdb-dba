/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text.RegularExpressions;
using CamusDB.Dba.Core.Analysis;

namespace CamusDB.Dba.Core.Safety;

/// <summary>Raised when a statement is refused before it reaches a node.</summary>
public sealed class StatementRefusedException(string message) : Exception(message);

/// <summary>
/// The boundary between the coding agent and a production node. Every statement an agent tool
/// sends to a node passes one of these checks first; a statement that fails never leaves the
/// process.
///
/// <para><b>Read-only means more than a leading keyword.</b> The checks also refuse:</para>
/// <list type="bullet">
///   <item>more than one statement (a <c>;</c> outside a literal followed by more text);</item>
///   <item>a call to <c>nextval</c> or <c>setval</c>, which move a sequence even inside a SELECT;</item>
///   <item><c>FOR UPDATE</c> / <c>FOR SHARE</c>, which take locks on production rows;</item>
///   <item><c>EXPLAIN (ANALYZE …)</c> unless the caller allows it: ANALYZE executes the statement;</item>
///   <item><c>EXPLAIN</c> of a statement with a placeholder. The server plans an unbound placeholder
///   as a <c>table-scan</c>, also for an equality on the primary key, so the plan is false evidence
///   of a missing index;</item>
///   <item>a literal or a comment without an end, because its extent is not known;</item>
///   <item>administration (<c>CANCEL QUERY</c>, <c>KILL TRANSACTION</c>, <c>CALL</c>, <c>SET</c>) and
///   anything else that is not a query, SHOW, DESCRIBE or EXPLAIN.</item>
/// </list>
/// <para>The checks read <see cref="SqlText.Structure"/>, where comments are gone and literals are
/// blank. A leading comment cannot hide the real first keyword, and a literal that contains
/// <c>';'</c> or <c>'for update'</c> is neither a false refusal nor a way around one. A text that
/// the CamusDB lexer could read differently (<see cref="SqlText.Problem"/>) is refused.</para>
///
/// <para><b>The guard is the first layer, not the only one.</b> It matches keywords and function
/// names, so it cannot see a user-defined function that draws from a sequence. Every statement that
/// can evaluate an expression therefore also runs in a transaction that the client declares
/// read-only (<see cref="NeedsReadOnlyTransaction"/>, <see cref="GuardedQuery"/>), and the server
/// refuses a write, a DDL statement or a sequence draw there.</para>
/// </summary>
public static partial class StatementGuard
{
    // A query can start with parentheses: (SELECT …) UNION (SELECT …).
    [GeneratedRegex(@"^(?<open>[\s(]*)(?<word>[A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex LeadingKeyword();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])`?(nextval|setval)`?\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex SequenceWrite();

    [GeneratedRegex(@"\bFOR\s+(UPDATE|SHARE|NO\s+KEY\s+UPDATE|KEY\s+SHARE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LockingClause();

    [GeneratedRegex(@"^EXPLAIN\s*(\(\s*[^)]*)?\bANALYZE\b", RegexOptions.IgnoreCase)]
    private static partial Regex ExplainAnalyze();

    [GeneratedRegex(@"\b(INSERT|UPDATE|DELETE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WriteKeyword();

    // `@name` is a placeholder. `@>` is the JSONB containment operator, and `t@ix` names an index.
    [GeneratedRegex(@"(?<![A-Za-z0-9_`])@[A-Za-z0-9_]+")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"^CREATE\s+((UNIQUE|INVERTED)\s+)?INDEX\s+(IF\s+NOT\s+EXISTS\s+)?[`\w]+\s+ON\s+(?<table>[`\w]+)\s*(USING\s+\w+\s*)?\(", RegexOptions.IgnoreCase)]
    private static partial Regex CreateIndex();

    [GeneratedRegex(@"^ALTER\s+TABLE\s+(?<table>[`\w]+)\s+ADD\s+(UNIQUE\s+)?INDEX\b", RegexOptions.IgnoreCase)]
    private static partial Regex AlterTableAddIndex();

    // Each query form of the grammar has this keyword. The bounds are the ones of the lexer, and not \b,
    // which also takes a letter outside ASCII as a part of the word.
    [GeneratedRegex(@"(?<![A-Za-z0-9_])SELECT(?![A-Za-z0-9_])", RegexOptions.IgnoreCase)]
    private static partial Regex SelectKeyword();

    private static readonly HashSet<string> MetadataKeywords = new(StringComparer.OrdinalIgnoreCase) { "SHOW", "DESCRIBE", "DESC", "EXPLAIN" };

    [GeneratedRegex(@"\b(LIMIT|OFFSET)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LimitOrOffset();

    private static readonly HashSet<string> QueryKeywords = new(StringComparer.OrdinalIgnoreCase) { "SELECT", "WITH" };

    private static readonly HashSet<string> ReadKeywords = new([.. QueryKeywords, .. MetadataKeywords], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> CatalogKeywords = new(StringComparer.OrdinalIgnoreCase) { "SHOW", "DESCRIBE", "DESC" };

    /// <summary>True when the statement has a <c>@name</c> placeholder outside its literals.</summary>
    public static bool HasPlaceholder(SqlText sql) => Placeholder().IsMatch(sql.Structure);

    private static SqlText ParseOne(string sql)
    {
        SqlText parsed = SqlText.Parse(sql);

        if (parsed.Text.Length == 0)
            throw new StatementRefusedException("The statement is empty.");

        if (!parsed.Terminated)
            throw new StatementRefusedException("A literal or a comment in the statement has no end.");

        if (parsed.Problem is { } problem)
            throw new StatementRefusedException($"The CamusDB lexer could read this statement differently than the guard does: {problem}. Rewrite that part.");

        if (parsed.Structure.Contains(';'))
            throw new StatementRefusedException("Send one statement at a time.");

        return parsed;
    }

    /// <summary>
    /// False only for a <c>SHOW</c> or <c>DESCRIBE</c> statement without a parenthesis outside its
    /// literals. Such a statement holds names, keywords and <c>LIKE</c> strings and nothing else, so it
    /// cannot call a function, and it runs as an ordinary autocommit statement. That matters because
    /// the server runs its server-level views (<c>SHOW SLOW QUERIES</c>, <c>SHOW VARIABLES</c> and the
    /// others) with no transaction, and a transaction needs a database. Every other statement can
    /// evaluate an expression, and runs in a transaction that the client declares read-only.
    /// </summary>
    /// <param name="checkedStatement">A statement that <see cref="RequireReadOnly"/> returned.</param>
    public static bool NeedsReadOnlyTransaction(string checkedStatement)
    {
        string structure = SqlText.Parse(checkedStatement).Structure;
        Match leading = LeadingKeyword().Match(structure);

        return !(leading.Success
            && !leading.Groups["open"].Value.Contains('(')
            && CatalogKeywords.Contains(leading.Groups["word"].Value)
            && !structure.Contains('('));
    }

    /// <summary>
    /// Appends <c>LIMIT <paramref name="limit"/></c> to a query that has no <c>LIMIT</c> or
    /// <c>OFFSET</c> of its own at the top level, so the server can stop when the caller has enough
    /// rows. Any other statement (EXPLAIN, SHOW, DESCRIBE, or a query with its own limit) is
    /// returned as it is.
    /// </summary>
    /// <param name="checkedStatement">A statement that <see cref="RequireReadOnly"/> returned.</param>
    public static string WithRowLimit(string checkedStatement, int limit)
    {
        SqlText parsed = SqlText.Parse(checkedStatement);
        string structure = parsed.Structure;

        if (!QueryKeywords.Contains(LeadingKeyword().Match(structure).Groups["word"].Value))
            return parsed.Text;

        string topLevel = TopLevel(structure);

        return LimitOrOffset().IsMatch(topLevel)
            ? parsed.Text
            : $"{parsed.Text} LIMIT {limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
    }

    /// <summary>The structure with everything inside parentheses replaced by spaces.</summary>
    private static string TopLevel(string structure)
    {
        char[] result = structure.ToCharArray();
        int depth = 0;

        for (int i = 0; i < result.Length; i++)
        {
            char c = result[i];

            if (c == '(')
                depth++;

            if (depth > 0)
                result[i] = ' ';

            if (c == ')' && depth > 0)
                depth--;
        }

        return new string(result);
    }

    /// <summary>
    /// Checks a diagnostic statement and returns its text without comments, or throws
    /// <see cref="StatementRefusedException"/> with the reason.
    /// </summary>
    /// <param name="allowExplainAnalyze">
    /// True only for a branch experiment, where executing the statement touches a copy.
    /// </param>
    public static string RequireReadOnly(string sql, bool allowExplainAnalyze = false)
    {
        SqlText parsed = ParseOne(sql);
        string structure = parsed.Structure;

        Match leading = LeadingKeyword().Match(structure);
        string keyword = leading.Groups["word"].Value;
        bool parenthesized = leading.Groups["open"].Value.Contains('(');

        if (!(parenthesized ? QueryKeywords : ReadKeywords).Contains(keyword))
            throw new StatementRefusedException($"Only SELECT, WITH … SELECT, SHOW, DESCRIBE and EXPLAIN are accepted; the statement starts with '{keyword}'.");

        if (SequenceWrite().Match(structure) is { Success: true } sequence)
            throw new StatementRefusedException($"The statement calls {sequence.Groups[1].Value.ToLowerInvariant()}(), which moves a sequence; it is a write.");

        if (LockingClause().IsMatch(structure))
            throw new StatementRefusedException("A locking read (FOR UPDATE / FOR SHARE) takes locks on production rows.");

        if (!allowExplainAnalyze && ExplainAnalyze().IsMatch(structure))
            throw new StatementRefusedException("EXPLAIN (ANALYZE) executes the statement. Use plain EXPLAIN here, or whatif_index to run it on a branch.");

        if (keyword.Equals("EXPLAIN", StringComparison.OrdinalIgnoreCase) && HasPlaceholder(parsed))
            throw new StatementRefusedException("The statement has a placeholder. CamusDB plans an unbound placeholder as a table scan whatever indexes exist, so the plan would mislead. Replace each placeholder with a literal of the column's type.");

        if (keyword.Equals("WITH", StringComparison.OrdinalIgnoreCase) && WriteKeyword().IsMatch(structure))
            throw new StatementRefusedException("A WITH statement that writes is not read-only.");

        return parsed.Text;
    }

    /// <summary>
    /// Checks a diagnostic statement that must not read application rows: <c>SHOW</c>, <c>DESCRIBE</c> or
    /// plain <c>EXPLAIN</c>. Everything that <see cref="RequireReadOnly"/> refuses is refused here too.
    ///
    /// <para><b>An <c>EXPLAIN</c> with a nested query is refused.</b> The planner runs an uncorrelated
    /// subquery and prints its value in the plan: <c>EXPLAIN SELECT * FROM t WHERE a = (SELECT secret
    /// FROM u …)</c> returns the secret. The text does not show which subqueries the planner runs, so
    /// each form with a second <c>SELECT</c> is refused, a <c>UNION</c> and a <c>WITH</c> included.</para>
    ///
    /// <para><b>Some column values still pass.</b> <c>SHOW STATISTICS</c> has the lowest and the highest value
    /// of a column. <c>SHOW SLOW QUERIES</c> and <c>SHOW STATEMENT STATS</c> have the literals of the
    /// statements. The plan of a view has the value of a subquery that the view itself contains. Only a
    /// privilege on the server can close these.</para>
    /// </summary>
    public static string RequireMetadataOnly(string sql)
    {
        Match leading = LeadingKeyword().Match(ParseOne(sql).Structure);

        if (leading.Groups["open"].Value.Contains('(') || !MetadataKeywords.Contains(leading.Groups["word"].Value))
            throw new StatementRefusedException($"Only SHOW, DESCRIBE and plain EXPLAIN are accepted, because diagnostics.allow_select is false; the statement starts with '{leading.Value.Trim()}'.");

        return RequireNoNestedQuery(RequireReadOnly(sql));
    }

    /// <summary>
    /// Refuses a statement whose plan can print the value of a nested query. See
    /// <see cref="RequireMetadataOnly"/>.
    /// </summary>
    internal static string RequireNoNestedQuery(string sql)
    {
        if (SelectKeyword().Count(SqlText.Parse(sql).Structure) > 1)
            throw new StatementRefusedException("The statement has a nested query. The planner runs it and prints its value in the plan, so it reads application rows, and diagnostics.allow_select is false. Explain each query separately, with a literal in place of the nested one.");

        return sql;
    }

    /// <summary>
    /// Checks the statement that a branch experiment measures: a read-only query
    /// (<c>SELECT</c>, <c>WITH … SELECT</c>, or a parenthesized one). The other read-only
    /// statements have no plan to measure.
    /// </summary>
    public static string RequireQuery(string sql)
    {
        string text = RequireReadOnly(sql);

        if (!QueryKeywords.Contains(LeadingKeyword().Match(text).Groups["word"].Value))
            throw new StatementRefusedException("The statement under test must be a SELECT.");

        if (HasPlaceholder(SqlText.Parse(text)))
            throw new StatementRefusedException("The statement under test has a placeholder. Replace each placeholder with a literal.");

        return text;
    }

    /// <summary>
    /// Checks a statement a branch experiment may run on the branch: a <c>CREATE INDEX</c> or an
    /// <c>ALTER TABLE … ADD INDEX</c>, nothing else. Returns the table it names.
    /// </summary>
    public static (string Statement, string Table) RequireIndexDdl(string sql)
    {
        SqlText parsed = ParseOne(sql);

        Match match = CreateIndex().Match(parsed.Structure);
        if (!match.Success)
            match = AlterTableAddIndex().Match(parsed.Structure);

        if (!match.Success)
            throw new StatementRefusedException("A branch experiment accepts only CREATE [UNIQUE] INDEX … ON t [USING GIN] (…) or ALTER TABLE t ADD [UNIQUE] INDEX ….");

        // ALTER TABLE t ADD INDEX i (a), DROP COLUMN c is two actions. Index DDL has a comma only
        // inside its column lists.
        if (TopLevel(parsed.Structure).Contains(','))
            throw new StatementRefusedException("The statement does more than add one index. Send each index as its own statement.");

        return (parsed.Text, match.Groups["table"].Value.Trim('`'));
    }
}
