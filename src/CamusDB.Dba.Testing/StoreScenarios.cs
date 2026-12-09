/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Reflection;
using CamusDB.Dba.Core.History;

namespace CamusDB.Dba.Testing;

/// <summary>
/// Opens the store under test. <b>Every call opens the same storage.</b> A scenario that opens it twice
/// acts as two processes: the collector in one, and <c>collect_now</c> in the other. The scenario
/// disposes what it opened.
/// </summary>
public delegate Task<DbaBackends> StoreFactory(CancellationToken ct);

/// <summary>Raised when a store breaks the rule that a scenario checks. The message says which one.</summary>
public sealed class ScenarioFailedException(string message) : Exception(message);

/// <summary>
/// One rule of the store contract, as a method that a test framework can call.
/// </summary>
/// <param name="Name">The name of the method, for the name of the test.</param>
/// <param name="RunAsync">Runs the scenario. It throws when the store breaks the rule.</param>
public sealed record StoreScenario(string Name, Func<StoreFactory, CancellationToken, Task> RunAsync)
{
    /// <summary>The name, so that a test framework shows it as the name of the case.</summary>
    public override string ToString() => Name;
}

/// <summary>
/// All scenarios, for a test that takes one scenario as its argument:
/// <code>
/// [TestCaseSource(typeof(StoreScenarios), nameof(StoreScenarios.All))]
/// public Task MyStoreKeepsTheContract(StoreScenario scenario) => scenario.RunAsync(OpenMyStore, CancellationToken.None);
/// </code>
/// The methods of <see cref="HistoryScenarios"/> and <see cref="FindingScenarios"/> can also be called one by one.
///
/// <para><b>A store does not need to be empty.</b> Each scenario uses a new cluster name, so the
/// scenarios can run in parallel and against one database that stays.</para>
/// </summary>
public static class StoreScenarios
{
    /// <summary>The scenarios for <see cref="IHistoryReader"/> and <see cref="ISnapshotSink"/>.</summary>
    public static IReadOnlyList<StoreScenario> History { get; } = From(typeof(HistoryScenarios));

    /// <summary>The scenarios for <see cref="IFindingStore"/>.</summary>
    public static IReadOnlyList<StoreScenario> Findings { get; } = From(typeof(FindingScenarios));

    /// <summary>Both lists.</summary>
    public static IReadOnlyList<StoreScenario> All { get; } = [.. History, .. Findings];

    // Found by reflection, so that a new scenario cannot be missing from the list.
    private static StoreScenario[] From(Type type) =>
        [.. type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .Select(m => new StoreScenario(m.Name, (Func<StoreFactory, CancellationToken, Task>)m.CreateDelegate(typeof(Func<StoreFactory, CancellationToken, Task>))))];
}
