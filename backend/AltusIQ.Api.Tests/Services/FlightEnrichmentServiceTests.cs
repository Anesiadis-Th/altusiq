using AltusIQ.Api.Background;
using AltusIQ.Api.Models;

namespace AltusIQ.Api.Tests.Services;

public class FlightEnrichmentServiceTests
{
    private const int RunAtHourUtc = 4;

    private static DateTime At(int hour, int minute) => new(2026, 12, 6, hour, minute, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 59)]
    public void Before_the_run_hour_yesterday_is_not_yet_eligible(int hour, int minute)
    {
        Assert.Equal(new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc), FlightEnrichmentService.ClosedBefore(At(hour, minute), RunAtHourUtc));
    }

    [Theory]
    [InlineData(4, 0)]
    [InlineData(23, 59)]
    public void From_the_run_hour_yesterday_is_eligible_and_today_is_not(int hour, int minute)
    {
        Assert.Equal(new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc), FlightEnrichmentService.ClosedBefore(At(hour, minute), RunAtHourUtc));
    }

    private static readonly EnrichmentSettings Settings = new()
    {
        RunAtHourUtc = RunAtHourUtc,
        RunRetryDelayMinutes = 60
    };

    [Fact]
    public void A_run_that_keeps_failing_is_tried_every_hour_until_the_next_run_hour()
    {
        var now = At(4, 0);
        var nextRunHour = now.AddDays(1);
        var delays = new List<TimeSpan>();

        while (now < nextRunHour)
        {
            var delay = FlightEnrichmentService.NextRun(now, EnrichmentRunOutcome.Failed, Settings);
            delays.Add(delay);
            now += delay;
        }

        Assert.Equal(24, delays.Count);
        Assert.All(delays, d => Assert.Equal(TimeSpan.FromMinutes(60), d));
        Assert.Equal(nextRunHour, now);
    }

    [Theory]
    [InlineData(3, 30, 30)]
    [InlineData(3, 0, 60)]
    public void A_failed_run_close_to_the_run_hour_waits_for_the_run_hour(int hour, int minute, int minutes)
    {
        Assert.Equal(
            TimeSpan.FromMinutes(minutes),
            FlightEnrichmentService.NextRun(At(hour, minute), EnrichmentRunOutcome.Failed, Settings));
    }

    [Fact]
    public void A_rate_limited_run_waits_for_the_next_run_hour()
    {
        Assert.Equal(
            TimeSpan.FromMinutes(23 * 60 + 59),
            FlightEnrichmentService.NextRun(At(4, 1), EnrichmentRunOutcome.RateLimited, Settings));
    }

    [Theory]
    [InlineData(4, 0, 24 * 60)]
    [InlineData(3, 30, 30)]
    [InlineData(19, 40, 8 * 60 + 20)]
    public void A_completed_run_waits_for_the_next_run_hour(int hour, int minute, int minutes)
    {
        Assert.Equal(
            TimeSpan.FromMinutes(minutes),
            FlightEnrichmentService.NextRun(At(hour, minute), EnrichmentRunOutcome.Completed, Settings));
    }
}
