using AltusIQ.Api.Investigation;
using AltusIQ.Api.Models;

namespace AltusIQ.Api.Digest;

public static class CandidateSignal
{
    public const string ChangedCode = "changed_code";
    public const string LandedElsewhere = "landed_elsewhere";
    public const string TurnedBack = "turned_back";
    public const string Repeated = "repeated";
    public const string HeldLong = "held_long";
}

public sealed record HoldSummary(
    int UnderFiveMinutes,
    int FiveToFifteenMinutes,
    int FifteenToSixtyMinutes,
    int HourOrMore,
    double MedianMinutes);

public sealed record Candidate(
    Guid EventId,
    string Icao24,
    string? Callsign,
    string Squawk,
    DateTime FirstSeenAt,
    DateTime LastSeenAt,
    double HoldMinutes,
    string Outcome,
    string OutcomeReason,
    string? LegDeparture,
    string? LegArrival,
    string? RouteOrigin,
    string? RouteDestination,
    IReadOnlyList<string> Signals);

/// <summary>Everything code can say about a UTC day's events before a model reads it.</summary>
public sealed record DayTable(
    DateOnly Day,
    int Events,
    IReadOnlyDictionary<string, int> BySquawk,
    IReadOnlyList<int> ByHour,
    HoldSummary Holds,
    IReadOnlyDictionary<string, int> Outcomes,
    int LegsSearched,
    int AircraftWithRepeats,
    int AircraftWithCodeChanges,
    int CandidateCount,
    IReadOnlyList<Candidate> Candidates);

public static class DayTableBuilder
{
    public static readonly TimeSpan HeldLong = TimeSpan.FromMinutes(15);

    /// <summary>Events are the day's by FirstSeenAt; 7500 events never enter (ADR-019).</summary>
    public static DayTable Build(
        DateOnly day, IEnumerable<AnomalyEvent> events, Func<string, bool> isPublicAirport, int maxCandidates)
    {
        var start = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var end = start.AddDays(1);

        var rows = events
            .Where(e => !e.Sensitive && e.FirstSeenAt >= start && e.FirstSeenAt < end)
            .OrderBy(e => e.FirstSeenAt)
            .Select(e =>
            {
                var route = PlannedRoute.FromTrace(e.InvestigationTraceJson);
                return (Event: e, Route: route, Label: EventOutcomeLabeler.Label(e, route, isPublicAirport));
            })
            .ToList();

        var byAircraft = rows.GroupBy(r => r.Event.Icao24).ToDictionary(g => g.Key, g => g.ToList());
        var codeChanges = byAircraft.Where(a => a.Value.Select(r => r.Event.Squawk).Distinct().Count() > 1).Select(a => a.Key).ToHashSet();
        var repeats = byAircraft.Where(a => a.Value.Count > 1).Select(a => a.Key).ToHashSet();

        var candidates = rows
            .Select(r => ToCandidate(r.Event, r.Route, r.Label, codeChanges.Contains(r.Event.Icao24), repeats.Contains(r.Event.Icao24)))
            .Where(c => c.Signals.Count > 0)
            .OrderByDescending(c => c.Signals.Count)
            .ThenByDescending(c => c.Squawk == "7700")
            .ThenByDescending(c => c.HoldMinutes)
            .ThenBy(c => c.FirstSeenAt)
            .ToList();

        var holds = rows.Select(r => Hold(r.Event)).ToList();

        return new DayTable(
            day,
            rows.Count,
            rows.GroupBy(r => r.Event.Squawk).OrderBy(g => g.Key).ToDictionary(g => g.Key, g => g.Count()),
            Enumerable.Range(0, 24).Select(h => rows.Count(r => r.Event.FirstSeenAt.Hour == h)).ToList(),
            new HoldSummary(
                holds.Count(h => h < 5),
                holds.Count(h => h is >= 5 and < 15),
                holds.Count(h => h is >= 15 and < 60),
                holds.Count(h => h >= 60),
                Median(holds)),
            rows.GroupBy(r => r.Label.Outcome).OrderBy(g => g.Key).ToDictionary(g => g.Key, g => g.Count()),
            rows.Count(r => r.Event.LegCheckedAt is not null),
            repeats.Count,
            codeChanges.Count,
            candidates.Count,
            candidates.Take(maxCandidates).ToList());
    }

    private static Candidate ToCandidate(
        AnomalyEvent e, PlannedRoute? route, OutcomeLabel label, bool changedCode, bool repeated)
    {
        var signals = new List<string>();

        if (changedCode)
            signals.Add(CandidateSignal.ChangedCode);
        else if (repeated)
            signals.Add(CandidateSignal.Repeated);

        if (label.Outcome == EventOutcome.Elsewhere)
            signals.Add(CandidateSignal.LandedElsewhere);

        // Returning to the departure airport is ordinary for a local flight; it stands out when the route left from there for somewhere else.
        if (label.Outcome == EventOutcome.ReturnedToOrigin && route is not null
            && Same(route.Origin, e.LegDepartureAirport) && !Same(route.Destination, e.LegArrivalAirport))
            signals.Add(CandidateSignal.TurnedBack);

        if (e.LastSeenAt - e.FirstSeenAt >= HeldLong)
            signals.Add(CandidateSignal.HeldLong);

        return new Candidate(
            e.Id, e.Icao24, e.Callsign, e.Squawk, e.FirstSeenAt, e.LastSeenAt, Math.Round(Hold(e), 1),
            label.Outcome, label.Reason, e.LegDepartureAirport, e.LegArrivalAirport,
            route?.Origin, route?.Destination, signals);
    }

    private static double Hold(AnomalyEvent e) => (e.LastSeenAt - e.FirstSeenAt).TotalMinutes;

    private static bool Same(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static double Median(List<double> values)
    {
        if (values.Count == 0)
            return 0;

        var sorted = values.Order().ToList();
        var mid = sorted.Count / 2;
        var median = sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
        return Math.Round(median, 1);
    }
}
