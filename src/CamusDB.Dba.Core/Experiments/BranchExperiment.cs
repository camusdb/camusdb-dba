/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Globalization;
using CamusDB.Dba.Core.Analysis;
using CamusDB.Dba.Core.Client;
using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.Safety;

namespace CamusDB.Dba.Core.Experiments;

/// <summary>One measured run of the statement under test.</summary>
public sealed record PlanRun(double? TimeMs, long RowsRead, IReadOnlyList<string> IndexesUsed, IReadOnlyList<string> FullScanTables, string Plan);

/// <summary>The result of a what-if experiment: the plan before and after the candidate indexes.</summary>
public sealed record ExperimentResult(
    string Branch,
    string Database,
    string Sql,
    IReadOnlyList<string> AppliedStatements,
    IReadOnlyList<PlanRun> Before,
    IReadOnlyList<PlanRun> After,
    double? MedianBeforeMs,
    double? MedianAfterMs,
    long RowsReadBefore,
    long RowsReadAfter,
    bool CandidateIndexUsed,
    bool BranchDropped,
    IReadOnlyList<string> Caveats);

/// <summary>
/// Tests an index on a copy-on-write branch of a production database before anyone builds it on
/// production.
///
/// <para><b>Why a branch.</b> <c>CREATE DATABASE x BRANCH FROM prod</c> is instant and copies no
/// rows: the branch reads the parent as of the fork and keeps its own writes private. An index
/// built on the branch, and an <c>EXPLAIN (ANALYZE)</c> run there, cannot change a production row
/// or a production plan. That turns "this index should help" into a measured before and after.</para>
///
/// <para><b>It is not free, which is why it is opt-in.</b> Building the index reads the whole
/// table through the parent's storage, and every <c>EXPLAIN (ANALYZE)</c> executes the statement.
/// Both load the production nodes. The experiment therefore refuses a table larger than
/// <see cref="ExperimentConfig.MaxTableRows"/>, refuses any statement but a SELECT and index DDL,
/// and always drops the branch, also when a step fails. The drop of a branch purges its keys before
/// it returns, and it leaves no orphan.</para>
///
/// <para><b>Timings are a small sample.</b> Each side runs <c>runs</c> times and the median is
/// reported, but the first run on the branch reads cold data, and the parent's load changes while
/// the experiment runs. Rows read and the indexes the plan uses are the stable evidence; the time
/// is supporting evidence.</para>
/// </summary>
public sealed class BranchExperiment
{
    private readonly DbaConfig config;

    private readonly TimeProvider time;

    public BranchExperiment(DbaConfig config, TimeProvider? time = null)
    {
        this.config = config;
        this.time = time ?? TimeProvider.System;
    }

    public async Task<ExperimentResult> RunAsync(
        INodeClient node,
        string database,
        string sql,
        IReadOnlyList<string> indexStatements,
        bool analyzeAfter,
        int runs,
        CancellationToken ct)
    {
        if (!config.Experiments.AllowBranchExperiments)
            throw new StatementRefusedException("Branch experiments are off. Set experiments.allow_branch_experiments to true in the agent configuration to allow them.");

        if (database.StartsWith(config.Experiments.BranchPrefix, StringComparison.Ordinal))
            throw new StatementRefusedException("The database is itself an experiment branch.");

        string select = StatementGuard.RequireQuery(sql);

        if (!config.Diagnostics.AllowSelect)
            StatementGuard.RequireNoNestedQuery(select);

        if (indexStatements.Count == 0)
            throw new StatementRefusedException("Give at least one CREATE INDEX statement to test.");

        List<(string Statement, string Table)> ddl = [.. indexStatements.Select(StatementGuard.RequireIndexDdl)];
        runs = Math.Clamp(runs, 1, 5);

        // Before anything reaches the node: an old server fails here, not after the branch exists.
        await ServerVersionGate.RequireAsync(node, time.GetUtcNow().ToUnixTimeMilliseconds(), ct).ConfigureAwait(false);

        foreach (string table in ddl.Select(d => d.Table).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            SqlResult stats = await node.QueryAsync(database, $"SHOW STATISTICS FOR {SnapshotCollector.Quote(table)}", 0, ct).ConfigureAwait(false);
            long rows = stats.Rows.FirstOrDefault(r => r.GetString("kind") == "table")?.GetLong("estimated_rows") ?? 0;

            if (rows > config.Experiments.MaxTableRows)
                throw new StatementRefusedException($"{table} has about {rows:N0} rows, above experiments.max_table_rows ({config.Experiments.MaxTableRows:N0}). Building the index on a branch would read the whole table from production storage.");
        }

        string branch = config.Experiments.BranchPrefix
            + time.GetUtcNow().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
            + "_" + Guid.NewGuid().ToString("N")[..6];

        List<string> caveats =
        [
            "The branch reads the parent's storage, so the timings include the production cluster's load at the time of the run.",
            "Rows read and the access path are the stable evidence; the times are a small sample.",
        ];

        await node.CreateBranchAsync(branch, database, ct).ConfigureAwait(false);

        List<PlanRun> before = [];
        List<PlanRun> after = [];
        List<string> applied = [];
        bool dropped = false;

        try
        {
            for (int i = 0; i < runs; i++)
                before.Add(await MeasureAsync(node, branch, select, ct).ConfigureAwait(false));

            foreach ((string statement, _) in ddl)
            {
                await node.ExecuteNonQueryAsync(branch, statement, ct).ConfigureAwait(false);
                applied.Add(statement);
            }

            if (analyzeAfter)
                foreach (string table in ddl.Select(d => d.Table).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    // ANALYZE answers with a result row, so it goes to the query endpoint.
                    await node.QueryAsync(branch, $"ANALYZE {SnapshotCollector.Quote(table)}", 0, ct).ConfigureAwait(false);
                    applied.Add($"ANALYZE {table}");
                }

            for (int i = 0; i < runs; i++)
                after.Add(await MeasureAsync(node, branch, select, ct).ConfigureAwait(false));
        }
        finally
        {
            long dropStarted = time.GetTimestamp();

            try
            {
                await node.DropDatabaseAsync(branch, CancellationToken.None).ConfigureAwait(false);
                dropped = true;

                double dropSeconds = time.GetElapsedTime(dropStarted).TotalSeconds;
                if (dropSeconds >= 5)
                    caveats.Add($"Dropping the branch took {dropSeconds:N0} s: DROP DATABASE purges every key the branch wrote before it returns, so each experiment on this table costs that much extra node time.");
            }
            catch (Exception ex)
            {
                caveats.Add($"The branch {branch} could not be dropped ({ex.Message}). Drop it by hand: DROP DATABASE {branch}.");
            }
        }

        HashSet<string> candidateNames = new(ddl.Select(d => IndexName(d.Statement)).Where(n => n is not null)!, StringComparer.OrdinalIgnoreCase);

        return new ExperimentResult(
            branch,
            database,
            select,
            applied,
            before,
            after,
            Median(before),
            Median(after),
            before.Count > 0 ? before[^1].RowsRead : 0,
            after.Count > 0 ? after[^1].RowsRead : 0,
            after.Any(r => r.IndexesUsed.Any(candidateNames.Contains)),
            dropped,
            caveats);
    }

    private async Task<PlanRun> MeasureAsync(INodeClient node, string branch, string select, CancellationToken ct)
    {
        // EXPLAIN (ANALYZE) executes the query, so it runs read-only like any other guarded statement.
        SqlResult rows = await GuardedQuery.RunAsync(node, branch, "EXPLAIN (ANALYZE) " + select, 500, time.GetUtcNow().ToUnixTimeMilliseconds(), ct, allowExplainAnalyze: true).ConfigureAwait(false);
        ExplainPlan plan = ExplainPlan.From(rows);

        return new PlanRun(
            plan.ActualTimeMs,
            plan.RowsRead,
            plan.IndexesUsed,
            plan.FullScanTables,
            string.Join("\n", plan.Nodes.Select(n => $"{n.Node}  {n.Detail}  actual_rows={n.ActualRows?.ToString(CultureInfo.InvariantCulture) ?? "-"}  rows_read={n.RowsRead?.ToString(CultureInfo.InvariantCulture) ?? "-"}")));
    }

    private static double? Median(List<PlanRun> runs)
    {
        List<double> times = [.. runs.Where(r => r.TimeMs is not null).Select(r => r.TimeMs!.Value).Order()];
        return times.Count == 0 ? null : times[times.Count / 2];
    }

    private static string? IndexName(string statement)
    {
        string[] words = statement.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        int index = Array.FindIndex(words, w => w.Equals("INDEX", StringComparison.OrdinalIgnoreCase));

        if (index < 0 || index + 1 >= words.Length)
            return null;

        int name = index + 1;

        if (words[name].Equals("IF", StringComparison.OrdinalIgnoreCase) && name + 3 < words.Length)
            name += 3;

        return words[name].Trim('`');
    }
}
