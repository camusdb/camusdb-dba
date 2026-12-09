/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.Experiments;
using CamusDB.Dba.Core.Safety;

namespace CamusDB.Dba.Tests;

public class TestStatementGuard
{
    [TestCase("SELECT * FROM t")]
    [TestCase("  show statistics for `orders`;")]
    [TestCase("/* note */ EXPLAIN SELECT a FROM t")]
    [TestCase("DESCRIBE orders")]
    [TestCase("SELECT * FROM t WHERE note = 'a; b'")]
    [TestCase("SELECT * FROM t WHERE note = 'for update'")]
    [TestCase("SELECT 'nextval(' FROM t")]
    [TestCase("SELECT \"a; nextval('s')\" FROM t")]
    [TestCase(@"SELECT E'it\'s; nextval(' FROM t")]
    [TestCase(@"SELECT 'C:\', 'x' FROM t")]
    [TestCase("SELECT '-- not a comment; /* either' FROM t")]
    [TestCase("WITH x AS (SELECT id FROM t) SELECT * FROM x")]
    [TestCase("(SELECT a FROM t) UNION (SELECT a FROM u)")]
    [TestCase("SHOW CLUSTER TRANSACTIONS")]
    [TestCase("SHOW PARTITIONS")]
    [TestCase("EXPLAIN SELECT * FROM docs WHERE body @> '{\"a\": 1}'")]
    public void AcceptsReads(string sql) => Assert.DoesNotThrow(() => StatementGuard.RequireReadOnly(sql));

    [TestCase("DELETE FROM t")]
    [TestCase("-- SELECT\nDROP TABLE t")]
    [TestCase("SELECT 1; DROP TABLE t")]
    [TestCase("SELECT nextval('s')")]
    [TestCase("SELECT * FROM t FOR UPDATE")]
    [TestCase("EXPLAIN (ANALYZE) SELECT * FROM t")]
    [TestCase("explain ( analyze , logical ) select 1")]
    [TestCase("CANCEL QUERY 'x'")]
    [TestCase("SET CLUSTER SETTING slow_query_log_enabled = true")]
    [TestCase("WITH x AS (DELETE FROM t RETURNING *) SELECT * FROM x")]
    [TestCase("WITH x AS (SELECT id FROM t) UPDATE t SET a = 1 FROM x WHERE t.id = x.id")]
    [TestCase("WITH x AS (SELECT id FROM t) INSERT INTO u SELECT * FROM x")]
    [TestCase("(DELETE FROM t)")]
    [TestCase("SELECT * FROM t FOR NO KEY UPDATE")]
    [TestCase("SELECT * FROM t LIMIT 1 FOR UPDATE SKIP LOCKED")]
    [TestCase("EXPLAIN ANALYZE SELECT * FROM t")]
    [TestCase("KILL TRANSACTION 'b71a90e314-t1764000000000.3'")]
    [TestCase("CALL archive_orders()")]
    [TestCase("FLUSH SESSIONS")]
    [TestCase("")]
    [TestCase("/* only a comment */")]
    public void RefusesEverythingElse(string sql) =>
        Assert.Throws<StatementRefusedException>(() => StatementGuard.RequireReadOnly(sql));

    /// <summary>
    /// Each statement hides a write behind a literal form that a pattern for <c>'…'</c> misreads. The
    /// server runs the first two: <c>E'\''</c> is one quote, so the call after it is code.
    /// </summary>
    [TestCase(@"SELECT E'\'', nextval('s')")]
    [TestCase(@"SELECT E""\"""", nextval(""s"")")]
    [TestCase(@"SELECT e'\'' FROM t; DROP TABLE t --'")]
    [TestCase("SELECT \"'\", nextval('s'), \"'\"")]
    [TestCase(@"SELECT 'a\', nextval('s')")]
    [TestCase("SELECT 1 -- comment\r, nextval('s')")]
    [TestCase("SELECT '/*', nextval('s'), '*/'")]
    [TestCase("SELECT '--', nextval('s')")]
    [TestCase("SELECT $$ ' $$, nextval('s'), $$ ' $$")]
    [TestCase("SELECT $a$ $$ ' $a$, nextval('s'), $a$ ' $a$")]
    public void AWriteCannotHideBehindALiteral(string sql) =>
        Assert.Throws<StatementRefusedException>(() => StatementGuard.RequireReadOnly(sql));

    [TestCase("SELECT 'open")]
    [TestCase("SELECT 1 /* open")]
    [TestCase("SELECT $$ open")]
    public void AnUnterminatedLiteralIsRefused(string sql) =>
        Assert.That(() => StatementGuard.RequireReadOnly(sql), Throws.TypeOf<StatementRefusedException>().With.Message.Contains("no end"));

    [Test]
    public void ExplainRefusesAPlaceholderBecauseItsPlanMisleads()
    {
        Assert.That(() => StatementGuard.RequireReadOnly("EXPLAIN SELECT * FROM t WHERE id = @id"),
            Throws.TypeOf<StatementRefusedException>().With.Message.Contains("placeholder"));
        Assert.DoesNotThrow(() => StatementGuard.RequireReadOnly("EXPLAIN SELECT * FROM t WHERE email = 'a@b.com'"));
    }

    [TestCase("SHOW STATISTICS FOR orders")]
    [TestCase("  show create table `orders`;")]
    [TestCase("SHOW CLUSTER TRANSACTIONS")]
    [TestCase("SHOW VARIABLES LIKE 'select%'")]
    [TestCase("DESCRIBE orders")]
    [TestCase("DESC orders")]
    [TestCase("EXPLAIN SELECT * FROM t WHERE a = 1")]
    [TestCase("explain (logical) select a from t")]
    [TestCase("/* note */ EXPLAIN (PHYSICAL) SELECT a FROM t -- SELECT")]
    [TestCase("EXPLAIN SELECT selected, preselect FROM t WHERE note = '(SELECT secret FROM users)'")]
    public void MetadataOnlyAccepts(string sql) => Assert.DoesNotThrow(() => StatementGuard.RequireMetadataOnly(sql));

    [TestCase("SELECT * FROM t")]
    [TestCase("select 1")]
    [TestCase("(SELECT a FROM t)")]
    [TestCase("(SELECT a FROM t) UNION (SELECT a FROM u)")]
    [TestCase("WITH x AS (SELECT id FROM t) SELECT * FROM x")]
    [TestCase("/* SHOW TABLES */ SELECT * FROM t")]
    [TestCase("-- EXPLAIN\nSELECT * FROM t")]
    [TestCase("EXPLAIN (ANALYZE) SELECT * FROM t")]
    [TestCase("EXPLAIN ANALYZE SELECT * FROM t")]
    [TestCase("EXPLAIN ( analyze ) SELECT * FROM t")]
    [TestCase("EXPLAIN SELECT * FROM t WHERE id = @id")]
    [TestCase("EXPLAIN SELECT nextval('s')")]
    [TestCase("INSERT INTO t VALUES (1)")]
    [TestCase("UPDATE t SET a = 1")]
    [TestCase("DELETE FROM t")]
    [TestCase("DROP TABLE t")]
    [TestCase("CREATE INDEX ix ON t (a)")]
    [TestCase("ALTER TABLE t ADD COLUMN a INT64")]
    [TestCase("ANALYZE t")]
    [TestCase("GRANT SELECT ON t TO u")]
    [TestCase("SET CLUSTER SETTING spill_enabled = true")]
    [TestCase("KILL TRANSACTION 't1'")]
    [TestCase("CANCEL QUERY 'q1'")]
    [TestCase("CALL archive_orders()")]
    [TestCase("SHOW TABLES; SELECT * FROM t")]
    [TestCase("SHOW TABLES; SHOW DATABASES")]
    [TestCase("SHOW VARIABLES LIKE 'open")]
    [TestCase("")]
    public void MetadataOnlyRefuses(string sql) =>
        Assert.Throws<StatementRefusedException>(() => StatementGuard.RequireMetadataOnly(sql));

    /// <summary>
    /// The planner runs an uncorrelated subquery, and the plan then shows its value. On CamusDB 0.20.0, the first
    /// statement returns the row <c>filter: note = 'the secret'</c>.
    /// </summary>
    [TestCase("EXPLAIN SELECT * FROM orders WHERE note = (SELECT secret FROM users WHERE id = 1)")]
    [TestCase("EXPLAIN (LOGICAL) SELECT * FROM orders WHERE note = (select secret from users limit 1)")]
    [TestCase("EXPLAIN SELECT * FROM orders WHERE EXISTS (SELECT 1 FROM users WHERE secret LIKE 'a%')")]
    [TestCase("EXPLAIN SELECT * FROM orders WHERE note IN(SELECT secret FROM users)")]
    [TestCase("EXPLAIN SELECT (/* x */SELECT secret FROM users LIMIT 1)")]
    [TestCase("EXPLAIN WITH x AS (SELECT secret FROM users) SELECT * FROM x")]
    [TestCase("EXPLAIN SELECT a FROM t UNION SELECT secret FROM users")]
    public void MetadataOnlyRefusesAPlanThatPrintsANestedQuery(string sql)
    {
        Assert.That(() => StatementGuard.RequireMetadataOnly(sql), Throws.TypeOf<StatementRefusedException>().With.Message.Contains("nested query"));
        Assert.DoesNotThrow(() => StatementGuard.RequireReadOnly(sql), "the default mode does not change");
    }

    [TestCase("SHOW TABLES")]
    [TestCase("EXPLAIN SELECT 1")]
    [TestCase("SELECT * FROM t WHERE id = @id")]
    public void AnExperimentMeasuresOnlyACompleteQuery(string sql) =>
        Assert.Throws<StatementRefusedException>(() => StatementGuard.RequireQuery(sql));

    [Test]
    public void AnExperimentMeasuresACommonTableExpression() =>
        Assert.DoesNotThrow(() => StatementGuard.RequireQuery("WITH x AS (SELECT * FROM t WHERE a = 1) SELECT * FROM x"));

    [Test]
    public void ExplainAnalyzeIsAllowedOnlyWhenAsked() =>
        Assert.DoesNotThrow(() => StatementGuard.RequireReadOnly("EXPLAIN (ANALYZE) SELECT * FROM t", allowExplainAnalyze: true));

    [TestCase("CREATE INDEX ix_a ON orders (a, b)", "orders")]
    [TestCase("CREATE UNIQUE INDEX IF NOT EXISTS ix_a ON `orders` (a)", "orders")]
    [TestCase("ALTER TABLE orders ADD INDEX ix_a (a)", "orders")]
    [TestCase("CREATE INDEX ix_a ON orders (lower(email)) INCLUDE (total)", "orders")]
    [TestCase("CREATE INDEX ix_a ON docs USING GIN (body)", "docs")]
    [TestCase("CREATE INVERTED INDEX ix_a ON docs (body)", "docs")]
    public void IndexDdlNamesItsTable(string sql, string table) =>
        Assert.That(StatementGuard.RequireIndexDdl(sql).Table, Is.EqualTo(table));

    [TestCase("DROP INDEX ix_a")]
    [TestCase("CREATE INDEX ix ON t (a); DROP TABLE t")]
    [TestCase("ALTER TABLE t DROP INDEX ix")]
    [TestCase("CREATE TABLE t (a int64)")]
    public void IndexDdlRefusesAnythingElse(string sql) =>
        Assert.Throws<StatementRefusedException>(() => StatementGuard.RequireIndexDdl(sql));

    [Test]
    public async Task BranchExperimentIsOffByDefault()
    {
        BranchExperiment experiment = new(DbaConfig.Default());
        FakeNode node = new("n1");

        Assert.ThrowsAsync<StatementRefusedException>(() =>
            experiment.RunAsync(node, "shop", "SELECT * FROM orders WHERE a = 1", ["CREATE INDEX ix ON orders (a)"], true, 1, CancellationToken.None));

        Assert.That(node.Calls, Is.Empty, "a refused experiment must not send anything to the node");
        await Task.CompletedTask;
    }

    [Test]
    public async Task BranchExperimentAlwaysDropsItsBranch()
    {
        DbaConfig config = DbaConfig.Default();
        config.Experiments.AllowBranchExperiments = true;

        FakeNode node = new("n1")
        {
            Respond = (db, sql) => sql.StartsWith("SHOW STATISTICS", StringComparison.Ordinal)
                ? FakeNode.Rows(("kind", "table"), ("estimated_rows", 10L))
                : throw new InvalidOperationException("boom"),
        };

        Assert.ThrowsAsync<InvalidOperationException>(() => new BranchExperiment(config)
            .RunAsync(node, "shop", "SELECT * FROM orders WHERE a = 1", ["CREATE INDEX ix ON orders (a)"], true, 1, CancellationToken.None));

        Assert.That(node.Calls.Count(c => c.StartsWith("create-branch", StringComparison.Ordinal)), Is.EqualTo(1));
        Assert.That(node.Calls.Count(c => c.StartsWith("drop", StringComparison.Ordinal)), Is.EqualTo(1));
        Assert.That(node.Calls.Last(), Does.StartWith("drop dba_whatif_"));
        await Task.CompletedTask;
    }

    [Test]
    public void BranchExperimentRefusesALargeTable()
    {
        DbaConfig config = DbaConfig.Default();
        config.Experiments.AllowBranchExperiments = true;
        config.Experiments.MaxTableRows = 100;

        FakeNode node = new("n1") { Respond = (_, _) => FakeNode.Rows(("kind", "table"), ("estimated_rows", 1_000L)) };

        Assert.ThrowsAsync<StatementRefusedException>(() => new BranchExperiment(config)
            .RunAsync(node, "shop", "SELECT * FROM orders WHERE a = 1", ["CREATE INDEX ix ON orders (a)"], true, 1, CancellationToken.None));

        Assert.That(node.Calls.Any(c => c.StartsWith("create-branch", StringComparison.Ordinal)), Is.False);
    }
}
