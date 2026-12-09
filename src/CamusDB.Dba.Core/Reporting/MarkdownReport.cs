/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text;
using System.Text.Json.Nodes;
using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.History;

namespace CamusDB.Dba.Core.Reporting;

/// <summary>
/// Renders the open findings of a cluster and their recommendations as Markdown, for an operator
/// to read or to paste into an issue. Each finding shows its evidence verbatim, so the reader can
/// check a recommendation against the numbers it rests on.
/// </summary>
public static class MarkdownReport
{
    public static async Task<string> RenderAsync(
        IHistoryReader history, IFindingStore store, string cluster, bool includeResolved = false, TimeProvider? time = null, CancellationToken ct = default)
    {
        StringBuilder md = new();
        long now = (time ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds();

        IReadOnlyList<StoredFinding> findings = await store.ListFindingsAsync(cluster, includeResolved ? null : FindingStatus.Open, null, 500, ct).ConfigureAwait(false);
        IReadOnlyList<NodeStatus> nodes = await history.LatestNodeStatusAsync(cluster, ct).ConfigureAwait(false);
        long? start = await history.HistoryStartMsAsync(cluster, ct).ConfigureAwait(false);

        md.AppendLine($"# CamusDB DBA report: {cluster}");
        md.AppendLine();
        md.AppendLine($"Generated {DetectionContext.Iso(now)}. History since {(start is { } first ? DetectionContext.Iso(first) : "—")}.");
        md.AppendLine();

        md.AppendLine("## Nodes");
        md.AppendLine();
        md.AppendLine("| Node | Reachable | Views | Data free | Last snapshot |");
        md.AppendLine("|---|---|---|---|---|");

        foreach (NodeStatus n in nodes)
            md.AppendLine($"| {n.Node} | {(n.Reachable ? "yes" : "**no**")} | {n.Capabilities} | {(n.Resources?.DataFreeFraction is { } f ? f.ToString("P0") : "—")} | {DetectionContext.Iso(n.TakenAtMs)} |");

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
            md.AppendLine($"| {f.Severity} | [{Escape(f.Title)}](#{f.Id}) | {f.Category} | {DetectionContext.Iso(f.FirstSeenMs)} | {recommended[f.Id].Count} |");
        }

        foreach (StoredFinding f in findings)
        {
            md.AppendLine();
            md.AppendLine($"<a id=\"{f.Id}\"></a>");
            md.AppendLine($"### {f.Severity}: {f.Title}");
            md.AppendLine();
            md.AppendLine($"`{f.Id}` · {f.Detector} · status {f.Status.ToString().ToLowerInvariant()} · seen {f.Occurrences} time(s), last {DetectionContext.Iso(f.LastSeenMs)}");
            md.AppendLine();
            md.AppendLine(f.Summary);
            md.AppendLine();
            md.AppendLine("<details><summary>Evidence</summary>");
            md.AppendLine();
            md.AppendLine("```json");
            md.AppendLine(JsonNode.Parse(f.EvidenceJson)?.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) ?? f.EvidenceJson);
            md.AppendLine("```");
            md.AppendLine();
            md.AppendLine("</details>");

            IReadOnlyList<Recommendation> recommendations = recommended[f.Id];

            if (recommendations.Count == 0)
            {
                md.AppendLine();
                md.AppendLine("Suggested next steps (detector):");
                md.AppendLine();
                foreach (string step in f.NextSteps)
                    md.AppendLine($"1. {step}");
                continue;
            }

            foreach (Recommendation r in recommendations)
            {
                md.AppendLine();
                md.AppendLine($"#### Recommendation {r.Id} ({r.Status}, confidence {r.Confidence}, by {r.Author})");
                md.AppendLine();
                md.AppendLine($"**{r.Summary}**");
                md.AppendLine();
                md.AppendLine($"*Diagnosis.* {r.Diagnosis}");
                md.AppendLine();

                int i = 1;
                foreach (RecommendedAction action in r.Actions)
                {
                    md.AppendLine($"{i++}. {action.Description}");

                    if (action.Sql is not null)
                    {
                        md.AppendLine();
                        md.AppendLine("   ```sql");
                        md.AppendLine($"   {action.Sql}");
                        md.AppendLine("   ```");
                    }

                    if (action.Rollback is not null)
                        md.AppendLine($"   Rollback: `{action.Rollback}`");
                }

                md.AppendLine();
                md.AppendLine($"*Evidence.* {r.Evidence}");
                md.AppendLine();
                md.AppendLine($"*Risk.* {r.Risk}");
                md.AppendLine();
                md.AppendLine($"*Verification.* {r.Verification}");
            }
        }

        return md.ToString();
    }

    private static string Escape(string text) => text.Replace("|", "\\|", StringComparison.Ordinal).Replace("[", "\\[", StringComparison.Ordinal).Replace("]", "\\]", StringComparison.Ordinal);
}
