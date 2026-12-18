using FreePartition.Core.Localization;

namespace FreePartition.Core.Util;

/// <summary>Status line of a long scan: how much was read, how fast, and how long it should still take.</summary>
public static class ScanStatusFormatter
{
    /// <summary>The estimate is not shown before this: the first seconds give a wildly wrong speed.</summary>
    private static readonly TimeSpan MinElapsedForEstimate = TimeSpan.FromSeconds(5);

    public static string Carving(long bytesScanned, long totalBytes, TimeSpan elapsed, int filesFound)
    {
        string found = Loc.T("{0:N0} file(s) found", filesFound);
        string time = Loc.T("{0} elapsed", FormatDuration(elapsed));

        if (totalBytes <= 0 || bytesScanned <= 0)
            return Loc.T("Searching for file signatures... {0} read", ByteFormatter.Format(bytesScanned)) + $" — {time} — {found}";

        double percent = Math.Min(100.0, bytesScanned * 100.0 / totalBytes);
        string text = Loc.T("Searching for file signatures... {0} of {1} ({2:0.0}%)",
            ByteFormatter.Format(bytesScanned), ByteFormatter.Format(totalBytes), percent);

        if (elapsed >= MinElapsedForEstimate)
        {
            double bytesPerSecond = bytesScanned / elapsed.TotalSeconds;
            var remaining = TimeSpan.FromSeconds(Math.Max(0, totalBytes - bytesScanned) / bytesPerSecond);
            text += $" — {ByteFormatter.Format((long)bytesPerSecond)}/s — " + Loc.T("{0}, about {1} left", time, FormatDuration(remaining));
        }
        else
        {
            text += $" — {time}";
        }

        return $"{text} — {found}";
    }

    /// <summary>h:mm:ss, with the hours growing past 24 instead of wrapping into days.</summary>
    public static string FormatDuration(TimeSpan duration) =>
        $"{(long)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}";
}
