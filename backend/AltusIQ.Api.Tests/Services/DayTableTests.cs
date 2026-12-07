using System.Text.Json;
using AltusIQ.Api.Digest;
using AltusIQ.Api.Investigation;
using AltusIQ.Api.Models;

namespace AltusIQ.Api.Tests.Services;

public class DayTableTests
{
    private static readonly DateOnly Day = new(2026, 12, 6);
    private static readonly DateTime Midnight = new(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc);
    private static readonly HashSet<string> PublicAirports = ["EGLL", "EDDM", "LBSF", "KATL", "KDTW"];

    private static AnomalyEvent Event(
        string icao24,
        string squawk,
        DateTime firstSeen,
        double holdMinutes = 3,
        string? departure = null,
        string? arrival = null,
        (string Origin, string Destination)? route = null,
        bool sensitive = false)
    {
        var hasLeg = departure is not null || arrival is not null;
        return new AnomalyEvent
        {
            Id = Guid.NewGuid(),
            Icao24 = icao24,
            Callsign = icao24.ToUpperInvariant(),
            Squawk = squawk,
            Kind = "emergency",
            Sensitive = sensitive,
            FirstSeenAt = firstSeen,
            ConfirmedAt = firstSeen.AddMinutes(2),
            LastSeenAt = firstSeen.AddMinutes(holdMinutes),
            LegCheckedAt = Midnight.AddDays(1).AddHours(4),
            LegFirstSeenAt = hasLeg ? firstSeen.AddMinutes(-30) : null,
            LegLastSeenAt = hasLeg ? firstSeen.AddMinutes(60) : null,
            LegDepartureAirport = departure,
            LegArrivalAirport = arrival,
            InvestigationTraceJson = route is null ? null : Trace(route.Value.Origin, route.Value.Destination)
        };
    }

    private static string Trace(string origin, string destination) =>
        JsonSerializer.Serialize(new
        {
            tool_outputs = new Dictionary<string, string?>
            {
                [ToolNames.GetRoute] = JsonSerializer.Serialize(new { origin = new { icao = origin }, destination = new { icao = destination } })
            }
        });

    private static DayTable Build(IEnumerable<AnomalyEvent> events, int maxCandidates = 8) =>
        DayTableBuilder.Build(Day, events, PublicAirports.Contains, maxCandidates);

    [Fact]
    public void Only_the_days_visible_events_are_counted_by_code_and_hour()
    {
        var table = Build([
            Event("a1", "7700", Midnight.AddHours(1)),
            Event("a2", "7700", Midnight.AddHours(1).AddMinutes(30)),
            Event("a3", "7600", Midnight.AddHours(23)),
            Event("a4", "7500", Midnight.AddHours(5), sensitive: true),
            Event("a5", "7700", Midnight.AddMinutes(-1)),
            Event("a6", "7700", Midnight.AddDays(1))
        ]);

        Assert.Equal(3, table.Events);
        Assert.Equal(new Dictionary<string, int> { ["7600"] = 1, ["7700"] = 2 }, table.BySquawk);
        Assert.Equal(24, table.ByHour.Count);
        Assert.Equal(2, table.ByHour[1]);
        Assert.Equal(1, table.ByHour[23]);
        Assert.Equal(3, table.ByHour.Sum());
    }

    [Fact]
    public void Holds_are_bucketed_with_their_median()
    {
        var table = Build([
            Event("a1", "7700", Midnight.AddHours(1), holdMinutes: 2),
            Event("a2", "7700", Midnight.AddHours(2), holdMinutes: 4),
            Event("a3", "7700", Midnight.AddHours(3), holdMinutes: 5),
            Event("a4", "7700", Midnight.AddHours(4), holdMinutes: 15),
            Event("a5", "7700", Midnight.AddHours(5), holdMinutes: 90)
        ]);

        Assert.Equal(new HoldSummary(2, 1, 1, 1, 5), table.Holds);
    }

    [Fact]
    public void Outcomes_are_counted_from_the_labeller()
    {
        var table = Build([
            Event("a1", "7700", Midnight.AddHours(1), departure: "EGLL", arrival: "EDDM", route: ("EGLL", "LBSF")),
            Event("a2", "7700", Midnight.AddHours(2), departure: "KATL", arrival: "KDTW", route: ("KATL", "KDTW")),
            Event("a3", "7600", Midnight.AddHours(3))
        ]);

        Assert.Equal(
            new Dictionary<string, int>
            {
                [EventOutcome.Elsewhere] = 1,
                [EventOutcome.PlannedDestination] = 1,
                [EventOutcome.Unknown] = 1
            },
            table.Outcomes);
    }

    [Fact]
    public void An_aircraft_that_changed_code_is_flagged_once_and_a_repeat_on_one_code_is_flagged_as_a_repeat()
    {
        var table = Build([
            Event("aca342", "7600", Midnight.AddHours(10)),
            Event("aca342", "7700", Midnight.AddHours(10).AddMinutes(32)),
            Event("n1", "7700", Midnight.AddHours(12)),
            Event("n1", "7700", Midnight.AddHours(14)),
            Event("quiet", "7700", Midnight.AddHours(15))
        ]);

        Assert.Equal(2, table.AircraftWithRepeats);
        Assert.Equal(1, table.AircraftWithCodeChanges);
        Assert.Equal(4, table.CandidateCount);
        Assert.All(table.Candidates.Where(c => c.Icao24 == "aca342"), c => Assert.Equal([CandidateSignal.ChangedCode], c.Signals));
        Assert.All(table.Candidates.Where(c => c.Icao24 == "n1"), c => Assert.Equal([CandidateSignal.Repeated], c.Signals));
        Assert.DoesNotContain(table.Candidates, c => c.Icao24 == "quiet");
    }

    [Fact]
    public void A_return_to_the_departure_airport_stands_out_only_against_a_route_that_left_from_there()
    {
        var table = Build([
            Event("turned", "7700", Midnight.AddHours(1), departure: "KATL", arrival: "KATL", route: ("KATL", "KDTW")),
            Event("local", "7600", Midnight.AddHours(2), departure: "KHWO", arrival: "KHWO"),
            Event("misfit", "7700", Midnight.AddHours(3), departure: "KEDC", arrival: "KEDC", route: ("KAUS", "KAUS"))
        ]);

        var candidate = Assert.Single(table.Candidates);
        Assert.Equal("turned", candidate.Icao24);
        Assert.Equal([CandidateSignal.TurnedBack], candidate.Signals);
        Assert.Equal(3, table.Outcomes[EventOutcome.ReturnedToOrigin]);
    }

    [Fact]
    public void Candidates_rank_by_signals_then_7700_then_hold_and_the_cap_keeps_the_total()
    {
        var table = Build([
            Event("long7600", "7600", Midnight.AddHours(1), holdMinutes: 40),
            Event("long7700", "7700", Midnight.AddHours(2), holdMinutes: 20),
            Event("longer7700", "7700", Midnight.AddHours(3), holdMinutes: 30),
            Event("two", "7600", Midnight.AddHours(4), holdMinutes: 16, departure: "EGLL", arrival: "EDDM", route: ("EGLL", "LBSF"))
        ], maxCandidates: 3);

        Assert.Equal(4, table.CandidateCount);
        Assert.Equal(["two", "longer7700", "long7700"], table.Candidates.Select(c => c.Icao24));
        Assert.Equal([CandidateSignal.LandedElsewhere, CandidateSignal.HeldLong], table.Candidates[0].Signals);
    }

    [Fact]
    public void A_candidate_carries_what_the_model_needs_to_check_it()
    {
        var evt = Event("baw892", "7700", Midnight.AddHours(9), holdMinutes: 4, departure: "EGLL", arrival: "EDDM", route: ("EGLL", "LBSF"));

        var candidate = Assert.Single(Build([evt]).Candidates);

        Assert.Equal(evt.Id, candidate.EventId);
        Assert.Equal(4, candidate.HoldMinutes);
        Assert.Equal(EventOutcome.Elsewhere, candidate.Outcome);
        Assert.Equal(OutcomeReason.LandedOffRoute, candidate.OutcomeReason);
        Assert.Equal(("EGLL", "EDDM", "EGLL", "LBSF"), (candidate.LegDeparture, candidate.LegArrival, candidate.RouteOrigin, candidate.RouteDestination));
    }

    [Fact]
    public void An_empty_day_builds_an_empty_table()
    {
        var table = Build([]);

        Assert.Equal(0, table.Events);
        Assert.Equal(new HoldSummary(0, 0, 0, 0, 0), table.Holds);
        Assert.Empty(table.Candidates);
    }
}
