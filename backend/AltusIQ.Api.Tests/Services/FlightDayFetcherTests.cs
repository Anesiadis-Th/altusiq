using System.Net;
using AltusIQ.Api.Models;
using AltusIQ.Api.Services;
using AltusIQ.Api.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace AltusIQ.Api.Tests.Services;

public class FlightDayFetcherTests
{
    private static readonly DateTime Date = new(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc);

    private sealed class Harness
    {
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 6, 4, 0, 0, TimeSpan.Zero));
        public FakeOpenSkyFlightsClient Client { get; }
        public EnrichmentSettings Settings { get; } = new()
        {
            WindowHours = 24,
            WindowStepMinutes = 24 * 60,
            FetchRetries = 3,
            FetchRetryDelaySeconds = 30
        };

        public Harness() => Client = new FakeOpenSkyFlightsClient(Clock);

        public FlightDayFetcher Fetcher => new(Client, Settings, Clock, NullLogger.Instance);

        public Task<Dictionary<string, List<OpenSkyFlightInfo>>> Fetch(CancellationToken ct = default) =>
            Drive(Fetcher.FetchAsync(Date, ct));

        private async Task<T> Drive<T>(Task<T> run)
        {
            for (var i = 0; i < 600 && !run.IsCompleted; i++)
            {
                Clock.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(1);
            }
            return await run;
        }
    }

    private static OpenSkyFlightInfo Leg(string icao) =>
        new(icao, 1_764_900_000, 1_764_903_600, "ESSA", "ENGM");

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task A_server_error_is_retried_and_the_retry_answers(HttpStatusCode status)
    {
        var h = new Harness();
        h.Client.ThenStatus(status).ThenLegs(Leg("4ab826"));

        var legs = await h.Fetch();

        Assert.Equal(2, h.Client.CallTimes.Count);
        Assert.Contains("4ab826", legs.Keys);
    }

    [Fact]
    public async Task A_network_error_or_a_timeout_is_retried()
    {
        var h = new Harness();
        h.Client
            .ThenThrow(new HttpRequestException("connection reset"))
            .ThenThrow(new TaskCanceledException("timeout"))
            .ThenLegs(Leg("4ab826"));

        var legs = await h.Fetch();

        Assert.Equal(3, h.Client.CallTimes.Count);
        Assert.Contains("4ab826", legs.Keys);
    }

    [Fact]
    public async Task Each_retry_waits_twice_as_long_as_the_last()
    {
        var h = new Harness();
        h.Client
            .ThenStatus(HttpStatusCode.BadGateway)
            .ThenStatus(HttpStatusCode.BadGateway)
            .ThenStatus(HttpStatusCode.BadGateway)
            .ThenLegs(Leg("4ab826"));

        await h.Fetch();

        var times = h.Client.CallTimes;
        Assert.Equal(4, times.Count);
        Assert.InRange((times[1] - times[0]).TotalSeconds, 30, 32);
        Assert.InRange((times[2] - times[1]).TotalSeconds, 60, 62);
        Assert.InRange((times[3] - times[2]).TotalSeconds, 120, 122);
    }

    [Fact]
    public async Task After_the_last_retry_the_error_ends_the_fetch()
    {
        var h = new Harness();
        for (var i = 0; i < 4; i++)
            h.Client.ThenStatus(HttpStatusCode.BadGateway);
        h.Client.ThenLegs(Leg("4ab826"));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => h.Fetch());

        Assert.Equal(HttpStatusCode.BadGateway, ex.StatusCode);
        Assert.Equal(4, h.Client.CallTimes.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_refused_call_is_not_retried(HttpStatusCode status)
    {
        var h = new Harness();
        h.Client.ThenStatus(status).ThenLegs(Leg("4ab826"));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => h.Fetch());

        Assert.Equal(status, ex.StatusCode);
        Assert.Single(h.Client.CallTimes);
    }

    [Fact]
    public async Task A_cancelled_run_is_not_retried()
    {
        var h = new Harness();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        h.Client.ThenThrow(new TaskCanceledException()).ThenLegs(Leg("4ab826"));

        await Assert.ThrowsAsync<TaskCanceledException>(() => h.Fetch(cts.Token));

        Assert.Single(h.Client.CallTimes);
    }

    [Fact]
    public async Task A_retried_window_keeps_the_legs_of_the_windows_before_it()
    {
        var h = new Harness();
        h.Settings.WindowHours = 2;
        h.Settings.WindowStepMinutes = 120;
        h.Client
            .ThenLegs(Leg("aaaaaa"))
            .ThenStatus(HttpStatusCode.ServiceUnavailable)
            .ThenLegs(Leg("bbbbbb"));

        var legs = await h.Fetch();

        Assert.Equal(13, h.Client.CallTimes.Count);
        Assert.Contains("aaaaaa", legs.Keys);
        Assert.Contains("bbbbbb", legs.Keys);
    }

    [Fact]
    public void Only_a_429_counts_as_rate_limited()
    {
        Assert.True(FlightDayFetcher.IsRateLimited(
            new HttpRequestException("429", null, HttpStatusCode.TooManyRequests)));
        Assert.False(FlightDayFetcher.IsRateLimited(
            new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable)));
        Assert.False(FlightDayFetcher.IsRateLimited(new TaskCanceledException()));
    }
}
