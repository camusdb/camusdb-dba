/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.Analysis;
using CamusDB.Dba.Core.Detection.Detectors;

namespace CamusDB.Dba.Tests;

public class TestAnalysis
{
    [Test]
    public void FingerprintStripsLiteralsAndCollapsesInLists()
    {
        string a = SqlFingerprint.Normalize("SELECT * FROM t WHERE a = 1 AND b = 'x' AND c IN (1, 2, 3)");
        string b = SqlFingerprint.Normalize("select *   from t where a = 42 and b = 'it''s' and c in (7)");

        Assert.That(a, Is.EqualTo("select * from t where a = ? and b = ? and c in (?)"));
        Assert.That(b, Is.EqualTo(a));
        Assert.That(SqlFingerprint.Of("SELECT 1 FROM t WHERE id = 5"), Is.EqualTo(SqlFingerprint.Of("SELECT 1 FROM t WHERE id = 6")));
    }

    [Test]
    public void FingerprintKeepsIdentifiersWithDigits()
    {
        Assert.That(SqlFingerprint.Normalize("SELECT col1 FROM t2 WHERE x = 3"), Is.EqualTo("select col1 from t2 where x = ?"));
    }

    [Test]
    public void FingerprintIgnoresComments()
    {
        Assert.That(SqlFingerprint.Of("/* app=web */ SELECT a FROM t -- trailing"), Is.EqualTo(SqlFingerprint.Of("SELECT a FROM t")));
    }

    [TestCase(@"SELECT a FROM t WHERE b = E'it\'s'")]
    [TestCase("SELECT a FROM t WHERE b = \"it's\"")]
    [TestCase("SELECT a FROM t WHERE b = X'ff'")]
    [TestCase("SELECT a FROM t WHERE b = '-- no comment'")]
    public void FingerprintKnowsEveryLiteralForm(string sql) =>
        Assert.That(SqlFingerprint.Normalize(sql), Is.EqualTo("select a from t where b = ?"));

    [Test]
    public void TheStructureLinesUpWithTheText()
    {
        SqlText parsed = SqlText.Parse(@"  /* c */ SELECT E'a\'b' , ""x"" FROM t WHERE c LIKE'%;' ; ");

        Assert.That(parsed.Text, Is.EqualTo(@"SELECT E'a\'b' , ""x"" FROM t WHERE c LIKE'%;'"));
        Assert.That(parsed.Structure, Is.EqualTo("SELECT '     ' , ' ' FROM t WHERE c LIKE'  '"));
        Assert.That(parsed.Terminated, Is.True);
    }

    private static ExplainPlan Plan(params (string Node, string Detail)[] rows) =>
        new([.. rows.Select(r => new PlanNode(r.Node, r.Detail, null, null, null, null, null))]);

    [Test]
    public void FullScanWithFilterProposesEqualityThenRangeIndex()
    {
        ExplainPlan plan = Plan(
            ("filter", "region = 'emea' AND created_at >= '2026-01-01' AND status = 1"),
            ("table-scan", "table=orders"));

        Assert.That(plan.FullScanTables, Is.EqualTo(new[] { "orders" }));

        CandidateIndex candidate = plan.CandidateIndexes().Single();
        Assert.That(candidate.Table, Is.EqualTo("orders"));
        Assert.That(candidate.Columns, Is.EqualTo(new[] { "region", "status", "created_at" }));
        Assert.That(candidate.CreateStatement, Is.EqualTo("CREATE INDEX dba_orders_region_status_created_at ON orders (region, status, created_at)"));
    }

    [Test]
    public void IndexScanProposesNothing()
    {
        ExplainPlan plan = Plan(("filter", "name = 'Bishop'"), ("index-range-scan", "index=year_idx, from>=2020"));

        Assert.That(plan.FullScanTables, Is.Empty);
        Assert.That(plan.IndexesUsed, Is.EqualTo(new[] { "year_idx" }));
        Assert.That(plan.CandidateIndexes(), Is.Empty);
    }

    [Test]
    public void ForcedIndexScanIsNotAFullScan()
    {
        ExplainPlan plan = Plan(("table-scan", "table=orders, forced-index=ix_total"));

        Assert.That(plan.FullScanTables, Is.Empty);
        Assert.That(plan.IndexesUsed, Is.EqualTo(new[] { "ix_total" }));
    }

    [Test]
    public void NotEqualAndLeadingWildcardNeverProposeAColumn()
    {
        IReadOnlyList<CandidateColumn> columns = ExplainPlan.FilterColumns("status <> 3 AND name LIKE '%x' AND code LIKE 'ab%'");

        Assert.That(columns.Select(c => c.Column), Is.EqualTo(new[] { "code" }));
        Assert.That(columns[0].Equality, Is.False);
    }

    [Test]
    public void TwoFullScansProposeNothing()
    {
        ExplainPlan plan = Plan(("hash-join", "on=a.id=b.a_id, build=b"), ("filter", "x = 1"), ("table-scan", "table=a"), ("table-scan", "table=b"));
        Assert.That(plan.CandidateIndexes(), Is.Empty);
    }

    private static PlanNode Row(string node, string detail, int? depth, long? rowsRead = null) =>
        new(node, detail, null, null, null, rowsRead, null, depth);

    [Test]
    public void DepthAttributesEachFilterToItsOwnScan()
    {
        ExplainPlan plan = new(
        [
            Row("union", "all", 0),
            Row("operand", "left", 1),
            Row("filter", "region = 'emea'", 2),
            Row("table-scan", "table=orders", 3),
            Row("operand", "right", 1),
            Row("filter", "kind = 2 AND at > 5", 2),
            Row("table-scan", "table=events", 3),
            Row("plan-info", "shape=1", null),
        ]);

        Assert.That(plan.CandidateIndexes().Select(c => c.CreateStatement), Is.EquivalentTo(new[]
        {
            "CREATE INDEX dba_orders_region ON orders (region)",
            "CREATE INDEX dba_events_kind_at ON events (kind, at)",
        }));
    }

    [Test]
    public void AFilterAboveAJoinProposesNothing()
    {
        ExplainPlan plan = new([Row("filter", "c.region = 'r1'", 0), Row("hash-join", "on=c.id=customer_id, build=c", 1), Row("table-scan", "table=customers", 2)]);

        Assert.That(plan.FullScanTables, Is.EqualTo(new[] { "customers" }));
        Assert.That(plan.CandidateIndexes(), Is.Empty, "the filter can name a column of the table that the join row hides");
    }

    [Test]
    public void ACaseFoldedComparisonProposesAnExpressionIndex()
    {
        ExplainPlan plan = new([Row("filter", "lower(email) = 'x = 1' AND region = 'r1'", 0), Row("table-scan", "table=customers", 1)]);

        Assert.That(plan.CandidateIndexes().Single().CreateStatement,
            Is.EqualTo("CREATE INDEX dba_customers_lower_email_region ON customers (lower(email), region)"));
    }

    [Test]
    public void JoinRowsNameTheIndexOfTheirRightSide()
    {
        ExplainPlan plan = Plan(
            ("hash-join", "on=p.id=owner_id, build=p, right-index=items_rarity_idx"),
            ("nested-loop-join", "on=a.x > b.y, right=b, range-seek=b_y_idx(y < a.x)"),
            ("hash-join", "on=a.id=id, build=a, right-in-list=c_kind_idx"),
            ("index-lookup", "index=users_lower_email, expressions=[lower(`email`)], key='a@x'"));

        Assert.That(plan.IndexesUsed, Is.EquivalentTo(new[] { "items_rarity_idx", "b_y_idx", "c_kind_idx", "users_lower_email" }));
    }

    [Test]
    public void RowsThatAPeerShippedAreCountedOnce()
    {
        ExplainPlan plan = new(
        [
            Row("gather", "spans=2", 0, 0),
            Row("gather-span", "partition 1: mode=local, rows_delivered=100", null),
            Row("gather-span", "partition 2: mode=remote, node=n2, rows_delivered=10, rows_shipped=10, remote_rows_scanned=500", null, 500),
            Row("table-scan", "table=orders", 1, 110),
        ]);

        Assert.That(plan.RowsRead, Is.EqualTo(600), "100 local rows and 500 rows on the peer, of which 10 were shipped");
    }

    [TestCase("SELECT * FROM t WHERE a = 1", "SELECT * FROM t WHERE a = 1")]
    [TestCase("UPDATE orders SET status = 2 WHERE region = 'emea';", "SELECT * FROM orders WHERE region = 'emea'")]
    [TestCase("DELETE FROM orders WHERE created_at < '2020-01-01' RETURNING id", "SELECT * FROM orders WHERE created_at < '2020-01-01'")]
    [TestCase("SELECT * FROM users WHERE email = 'a@b.com'", "SELECT * FROM users WHERE email = 'a@b.com'")]
    [TestCase("SELECT * FROM jobs WHERE state = 'new' LIMIT 1 FOR UPDATE SKIP LOCKED", "SELECT * FROM jobs WHERE state = 'new' LIMIT 1")]
    [TestCase("UPDATE orders AS o SET note = ' WHERE x' WHERE o.region = 'RETURNING'", "SELECT * FROM orders AS o WHERE o.region = 'RETURNING'")]
    [TestCase("SELECT * FROM docs WHERE body @> '{}'", "SELECT * FROM docs WHERE body @> '{}'")]
    public void ProbeSelectBuildsTheExplainableSelect(string sql, string expected) =>
        Assert.That(MissingIndexDetector.ProbeSelect(sql), Is.EqualTo(expected));

    [TestCase("SELECT * FROM t WHERE a IN (SELECT b FROM u)")]
    [TestCase("SELECT * FROM t WHERE a = @a")]
    [TestCase("INSERT INTO t VALUES (1)")]
    [TestCase("UPDATE t SET a = 1")]
    [TestCase("UPDATE t SET a = u.a FROM u WHERE t.id = u.id")]
    [TestCase("DELETE FROM t USING u WHERE t.id = u.id")]
    [TestCase("SELECT 'open")]
    public void ProbeSelectRefusesWhatPlainExplainCannotSafelyShow(string sql) =>
        Assert.That(MissingIndexDetector.ProbeSelect(sql), Is.Null);
}
