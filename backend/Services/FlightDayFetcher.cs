using System.Net;
using AltusIQ.Api.Models;

namespace AltusIQ.Api.Services;

public class FlightDayFetcher
{
    private readonly IOpenSkyFlightsClient _client;
    private readonly EnrichmentSettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;

    public FlightDayFetcher(
        IOpenSkyFlightsClient client,
        EnrichmentSettings settings,
        TimeProvider clock,
        ILogger logger)
    {
        _client = client;
        _settings = settings;
        _clock = clock;
        _logger = logger;
    }

    public async Task<Dictionary<string, List<OpenSkyFlightInfo>>> FetchAsync(
        DateTime date, CancellationToken ct)
    {
        var windows = EnrichmentWindows.ForDate(
            date,
            TimeSpan.FromHours(_settings.WindowHours),
            TimeSpan.FromMinutes(_settings.WindowStepMinutes));
        var legs = new List<OpenSkyFlightInfo>();

        foreach (var (begin, end) in windows)
            legs.AddRange(await FetchWindowAsync(begin, end, ct));

        return FlightEnricher.GroupByAircraft(legs);
    }

    private async Task<IReadOnlyList<OpenSkyFlightInfo>> FetchWindowAsync(
        DateTime begin, DateTime end, CancellationToken ct)
    {
        for (var retry = 1; ; retry++)
        {
            try
            {
                return await _client.GetAllFlightsAsync(
                    new DateTimeOffset(begin).ToUnixTimeSeconds(),
                    new DateTimeOffset(end).ToUnixTimeSeconds(),
                    ct);
            }
            catch (Exception ex) when (retry <= _settings.FetchRetries && IsTransient(ex, ct))
            {
                var wait = RetryWait(retry);
                _logger.LogWarning(
                    "OpenSky flights call for {Begin:yyyy-MM-dd HH:mm} to {End:HH:mm} failed ({Reason}), " +
                    "retry {Retry} of {Max} in {Seconds:0} s",
                    begin, end, ex.Message, retry, _settings.FetchRetries, wait.TotalSeconds);
                await Task.Delay(wait, _clock, ct);
            }
        }
    }

    public TimeSpan RetryWait(int retry) =>
        TimeSpan.FromSeconds(_settings.FetchRetryDelaySeconds * Math.Pow(2, retry - 1));

    /// <summary>A refused call (4xx, 429 included) fails the same way when repeated, so only these are retried.</summary>
    public static bool IsTransient(Exception ex, CancellationToken ct) => ex switch
    {
        HttpRequestException { StatusCode: null } => true,
        HttpRequestException { StatusCode: { } status } => (int)status >= 500,
        TaskCanceledException => !ct.IsCancellationRequested,
        IOException => true,
        _ => false
    };

    public static bool IsRateLimited(Exception ex) =>
        ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests };
}
