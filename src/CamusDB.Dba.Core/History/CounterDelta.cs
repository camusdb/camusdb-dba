/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

namespace CamusDB.Dba.Core.History;

/// <summary>
/// The change of a cumulative counter between two snapshots of one node. Every store that receives
/// snapshots needs the same rule, so it is here and not in one of them.
/// </summary>
public static class CounterDelta
{
    /// <summary>
    /// The change of a cumulative counter. A value that went down means the node restarted and
    /// counted again from zero, so the new value is the whole change since the restart. Without a
    /// previous value there is nothing to compare with, and the change is zero.
    /// </summary>
    public static long Of(long current, long? previous) => previous is null ? 0 : current >= previous ? current - previous.Value : current;

    /// <inheritdoc cref="Of(long, long?)"/>
    public static double Of(double current, double? previous) => previous is null ? 0 : current >= previous ? current - previous.Value : current;
}
