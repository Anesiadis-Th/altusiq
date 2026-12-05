namespace AltusIQ.Api.Services;

public static class EnrichmentWindows
{
    /// <summary>
    /// OpenSky's /flights/all returns only legs that begin and end inside the requested window,
    /// so windows overlap: any leg up to (length - step) long that ends on the date fits one of them.
    /// </summary>
    public static IReadOnlyList<(DateTime Begin, DateTime End)> ForDate(DateTime date, TimeSpan length, TimeSpan step)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(step, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(step, length);

        var dayStart = DateTime.SpecifyKind(date.Date, DateTimeKind.Utc);
        var lastBegin = dayStart.AddDays(1) - length;
        var windows = new List<(DateTime Begin, DateTime End)>();

        for (var begin = dayStart - length + step; begin <= lastBegin; begin += step)
            windows.Add((begin, begin + length));

        return windows;
    }
}
