using AltusIQ.Api.Services;

namespace AltusIQ.Api.Tests.Services;

public class EnrichmentWindowsTests
{
    private static readonly DateTime Date = new(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Length = TimeSpan.FromHours(2);
    private static readonly TimeSpan Step = TimeSpan.FromMinutes(30);

    private static IReadOnlyList<(DateTime Begin, DateTime End)> Windows() =>
        EnrichmentWindows.ForDate(Date, Length, Step);

    private static bool FitsAWindow(DateTime first, DateTime last) =>
        Windows().Any(w => w.Begin <= first && last <= w.End);

    [Fact]
    public void No_window_is_longer_than_OpenSky_allows()
    {
        Assert.All(Windows(), w => Assert.True(w.End - w.Begin <= TimeSpan.FromHours(2)));
    }

    [Fact]
    public void A_flight_across_an_even_hour_fits_a_window()
    {
        Assert.True(FitsAWindow(Date.AddHours(11).AddMinutes(40), Date.AddHours(12).AddMinutes(20)));
    }

    [Fact]
    public void Every_flight_up_to_ninety_minutes_that_ends_on_the_date_fits_a_window()
    {
        int[] durations = [1, 30, 60, 89, 90];

        for (var end = Date; end < Date.AddDays(1); end = end.AddMinutes(1))
        {
            foreach (var minutes in durations)
                Assert.True(FitsAWindow(end.AddMinutes(-minutes), end), $"{minutes} min ending {end:HH:mm}");
        }
    }

    [Fact]
    public void No_window_reaches_past_the_date()
    {
        Assert.All(Windows(), w => Assert.True(w.End <= Date.AddDays(1)));
    }

    [Fact]
    public void A_half_hour_step_asks_for_48_windows_a_day()
    {
        Assert.Equal(48, Windows().Count);
    }
}
