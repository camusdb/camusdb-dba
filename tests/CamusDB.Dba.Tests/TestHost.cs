/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Reflection;
using System.Text.RegularExpressions;
using CamusDB.Client;
using CamusDB.Dba.Core.Client;
using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.Detection.Detectors;
using CamusDB.Dba.Core.History;
using CamusDB.Dba.Core.Monitoring;
using CamusDB.Dba.Core.Tools;
using CamusDB.Dba.Testing;
using Monitor = CamusDB.Dba.Core.Monitoring.Monitor;

namespace CamusDB.Dba.Tests;

/// <summary>
/// What a host application relies on: the clock, the stores and the credentials come from the host, and the
/// package touches no file and starts no process on its own.
/// </summary>
public partial class TestHost
{
    private static string RepositoryRoot()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CamusDB.Dba.slnx")))
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("Repository root not found.");

        return root;
    }

    private static IEnumerable<string> Sources(string folder) => Directory
        .EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
        .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin"));

    private static DbaConfig Config()
    {
        DbaConfig config = new()
        {
            // No file can exist below a device, so each attempt to read or to make one fails.
            StorePath = "/dev/null/not-a-folder/history.db",
            Clusters = [new ClusterConfig { Name = "c", Nodes = ["n1"] }],
        };

        config.Agent.Enabled = true;
        config.Agent.WorkingDirectory = "/dev/null/not-a-folder";
        config.Agent.Command = "/dev/null/not-a-program";
        config.Validate();
        return config;
    }

    private static readonly string UnreachableId = Finding.IdFor("c", "observability", "unreachable:n1");

    /// <summary>A cluster whose only node is down while <paramref name="down"/> is true.</summary>
    private static FakeFactory Clients(Func<bool> down) => new(new FakeNode("n1")
    {
        Respond = (_, _) => down() ? throw new HttpRequestException("connection refused") : SqlResult.Empty,
    });

    [Test]
    public async Task AFindingMovesFromOpenToResolvedOnTheClockOfTheHost()
    {
        ManualTime time = new(TestHistory.T0);
        bool down = true;
        using DbaBackends backends = InMemoryBackends.Create();
        Monitor monitor = new(Config(), backends, Clients(() => down), time: time);

        CycleResult first = (await monitor.RunCycleAsync(runAgent: false, log: null, CancellationToken.None)).Single();
        Assert.That(first.TakenAtMs, Is.EqualTo(TestHistory.T0));

        StoredFinding opened = (await backends.Findings.GetFindingAsync(UnreachableId))!;
        Assert.That((opened.Status, opened.FirstSeenMs), Is.EqualTo((FindingStatus.Open, TestHistory.T0)));

        down = false;

        for (int clean = 1; clean <= 3; clean++)
        {
            time.Advance(TimeSpan.FromMinutes(1));
            await monitor.RunCycleAsync(runAgent: false, log: null, CancellationToken.None);

            StoredFinding now = (await backends.Findings.GetFindingAsync(UnreachableId))!;
            Assert.That(now.Status, Is.EqualTo(clean < 3 ? FindingStatus.Open : FindingStatus.Resolved), $"after {clean} clean run(s)");
            Assert.That(now.ResolvedMs, Is.EqualTo(clean < 3 ? null : TestHistory.Minutes(3)));
        }
    }

    [Test]
    public async Task WithoutTheAgentNoProcessStartsAndNoPromptIsRead()
    {
        InMemoryFindingStore findings = new();
        using DbaBackends backends = InMemoryBackends.Over(new InMemoryHistoryStore(), findings);
        Monitor monitor = new(Config(), backends, Clients(() => true));

        await monitor.RunCycleAsync(runAgent: false, log: null, CancellationToken.None);

        Assert.That((await findings.GetFindingAsync(UnreachableId))!.Severity, Is.EqualTo(Severity.Critical), "the agent would take this finding");
        Assert.That(findings.AgentRuns, Is.Empty);
        Assert.That((await findings.GetFindingAsync(UnreachableId))!.LastAgentRunMs, Is.Null);

        // The same monitor with the agent does try, so the checks above can fail.
        await monitor.RunCycleAsync(runAgent: true, log: null, CancellationToken.None);
        Assert.That(() => findings.AgentRuns.SingleOrDefault()?.ExitCode, Is.EqualTo(-2).After(5_000, 20));
    }

    [Test]
    public async Task CollectNowStartsNoAgent()
    {
        InMemoryFindingStore findings = new();
        using DbaBackends backends = InMemoryBackends.Over(new InMemoryHistoryStore(), findings);

        await new DbaToolService(Config(), backends, Clients(() => true)).CollectNowAsync();

        Assert.That(await findings.GetFindingAsync(UnreachableId), Is.Not.Null);
        Assert.That(findings.AgentRuns, Is.Empty);
    }

    /// <summary>A sink that fails to prune, as a store behind a network sometimes does.</summary>
    private sealed class FailingPrune(InMemoryHistoryStore inner) : ISnapshotSink
    {
        public int Attempts { get; private set; }

        public Task<IReadOnlyDictionary<string, long>> StoreAsync(Core.Collection.ClusterSnapshot snapshot, CancellationToken ct = default) => inner.StoreAsync(snapshot, ct);

        public Task PruneAsync(long cutoffMs, CancellationToken ct = default)
        {
            Attempts++;
            return Task.FromException(new TimeoutException("the store did not answer"));
        }
    }

    [Test]
    public async Task AFailedPruneDoesNotStopTheCollection()
    {
        InMemoryHistoryStore history = new();
        FailingPrune sink = new(history);
        using DbaBackends backends = new(history, sink, new InMemoryFindingStore(), "failing prune");
        Monitor monitor = new(Config(), backends, Clients(() => false));
        List<string> log = [];

        await monitor.RunCycleAsync(runAgent: false, log.Add, CancellationToken.None);
        await monitor.RunCycleAsync(runAgent: false, log.Add, CancellationToken.None);

        Assert.That(sink.Attempts, Is.EqualTo(2), "the next cycle tries again");
        Assert.That(log, Has.Some.Contains("prune failed: the store did not answer"));
    }

    // ---------------------------------------------------------------------------------------------
    // Credentials
    // ---------------------------------------------------------------------------------------------

    private static async Task<(object? User, object? Password, object? Token)> Login(ClusterConfig cluster, NodeCredentialSource? source)
    {
        CamusNodeClient node = new(cluster, "http://n1:5095", 15, source);
        CamusConnectionStringBuilder builder = await node.BuildConnectionStringAsync("shop", null, CancellationToken.None);

        object? Value(string key) => builder.Config.GetValueOrDefault(key);
        return (Value("User"), Value("Password"), Value("AccessToken"));
    }

    [Test]
    public async Task TheHostGivesTheCredentialsForEachConnection()
    {
        ClusterConfig cluster = new() { Name = "prod", Nodes = ["http://n1:5095"], UserEnv = "CAMUS_DBA_TEST_NOT_SET", PasswordEnv = "CAMUS_DBA_TEST_NOT_SET" };
        int asked = 0;

        ValueTask<NodeCredentials?> Source(ClusterConfig c, CancellationToken ct) => ValueTask.FromResult<NodeCredentials?>(new NodeCredentials($"{c.Name}-user", $"password-{++asked}"));

        Assert.That(await Login(cluster, Source), Is.EqualTo(((object?)"prod-user", (object?)"password-1", (object?)null)));
        Assert.That(await Login(cluster, Source), Is.EqualTo(((object?)"prod-user", (object?)"password-2", (object?)null)), "a rotated password needs no restart");
        Assert.That(await Login(cluster, (_, _) => ValueTask.FromResult<NodeCredentials?>(new NodeCredentials(null, null, "token"))), Is.EqualTo(((object?)null, (object?)null, (object?)"token")));
    }

    [Test]
    public async Task TheEnvironmentIsTheDefault()
    {
        ClusterConfig cluster = new() { Name = "prod", Nodes = ["http://n1:5095"], UserEnv = "CAMUS_DBA_TEST_USER", PasswordEnv = "CAMUS_DBA_TEST_PASSWORD" };
        Environment.SetEnvironmentVariable("CAMUS_DBA_TEST_USER", "env-user");
        Environment.SetEnvironmentVariable("CAMUS_DBA_TEST_PASSWORD", "env-password");

        try
        {
            (object?, object?, object?) expected = ("env-user", "env-password", null);
            Assert.That(await Login(cluster, null), Is.EqualTo(expected));
            Assert.That(await Login(cluster, (_, _) => ValueTask.FromResult<NodeCredentials?>(null)), Is.EqualTo(expected), "a source that gives null uses the environment");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CAMUS_DBA_TEST_USER", null);
            Environment.SetEnvironmentVariable("CAMUS_DBA_TEST_PASSWORD", null);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Credentials over a private http link (Vlitz: the collector could not log in, CADB0519)
    // ---------------------------------------------------------------------------------------------

    /// <summary>A node that a host reaches over plain http inside its own network, as Vlitz reaches production.</summary>
    private const string PrivateHttpNode = "http://10.142.0.2:5096";

    private static ValueTask<NodeCredentials?> PrivateLinkLogin(ClusterConfig cluster, CancellationToken ct) =>
        ValueTask.FromResult<NodeCredentials?>(new NodeCredentials("dba", "s3cret"));

    private static ValueTask<CamusConnectionStringBuilder> PrivateLinkConnectionString(bool allow) =>
        new CamusNodeClient(new ClusterConfig { Name = "prod", Nodes = [PrivateHttpNode], Protocol = "Grpc", AllowInsecureCredentials = allow }, PrivateHttpNode, 15, PrivateLinkLogin)
            .BuildConnectionStringAsync(null, null, CancellationToken.None);

    /// <summary>
    /// <c>CamusConnection.AccessToken</c> applies the client's transport rule to the connection string and never
    /// logs in, so the test proves what the client accepts without a node.
    /// </summary>
    [Test]
    public async Task AHostCanAllowCredentialsOverAPrivateHttpLink()
    {
        CamusConnectionStringBuilder allowed = await PrivateLinkConnectionString(allow: true);

        Assert.That(allowed.Config[CamusConnectionStringBuilder.AllowInsecureCredentialsKey], Is.EqualTo("true"));
        Assert.That(allowed.Config["Endpoint"], Is.EqualTo(PrivateHttpNode), "the option is a key of its own, not a part of the endpoint");

        using (CamusConnection connection = new(allowed))
            Assert.That(connection.AccessToken, Is.Null, "the client accepts the credentials, and no login happened yet");

        CamusConnectionStringBuilder refused = await PrivateLinkConnectionString(allow: false);
        Assert.That(refused.Config, Does.Not.ContainKey(CamusConnectionStringBuilder.AllowInsecureCredentialsKey), "off by default");

        using (CamusConnection connection = new(refused))
        {
            CamusException ex = Assert.Throws<CamusException>(() => _ = connection.AccessToken)!;
            Assert.That(ex.Code, Is.EqualTo("CADB0519"));
        }
    }

    /// <summary>
    /// The whole path with the real client: collector, store and detector. With the option off the client refuses
    /// before it sends anything, so the test needs no node. The node can be up, so the finding must name the
    /// refusal and not say that the node does not answer.
    /// </summary>
    [Test]
    public async Task ARefusedLoginIsReportedAsCADB0519AndNotAsAnUnreachableNode()
    {
        using TestHistory history = new();
        ClusterConfig cluster = new() { Name = TestHistory.Cluster, Nodes = [PrivateHttpNode], Protocol = "Grpc" };
        DbaConfig config = new() { Clusters = [cluster] };

        ClusterSnapshot snapshot = await new SnapshotCollector(config, new CamusNodeClientFactory(config, PrivateLinkLogin)).CollectAsync(cluster, false, CancellationToken.None);
        NodeSnapshot node = snapshot.Nodes.Single();

        Assert.That(node.Reachable, Is.False);
        Assert.That(node.Error, Does.StartWith("CADB0519"));

        await history.Add(TestHistory.Minutes(0), node);
        Finding finding = (await history.Run(new ObservabilityDetector(), TestHistory.Minutes(1))).Findings.Single();

        Assert.That(finding.Subject, Is.EqualTo($"credentials_refused:{PrivateHttpNode}"));
        Assert.That(finding.Severity, Is.EqualTo(Severity.Critical), "nothing on the node is monitored");
        Assert.That(finding.Title, Is.EqualTo($"The collector refuses to send credentials to {PrivateHttpNode} over http (CADB0519)"));
        Assert.That(finding.Title + finding.Summary, Does.Not.Contain("does not answer"));
        Assert.That((string?)finding.Evidence["code"], Is.EqualTo("CADB0519"));
        Assert.That((string?)finding.Evidence["refused_by"], Is.EqualTo("client"));
        Assert.That(finding.NextSteps, Has.Some.Contains("allow_insecure_credentials"));
    }

    [Test]
    public void ALogOfTheCredentialsShowsNoSecret() =>
        Assert.That(new NodeCredentials("dba", "hunter2", "token-1").ToString(), Does.Contain("dba").And.Not.Contain("hunter2").And.Not.Contain("token-1"));

    // ---------------------------------------------------------------------------------------------
    // The boundaries of the packages
    // ---------------------------------------------------------------------------------------------

    [Test]
    public void TheCorePackageNeedsNoStoreAndNoToolProtocol()
    {
        foreach (Assembly assembly in (Assembly[])[typeof(DbaConfig).Assembly, typeof(StoreScenarios).Assembly])
        {
            string[] references = [.. assembly.GetReferencedAssemblies().Select(a => a.Name!)];
            Assert.That(references, Has.None.Contains("Sqlite").And.None.StartWith("ModelContextProtocol").And.None.StartWith("nunit").IgnoreCase, assembly.GetName().Name);
        }

        string project = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "CamusDB.Dba.Core", "CamusDB.Dba.Core.csproj"));
        Assert.That(Regex.Matches(project, "PackageReference Include=\"([^\"]+)\"").Select(m => m.Groups[1].Value), Is.EqualTo(new[] { "CamusDB.Client" }));
    }

    /// <summary>
    /// Only the SQLite package and the program that chooses it may name SQLite. Everything else goes
    /// through the interfaces, which is what lets a backend change without touching it.
    /// </summary>
    [Test]
    public void OnlyTheSqlitePackageNamesSqlite()
    {
        string root = RepositoryRoot();
        string src = Path.Combine(root, "src");
        string sqlite = Path.Combine(src, "CamusDB.Dba.Sqlite") + Path.DirectorySeparatorChar;
        string program = Path.Combine(src, "CamusDB.Dba", "Program.cs");

        string[] offenders = [.. Sources(src)
            .Where(f => !f.StartsWith(sqlite, StringComparison.Ordinal) && f != program)
            .Where(f => SqliteName().IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(root, f))];

        Assert.That(offenders, Is.Empty);
    }

    // The package name in a comment is not a use of it.
    [GeneratedRegex(@"Microsoft\.Data\.Sqlite|SqliteHistoryStore|SqliteBackends|using CamusDB\.Dba\.Sqlite")]
    private static partial Regex SqliteName();

    /// <summary>
    /// A store of a host is a network call. A wait on its task blocks a thread of the host, and can deadlock
    /// one that has a synchronization context.
    /// </summary>
    [Test]
    public void NothingInTheCoreBlocksOnATask()
    {
        string root = RepositoryRoot();

        string[] offenders = [.. Sources(Path.Combine(root, "src", "CamusDB.Dba.Core"))
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (Where: $"{Path.GetRelativePath(root, f)}:{i + 1}", Line: line)))
            .Where(x => BlockingWait().IsMatch(x.Line))
            .Select(x => $"{x.Where} {x.Line.Trim()}")];

        Assert.That(offenders, Is.Empty);
    }

    [GeneratedRegex(@"\.GetAwaiter\(\)\s*\.GetResult\(|\.Result\b(?!\s*=)|\.Wait\(|Task\.WaitA(ll|ny)\(")]
    private static partial Regex BlockingWait();
}
