/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace CamusDB.Dba.Core.Analysis;

/// <summary>
/// Reduces a statement text to its shape: literals become <c>?</c>, a list of literals in
/// <c>IN (…)</c> becomes one <c>?</c>, whitespace collapses, and case folds outside quoted
/// identifiers.
///
/// <para>This is the agent's own fingerprint, used only to group slow-log entries. It is not the
/// engine's <c>shape_id</c>, which is computed from the parse tree, so the two never compare
/// equal. When the server has <c>SHOW STATEMENT STATS</c> the detectors key on the engine's id
/// and use this one only for slow-log entries.</para>
/// </summary>
public static partial class SqlFingerprint
{
    [GeneratedRegex(@"(?<![A-Za-z_0-9.])-?\d+(?:_\d+)*(?:\.\d+)?(?:[eE][+-]?\d+)?(?![A-Za-z_0-9])")]
    private static partial Regex NumberLiteral();

    [GeneratedRegex(@"\bIN\s*\(\s*\?(?:\s*,\s*\?)*\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex InList();

    [GeneratedRegex(@"\b(?:TRUE|FALSE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex BoolLiteral();

    [GeneratedRegex(@"(?<![\w`])@\w+|\$\d+")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    /// <summary>Returns the normalized statement text.</summary>
    public static string Normalize(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return "";

        string text = SqlText.Parse(sql).ReplaceLiterals("?");
        text = Placeholder().Replace(text, "?");
        text = NumberLiteral().Replace(text, "?");
        text = BoolLiteral().Replace(text, "?");
        text = Whitespace().Replace(text, " ").Trim();
        text = InList().Replace(text, "IN (?)");

        return text.ToLowerInvariant();
    }

    /// <summary>Returns a 16-hex-digit hash of the normalized text, stable across processes.</summary>
    public static string Of(string sql)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(sql)));
        return Convert.ToHexStringLower(hash.AsSpan(0, 8));
    }
}
