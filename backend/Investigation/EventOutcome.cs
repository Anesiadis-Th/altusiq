using System.Text.Json;
using AltusIQ.Api.Models;

namespace AltusIQ.Api.Investigation;

public static class EventOutcome
{
    public const string ReturnedToOrigin = "returned_to_origin";
    public const string PlannedDestination = "planned_destination";
    public const string Elsewhere = "elsewhere";
    public const string Unknown = "unknown";
}

public static class OutcomeReason
{
    public const string LegNotChecked = "leg_not_checked";
    public const string NoLeg = "no_leg";
    public const string NoArrival = "no_arrival";
    public const string SameAirport = "same_airport";
    public const string NoRoute = "no_route";
    public const string ArrivalMatchesRoute = "arrival_matches_route";
    public const string RouteDoesNotFit = "route_does_not_fit";
    public const string ArrivalNotPublic = "arrival_not_public";
    public const string LandedOffRoute = "landed_off_route";
}

public sealed record OutcomeLabel(string Outcome, string Reason);

public sealed record PlannedRoute(string Origin, string Destination)
{
    /// <summary>The adsbdb route the event's tools fetched, as stored in its trace.</summary>
    public static PlannedRoute? FromTrace(string? traceJson)
    {
        if (string.IsNullOrWhiteSpace(traceJson))
            return null;

        try
        {
            using var trace = JsonDocument.Parse(traceJson);

            if (!trace.RootElement.TryGetProperty("tool_outputs", out var outputs)
                || outputs.ValueKind != JsonValueKind.Object
                || !outputs.TryGetProperty(ToolNames.GetRoute, out var output)
                || output.ValueKind != JsonValueKind.String)
                return null;

            using var route = JsonDocument.Parse(output.GetString()!);
            var origin = Icao(route.RootElement, "origin");
            var destination = Icao(route.RootElement, "destination");

            return origin is null || destination is null ? null : new PlannedRoute(origin, destination);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Icao(JsonElement route, string end) =>
        route.ValueKind == JsonValueKind.Object
        && route.TryGetProperty(end, out var airport)
        && airport.ValueKind == JsonValueKind.Object
        && airport.TryGetProperty("icao", out var icao)
        && icao.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(icao.GetString())
            ? icao.GetString()!.Trim()
            : null;
}

/// <summary>
/// Labels where an event's flight ended, from the OpenSky leg and the adsbdb route.
/// A route counts only where it fits the leg, and a guess stays unknown.
/// </summary>
public static class EventOutcomeLabeler
{
    public static OutcomeLabel Label(AnomalyEvent evt, PlannedRoute? route, Func<string, bool> isPublicAirport)
    {
        if (evt.LegFirstSeenAt is null)
            return Unknown(evt.LegCheckedAt is null ? OutcomeReason.LegNotChecked : OutcomeReason.NoLeg);

        var departure = evt.LegDepartureAirport;
        var arrival = evt.LegArrivalAirport;

        if (arrival is null)
            return Unknown(OutcomeReason.NoArrival);

        if (Same(departure, arrival))
            return new(EventOutcome.ReturnedToOrigin, OutcomeReason.SameAirport);

        if (route is null)
            return Unknown(OutcomeReason.NoRoute);

        if (Same(arrival, route.Destination))
            return new(EventOutcome.PlannedDestination, OutcomeReason.ArrivalMatchesRoute);

        if (!Same(departure, route.Origin))
            return Unknown(OutcomeReason.RouteDoesNotFit);

        // OpenSky names the airfield nearest the last sighting, often a private strip when coverage ends short of the airport.
        if (!isPublicAirport(arrival))
            return Unknown(OutcomeReason.ArrivalNotPublic);

        return new(EventOutcome.Elsewhere, OutcomeReason.LandedOffRoute);
    }

    private static OutcomeLabel Unknown(string reason) => new(EventOutcome.Unknown, reason);

    private static bool Same(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
