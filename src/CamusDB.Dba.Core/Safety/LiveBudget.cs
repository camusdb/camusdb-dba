/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

namespace CamusDB.Dba.Core.Safety;

/// <summary>
/// The load one MCP server may put on the cluster with live statements: one statement at a time,
/// and at most <c>perMinute</c> starts in any 60-second window. A call over the limit is refused
/// with the time to wait, so an agent in a loop gets a clear answer instead of a queue that grows.
/// The tools that read the history file do not count.
/// </summary>
public sealed class LiveBudget(int perMinute, TimeProvider? clock = null)
{
    private readonly SemaphoreSlim oneAtATime = new(1, 1);

    private readonly Queue<DateTimeOffset> starts = new();

    private readonly TimeProvider time = clock ?? TimeProvider.System;

    public int PerMinute { get; } = Math.Max(1, perMinute);

    /// <summary>
    /// Waits for the statement before it to end, then takes one start from the window. Dispose the
    /// result when the statement ends.
    /// </summary>
    /// <exception cref="StatementRefusedException">The window already holds <see cref="PerMinute"/> starts.</exception>
    public async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        await oneAtATime.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            DateTimeOffset now = time.GetUtcNow();

            while (starts.Count > 0 && now - starts.Peek() >= TimeSpan.FromMinutes(1))
                starts.Dequeue();

            if (starts.Count >= PerMinute)
            {
                int wait = (int)Math.Ceiling((starts.Peek() + TimeSpan.FromMinutes(1) - now).TotalSeconds);
                throw new StatementRefusedException(
                    $"This server already sent {PerMinute} live statements in the last minute (live_statements_per_minute). Wait {Math.Max(1, wait)} s, or answer from the history tools.");
            }

            starts.Enqueue(now);
            return new Release(oneAtATime);
        }
        catch
        {
            oneAtATime.Release();
            throw;
        }
    }

    private sealed class Release(SemaphoreSlim semaphore) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                semaphore.Release();
        }
    }
}
