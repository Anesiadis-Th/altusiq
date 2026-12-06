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
        RunRetries = 3,
        RunRetryDelayMinutes = 60
    };

    [Fact]
    public void A_failed_run_is_retried_after_the_delay_until_the_retries_run_out()
    {
        var retriesUsed = 0;
        var delays = new List<TimeSpan>();

        for (var run = 0; run < 4; run++)
        {
            (var delay, retriesUsed) = FlightEnrichmentService.NextRun(
                At(4, 1), EnrichmentRunOutcome.Failed, retriesUsed, Settings);
            delays.Add(delay);
        }

        Assert.Equal(
            [TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(23 * 60 + 59)],
            delays);
        Assert.Equal(0, retriesUsed);
    }

    [Fact]
    public void A_rate_limited_run_waits_for_the_next_run_hour()
    {
        var (delay, retriesUsed) = FlightEnrichmentService.NextRun(
            At(4, 1), EnrichmentRunOutcome.RateLimited, 0, Settings);

        Assert.Equal(TimeSpan.FromMinutes(23 * 60 + 59), delay);
        Assert.Equal(0, retriesUsed);
    }

    [Theory]
    [InlineData(4, 0, 24 * 60)]
    [InlineData(3, 30, 30)]
    [InlineData(19, 40, 8 * 60 + 20)]
    public void A_completed_run_waits_for_the_next_run_hour(int hour, int minute, int minutes)
    {
        var (delay, retriesUsed) = FlightEnrichmentService.NextRun(
            At(hour, minute), EnrichmentRunOutcome.Completed, 2, Settings);

        Assert.Equal(TimeSpan.FromMinutes(minutes), delay);
        Assert.Equal(0, retriesUsed);
    }
}
