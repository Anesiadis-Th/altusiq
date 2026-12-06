using AltusIQ.Api.Data;
using AltusIQ.Api.Models;
using AltusIQ.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AltusIQ.Api.Background;

public enum EnrichmentRunOutcome
{
    Completed,
    Failed,
    RateLimited
}

public class FlightEnrichmentService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly EnrichmentSettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<FlightEnrichmentService> _logger;

    public FlightEnrichmentService(
        IServiceScopeFactory scopeFactory,
        IOptions<EnrichmentSettings> settings,
        TimeProvider clock,
        ILogger<FlightEnrichmentService> logger)
    {
        _scopeFactory = scopeFactory;
        _settings = settings.Value;
        _clock = clock;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Flight enrichment service started. Daily run hour (UTC): {Hour}, " +
            "max attempts: {MaxAttempts}, lookback: {Lookback}d",
            _settings.RunAtHourUtc, _settings.MaxAttempts, _settings.MaxLookbackDays);

        var outcome = await SafeRunAsync(stoppingToken);
        var retriesUsed = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            (var delay, retriesUsed) = NextRun(
                _clock.GetUtcNow().UtcDateTime, outcome, retriesUsed, _settings);

            if (retriesUsed > 0)
                _logger.LogWarning(
                    "Enrichment run failed, retry {Retry} of {Max} in {Minutes:0} min",
                    retriesUsed, _settings.RunRetries, delay.TotalMinutes);
            else
                _logger.LogInformation(
                    "Next enrichment run in {Hours:F1}h", delay.TotalHours);

            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            outcome = await SafeRunAsync(stoppingToken);
        }

        _logger.LogInformation("Flight enrichment service stopped");
    }

    private async Task<EnrichmentRunOutcome> SafeRunAsync(CancellationToken ct)
    {
        try
        {
            return await RunNightlyAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return EnrichmentRunOutcome.Completed;
        }
        catch (Exception ex) when (FlightDayFetcher.IsRateLimited(ex))
        {
            _logger.LogError(
                "OpenSky refused the enrichment run (429), the flights credits are spent until they refill");
            return EnrichmentRunOutcome.RateLimited;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during nightly enrichment run");
            return EnrichmentRunOutcome.Failed;
        }
    }

    /// <summary>A failed run is retried a few times; a refused one waits for the run hour, after the credits refill.</summary>
    public static (TimeSpan Delay, int RetriesUsed) NextRun(
        DateTime nowUtc, EnrichmentRunOutcome outcome, int retriesUsed, EnrichmentSettings settings)
    {
        if (outcome == EnrichmentRunOutcome.Failed && retriesUsed < settings.RunRetries)
            return (TimeSpan.FromMinutes(settings.RunRetryDelayMinutes), retriesUsed + 1);

        return (TimeUntilRunHour(nowUtc, settings.RunAtHourUtc), 0);
    }

    /// <summary>A day becomes eligible at the run hour after it ends, so it is fetched once and whole.</summary>
    public static DateTime ClosedBefore(DateTime nowUtc, int runAtHourUtc) =>
        nowUtc.Hour >= runAtHourUtc ? nowUtc.Date : nowUtc.Date.AddDays(-1);

    private static TimeSpan TimeUntilRunHour(DateTime nowUtc, int runAtHourUtc)
    {
        var next = new DateTime(
            nowUtc.Year, nowUtc.Month, nowUtc.Day,
            runAtHourUtc, 0, 0, DateTimeKind.Utc);

        if (next <= nowUtc)
            next = next.AddDays(1);

        return next - nowUtc;
    }

    private async Task<EnrichmentRunOutcome> RunNightlyAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AltusIqDbContext>();
        var fetcher = new FlightDayFetcher(
            scope.ServiceProvider.GetRequiredService<IOpenSkyFlightsClient>(),
            _settings, _clock, _logger);

        var nowUtc = _clock.GetUtcNow().UtcDateTime;
        var cutoff = ClosedBefore(nowUtc, _settings.RunAtHourUtc);
        var earliest = nowUtc.Date.AddDays(-_settings.MaxLookbackDays);

        var dates = await db.Flights
            .Where(f => f.ClosedAt != null
                && f.EnrichedAt == null
                && f.ClosedAt < cutoff
                && f.ClosedAt >= earliest
                && f.EnrichmentAttempts < _settings.MaxAttempts)
            .Select(f => f.ClosedAt!.Value.Date)
            .Distinct()
            .OrderBy(d => d)
            .ToListAsync(ct);

        if (dates.Count == 0)
        {
            _logger.LogInformation(
                "Enrichment run: no pending flights, skipping (0 credits spent)");
            return EnrichmentRunOutcome.Completed;
        }

        _logger.LogInformation(
            "Enrichment run: {Count} date(s) with pending flights: {Dates}",
            dates.Count, string.Join(", ", dates.Select(d => d.ToString("yyyy-MM-dd"))));

        var outcome = EnrichmentRunOutcome.Completed;

        foreach (var date in dates)
        {
            if (!await EnrichDateAsync(db, fetcher, date, cutoff, ct))
                outcome = EnrichmentRunOutcome.Failed;
        }

        return outcome;
    }

    private async Task<bool> EnrichDateAsync(
        AltusIqDbContext db,
        FlightDayFetcher fetcher,
        DateTime date,
        DateTime cutoff,
        CancellationToken ct)
    {
        var legsByAircraft = await fetcher.FetchAsync(date, ct);

        if (legsByAircraft.Count == 0)
        {
            _logger.LogWarning(
                "OpenSky returned no flights at all for {Date} (batch likely not processed yet), " +
                "skipping this date without incrementing attempts",
                date.ToString("yyyy-MM-dd"));
            return false;
        }

        await EnrichFlightsAsync(db, legsByAircraft, date, cutoff, ct);
        await RecordEventLegsAsync(db, legsByAircraft, date, ct);
        return true;
    }

    private async Task EnrichFlightsAsync(
        AltusIqDbContext db,
        IReadOnlyDictionary<string, List<OpenSkyFlightInfo>> legsByAircraft,
        DateTime date,
        DateTime cutoff,
        CancellationToken ct)
    {
        var pending = await db.Flights
            .Where(f => f.ClosedAt != null
                && f.EnrichedAt == null
                && f.ClosedAt < cutoff
                && f.EnrichmentAttempts < _settings.MaxAttempts
                && f.ClosedAt!.Value.Date == date)
            .ToListAsync(ct);

        var tally = FlightEnricher.Apply(pending, legsByAircraft, DateTime.UtcNow);

        if (tally.RejectedCodes.Count > 0)
        {
            _logger.LogWarning(
                "Stored {Count} airport code(s) as unknown, longer than {Max} characters: {Codes}",
                tally.RejectedCodes.Count, Flight.AirportCodeMaxLength,
                string.Join(", ", tally.RejectedCodes.Distinct().Take(10)));
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            db.ChangeTracker.Clear();
            _logger.LogError(
                "Enrichment of {Date} was not saved: {Reason}",
                date.ToString("yyyy-MM-dd"), ex.InnerException?.Message ?? ex.Message);
            return;
        }

        _logger.LogInformation(
            "Enriched date {Date}: {Enriched} matched, {NoMatch} no-match of {Total} pending",
            date.ToString("yyyy-MM-dd"), tally.Enriched, tally.NoMatch, pending.Count);
    }

    private async Task RecordEventLegsAsync(
        AltusIqDbContext db,
        IReadOnlyDictionary<string, List<OpenSkyFlightInfo>> legsByAircraft,
        DateTime date,
        CancellationToken ct)
    {
        var dayStart = DateTime.SpecifyKind(date.Date, DateTimeKind.Utc);
        var from = dayStart.AddHours(-_settings.WindowHours);
        var until = dayStart.AddDays(1);

        var events = await db.AnomalyEvents
            .Where(e => e.LegFirstSeenAt == null
                && e.LastSeenAt >= from
                && e.FirstSeenAt < until)
            .ToListAsync(ct);

        var tally = FlightEnricher.ApplyToEvents(events, legsByAircraft, DateTime.UtcNow);

        if (tally.RejectedCodes.Count > 0)
        {
            _logger.LogWarning(
                "Stored {Count} event leg airport code(s) as unknown, longer than {Max} characters: {Codes}",
                tally.RejectedCodes.Count, Flight.AirportCodeMaxLength,
                string.Join(", ", tally.RejectedCodes.Distinct().Take(10)));
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            db.ChangeTracker.Clear();
            _logger.LogError(
                "Event legs for {Date} were not saved: {Reason}",
                date.ToString("yyyy-MM-dd"), ex.InnerException?.Message ?? ex.Message);
            return;
        }

        _logger.LogInformation(
            "Event legs for {Date}: {Found} of {Searched} events had a leg in the batch",
            date.ToString("yyyy-MM-dd"), tally.Found, tally.Searched);
    }
}
