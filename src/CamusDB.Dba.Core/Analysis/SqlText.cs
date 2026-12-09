/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text;

namespace CamusDB.Dba.Core.Analysis;

/// <summary>
/// A statement text with its comments removed, beside a copy whose literals are blank. The guard,
/// the fingerprint and the plan probe all look for structure (a keyword, a <c>;</c>, a call), and
/// a literal that contains the same characters must not count.
///
/// <para><b>The rules copy the CamusDB lexer</b> (<c>SQLParser.Language.analyzer.lex</c>, and
/// <c>SqlScriptSplitter</c> in the engine), and must change with it:</para>
/// <list type="bullet">
///   <item><c>'…'</c> and <c>"…"</c> are strings. A doubled quote is a quote, and a backslash is an
///   ordinary character.</item>
///   <item><c>E'…'</c> and <c>E"…"</c> are strings where a backslash escapes the next character.</item>
///   <item><c>X'…'</c> is a bytes literal.</item>
///   <item><c>$$…$$</c> and <c>$tag$…$tag$</c> are raw text.</item>
///   <item><c>--</c> comments end at a carriage return or at a line feed. <c>/* … */</c> comments do
///   not nest.</item>
/// </list>
///
/// <para><b>Why a scanner and not a regular expression.</b> A pattern for <c>'…'</c> alone reads
/// <c>E'\'', nextval('</c> as one literal, so a statement could hide a call that moves a sequence.
/// One pass that knows every form cannot lose its place.</para>
/// </summary>
public sealed class SqlText
{
    private readonly IReadOnlyList<(int Start, int Length)> literals;

    /// <summary>The statement without comments, outer whitespace and trailing <c>;</c>.</summary>
    public string Text { get; }

    /// <summary>
    /// <see cref="Text"/> with the content of each literal replaced by spaces between two single
    /// quotes. Both strings have the same length, so an index into one is valid in the other.
    /// </summary>
    public string Structure { get; }

    /// <summary>False when a literal or a block comment has no end. The server refuses such a text.</summary>
    public bool Terminated { get; }

    private SqlText(string text, string structure, IReadOnlyList<(int, int)> literals, bool terminated)
    {
        Text = text;
        Structure = structure;
        this.literals = literals;
        Terminated = terminated;
    }

    /// <summary><see cref="Text"/> with each literal replaced by <paramref name="replacement"/>.</summary>
    public string ReplaceLiterals(string replacement)
    {
        StringBuilder result = new(Text.Length);
        int position = 0;

        foreach ((int start, int length) in literals)
        {
            result.Append(Text, position, start - position).Append(replacement);
            position = start + length;
        }

        return result.Append(Text, position, Text.Length - position).ToString();
    }

    public static SqlText Parse(string? sql)
    {
        string source = sql ?? "";
        StringBuilder text = new(source.Length);
        StringBuilder structure = new(source.Length);
        List<(int Start, int Length)> literals = [];
        bool terminated = true;
        int i = 0;

        while (i < source.Length)
        {
            char c = source[i];

            if (c == '-' && Next(source, i) == '-')
            {
                while (i < source.Length && source[i] is not ('\r' or '\n'))
                    i++;

                text.Append(' ');
                structure.Append(' ');
                continue;
            }

            if (c == '/' && Next(source, i) == '*')
            {
                int close = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                terminated &= close >= 0;
                i = close < 0 ? source.Length : close + 2;

                text.Append(' ');
                structure.Append(' ');
                continue;
            }

            int end = LiteralEnd(source, i, out bool closed);

            if (end < 0)
            {
                text.Append(c);
                structure.Append(c);
                i++;
                continue;
            }

            // The prefix of E'…' and X'…' belongs to the literal, so the span starts at i, not at the quote.
            terminated &= closed;
            literals.Add((text.Length, end - i));
            text.Append(source, i, end - i);

            int length = end - i;
            structure.Append('\'').Append(' ', Math.Max(0, length - 2));

            if (length > 1)
                structure.Append('\'');

            i = end;
        }

        return Trim(text.ToString(), structure.ToString(), literals, terminated);
    }

    /// <summary>
    /// The index after the literal that starts at <paramref name="start"/>, or -1 when none starts
    /// there.
    /// </summary>
    private static int LiteralEnd(string source, int start, out bool closed)
    {
        char c = source[start];
        int quoteIndex = start;
        closed = true;

        if (c == '$')
        {
            string? quote = DollarQuoteAt(source, start);

            if (quote is null)
                return -1;

            int close = source.IndexOf(quote, start + quote.Length, StringComparison.Ordinal);
            closed = close >= 0;
            return closed ? close + quote.Length : source.Length;
        }

        bool prefixed = c is 'E' or 'e' or 'X' or 'x'
            && Next(source, start) is '\'' or '"'
            && !(start > 0 && IsWord(source[start - 1]));

        if (prefixed && c is 'X' or 'x' && Next(source, start) == '"')
            prefixed = false;

        if (prefixed)
            quoteIndex = start + 1;
        else if (c is not ('\'' or '"'))
            return -1;

        char quoteChar = source[quoteIndex];
        bool backslashEscapes = prefixed && c is 'E' or 'e';

        for (int i = quoteIndex + 1; i < source.Length; i++)
        {
            if (backslashEscapes && source[i] == '\\')
                i++;
            else if (source[i] == quoteChar)
            {
                if (Next(source, i) != quoteChar)
                    return i + 1;

                i++;
            }
        }

        closed = false;
        return source.Length;
    }

    /// <summary>Removes outer whitespace and trailing <c>;</c> from both strings at the same positions.</summary>
    private static SqlText Trim(string text, string structure, List<(int Start, int Length)> literals, bool terminated)
    {
        int start = 0;
        int end = structure.Length;

        while (start < end && char.IsWhiteSpace(structure[start]))
            start++;

        while (end > start && (char.IsWhiteSpace(structure[end - 1]) || structure[end - 1] == ';'))
            end--;

        return new SqlText(text[start..end], structure[start..end], [.. literals.Select(l => (l.Start - start, l.Length))], terminated);
    }

    private static string? DollarQuoteAt(string source, int start)
    {
        int i = start + 1;

        if (i < source.Length && (char.IsAsciiLetter(source[i]) || source[i] == '_'))
            while (i < source.Length && IsWord(source[i]))
                i++;

        return i < source.Length && source[i] == '$' ? source[start..(i + 1)] : null;
    }

    private static char Next(string source, int i) => i + 1 < source.Length ? source[i + 1] : '\0';

    private static bool IsWord(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
}
