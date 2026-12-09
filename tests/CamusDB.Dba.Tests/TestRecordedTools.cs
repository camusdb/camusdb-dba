/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.Collection;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.History;
using CamusDB.Dba.Core.Reporting;
using CamusDB.Dba.Core.Tools;
using CamusDB.Dba.Mcp;
using CamusDB.Dba.Sqlite;
using CamusDB.Dba.Testing;

namespace CamusDB.Dba.Tests;

/// <summary>
/// Compares each MCP tool result and the report with the files in <c>Golden</c>, byte for byte. The files
/// come from the program before the stores became asynchronous and before the tool logic left the MCP
/// class. They show that the coding agent sees no difference. A change that is intended needs new files:
/// set <c>CAMUS_DBA_WRITE_GOLDEN</c> to a folder, run the SQLite case, and read the difference first.
/// </summary>
public class TestRecordedTools
{
    private static IEnumerable<TestCaseData> Stores()
    {
        yield return new TestCaseData((Func<DbaBackends>)(() => SqliteBackends.Open(":memory:"))).SetArgDisplayNames("SQLite");
        yield return new TestCaseData((Func<DbaBackends>)InMemoryBackends.Create).SetArgDisplayNames("in memory");
    }

    [TestCaseSource(nameof(Stores)), SetCulture("en-US")]
    public async Task EachToolGivesTheRecordedResult(Func<DbaBackends> open)
    {
        DbaConfig config = RecordedHistory.Config();
        ManualTime time = new(RecordedHistory.Now);
        FakeFactory clients = RecordedHistory.Clients();
        using DbaBackends backends = open();
        DetectionEngine engine = new(backends.Findings);

        foreach (ClusterSnapshot snapshot in RecordedHistory.Snapshots())
        {
            await backends.Sink!.StoreAsync(snapshot);

            // Once a day, and then each snapshot of the last half hour.
            if (snapshot.TakenAtMs % 86_400_000 != 0 && snapshot.TakenAtMs < RecordedHistory.Now - 30 * 60_000)
                continue;

            await engine.RunAsync(new DetectionContext
            {
                Cluster = config.Clusters[0],
                Thresholds = config.Thresholds,
                History = backends.History,
                NowMs = snapshot.TakenAtMs,
                Nodes = await backends.History.LatestNodeStatusAsync("test"),
                Clients = clients.Create(config.Clusters[0]),
            }, CancellationToken.None);
        }

        Dictionary<string, string> actual = new(StringComparer.Ordinal)
        {
            ["report.md"] = await MarkdownReport.RenderAsync(backends.History, backends.Findings, "test", includeResolved: true, time),
        };

        DbaTools tools = new(new DbaToolService(config, backends, clients, time));

        foreach ((string tool, string text) in await new RecordedToolCalls(tools, time.Advance).RunAsync())
            actual[tool + ".txt"] = text;

        if (Environment.GetEnvironmentVariable("CAMUS_DBA_WRITE_GOLDEN") is { Length: > 0 } folder)
            foreach ((string file, string text) in actual)
                await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(folder).FullName, file), text);

        string golden = Path.Combine(AppContext.BaseDirectory, "Golden");
        Assert.That(actual.Keys, Is.EquivalentTo(Directory.EnumerateFiles(golden).Select(Path.GetFileName)), "each tool has a recorded result");

        Assert.Multiple(() =>
        {
            foreach ((string file, string text) in actual)
                Assert.That(text, Is.EqualTo(File.ReadAllText(Path.Combine(golden, file))), file);
        });
    }
}
