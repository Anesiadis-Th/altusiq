using AltusIQ.Api.Background;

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
}
