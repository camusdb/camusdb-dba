/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text.Json.Nodes;
using CamusDB.Dba.Core.Analysis;

namespace CamusDB.Dba.Core.Safety;

/// <summary>
/// Removes the literal values from statement text before it leaves this process. The slow log,
/// statement statistics, running queries and transactions keep each statement as the application
/// typed it, with its values: personal data, and tokens in an <c>INSERT</c> or an
/// <c>UPDATE</c>. The tools return the normalized text (each literal replaced with <c>?</c>) unless
/// the call asks for the raw text, which is then cut to <see cref="RawLimit"/> characters.
/// </summary>
public static class SqlRedaction
{
    /// <summary>The most characters of raw statement text that one value carries.</summary>
    public const int RawLimit = 2000;

    /// <summary>The normalized text, or the raw text cut to <see cref="RawLimit"/>.</summary>
    public static string? Text(string? sql, bool raw)
    {
        if (sql is null)
            return null;

        if (!raw)
            return SqlFingerprint.Normalize(sql);

        return sql.Length <= RawLimit ? sql : string.Concat(sql.AsSpan(0, RawLimit), $" … [cut: {sql.Length - RawLimit} more characters]");
    }

    /// <summary>
    /// True for a JSON key that holds statement text: <c>sql</c>, or a key that ends with
    /// <c>_sql</c> (<c>sample_sql</c>, <c>last_sql</c>).
    /// </summary>
    public static bool IsSqlKey(string key) =>
        key.Equals("sql", StringComparison.OrdinalIgnoreCase) || key.EndsWith("_sql", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Applies <see cref="Text"/> to every string under a key that <see cref="IsSqlKey"/> accepts,
    /// at any depth, in place. Returns <paramref name="node"/>.
    /// </summary>
    public static JsonNode? Json(JsonNode? node, bool raw)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (string key in obj.Select(p => p.Key).ToList())
                {
                    if (IsSqlKey(key) && obj[key] is JsonValue value && value.TryGetValue(out string? sql))
                        obj[key] = Text(sql, raw);
                    else
                        Json(obj[key], raw);
                }

                break;

            case JsonArray array:
                foreach (JsonNode? item in array)
                    Json(item, raw);

                break;
        }

        return node;
    }
}
