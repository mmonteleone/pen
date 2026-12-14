using System.Globalization;
using System.Text.RegularExpressions;

namespace Pen.Proxy.Tests;

/// <summary>Reads what the watcher logs at debug level each time its queue empties: how many new entries it scanned
/// for since the last time, and how many it skipped as already scanned.</summary>
internal static partial class WatcherCatchUps
{
    /// <summary>Adds up what <paramref name="messages"/>, the watcher's, say it scanned for and skipped.</summary>
    public static (int Scanned, int Skipped) Total(IEnumerable<string> messages)
    {
        var (scanned, skipped) = (0, 0);
        foreach (var message in messages)
        {
            if (CaughtUp().Match(message) is not { Success: true } caughtUp)
                continue;
            scanned += int.Parse(caughtUp.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
            skipped += int.Parse(caughtUp.Groups[2].ValueSpan, CultureInfo.InvariantCulture);
        }
        return (scanned, skipped);
    }

    [GeneratedRegex("^caught up: scanned for ([0-9]+) new entries, skipped ([0-9]+) already scanned$")]
    private static partial Regex CaughtUp();
}
