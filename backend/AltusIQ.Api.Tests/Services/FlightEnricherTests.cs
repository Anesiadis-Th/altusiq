using AltusIQ.Api.Data;
using AltusIQ.Api.Models;
using AltusIQ.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace AltusIQ.Api.Tests.Services;

public class FlightEnricherTests
{
    private const string Icao = "4ab826";

    private static readonly DateTime Opened = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Closed = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = new(2026, 12, 4, 4, 0, 0, DateTimeKind.Utc);

    private static long Unix(DateTime t) => new DateTimeOffset(t).ToUnixTimeSeconds();

    private static Flight NewFlight() => new()
    {
        Icao24 = Icao,
        OpenedAt = Opened,
        ClosedAt = Closed
    };

    private static OpenSkyFlightInfo Leg(DateTime first, DateTime last, string? departure, string? arrival) =>
        new(Icao, Unix(first), Unix(last), departure, arrival);

    private static Dictionary<string, List<OpenSkyFlightInfo>> Legs(params OpenSkyFlightInfo[] legs) =>
        new() { [Icao] = [.. legs] };

    [Fact]
    public void A_matched_flight_gets_both_airports_and_the_run_time()
    {
        var flight = NewFlight();

        var tally = FlightEnricher.Apply([flight], Legs(Leg(Opened, Closed, "ESSA", "ENGM")), Now);

        Assert.Equal("ESSA", flight.DepartureAirport);
        Assert.Equal("ENGM", flight.ArrivalAirport);
        Assert.Equal(Now, flight.EnrichedAt);
        Assert.Equal(1, flight.EnrichmentAttempts);
        Assert.Equal(1, tally.Enriched);
        Assert.Equal(0, tally.NoMatch);
    }

    [Fact]
    public void The_leg_with_the_greatest_overlap_wins()
    {
        var flight = NewFlight();

        FlightEnricher.Apply([flight], Legs(
            Leg(Opened.AddHours(-3), Opened.AddMinutes(30), "EKCH", "ESSA"),
            Leg(Opened.AddMinutes(40), Closed.AddMinutes(20), "ESSA", "ENGM"),
            Leg(Closed.AddMinutes(-20), Closed.AddHours(2), "ENGM", "EFHK")), Now);

        Assert.Equal("ESSA", flight.DepartureAirport);
        Assert.Equal("ENGM", flight.ArrivalAirport);
    }

    [Fact]
    public void An_aircraft_without_legs_is_a_no_match_that_still_spends_an_attempt()
    {
        var flight = NewFlight();

        var tally = FlightEnricher.Apply([flight], new Dictionary<string, List<OpenSkyFlightInfo>>(), Now);

        Assert.Null(flight.DepartureAirport);
        Assert.Null(flight.EnrichedAt);
        Assert.Equal(1, flight.EnrichmentAttempts);
        Assert.Equal(0, tally.Enriched);
        Assert.Equal(1, tally.NoMatch);
    }

    [Fact]
    public void An_airfield_code_without_ICAO_form_is_kept()
    {
        var flight = NewFlight();

        FlightEnricher.Apply([flight], Legs(Leg(Opened, Closed, "SE-0123", "ESSA")), Now);

        Assert.Equal("SE-0123", flight.DepartureAirport);
    }

    [Fact]
    public void A_code_longer_than_the_column_is_stored_as_unknown_and_reported()
    {
        var flight = NewFlight();

        var tally = FlightEnricher.Apply([flight], Legs(Leg(Opened, Closed, "ABCDEFGHIJKLMNOP", "ABCDEFGHIJKLMNOPQ")), Now);

        Assert.Equal("ABCDEFGHIJKLMNOP", flight.DepartureAirport);
        Assert.Null(flight.ArrivalAirport);
        Assert.Equal(Now, flight.EnrichedAt);
        Assert.Equal(["ABCDEFGHIJKLMNOPQ"], tally.RejectedCodes);
    }

    [Fact]
    public void Padded_codes_are_trimmed_and_blank_codes_are_unknown()
    {
        var flight = NewFlight();

        FlightEnricher.Apply([flight], Legs(Leg(Opened, Closed, "ESSA  ", "   ")), Now);

        Assert.Equal("ESSA", flight.DepartureAirport);
        Assert.Null(flight.ArrivalAirport);
    }

    [Fact]
    public void A_leg_returned_by_two_windows_is_kept_once()
    {
        var leg = Leg(Opened, Closed, "ESSA", "ENGM");
        var later = Leg(Closed.AddHours(1), Closed.AddHours(2), "ENGM", "EKCH");
        var other = new OpenSkyFlightInfo("3c6444", Unix(Opened), Unix(Closed), "EDDF", "ESSA");

        var grouped = FlightEnricher.GroupByAircraft([leg, later, other, leg with { }]);

        Assert.Equal([leg, later], grouped[Icao]);
        Assert.Single(grouped["3c6444"]);
    }

    private static AnomalyEvent NewEvent(DateTime firstSeen, DateTime lastSeen) => new()
    {
        Icao24 = Icao,
        Squawk = "7700",
        Kind = "squawk_7700",
        FirstSeenAt = firstSeen,
        LastSeenAt = lastSeen
    };

    [Fact]
    public void An_event_during_a_leg_gets_the_leg_and_a_checked_time()
    {
        var evt = NewEvent(Opened.AddMinutes(40), Opened.AddMinutes(44));

        var tally = FlightEnricher.ApplyToEvents([evt], Legs(Leg(Opened, Closed, "KDEN", " KCOS ")), Now);

        Assert.Equal(Opened, evt.LegFirstSeenAt);
        Assert.Equal(Closed, evt.LegLastSeenAt);
        Assert.Equal("KDEN", evt.LegDepartureAirport);
        Assert.Equal("KCOS", evt.LegArrivalAirport);
        Assert.Equal(Now, evt.LegCheckedAt);
        Assert.Equal(1, tally.Searched);
        Assert.Equal(1, tally.Found);
    }

    [Fact]
    public void An_event_with_no_leg_is_checked_and_left_without_one()
    {
        var evt = NewEvent(Opened.AddMinutes(40), Opened.AddMinutes(44));

        var tally = FlightEnricher.ApplyToEvents([evt], new Dictionary<string, List<OpenSkyFlightInfo>>(), Now);

        Assert.Null(evt.LegFirstSeenAt);
        Assert.Null(evt.LegArrivalAirport);
        Assert.Equal(Now, evt.LegCheckedAt);
        Assert.Equal(1, tally.Searched);
        Assert.Equal(0, tally.Found);
    }

    [Fact]
    public void A_leg_of_the_same_aircraft_that_ended_before_the_event_is_not_its_leg()
    {
        var evt = NewEvent(Closed.AddMinutes(30), Closed.AddMinutes(34));

        FlightEnricher.ApplyToEvents([evt], Legs(Leg(Opened, Closed, "KDEN", "KCOS")), Now);

        Assert.Null(evt.LegFirstSeenAt);
        Assert.Equal(Now, evt.LegCheckedAt);
    }

    [Fact]
    public void The_airport_columns_hold_every_code_the_enricher_keeps()
    {
        var options = new DbContextOptionsBuilder<AltusIqDbContext>()
            .UseNpgsql("Host=localhost", o => o.UseNetTopologySuite())
            .Options;
        using var db = new AltusIqDbContext(options);
        var flight = db.Model.FindEntityType(typeof(Flight))!;
        var evt = db.Model.FindEntityType(typeof(AnomalyEvent))!;

        Assert.Equal(16, Flight.AirportCodeMaxLength);
        Assert.Equal(Flight.AirportCodeMaxLength, flight.FindProperty(nameof(Flight.DepartureAirport))!.GetMaxLength());
        Assert.Equal(Flight.AirportCodeMaxLength, flight.FindProperty(nameof(Flight.ArrivalAirport))!.GetMaxLength());
        Assert.Equal(Flight.AirportCodeMaxLength, evt.FindProperty(nameof(AnomalyEvent.LegDepartureAirport))!.GetMaxLength());
        Assert.Equal(Flight.AirportCodeMaxLength, evt.FindProperty(nameof(AnomalyEvent.LegArrivalAirport))!.GetMaxLength());
    }
}
