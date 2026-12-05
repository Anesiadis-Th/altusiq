using AltusIQ.Api.Models;

namespace AltusIQ.Api.Services;

public sealed record EnrichmentTally(int Enriched, int NoMatch, IReadOnlyList<string> RejectedCodes);

public static class FlightEnricher
{
    public static EnrichmentTally Apply(
        IEnumerable<Flight> pending,
        IReadOnlyDictionary<string, List<OpenSkyFlightInfo>> legsByAircraft,
        DateTime nowUtc)
    {
        var enriched = 0;
        var noMatch = 0;
        var rejected = new List<string>();

        foreach (var flight in pending)
        {
            flight.EnrichmentAttempts++;

            var transitBegin = new DateTimeOffset(flight.OpenedAt).ToUnixTimeSeconds();
            var transitEnd = new DateTimeOffset(flight.ClosedAt!.Value).ToUnixTimeSeconds();

            var match = legsByAircraft.TryGetValue(flight.Icao24, out var legs)
                ? BestMatch(legs, transitBegin, transitEnd)
                : null;

            if (match is null)
            {
                noMatch++;
                continue;
            }

            flight.DepartureAirport = AirportCode(match.DepartureAirport, rejected);
            flight.ArrivalAirport = AirportCode(match.ArrivalAirport, rejected);
            flight.EnrichedAt = nowUtc;
            enriched++;
        }

        return new EnrichmentTally(enriched, noMatch, rejected);
    }

    /// <summary>Overlapping windows return the same leg more than once.</summary>
    public static Dictionary<string, List<OpenSkyFlightInfo>> GroupByAircraft(IEnumerable<OpenSkyFlightInfo> legs) =>
        legs.Distinct()
            .GroupBy(leg => leg.Icao24)
            .ToDictionary(group => group.Key, group => group.ToList());

    /// <summary>A code the column cannot hold is stored as unknown, so one value cannot fail the whole day's save.</summary>
    private static string? AirportCode(string? raw, List<string> rejected)
    {
        var code = raw?.Trim();

        if (string.IsNullOrEmpty(code))
            return null;

        if (code.Length > Flight.AirportCodeMaxLength)
        {
            rejected.Add(code);
            return null;
        }

        return code;
    }

    private static OpenSkyFlightInfo? BestMatch(
        IReadOnlyList<OpenSkyFlightInfo> candidates, long transitBegin, long transitEnd)
    {
        OpenSkyFlightInfo? best = null;
        long bestOverlap = 0;

        foreach (var candidate in candidates)
        {
            var overlap = Math.Min(transitEnd, candidate.LastSeen)
                - Math.Max(transitBegin, candidate.FirstSeen);

            if (overlap > bestOverlap)
            {
                bestOverlap = overlap;
                best = candidate;
            }
        }

        return best;
    }
}
