/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text.Json;
using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.History;
using CamusDB.Dba.Core.Safety;
using Microsoft.Data.Sqlite;

namespace CamusDB.Dba.Sqlite;

/// <summary>
/// The agent's memory: a SQLite file that holds every snapshot the collector took, the findings
/// the detectors opened, and the recommendations the coding agent wrote.
///
/// <para><b>Why the agent keeps its own history.</b> CamusDB's diagnostic views are in memory on
/// each node. The slow query log is a ring of a few hundred entries, every counter starts at zero
/// when the node restarts, and nothing is kept across nodes. Questions like "is this index read at
/// all in a week" or "was this statement fast yesterday" need a history the server does not have.</para>
///
/// <para><b>Deltas are computed when a snapshot is stored, not when it is read.</b> Each cumulative
/// counter is stored as its change since the previous snapshot of the same node; when the counter
/// went down, the node restarted and the new value is the whole change. A window is then a plain
/// <c>SUM</c> over the snapshots inside it, and a restart in the middle of a window does not
/// produce a negative or a doubled number. The latest cumulative values live in the
/// <c>*_cumulative</c> and <c>index_catalog</c> tables, so a restarted collector continues the
/// deltas where it stopped.</para>
///
/// <para><b>Only rows that changed are stored.</b> A node can track thousands of statement shapes
/// and indexes; storing every row every minute would grow the file by millions of rows a day. A
/// shape or an index whose counters did not move adds nothing.</para>
///
/// <para><b>Two processes share the file.</b> The collector writes and the MCP server reads (and
/// writes findings and recommendations). The file runs in WAL mode with a busy timeout, so a
/// reader never blocks the writer and short write conflicts wait instead of failing.</para>
///
/// <para><b>The file holds production data.</b> Slow-log and statement text keep the literal
/// values the application sent, and transactions carry user names and client addresses. The
/// directory is created 0700 and the file is kept 0600 (SQLite gives its WAL and shared-memory
/// files the mode of the database file), and <c>secure_delete</c> overwrites what
/// <see cref="PruneAsync"/> deletes.</para>
///
/// <para><b>Every method completes before it returns.</b> SQLite reads and writes a local file, and its
/// provider has no asynchronous I/O. The tasks exist because the interfaces also serve stores behind a
/// network.</para>
/// </summary>
public sealed partial class SqliteHistoryStore : IHistoryReader, ISnapshotSink, IFindingStore, IDisposable
{
    private readonly SqliteConnection connection;

    private readonly Lock gate = new();

    public string Path { get; }

    public SqliteHistoryStore(string path)
    {
        Path = path == ":memory:" ? path : DbaConfig.ResolvePath(path);

        if (Path != ":memory:")
        {
            PrivateFiles.EnsureDirectory(System.IO.Path.GetDirectoryName(Path)!);

            // An empty file is an empty SQLite database. Creating it first fixes its mode before
            // SQLite opens it, and SQLite gives the WAL and the shared-memory file the same mode.
            if (!File.Exists(Path))
                PrivateFiles.Write(Path, "");

            foreach (string file in new[] { Path, Path + "-wal", Path + "-shm" })
                PrivateFiles.Restrict(file);
        }

        connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());

        connection.Open();

        Execute("PRAGMA journal_mode = WAL;");
        Execute("PRAGMA busy_timeout = 5000;");
        Execute("PRAGMA synchronous = NORMAL;");
        Execute("PRAGMA foreign_keys = ON;");
        Execute("PRAGMA secure_delete = ON;");

        Migrate();
    }

    public void Dispose() => connection.Dispose();

    private void Migrate()
    {
        Execute("""
            CREATE TABLE IF NOT EXISTS snapshots (
                id INTEGER PRIMARY KEY,
                cluster TEXT NOT NULL,
                node TEXT NOT NULL,
                taken_ms INTEGER NOT NULL,
                reachable INTEGER NOT NULL,
                error TEXT,
                capabilities INTEGER NOT NULL,
                view_errors TEXT,
                resources TEXT,
                running TEXT,
                slow_log_lost INTEGER NOT NULL DEFAULT 0,
                restarted INTEGER NOT NULL DEFAULT 0,
                transactions TEXT,
                partitions TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_snapshots_node ON snapshots (cluster, node, taken_ms);
            CREATE INDEX IF NOT EXISTS ix_snapshots_time ON snapshots (cluster, taken_ms);

            CREATE TABLE IF NOT EXISTS engine_metrics (
                snapshot_id INTEGER NOT NULL REFERENCES snapshots (id) ON DELETE CASCADE,
                metric TEXT NOT NULL,
                tags TEXT NOT NULL,
                kind TEXT NOT NULL,
                count REAL,
                total REAL,
                min REAL,
                max REAL,
                last REAL,
                d_count REAL,
                d_total REAL
            );
            CREATE INDEX IF NOT EXISTS ix_engine_metrics ON engine_metrics (snapshot_id, metric);

            CREATE TABLE IF NOT EXISTS variables (
                cluster TEXT NOT NULL,
                node TEXT NOT NULL,
                name TEXT NOT NULL,
                value TEXT,
                default_value TEXT,
                source TEXT,
                mutability TEXT,
                scope TEXT,
                updated_ms INTEGER NOT NULL,
                PRIMARY KEY (cluster, node, name)
            );

            CREATE TABLE IF NOT EXISTS variable_changes (
                cluster TEXT NOT NULL,
                node TEXT NOT NULL,
                name TEXT NOT NULL,
                old_value TEXT,
                new_value TEXT,
                changed_ms INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS slow_queries (
                cluster TEXT NOT NULL,
                node TEXT NOT NULL,
                seq INTEGER NOT NULL,
                started_ms INTEGER NOT NULL,
                duration_ms REAL NOT NULL,
                database TEXT NOT NULL,
                user_name TEXT,
                kind TEXT NOT NULL,
                rows_returned INTEGER NOT NULL,
                rows_read INTEGER NOT NULL,
                full_scan INTEGER NOT NULL,
                spilled INTEGER NOT NULL,
                outcome TEXT NOT NULL,
                error_code TEXT,
                sql TEXT NOT NULL,
                fingerprint TEXT NOT NULL,
                PRIMARY KEY (cluster, node, started_ms, seq)
            );
            CREATE INDEX IF NOT EXISTS ix_slow_queries_time ON slow_queries (cluster, started_ms);
            CREATE INDEX IF NOT EXISTS ix_slow_queries_fp ON slow_queries (cluster, fingerprint, started_ms);

            CREATE TABLE IF NOT EXISTS statement_shapes (
                cluster TEXT NOT NULL,
                database TEXT NOT NULL,
                shape_id TEXT NOT NULL,
                kind TEXT NOT NULL,
                sample_sql TEXT NOT NULL,
                first_seen_ms INTEGER NOT NULL,
                last_seen_ms INTEGER NOT NULL,
                PRIMARY KEY (cluster, database, shape_id)
            );

            CREATE TABLE IF NOT EXISTS statement_cumulative (
                cluster TEXT NOT NULL,
                node TEXT NOT NULL,
                database TEXT NOT NULL,
                shape_id TEXT NOT NULL,
                calls INTEGER NOT NULL,
                errors INTEGER NOT NULL,
                total_ms REAL NOT NULL,
                sum_sq_ms REAL NOT NULL,
                rows_read INTEGER NOT NULL,
                rows_returned INTEGER NOT NULL,
                full_scans INTEGER NOT NULL,
                spills INTEGER NOT NULL,
                retries INTEGER NOT NULL,
                plan_changes INTEGER NOT NULL,
                PRIMARY KEY (cluster, node, database, shape_id)
            );

            CREATE TABLE IF NOT EXISTS statement_deltas (
                snapshot_id INTEGER NOT NULL REFERENCES snapshots (id) ON DELETE CASCADE,
                cluster TEXT NOT NULL,
                node TEXT NOT NULL,
                taken_ms INTEGER NOT NULL,
                database TEXT NOT NULL,
                shape_id TEXT NOT NULL,
                kind TEXT NOT NULL,
                calls INTEGER NOT NULL,
                errors INTEGER NOT NULL,
                total_ms REAL NOT NULL,
                sum_sq_ms REAL NOT NULL,
                max_ms REAL NOT NULL,
                rows_read INTEGER NOT NULL,
                rows_returned INTEGER NOT NULL,
                full_scans INTEGER NOT NULL,
                spills INTEGER NOT NULL,
                retries INTEGER NOT NULL,
                plan_changes INTEGER NOT NULL,
                last_plan TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_statement_deltas_time ON statement_deltas (cluster, taken_ms);
            CREATE INDEX IF NOT EXISTS ix_statement_deltas_shape ON statement_deltas (cluster, database, shape_id, taken_ms);

            CREATE TABLE IF NOT EXISTS index_catalog (
                cluster TEXT NOT NULL,
                node TEXT NOT NULL,
                database TEXT NOT NULL,
                table_name TEXT NOT NULL,
                index_name TEXT NOT NULL,
                is_unique INTEGER NOT NULL,
                reads INTEGER NOT NULL,
                constraint_reads INTEGER NOT NULL,
                entries_read INTEGER NOT NULL,
                writes INTEGER NOT NULL,
                last_read_ms INTEGER,
                tracked_since_ms INTEGER,
                first_seen_ms INTEGER NOT NULL,
                last_seen_ms INTEGER NOT NULL,
                PRIMARY KEY (cluster, node, database, table_name, index_name)
            );

            CREATE TABLE IF NOT EXISTS index_deltas (
                snapshot_id INTEGER NOT NULL REFERENCES snapshots (id) ON DELETE CASCADE,
                cluster TEXT NOT NULL,
                node TEXT NOT NULL,
                taken_ms INTEGER NOT NULL,
                database TEXT NOT NULL,
                table_name TEXT NOT NULL,
                index_name TEXT NOT NULL,
                reads INTEGER NOT NULL,
                constraint_reads INTEGER NOT NULL,
                entries_read INTEGER NOT NULL,
                writes INTEGER NOT NULL,
                reset INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_index_deltas ON index_deltas (cluster, database, table_name, index_name, taken_ms);

            CREATE TABLE IF NOT EXISTS table_stats (
                cluster TEXT NOT NULL,
                taken_ms INTEGER NOT NULL,
                database TEXT NOT NULL,
                table_name TEXT NOT NULL,
                estimated_rows INTEGER,
                last_analyzed_ms INTEGER,
                stale_mutations INTEGER NOT NULL,
                indexes TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_table_stats ON table_stats (cluster, database, table_name, taken_ms);

            CREATE TABLE IF NOT EXISTS findings (
                id TEXT PRIMARY KEY,
                cluster TEXT NOT NULL,
                detector TEXT NOT NULL,
                category TEXT NOT NULL,
                subject TEXT NOT NULL,
                severity TEXT NOT NULL,
                status TEXT NOT NULL,
                title TEXT NOT NULL,
                summary TEXT NOT NULL,
                evidence TEXT NOT NULL,
                next_steps TEXT NOT NULL,
                first_seen_ms INTEGER NOT NULL,
                last_seen_ms INTEGER NOT NULL,
                occurrences INTEGER NOT NULL,
                clean_runs INTEGER NOT NULL DEFAULT 0,
                resolved_ms INTEGER,
                last_agent_run_ms INTEGER,
                note TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_findings_status ON findings (cluster, status, severity);

            CREATE TABLE IF NOT EXISTS recommendations (
                id INTEGER PRIMARY KEY,
                finding_id TEXT NOT NULL REFERENCES findings (id) ON DELETE CASCADE,
                created_ms INTEGER NOT NULL,
                author TEXT NOT NULL,
                summary TEXT NOT NULL,
                diagnosis TEXT NOT NULL,
                actions TEXT NOT NULL,
                evidence TEXT NOT NULL,
                risk TEXT NOT NULL,
                verification TEXT NOT NULL,
                confidence TEXT NOT NULL,
                status TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_recommendations_finding ON recommendations (finding_id);

            CREATE TABLE IF NOT EXISTS finding_events (
                finding_id TEXT NOT NULL REFERENCES findings (id) ON DELETE CASCADE,
                at_ms INTEGER NOT NULL,
                actor TEXT NOT NULL,
                agent_run_id INTEGER,
                old_status TEXT,
                new_status TEXT NOT NULL,
                note TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_finding_events ON finding_events (finding_id, at_ms);

            CREATE TABLE IF NOT EXISTS agent_runs (
                id INTEGER PRIMARY KEY,
                cluster TEXT NOT NULL,
                started_ms INTEGER NOT NULL,
                finished_ms INTEGER,
                command TEXT NOT NULL,
                finding_ids TEXT NOT NULL,
                exit_code INTEGER,
                output TEXT
            );
            """);

        // Columns added after the first version of the file. CREATE TABLE IF NOT EXISTS leaves an
        // existing table as it is.
        AddColumn("snapshots", "transactions", "TEXT");
        AddColumn("snapshots", "partitions", "TEXT");
        AddColumn("snapshots", "branches", "TEXT");
        AddColumn("recommendations", "recorded_by", "TEXT");
        AddColumn("recommendations", "agent_run_id", "INTEGER");
    }

    /// <summary>
    /// Adds a column to a table of an older file. The collector and the MCP server can open the same
    /// old file at the same time, so the other process can add the column between the check and the
    /// ALTER. That error is the wanted state, and it is ignored.
    /// </summary>
    private void AddColumn(string table, string column, string type)
    {
        if (Scalar<long>("SELECT COUNT(*) FROM pragma_table_info($t) WHERE name = $c", ("$t", table), ("$c", column)) > 0)
            return;

        try
        {
            Execute($"ALTER TABLE {table} ADD COLUMN {column} {type}");
        }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase))
        {
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Low-level helpers
    // ---------------------------------------------------------------------------------------------

    internal void Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        lock (gate)
        {
            using SqliteCommand command = Command(sql, null, parameters);
            command.ExecuteNonQuery();
        }
    }

    private SqliteCommand Command(string sql, SqliteTransaction? transaction, params (string Name, object? Value)[] parameters)
    {
        SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;

        // CreateCommand already joins the transaction that InTransaction has open.
        if (transaction is not null)
            command.Transaction = transaction;

        foreach ((string name, object? value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);

        return command;
    }

    /// <summary>Runs a query and maps each row.</summary>
    internal List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] parameters)
    {
        lock (gate)
        {
            using SqliteCommand command = Command(sql, null, parameters);
            using SqliteDataReader reader = command.ExecuteReader();

            List<T> rows = [];
            while (reader.Read())
                rows.Add(map(reader));

            return rows;
        }
    }

    internal T? Scalar<T>(string sql, params (string Name, object? Value)[] parameters)
    {
        lock (gate)
        {
            using SqliteCommand command = Command(sql, null, parameters);
            object? value = command.ExecuteScalar();

            return value is null or DBNull ? default : (T)Convert.ChangeType(value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Runs <paramref name="body"/> in one write transaction. It takes the write lock of the file
    /// first, so what the body reads stays true until it writes, also against another process.
    /// </summary>
    private T InTransaction<T>(Func<T> body)
    {
        lock (gate)
        {
            using SqliteTransaction tx = connection.BeginTransaction();
            T result = body();
            tx.Commit();
            return result;
        }
    }

    /// <summary>
    /// Runs <paramref name="body"/> now and returns its result, or its error, as a completed task. A
    /// caller that awaits the task later than the call then sees the error at the await.
    /// </summary>
    private static Task<T> Complete<T>(Func<T> body, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<T>(ct);

        try
        {
            return Task.FromResult(body());
        }
        catch (Exception ex)
        {
            return Task.FromException<T>(ex);
        }
    }

    /// <inheritdoc cref="Complete{T}(Func{T}, CancellationToken)"/>
    private static Task Complete(Action body, CancellationToken ct) => Complete(() => { body(); return true; }, ct);

    /// <summary><see cref="Query"/> as a completed task.</summary>
    private Task<IReadOnlyList<T>> QueryAsync<T>(string sql, Func<SqliteDataReader, T> map, CancellationToken ct, params (string Name, object? Value)[] parameters) =>
        Complete<IReadOnlyList<T>>(() => Query(sql, map, parameters), ct);

    private static long? NullableLong(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    private static double? NullableDouble(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);

    private static string? NullableString(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    // ---------------------------------------------------------------------------------------------
    // Snapshot ingestion
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Stores one cluster snapshot in one transaction: a row per node, the deltas of every
    /// cumulative view, the new slow-log entries, and the table statistics when the cycle read them.
    /// Returns the snapshot ids per node.
    /// </summary>
    public Task<IReadOnlyDictionary<string, long>> StoreAsync(ClusterSnapshot snapshot, CancellationToken ct = default) =>
        Complete(() => Store(snapshot), ct);

    private IReadOnlyDictionary<string, long> Store(ClusterSnapshot snapshot)
    {
        lock (gate)
        {
            using SqliteTransaction tx = connection.BeginTransaction();
            Dictionary<string, long> ids = new(StringComparer.Ordinal);

            foreach (NodeSnapshot node in snapshot.Nodes)
                ids[node.Node] = StoreNode(tx, node);

            if (snapshot.TableStatsCollected)
                foreach (TableStatsRow table in snapshot.TableStats)
                    using (SqliteCommand command = Command(
                        "INSERT INTO table_stats VALUES ($c, $t, $d, $tb, $r, $a, $s, $i)", tx,
                        ("$c", snapshot.Cluster), ("$t", snapshot.TakenAtMs), ("$d", table.Database), ("$tb", table.Table),
                        ("$r", table.EstimatedRows), ("$a", table.LastAnalyzedMs), ("$s", table.StaleMutations),
                        ("$i", JsonSerializer.Serialize(table.Indexes))))
                        command.ExecuteNonQuery();

            tx.Commit();
            return ids;
        }
    }

    private long StoreNode(SqliteTransaction tx, NodeSnapshot node)
    {
        long? previousId = null;
        long? previousTakenMs = null;

        using (SqliteCommand command = Command(
            "SELECT id, taken_ms FROM snapshots WHERE cluster = $c AND node = $n AND reachable = 1 ORDER BY taken_ms DESC LIMIT 1", tx,
            ("$c", node.Cluster), ("$n", node.Node)))
        using (SqliteDataReader reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                previousId = reader.GetInt64(0);
                previousTakenMs = reader.GetInt64(1);
            }
        }

        // The node restarted since the previous snapshot when its uptime is shorter than the gap.
        bool restarted = node.Resources?.UptimeSeconds is { } uptime && previousTakenMs is { } prev
            && uptime * 1000 < node.TakenAtMs - prev;

        long slowLogLost = node.Has(Capabilities.SlowQueries) ? StoreSlowQueries(tx, node) : 0;

        // The partitions are a picture of now, and raft.* in engine_metrics holds their history. One
        // row per partition per minute would be most of the file, so only the newest snapshot has them.
        if (previousId is not null)
            using (SqliteCommand command = Command("UPDATE snapshots SET partitions = NULL WHERE id = $id", tx, ("$id", previousId)))
                command.ExecuteNonQuery();

        long id;
        using (SqliteCommand command = Command("""
            INSERT INTO snapshots (cluster, node, taken_ms, reachable, error, capabilities, view_errors, resources, running, slow_log_lost, restarted, transactions, partitions, branches)
            VALUES ($c, $n, $t, $r, $e, $cap, $ve, $res, $run, $lost, $rs, $tx, $parts, $br)
            RETURNING id
            """, tx,
            ("$c", node.Cluster), ("$n", node.Node), ("$t", node.TakenAtMs), ("$r", node.Reachable ? 1 : 0),
            ("$e", node.Error), ("$cap", (int)node.Capabilities),
            ("$ve", node.ViewErrors.Count == 0 ? null : JsonSerializer.Serialize(node.ViewErrors)),
            ("$res", node.Resources is null ? null : JsonSerializer.Serialize(node.Resources, DbaConfig.JsonOptions)),
            ("$run", node.RunningQueries.Count == 0 ? null : JsonSerializer.Serialize(node.RunningQueries, DbaConfig.JsonOptions)),
            ("$lost", slowLogLost), ("$rs", restarted ? 1 : 0),
            ("$tx", node.OpenTransactions.Count == 0 ? null : JsonSerializer.Serialize(node.OpenTransactions, DbaConfig.JsonOptions)),
            ("$parts", node.Partitions.Count == 0 ? null : JsonSerializer.Serialize(node.Partitions, DbaConfig.JsonOptions)),
            ("$br", node.ExperimentBranches.Count == 0 ? null : JsonSerializer.Serialize(node.ExperimentBranches))))
        {
            id = (long)command.ExecuteScalar()!;
        }

        if (!node.Reachable)
            return id;

        if (node.Has(Capabilities.EngineStats))
            StoreEngineMetrics(tx, id, previousId, node);

        if (node.Has(Capabilities.Variables))
            StoreVariables(tx, node);

        if (node.Has(Capabilities.StatementStats))
            StoreStatementStats(tx, id, node);

        if (node.Has(Capabilities.IndexUsage))
            StoreIndexUsage(tx, id, node);

        return id;
    }

    private void StoreEngineMetrics(SqliteTransaction tx, long id, long? previousId, NodeSnapshot node)
    {
        Dictionary<string, (double? Count, double? Total)> previous = new(StringComparer.Ordinal);

        if (previousId is not null)
        {
            using SqliteCommand read = Command("SELECT metric, tags, count, total FROM engine_metrics WHERE snapshot_id = $s", tx, ("$s", previousId));
            using SqliteDataReader reader = read.ExecuteReader();

            while (reader.Read())
                previous[$"{reader.GetString(0)}|{reader.GetString(1)}"] = (NullableDouble(reader, 2), NullableDouble(reader, 3));
        }

        using SqliteCommand insert = Command(
            "INSERT INTO engine_metrics VALUES ($s, $m, $tg, $k, $c, $t, $mn, $mx, $l, $dc, $dt)", tx,
            ("$s", id), ("$m", ""), ("$tg", ""), ("$k", ""), ("$c", null), ("$t", null), ("$mn", null), ("$mx", null), ("$l", null), ("$dc", null), ("$dt", null));

        foreach (EngineMetric metric in node.EngineMetrics)
        {
            double? dCount = null;
            double? dTotal = null;

            // The engine adds a counter to the view at its first event. A counter that the previous
            // snapshot did not have was therefore zero there, and its whole value is the change.
            bool known = previous.TryGetValue(metric.Key, out (double? Count, double? Total) prev);

            if (!known && previous.Count > 0)
                prev = (0, 0);

            if (metric.IsCumulative && (known || previous.Count > 0))
            {
                if (metric.Count is { } count)
                    dCount = CounterDelta.Of(count, prev.Count);

                if (metric.Total is { } total)
                    dTotal = CounterDelta.Of(total, prev.Total);
            }

            insert.Parameters["$m"].Value = metric.Metric;
            insert.Parameters["$tg"].Value = metric.Tags;
            insert.Parameters["$k"].Value = metric.Kind;
            insert.Parameters["$c"].Value = (object?)metric.Count ?? DBNull.Value;
            insert.Parameters["$t"].Value = (object?)metric.Total ?? DBNull.Value;
            insert.Parameters["$mn"].Value = (object?)metric.Min ?? DBNull.Value;
            insert.Parameters["$mx"].Value = (object?)metric.Max ?? DBNull.Value;
            insert.Parameters["$l"].Value = (object?)metric.Last ?? DBNull.Value;
            insert.Parameters["$dc"].Value = (object?)dCount ?? DBNull.Value;
            insert.Parameters["$dt"].Value = (object?)dTotal ?? DBNull.Value;
            insert.ExecuteNonQuery();
        }
    }

    private void StoreVariables(SqliteTransaction tx, NodeSnapshot node)
    {
        Dictionary<string, string?> current = new(StringComparer.Ordinal);

        using (SqliteCommand read = Command("SELECT name, value FROM variables WHERE cluster = $c AND node = $n", tx, ("$c", node.Cluster), ("$n", node.Node)))
        using (SqliteDataReader reader = read.ExecuteReader())
            while (reader.Read())
                current[reader.GetString(0)] = NullableString(reader, 1);

        foreach (VariableRow variable in node.Variables)
        {
            if (current.TryGetValue(variable.Name, out string? old) && old != variable.Value)
                using (SqliteCommand change = Command(
                    "INSERT INTO variable_changes VALUES ($c, $n, $name, $old, $new, $t)", tx,
                    ("$c", node.Cluster), ("$n", node.Node), ("$name", variable.Name), ("$old", old), ("$new", variable.Value), ("$t", node.TakenAtMs)))
                    change.ExecuteNonQuery();

            using SqliteCommand upsert = Command("""
                INSERT INTO variables VALUES ($c, $n, $name, $v, $d, $s, $m, $sc, $t)
                ON CONFLICT (cluster, node, name) DO UPDATE SET value = $v, default_value = $d, source = $s, mutability = $m, scope = $sc, updated_ms = $t
                """, tx,
                ("$c", node.Cluster), ("$n", node.Node), ("$name", variable.Name), ("$v", variable.Value), ("$d", variable.Default),
                ("$s", variable.Source), ("$m", variable.Mutability), ("$sc", variable.Scope), ("$t", node.TakenAtMs));
            upsert.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Stores the slow-log entries not seen before and returns how many qualifying entries the
    /// ring overwrote before the collector could read them. <c>seq</c> counts every recorded entry
    /// on the node, so when the newest <c>seq</c> advanced by more than the number of new entries
    /// the ring still holds, the difference was lost. A <c>seq</c> that went down means the node
    /// restarted; nothing can be said about loss then.
    /// </summary>
    private long StoreSlowQueries(SqliteTransaction tx, NodeSnapshot node)
    {
        long? previousMax;

        using (SqliteCommand read = Command(
            "SELECT seq FROM slow_queries WHERE cluster = $c AND node = $n ORDER BY started_ms DESC, seq DESC LIMIT 1", tx,
            ("$c", node.Cluster), ("$n", node.Node)))
        {
            object? value = read.ExecuteScalar();
            previousMax = value is long l ? l : null;
        }

        long lost = 0;

        if (previousMax is { } prev && node.SlowQueries.Count > 0)
        {
            long newestSeq = node.SlowQueries.Max(q => q.Seq);

            if (newestSeq >= prev)
            {
                long held = node.SlowQueries.Count(q => q.Seq > prev);
                lost = Math.Max(0, newestSeq - prev - held);
            }
        }

        using SqliteCommand insert = Command("""
            INSERT OR IGNORE INTO slow_queries VALUES ($c, $n, $seq, $st, $d, $db, $u, $k, $rr, $rd, $fs, $sp, $o, $e, $sql, $fp)
            """, tx,
            ("$c", node.Cluster), ("$n", node.Node), ("$seq", 0L), ("$st", 0L), ("$d", 0.0), ("$db", ""), ("$u", null), ("$k", ""),
            ("$rr", 0L), ("$rd", 0L), ("$fs", 0), ("$sp", 0), ("$o", ""), ("$e", null), ("$sql", ""), ("$fp", ""));

        foreach (SlowQueryRow q in node.SlowQueries)
        {
            insert.Parameters["$seq"].Value = q.Seq;
            insert.Parameters["$st"].Value = q.StartedAtMs;
            insert.Parameters["$d"].Value = q.DurationMs;
            insert.Parameters["$db"].Value = q.Database;
            insert.Parameters["$u"].Value = (object?)q.User ?? DBNull.Value;
            insert.Parameters["$k"].Value = q.Kind;
            insert.Parameters["$rr"].Value = q.RowsReturned;
            insert.Parameters["$rd"].Value = q.RowsRead;
            insert.Parameters["$fs"].Value = q.FullScan ? 1 : 0;
            insert.Parameters["$sp"].Value = q.Spilled ? 1 : 0;
            insert.Parameters["$o"].Value = q.Outcome;
            insert.Parameters["$e"].Value = (object?)q.ErrorCode ?? DBNull.Value;
            insert.Parameters["$sql"].Value = q.Sql;
            insert.Parameters["$fp"].Value = q.Fingerprint;
            insert.ExecuteNonQuery();
        }

        return lost;
    }

    private void StoreStatementStats(SqliteTransaction tx, long id, NodeSnapshot node)
    {
        Dictionary<string, long[]> previousLongs = new(StringComparer.Ordinal);
        Dictionary<string, double[]> previousDoubles = new(StringComparer.Ordinal);

        using (SqliteCommand read = Command("""
            SELECT database, shape_id, calls, errors, rows_read, rows_returned, full_scans, spills, retries, plan_changes, total_ms, sum_sq_ms
            FROM statement_cumulative WHERE cluster = $c AND node = $n
            """, tx, ("$c", node.Cluster), ("$n", node.Node)))
        using (SqliteDataReader reader = read.ExecuteReader())
        {
            while (reader.Read())
            {
                string key = $"{reader.GetString(0)}|{reader.GetString(1)}";
                previousLongs[key] = [reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9)];
                previousDoubles[key] = [reader.GetDouble(10), reader.GetDouble(11)];
            }
        }

        foreach (StatementStatRow row in node.StatementStats)
        {
            bool known = previousLongs.TryGetValue(row.Key, out long[]? p);
            previousDoubles.TryGetValue(row.Key, out double[]? pd);

            // A shape seen for the first time contributes its whole history only if it first ran
            // after the previous snapshot; otherwise the history predates the collector and would
            // land in one window as a burst that never happened.
            bool firstSeenRecently = !known && row.FirstSeenMs is { } first && first >= node.TakenAtMs - 2L * 60 * 60 * 1000;

            long dCalls = known ? CounterDelta.Of(row.Calls, p![0]) : firstSeenRecently ? row.Calls : 0;
            bool reset = known && row.Calls < p![0];

            long D(long current, int index) => known ? CounterDelta.Of(current, reset ? 0 : p![index]) : firstSeenRecently ? current : 0;
            double DD(double current, int index) => known ? CounterDelta.Of(current, reset ? 0 : pd![index]) : firstSeenRecently ? current : 0;

            using (SqliteCommand upsertShape = Command("""
                INSERT INTO statement_shapes VALUES ($c, $d, $s, $k, $sql, $t, $t)
                ON CONFLICT (cluster, database, shape_id) DO UPDATE SET last_seen_ms = MAX(last_seen_ms, $t)
                """, tx,
                ("$c", node.Cluster), ("$d", row.Database), ("$s", row.ShapeId), ("$k", row.Kind), ("$sql", row.SampleSql),
                ("$t", dCalls > 0 || !known ? node.TakenAtMs : 0L)))
                upsertShape.ExecuteNonQuery();

            if (dCalls > 0)
            {
                using SqliteCommand insert = Command("""
                    INSERT INTO statement_deltas VALUES ($id, $c, $n, $t, $d, $s, $k, $calls, $err, $tot, $sq, $max, $rr, $rret, $fs, $sp, $ret, $pc, $lp)
                    """, tx,
                    ("$id", id), ("$c", node.Cluster), ("$n", node.Node), ("$t", node.TakenAtMs), ("$d", row.Database), ("$s", row.ShapeId),
                    ("$k", row.Kind), ("$calls", dCalls), ("$err", D(row.Errors, 1)), ("$tot", DD(row.TotalMs, 0)), ("$sq", DD(row.SumSqMs, 1)),
                    ("$max", row.MaxMs), ("$rr", D(row.RowsRead, 2)), ("$rret", D(row.RowsReturned, 3)), ("$fs", D(row.FullScans, 4)),
                    ("$sp", D(row.Spills, 5)), ("$ret", D(row.Retries, 6)), ("$pc", D(row.PlanChanges, 7)), ("$lp", row.LastPlan));
                insert.ExecuteNonQuery();
            }

            using SqliteCommand cumulative = Command("""
                INSERT INTO statement_cumulative VALUES ($c, $n, $d, $s, $calls, $err, $tot, $sq, $rr, $rret, $fs, $sp, $ret, $pc)
                ON CONFLICT (cluster, node, database, shape_id) DO UPDATE SET
                    calls = $calls, errors = $err, total_ms = $tot, sum_sq_ms = $sq, rows_read = $rr, rows_returned = $rret,
                    full_scans = $fs, spills = $sp, retries = $ret, plan_changes = $pc
                """, tx,
                ("$c", node.Cluster), ("$n", node.Node), ("$d", row.Database), ("$s", row.ShapeId), ("$calls", row.Calls), ("$err", row.Errors),
                ("$tot", row.TotalMs), ("$sq", row.SumSqMs), ("$rr", row.RowsRead), ("$rret", row.RowsReturned), ("$fs", row.FullScans),
                ("$sp", row.Spills), ("$ret", row.Retries), ("$pc", row.PlanChanges));
            cumulative.ExecuteNonQuery();
        }
    }

    private void StoreIndexUsage(SqliteTransaction tx, long id, NodeSnapshot node)
    {
        Dictionary<string, (long Reads, long ConstraintReads, long EntriesRead, long Writes, long? TrackedSince)> previous = new(StringComparer.Ordinal);

        using (SqliteCommand read = Command("""
            SELECT database, table_name, index_name, reads, constraint_reads, entries_read, writes, tracked_since_ms
            FROM index_catalog WHERE cluster = $c AND node = $n
            """, tx, ("$c", node.Cluster), ("$n", node.Node)))
        using (SqliteDataReader reader = read.ExecuteReader())
            while (reader.Read())
                previous[$"{reader.GetString(0)}|{reader.GetString(1)}|{reader.GetString(2)}"] =
                    (reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6), NullableLong(reader, 7));

        foreach (IndexUsageRow row in node.IndexUsage)
        {
            bool known = previous.TryGetValue(row.Key, out var p);

            // The counters restarted when tracked_since moved forward, even if no counter went down
            // yet (a restart followed by fewer reads than before would otherwise look like zero).
            bool reset = known && (row.TrackedSinceMs != p.TrackedSince || row.Reads < p.Reads || row.Writes < p.Writes);

            long dReads = known ? (reset ? row.Reads : row.Reads - p.Reads) : 0;
            long dConstraint = known ? (reset ? row.ConstraintReads : row.ConstraintReads - p.ConstraintReads) : 0;
            long dEntries = known ? (reset ? row.EntriesRead : row.EntriesRead - p.EntriesRead) : 0;
            long dWrites = known ? (reset ? row.Writes : row.Writes - p.Writes) : 0;

            if (dReads != 0 || dConstraint != 0 || dEntries != 0 || dWrites != 0 || reset)
                using (SqliteCommand insert = Command(
                    "INSERT INTO index_deltas VALUES ($id, $c, $n, $t, $d, $tb, $i, $r, $cr, $er, $w, $rs)", tx,
                    ("$id", id), ("$c", node.Cluster), ("$n", node.Node), ("$t", node.TakenAtMs), ("$d", row.Database), ("$tb", row.Table),
                    ("$i", row.Index), ("$r", dReads), ("$cr", dConstraint), ("$er", dEntries), ("$w", dWrites), ("$rs", reset ? 1 : 0)))
                    insert.ExecuteNonQuery();

            using SqliteCommand upsert = Command("""
                INSERT INTO index_catalog VALUES ($c, $n, $d, $tb, $i, $u, $r, $cr, $er, $w, $lr, $ts, $t, $t)
                ON CONFLICT (cluster, node, database, table_name, index_name) DO UPDATE SET
                    is_unique = $u, reads = $r, constraint_reads = $cr, entries_read = $er, writes = $w,
                    last_read_ms = COALESCE($lr, last_read_ms), tracked_since_ms = $ts, last_seen_ms = $t
                """, tx,
                ("$c", node.Cluster), ("$n", node.Node), ("$d", row.Database), ("$tb", row.Table), ("$i", row.Index), ("$u", row.Unique ? 1 : 0),
                ("$r", row.Reads), ("$cr", row.ConstraintReads), ("$er", row.EntriesRead), ("$w", row.Writes), ("$lr", row.LastReadAtMs),
                ("$ts", row.TrackedSinceMs), ("$t", node.TakenAtMs));
            upsert.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Deletes what is older than <paramref name="cutoffMs"/>: snapshots and their rows, slow-log
    /// entries, table statistics, setting changes, agent runs, statement shapes (and their sample
    /// text) not seen since, and the settings of nodes not seen since.
    ///
    /// <para>Findings are kept, because this file also holds them. A finding that resolved, or that
    /// is suppressed and was not seen, before the cutoff keeps its title and its recommendations, but
    /// its evidence is cleared, because the evidence quotes statement text. Open findings keep their
    /// evidence: it is current.</para>
    /// </summary>
    public Task PruneAsync(long cutoffMs, CancellationToken ct = default) =>
        Complete(() =>
        {
            Execute("DELETE FROM snapshots WHERE taken_ms < $t", ("$t", cutoffMs));
            Execute("DELETE FROM slow_queries WHERE started_ms < $t", ("$t", cutoffMs));
            Execute("DELETE FROM table_stats WHERE taken_ms < $t", ("$t", cutoffMs));
            Execute("DELETE FROM variable_changes WHERE changed_ms < $t", ("$t", cutoffMs));
            Execute("DELETE FROM agent_runs WHERE started_ms < $t", ("$t", cutoffMs));
            Execute("DELETE FROM statement_shapes WHERE last_seen_ms < $t", ("$t", cutoffMs));
            Execute("DELETE FROM statement_cumulative WHERE NOT EXISTS (SELECT 1 FROM statement_shapes s WHERE s.cluster = statement_cumulative.cluster AND s.database = statement_cumulative.database AND s.shape_id = statement_cumulative.shape_id)");
            Execute("DELETE FROM variables WHERE updated_ms < $t", ("$t", cutoffMs));
            Execute("""
                UPDATE findings SET evidence = '{"pruned":true}'
                WHERE evidence <> '{"pruned":true}'
                  AND ((status = 'resolved' AND resolved_ms < $t) OR (status = 'suppressed' AND last_seen_ms < $t))
                """, ("$t", cutoffMs));
        }, ct);
}
