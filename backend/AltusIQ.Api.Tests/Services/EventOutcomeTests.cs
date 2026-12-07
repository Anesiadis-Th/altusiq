using AltusIQ.Api.Investigation;
using AltusIQ.Api.Models;

namespace AltusIQ.Api.Tests.Services;

public class EventOutcomeTests
{
    private static readonly DateTime T = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    private static readonly HashSet<string> PublicAirports = ["EDDM", "KMSP", "KCVG", "RJTT", "KDTW"];

    private static AnomalyEvent Event(string? departure, string? arrival, bool legFound = true, bool legChecked = true) => new()
    {
        Icao24 = "abc123",
        Squawk = "7700",
        Kind = "emergency",
        LegCheckedAt = legChecked ? T : null,
        LegFirstSeenAt = legFound ? T : null,
        LegLastSeenAt = legFound ? T.AddHours(1) : null,
        LegDepartureAirport = departure,
        LegArrivalAirport = arrival
    };

    private static OutcomeLabel Label(AnomalyEvent evt, PlannedRoute? route) =>
        EventOutcomeLabeler.Label(evt, route, PublicAirports.Contains);

    [Theory]
    [InlineData("EGLL", "EDDM", "EGLL", "LBSF", EventOutcome.Elsewhere, OutcomeReason.LandedOffRoute)]
    [InlineData("KATL", "KDTW", "KATL", "KDTW", EventOutcome.PlannedDestination, OutcomeReason.ArrivalMatchesRoute)]
    [InlineData("KSAV", "KCVG", "KPIE", "KCVG", EventOutcome.PlannedDestination, OutcomeReason.ArrivalMatchesRoute)]
    [InlineData(null, "RJTT", "ROAH", "RJTT", EventOutcome.PlannedDestination, OutcomeReason.ArrivalMatchesRoute)]
    [InlineData("KHWO", "KHWO", null, null, EventOutcome.ReturnedToOrigin, OutcomeReason.SameAirport)]
    [InlineData("KEDC", "KEDC", "KAUS", "KAUS", EventOutcome.ReturnedToOrigin, OutcomeReason.SameAirport)]
    [InlineData("KAUS", "KATL", "KATL", "KAUS", EventOutcome.Unknown, OutcomeReason.RouteDoesNotFit)]
    [InlineData(null, "SBGL", "SBGL", "SBGR", EventOutcome.Unknown, OutcomeReason.RouteDoesNotFit)]
    [InlineData("KCVG", "GA35", "KCVG", "KPGD", EventOutcome.Unknown, OutcomeReason.ArrivalNotPublic)]
    [InlineData("KBRO", "KMEM", null, null, EventOutcome.Unknown, OutcomeReason.NoRoute)]
    [InlineData("PANC", null, "PANC", "PABE", EventOutcome.Unknown, OutcomeReason.NoArrival)]
    public void Labels_follow_the_leg_and_only_a_route_that_fits_it(
        string? departure, string? arrival, string? routeOrigin, string? routeDestination, string outcome, string reason)
    {
        var route = routeOrigin is null ? null : new PlannedRoute(routeOrigin, routeDestination!);

        Assert.Equal(new OutcomeLabel(outcome, reason), Label(Event(departure, arrival), route));
    }

    [Fact]
    public void An_event_the_batch_held_no_leg_for_is_unknown()
    {
        Assert.Equal(
            new OutcomeLabel(EventOutcome.Unknown, OutcomeReason.NoLeg),
            Label(Event(null, null, legFound: false), new PlannedRoute("KATL", "KDTW")));
    }

    [Fact]
    public void An_event_no_batch_has_been_searched_for_yet_says_so()
    {
        Assert.Equal(
            new OutcomeLabel(EventOutcome.Unknown, OutcomeReason.LegNotChecked),
            Label(Event(null, null, legFound: false, legChecked: false), null));
    }

    [Fact]
    public void Airport_codes_compare_without_case_or_padding()
    {
        Assert.Equal(EventOutcome.PlannedDestination, Label(Event("katl", "KDTW "), new PlannedRoute("KATL", "kdtw")).Outcome);
    }

    private static string Trace(string? routeOutput) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            tools_called = new[] { ToolNames.GetRoute },
            tool_outputs = new Dictionary<string, string?> { [ToolNames.GetRoute] = routeOutput },
            unsupported_tokens = Array.Empty<string>(),
            model_calls = 0
        });

    [Fact]
    public void The_route_is_read_from_the_stored_tool_output()
    {
        var output = """{"callsign":"BAW892","airline":"British Airways","origin":{"icao":"EGLL","name":"London Heathrow"},"destination":{"icao":"LBSF","name":"Sofia"}}""";

        Assert.Equal(new PlannedRoute("EGLL", "LBSF"), PlannedRoute.FromTrace(Trace(output)));
    }

    [Theory]
    [InlineData("""{"result":null,"note":"nothing returned"}""")]
    [InlineData("""{"error":"timeout"}""")]
    [InlineData("""{"origin":{"icao":"EGLL"},"destination":{"icao":null}}""")]
    [InlineData("not json")]
    [InlineData(null)]
    public void A_missing_or_unusable_route_output_gives_no_route(string? output)
    {
        Assert.Null(PlannedRoute.FromTrace(Trace(output)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("""{"tools_called":[],"tool_outputs":{}}""")]
    [InlineData("""{"error":"x"}""")]
    [InlineData("{")]
    public void A_trace_without_a_route_call_gives_no_route(string? trace)
    {
        Assert.Null(PlannedRoute.FromTrace(trace));
    }

    [Fact]
    public void The_airport_index_knows_its_codes_in_any_case()
    {
        var index = new AirportIndex([new AirportIndex.Airport("EDDM", "MUC", "Munich", 48.35, 11.79)]);

        Assert.True(index.Contains("eddm"));
        Assert.False(index.Contains("GA35"));
    }
}
