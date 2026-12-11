/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Globalization;
using System.Runtime.CompilerServices;
using CamusDB.Client;
using CamusDB.Dba.Core.Config;

namespace CamusDB.Dba.Core.Client;

/// <summary>
/// The rows of one statement, with the column names in result order. Each row is a
/// column-name map so a reader does not depend on the column order of a server version.
/// </summary>
public sealed record SqlResult(IReadOnlyList<string> Columns, IReadOnlyList<SqlRow> Rows, bool Truncated)
{
    public static readonly SqlResult Empty = new([], [], false);
}

/// <summary>
/// One result row with lenient typed getters. CamusDB returns some numbers as <c>INT64</c> on
/// one version and as <c>FLOAT64</c> or text on another, so every getter converts instead of
/// casting, and a missing column reads as null rather than throwing.
/// </summary>
public sealed class SqlRow(IReadOnlyDictionary<string, object?> values)
{
    public IReadOnlyDictionary<string, object?> Values { get; } = values;

    public object? this[string column] => Values.TryGetValue(column, out object? value) ? value : null;

    public bool Has(string column) => Values.ContainsKey(column);

    public string? GetString(string column) => this[column] switch
    {
        null => null,
        string s => s,
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        object o => o.ToString(),
    };

    public long? GetLong(string column) => this[column] switch
    {
        null => null,
        long l => l,
        int i => i,
        double d => (long)d,
        float f => (long)f,
        decimal m => (long)m,
        bool b => b ? 1 : 0,
        string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) => parsed,
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) => (long)parsed,
        _ => null,
    };

    public double? GetDouble(string column) => this[column] switch
    {
        null => null,
        double d => d,
        float f => f,
        long l => l,
        int i => i,
        decimal m => (double)m,
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) => parsed,
        _ => null,
    };

    public bool? GetBool(string column) => this[column] switch
    {
        null => null,
        bool b => b,
        long l => l != 0,
        int i => i != 0,
        string s when bool.TryParse(s, out bool parsed) => parsed,
        string s when s is "1" or "0" => s == "1",
        _ => null,
    };

    /// <summary>Reads an ISO-8601 UTC timestamp column as Unix milliseconds.</summary>
    public long? GetTimestampMs(string column)
    {
        object? value = this[column];

        if (value is DateTime dt)
            return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

        if (value is DateTimeOffset dto)
            return dto.ToUnixTimeMilliseconds();

        string? text = GetString(column);

        return text is not null && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed)
            ? parsed.ToUnixTimeMilliseconds()
            : null;
    }
}

/// <summary>
/// Everything the agent asks of one CamusDB node. It is an interface so the collector and the
/// detectors can be tested against a scripted node, with no server.
/// </summary>
public interface INodeClient
{
    /// <summary>The endpoint this client talks to. Every call goes to this node and no other.</summary>
    string Endpoint { get; }

    /// <summary>
    /// Runs a statement the agent wrote itself (a constant <c>SHOW</c>, for example) as an autocommit
    /// statement, and reads at most <paramref name="cap"/> rows (all when 0). Text that came from the
    /// coding agent or from the cluster goes through <see cref="ReadOnlyQueryAsync"/>, by way of
    /// <see cref="Safety.GuardedQuery"/>.
    /// </summary>
    Task<SqlResult> QueryAsync(string? database, string sql, int cap, CancellationToken ct);

    /// <summary>
    /// Runs a statement inside a transaction that the client declares read-only, reads at most
    /// <paramref name="cap"/> rows (all when 0) and rolls the transaction back. The server refuses a
    /// write, schema DDL, <c>nextval()</c> and <c>setval()</c> in such a transaction, whatever the
    /// statement text looks like. Rows are pulled one at a time, so the rest of a large result is
    /// never read.
    /// </summary>
    Task<SqlResult> ReadOnlyQueryAsync(string database, string sql, int cap, CancellationToken ct);

    /// <summary>Reads the node's disk, CPU and memory.</summary>
    Task<CamusNodeStats> GetNodeStatsAsync(CancellationToken ct);

    /// <summary>Runs a DDL or non-query statement. Only the branch experiment calls this.</summary>
    Task ExecuteNonQueryAsync(string database, string sql, CancellationToken ct);

    /// <summary>Creates a copy-on-write branch of <paramref name="source"/>.</summary>
    Task CreateBranchAsync(string branch, string source, CancellationToken ct);

    /// <summary>Drops a database. Only the branch experiment calls this, on a branch it created.</summary>
    Task DropDatabaseAsync(string database, CancellationToken ct);
}

/// <summary>
/// How a node client logs in: a user and a password, or a bearer token. An empty value is not sent.
/// </summary>
public sealed record NodeCredentials(string? User, string? Password, string? AccessToken = null)
{
    /// <summary>Hides the secrets, so that a log of the record shows none.</summary>
    public override string ToString() => $"NodeCredentials {{ User = {User} }}";

    /// <summary>
    /// The credentials of <paramref name="cluster"/>: what <paramref name="source"/> gives, else the
    /// environment variables that the cluster names. A variable that the configuration names but
    /// that has no value is an error, not a connection without a credential: the operator meant to
    /// authenticate.
    /// </summary>
    /// <exception cref="CredentialMissingException">A named variable is not set or is empty.</exception>
    public static async ValueTask<NodeCredentials> ResolveAsync(ClusterConfig cluster, NodeCredentialSource? source, CancellationToken ct)
    {
        if (source is not null && await source(cluster, ct).ConfigureAwait(false) is { } given)
            return given;

        string? Read(string? variable)
        {
            if (variable is null)
                return null;

            string? value = Environment.GetEnvironmentVariable(variable);

            return string.IsNullOrEmpty(value)
                ? throw new CredentialMissingException($"Cluster '{cluster.Name}' names the environment variable {variable}, but it is not set or it is empty.")
                : value;
        }

        return new NodeCredentials(Read(cluster.UserEnv), Read(cluster.PasswordEnv), Read(cluster.AccessTokenEnv));
    }
}

/// <summary>
/// Gives the credentials of a cluster. A host uses it when its secrets are not in environment
/// variables. The client asks before each connection, so a rotated password needs no restart, and a
/// source that calls a secret store must keep the answer itself.
/// </summary>
/// <returns>
/// The credentials, or null to read the environment variables that <paramref name="cluster"/> names.
/// </returns>
public delegate ValueTask<NodeCredentials?> NodeCredentialSource(ClusterConfig cluster, CancellationToken ct);

/// <summary>
/// <see cref="INodeClient"/> over <c>CamusDB.Client</c>, pinned to one endpoint.
///
/// <para><b>One endpoint per client is deliberate.</b> The client library round-robins over a
/// list of endpoints, which is right for an application and wrong here: <c>SHOW SLOW QUERIES</c>
/// and the other views answer for the node that serves them, so a statement that lands on a
/// different node than the one the collector meant would file one node's numbers under another.</para>
///
/// <para>Each call opens a short-lived autocommit connection. The client caches the login per
/// credential set for the process, so this costs no password check per call.</para>
/// </summary>
public sealed class CamusNodeClient : INodeClient
{
    private readonly ClusterConfig cluster;

    private readonly int timeoutSeconds;

    private readonly NodeCredentialSource? credentials;

    public string Endpoint { get; }

    public CamusNodeClient(ClusterConfig cluster, string endpoint, int timeoutSeconds, NodeCredentialSource? credentials = null)
    {
        this.cluster = cluster;
        this.timeoutSeconds = timeoutSeconds;
        this.credentials = credentials;
        Endpoint = endpoint;
    }

    /// <summary>
    /// Timeout for <see cref="DropDatabaseAsync"/>. <c>DROP DATABASE</c> of a branch returns only after
    /// it purged the keys that the branch wrote. The purge takes under a second for 20,000 index
    /// entries, but it grows with the index, and a server without the batched purge needs about
    /// 100 s for the same index. The ordinary statement timeout would report such a drop as a
    /// failure although it later succeeds.
    /// </summary>
    public const int DropTimeoutSeconds = 600;

    internal async ValueTask<CamusConnectionStringBuilder> BuildConnectionStringAsync(string? database, int? timeoutOverride, CancellationToken ct)
    {
        CamusConnectionStringBuilder builder = new($"Endpoint={Endpoint}");
        builder.Config["Database"] = database ?? "";
        builder.Config["Protocol"] = cluster.Protocol;
        builder.Config["Timeout"] = (timeoutOverride ?? timeoutSeconds).ToString(CultureInfo.InvariantCulture);

        // A key of its own, never a part of Endpoint: the endpoint is the node's name in every finding.
        if (cluster.AllowInsecureCredentials)
            builder.Config[CamusConnectionStringBuilder.AllowInsecureCredentialsKey] = "true";

        NodeCredentials login = await NodeCredentials.ResolveAsync(cluster, credentials, ct).ConfigureAwait(false);

        Set(builder, "User", login.User);
        Set(builder, "Password", login.Password);
        Set(builder, "AccessToken", login.AccessToken);

        return builder;
    }

    private static void Set(CamusConnectionStringBuilder builder, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
            builder.Config[key] = value;
    }

    private async Task<CamusConnection> OpenAsync(string? database, CancellationToken ct, int? timeoutOverride = null)
    {
        CamusConnection connection = new(await BuildConnectionStringAsync(database, timeoutOverride, ct).ConfigureAwait(false));
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    public async Task<SqlResult> QueryAsync(string? database, string sql, int cap, CancellationToken ct)
    {
        CamusConnection connection = await OpenAsync(database, ct).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable closing = connection.ConfigureAwait(false);
        using CamusCommand command = connection.CreateSelectCommand(sql);
        CamusDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable closingReader = reader.ConfigureAwait(false);

        return await ReadAsync(reader, cap, ct).ConfigureAwait(false);
    }

    public async Task<SqlResult> ReadOnlyQueryAsync(string database, string sql, int cap, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(database))
            throw new ArgumentException("A read-only transaction needs a database.", nameof(database));

        CamusConnection connection = await OpenAsync(database, ct).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable closing = connection.ConfigureAwait(false);

        // Snapshot is Serializable and ReadOnly: a lock-free, consistent read that the server marks
        // as declared read-only, so it refuses writes, DDL and sequence draws.
        CamusTransaction transaction = await connection.BeginTransactionAsync(CamusTransactionOptions.Snapshot, ct).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable closingTransaction = transaction.ConfigureAwait(false);

        try
        {
            using CamusCommand command = connection.CreateSelectCommand(sql);
            command.Transaction = transaction;

            CamusDataReader reader = await command.ExecuteStreamReaderAsync(ct).ConfigureAwait(false);
            await using ConfiguredAsyncDisposable closingReader = reader.ConfigureAwait(false);

            return await ReadAsync(reader, cap, ct).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The statement already failed or returned its rows. A rollback that fails leaves a
                // read-only snapshot that the server expires on its own; it holds no lock.
            }
        }
    }

    private static async Task<SqlResult> ReadAsync(CamusDataReader reader, int cap, CancellationToken ct)
    {
        List<string> columns = [];
        for (int i = 0; i < reader.FieldCount; i++)
            columns.Add(reader.GetName(i));

        List<SqlRow> rows = [];
        bool truncated = false;

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (cap > 0 && rows.Count >= cap)
            {
                truncated = true;
                break;
            }

            Dictionary<string, object?> values = new(reader.FieldCount, StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < reader.FieldCount; i++)
            {
                ColumnValue cell = reader.GetColumnValue(i);
                values[columns[i]] = cell.Type switch
                {
                    ColumnType.Null => null,
                    ColumnType.Numeric => cell.StrValue,
                    _ => reader.GetValue(i),
                };
            }

            rows.Add(new SqlRow(values));
        }

        return new SqlResult(columns, rows, truncated);
    }

    public async Task<CamusNodeStats> GetNodeStatsAsync(CancellationToken ct)
    {
        CamusConnection connection = await OpenAsync(null, ct).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable closing = connection.ConfigureAwait(false);
        return await connection.GetNodeStatsAsync(Endpoint, ct).ConfigureAwait(false);
    }

    public async Task ExecuteNonQueryAsync(string database, string sql, CancellationToken ct)
    {
        CamusConnection connection = await OpenAsync(database, ct).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable closing = connection.ConfigureAwait(false);
        using CamusCommand command = connection.CreateCamusCommand(sql);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates the branch with <c>CREATE DATABASE … BRANCH FROM …</c>, the documented form, so the
    /// statement in a server log is the one an operator would type.
    /// </summary>
    public Task CreateBranchAsync(string branch, string source, CancellationToken ct) =>
        ExecuteNonQueryAsync(source, $"CREATE DATABASE {Collection.SnapshotCollector.Quote(branch)} BRANCH FROM {Collection.SnapshotCollector.Quote(source)}", ct);

    /// <summary>Drops a database with the SQL statement, for the same reason as <see cref="CreateBranchAsync"/>.</summary>
    public async Task DropDatabaseAsync(string database, CancellationToken ct)
    {
        CamusConnection connection = await OpenAsync(null, ct, DropTimeoutSeconds).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable closing = connection.ConfigureAwait(false);
        using CamusCommand command = connection.CreateCamusCommand($"DROP DATABASE {Collection.SnapshotCollector.Quote(database)}");
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>Raised when the configuration names a credential variable that has no value.</summary>
public sealed class CredentialMissingException(string message) : Exception(message);

/// <summary>Builds the node clients of a cluster, in the order of <see cref="ClusterConfig.Nodes"/>. Replaced in tests.</summary>
public interface INodeClientFactory
{
    IReadOnlyList<INodeClient> Create(ClusterConfig cluster);
}

/// <summary>Builds a <see cref="CamusNodeClient"/> for each node of a cluster.</summary>
/// <param name="config">Gives the statement timeout.</param>
/// <param name="credentials">
/// Gives the user and the password. When null, the environment variables that each cluster names.
/// </param>
public sealed class CamusNodeClientFactory(DbaConfig config, NodeCredentialSource? credentials = null) : INodeClientFactory
{
    public IReadOnlyList<INodeClient> Create(ClusterConfig cluster) =>
        [.. cluster.Nodes.Select(endpoint => new CamusNodeClient(cluster, endpoint, config.StatementTimeoutSeconds, credentials))];
}
