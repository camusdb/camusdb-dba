/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text.RegularExpressions;
using CamusDB.Dba.Core.Analysis;

namespace CamusDB.Dba.Core.Safety;

/// <summary>
/// Marks what an operator must look at twice in the SQL of a recommendation. The coding agent
/// writes that SQL, and the agent reads text from the cluster, which anyone who can run a
/// statement on a monitored database controls. Nothing checks the SQL against the finding, so the
/// report says plainly when it drops, grants, changes a setting or does more than one thing.
/// </summary>
public static partial class RecommendationReview
{
    [GeneratedRegex(@"\b(GRANT|REVOKE)\b|\b(CREATE|ALTER|DROP)\s+(USER|ROLE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AccessControl();

    [GeneratedRegex(@"\bDROP\b", RegexOptions.IgnoreCase)]
    private static partial Regex Drop();

    [GeneratedRegex(@"\bTRUNCATE\b", RegexOptions.IgnoreCase)]
    private static partial Regex Truncate();

    [GeneratedRegex(@"\bSET\s+CLUSTER\s+SETTING\b", RegexOptions.IgnoreCase)]
    private static partial Regex ClusterSetting();

    [GeneratedRegex(@"\b(INSERT|UPDATE|DELETE|UPSERT)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DataChange();

    [GeneratedRegex(@"\b(CREATE|ALTER|COMMENT|REFRESH)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SchemaChange();

    [GeneratedRegex(@"\b(KILL|CANCEL)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Interrupts();

    /// <summary>One short phrase per concern, empty when the SQL is a single plain statement.</summary>
    public static IReadOnlyList<string> Flags(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return [];

        SqlText parsed = SqlText.Parse(sql);
        string structure = parsed.Structure;
        List<string> flags = [];

        if (parsed.Problem is not null || !parsed.Terminated)
            flags.Add("has hidden, ambiguous or unterminated text");

        if (structure.Contains(';'))
            flags.Add("more than one statement");

        if (AccessControl().IsMatch(structure))
            flags.Add("changes an account or a grant");

        if (Drop().IsMatch(structure))
            flags.Add("drops an object");

        if (Truncate().IsMatch(structure))
            flags.Add("deletes every row of a table");

        if (ClusterSetting().IsMatch(structure))
            flags.Add("changes a cluster setting");

        if (DataChange().IsMatch(structure))
            flags.Add("changes rows");

        if (Interrupts().IsMatch(structure))
            flags.Add("ends a client's statement or transaction");

        if (SchemaChange().IsMatch(structure) && !flags.Contains("changes an account or a grant"))
            flags.Add("changes the schema");

        return flags;
    }
}
