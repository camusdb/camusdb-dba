/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

namespace CamusDB.Dba.Tests;

/// <summary>A clock that moves only when a test moves it.</summary>
internal sealed class ManualTime(long nowMs) : TimeProvider
{
    public long NowMs { get; private set; } = nowMs;

    public void Advance(TimeSpan by) => NowMs += (long)by.TotalMilliseconds;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(NowMs);

    public override long GetTimestamp() => NowMs * TimeSpan.TicksPerMillisecond;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
}
