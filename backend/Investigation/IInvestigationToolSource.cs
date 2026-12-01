namespace AltusIQ.Api.Investigation;

/// <summary>Each method returns compact JSON, or null when the source has nothing.</summary>
public interface IInvestigationToolSource
{
    Task<string?> GetTrailAsync(string icao24, CancellationToken ct);
    Task<string?> NearestAirportsAsync(double latitude, double longitude, int limit, CancellationToken ct);
    Task<string?> GetMetarAsync(string icao, CancellationToken ct);
    Task<string?> GetRouteAsync(string callsign, CancellationToken ct);
    Task<string?> RecentFlightsAsync(string icao24, CancellationToken ct);
}

public static class ToolNames
{
    public const string GetTrail = "get_trail";
    public const string NearestAirports = "nearest_airports";
    public const string GetMetar = "get_metar";
    public const string GetRoute = "get_route";
    public const string RecentFlights = "recent_flights";

    public static readonly IReadOnlyList<string> All =
        [GetTrail, NearestAirports, GetMetar, GetRoute, RecentFlights];
}
