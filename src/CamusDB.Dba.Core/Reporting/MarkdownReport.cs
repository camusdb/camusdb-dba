/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.History;
using CamusDB.Dba.Core.Safety;

namespace CamusDB.Dba.Core.Reporting;

/// <summary>
/// Renders the open findings of a cluster and their recommendations as Markdown, for an operator
/// to read or to paste into an issue. Each finding shows its evidence verbatim, so the reader can
/// check a recommendation against the numbers it rests on.
///
/// <para><b>Everything but this class's own words is escaped.</b> Titles and summaries quote
/// names and statement text from the cluster, and the coding agent writes every word of a
/// recommendation. Prose is escaped so it cannot open a heading, a list, a link, a code block or
/// HTML. Code goes in a fence longer than any run of backticks inside it, so it cannot close the
/// fence and start a second, hidden block.</para>
///
/// <para><b>A recommendation is labelled as the agent's.</b> Its heading says that the coding agent
/// wrote it and which process stored it, and a line before its SQL names what the SQL does that
/// needs a second look (<see cref="RecommendationReview"/>).</para>
/// </summary>
public static partial class MarkdownReport
{
    [GeneratedRegex(@"`+")]
    private static partial Regex BacktickRun();

    [GeneratedRegex(@"^(\s*)(\d+)([.)])")]
    private static partial Regex OrderedListStart();

    /// <param name="includeRawSql">Show statement text in the evidence with its literal values; by default each literal is replaced with <c>?</c>.</param>
    public static async Task<string> RenderAsync(
        IHistoryReader history, IFindingStore store, string cluster, bool includeResolved = false, TimeProvider? time = null, bool includeRawSql = false, CancellationToken ct = default)
    {
        StringBuilder md = new();
        long now = (time ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds();

        IReadOnlyList<StoredFinding> findings = await store.ListFindingsAsync(cluster, includeResolved ? null : FindingStatus.Open, null, 500, ct).ConfigureAwait(false);
        IReadOnlyList<NodeStatus> nodes = await history.LatestNodeStatusAsync(cluster, ct).ConfigureAwait(false);
        long? start = await history.HistoryStartMsAsync(cluster, ct).ConfigureAwait(false);

        md.AppendLine($"# CamusDB DBA report: {Line(cluster)}");
        md.AppendLine();
        md.AppendLine($"Generated {DetectionContext.Iso(now)}. History since {(start is { } first ? DetectionContext.Iso(first) : "—")}.");
        md.AppendLine();

        md.AppendLine("## Nodes");
        md.AppendLine();
        md.AppendLine("| Node | Reachable | Views | Data free | Last snapshot |");
        md.AppendLine("|---|---|---|---|---|");

        foreach (NodeStatus n in nodes)
            md.AppendLine($"| {Line(n.Node)} | {(n.Reachable ? "yes" : "**no**")} | {Line(n.Capabilities.ToString())} | {(n.Resources?.DataFreeFraction is { } f ? f.ToString("P0") : "—")} | {DetectionContext.Iso(n.TakenAtMs)} |");

        md.AppendLine();
        md.AppendLine($"## Findings ({findings.Count})");
        md.AppendLine();

        if (findings.Count == 0)
        {
            md.AppendLine("No open findings.");
            return md.ToString();
        }

        md.AppendLine("| Severity | Finding | Category | Since | Recommendations |");
        md.AppendLine("|---|---|---|---|---|");

        Dictionary<string, IReadOnlyList<Recommendation>> recommended = new(StringComparer.Ordinal);

        foreach (StoredFinding f in findings)
        {
            recommended[f.Id] = await store.ListRecommendationsAsync(f.Id, ct: ct).ConfigureAwait(false);
            md.AppendLine($"| {f.Severity} | [{Line(f.Title)}](#{Anchor(f.Id)}) | {Line(f.Category)} | {DetectionContext.Iso(f.FirstSeenMs)} | {recommended[f.Id].Count} |");
        }

        foreach (StoredFinding f in findings)
        {
            md.AppendLine();
            md.AppendLine($"<a id=\"{Anchor(f.Id)}\"></a>");
            md.AppendLine($"### {f.Severity}: {Line(f.Title)}");
            md.AppendLine();
            md.AppendLine($"{Code(f.Id)} · {Line(f.Detector)} · status {f.Status.ToString().ToLowerInvariant()} · seen {f.Occurrences} time(s), last {DetectionContext.Iso(f.LastSeenMs)}");
            md.AppendLine();
            md.AppendLine(Prose(f.Summary));
            md.AppendLine();
            md.AppendLine("<details><summary>Evidence</summary>");
            md.AppendLine();
            JsonNode? evidence = SqlRedaction.Json(JsonNode.Parse(f.EvidenceJson), includeRawSql);
            AppendFence(md, evidence?.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) ?? "null", "json", "");
            md.AppendLine();
            md.AppendLine("</details>");

            IReadOnlyList<Recommendation> recommendations = recommended[f.Id];

            if (recommendations.Count == 0)
            {
                md.AppendLine();
                md.AppendLine("Suggested next steps (detector):");
                md.AppendLine();
                foreach (string step in f.NextSteps)
                    md.AppendLine($"1. {Line(step)}");
                continue;
            }

            foreach (Recommendation r in recommendations)
            {
                md.AppendLine();
                md.AppendLine($"#### Recommendation {r.Id} ({Line(r.Status)}, confidence {Line(r.Confidence)})");
                md.AppendLine();
                md.AppendLine($"*Written by the coding agent (it calls itself {Code(r.Author)}); stored by {Line(r.RecordedBy)}. Nothing checked it: review every statement before you run it.*");
                md.AppendLine();
                md.AppendLine($"**{Line(r.Summary)}**");
                md.AppendLine();
                md.AppendLine($"*Diagnosis.* {Prose(r.Diagnosis)}");
                md.AppendLine();

                int i = 1;
                foreach (RecommendedAction action in r.Actions)
                {
                    md.AppendLine($"{i++}. {Line(action.Description)}");

                    if (action.Sql is not null)
                    {
                        IReadOnlyList<string> flags = RecommendationReview.Flags(action.Sql);

                        md.AppendLine();

                        if (flags.Count > 0)
                        {
                            md.AppendLine($"   **Review before running: this SQL {string.Join("; ", flags)}.**");
                            md.AppendLine();
                        }

                        AppendFence(md, action.Sql, "sql", "   ");
                    }

                    if (action.Rollback is not null)
                    {
                        md.AppendLine();
                        md.AppendLine("   Rollback:");
                        md.AppendLine();
                        AppendFence(md, action.Rollback, "", "   ");
                    }
                }

                md.AppendLine();
                md.AppendLine($"*Evidence.* {Prose(r.Evidence)}");
                md.AppendLine();
                md.AppendLine($"*Risk.* {Prose(r.Risk)}");
                md.AppendLine();
                md.AppendLine($"*Verification.* {Prose(r.Verification)}");
            }
        }

        return md.ToString();
    }

    /// <summary>
    /// A fenced block whose fence is one backtick longer than the longest run inside the content
    /// (at least three), so no line of the content can close it. Each line is indented by
    /// <paramref name="indent"/>, so the block stays inside its list item.
    /// </summary>
    public static void AppendFence(StringBuilder md, string content, string info, string indent)
    {
        int longest = BacktickRun().Matches(content).Select(m => m.Length).DefaultIfEmpty(0).Max();
        string fence = new('`', Math.Max(3, longest + 1));

        md.Append(indent).Append(fence).AppendLine(info);

        foreach (string line in content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
            md.Append(indent).AppendLine(line);

        md.Append(indent).AppendLine(fence);
    }

    /// <summary>Inline code that no backtick in <paramref name="text"/> can end.</summary>
    public static string Code(string text)
    {
        string single = OneLine(text);
        int longest = BacktickRun().Matches(single).Select(m => m.Length).DefaultIfEmpty(0).Max();
        string ticks = new('`', longest + 1);
        string pad = single.StartsWith('`') || single.EndsWith('`') ? " " : "";

        return $"{ticks}{pad}{single}{pad}{ticks}";
    }

    /// <summary>Escaped text on one line: for headings, table cells, list items and bold text.</summary>
    public static string Line(string? text) => Inline(OneLine(text ?? ""));

    /// <summary>
    /// Escaped text that keeps its line breaks. Blank lines are removed, so the text stays one
    /// paragraph, and each line loses its indentation and any mark that would start a block.
    /// </summary>
    public static string Prose(string? text)
    {
        IEnumerable<string> lines = (text ?? "")
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .Select(l => BlockSafe(Inline(l)));

        return string.Join("\n", lines);
    }

    private static string OneLine(string text) =>
        string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim())).Trim();

    /// <summary>
    /// Escapes the characters that start inline Markdown or HTML. An <c>_</c> between two letters or
    /// digits stays as it is: CommonMark does not open or close emphasis inside a word, and setting
    /// names such as <c>default_isolation_level</c> stay readable.
    /// </summary>
    private static string Inline(string text)
    {
        StringBuilder result = new(text.Length + 8);

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];

            if (c == '_' && i > 0 && i < text.Length - 1 && char.IsLetterOrDigit(text[i - 1]) && char.IsLetterOrDigit(text[i + 1]))
            {
                result.Append(c);
                continue;
            }

            switch (c)
            {
                case '&':
                    result.Append("&amp;");
                    break;

                case '<':
                    result.Append("&lt;");
                    break;

                case '>':
                    result.Append("&gt;");
                    break;

                case '\\' or '`' or '*' or '_' or '[' or ']' or '!' or '|' or '~' or '#':
                    result.Append('\\').Append(c);
                    break;

                default:
                    result.Append(c);
                    break;
            }
        }

        return result.ToString();
    }

    /// <summary>Escapes a mark at the start of a line that would open a list, a heading or a rule.</summary>
    private static string BlockSafe(string line)
    {
        if (line.Length > 0 && line[0] is '-' or '+' or '=')
            return "\\" + line;

        return OrderedListStart().Replace(line, "$1$2\\$3", 1);
    }

    /// <summary>A finding id reduced to the characters an HTML id and a URL fragment take as they are.</summary>
    private static string Anchor(string id) => new([.. id.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-')]);
}
