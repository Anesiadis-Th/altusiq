using System.Globalization;
using AltusIQ.Api.Investigation;

namespace AltusIQ.Api.Digest;

/// <summary>The digest code writes from the day table when no model produces one. It states counts and signals, nothing more.</summary>
public static class DataOnlyDigest
{
    public const int Notable = 3;

    public static DigestReply Build(DayTable table)
    {
        var day = table.Day.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);

        if (table.Events == 0)
            return new DigestReply($"No 7600 or 7700 events were recorded on {day}.", [], "There were no events to compare.");

        return new DigestReply(Summary(table, day), table.Candidates.Take(Notable).Select(Note).ToList(), LikelyNoise(table));
    }

    private static string Summary(DayTable table, string day)
    {
        var codes = string.Join(" and ", table.BySquawk.OrderByDescending(c => c.Key).Select(c => $"{c.Value} on {c.Key}"));
        var heldLong = table.Holds.FifteenToSixtyMinutes + table.Holds.HourOrMore;
        var sentences = new List<string>
        {
            $"{table.Events} {Plural(table.Events, "event")} on {day}: {codes}.",
            $"The median hold was {Minutes(table.Holds.MedianMinutes)}, and {heldLong} held the code 15 minutes or more."
        };

        if (table.LegsSearched == 0)
        {
            sentences.Add("OpenSky's flight data for the day was not available, so outcomes are not known yet.");
        }
        else
        {
            var outcomes = new List<string>();
            Add(outcomes, table, EventOutcome.ReturnedToOrigin, "returned to the departure airport");
            Add(outcomes, table, EventOutcome.PlannedDestination, "landed at the listed destination");
            Add(outcomes, table, EventOutcome.Elsewhere, "landed away from the listed destination");

            sentences.Add(outcomes.Count == 0
                ? "No outcome could be told from the data."
                : $"Of those with a known outcome, {string.Join(", ", outcomes)}.");
        }

        return string.Join(" ", sentences);
    }

    private static void Add(List<string> parts, DayTable table, string outcome, string text)
    {
        if (table.Outcomes.TryGetValue(outcome, out var count) && count > 0)
            parts.Add($"{count} {text}");
    }

    private static DigestNote Note(Candidate c)
    {
        var name = c.Callsign ?? c.Icao24;
        var sentences = new List<string> { $"{name} held {c.Squawk} for {Minutes(c.HoldMinutes)}." };

        if (c.Signals.Contains(CandidateSignal.ChangedCode))
            sentences.Add("The same aircraft set another code that day.");
        else if (c.Signals.Contains(CandidateSignal.Repeated))
            sentences.Add($"The same aircraft set {c.Squawk} more than once that day.");

        if (c.Signals.Contains(CandidateSignal.LandedElsewhere))
            sentences.Add($"It left {c.LegDeparture} listed for {c.RouteDestination}, and OpenSky estimated its arrival at {c.LegArrival}.");

        if (c.Signals.Contains(CandidateSignal.TurnedBack))
            sentences.Add($"It returned to {c.LegDeparture}, listed for {c.RouteDestination}.");

        return new DigestNote(c.EventId, string.Join(" ", sentences));
    }

    private static string LikelyNoise(DayTable table)
    {
        var text = $"{table.Holds.UnderFiveMinutes} of {table.Events} events held the code for under five minutes.";
        return table.AircraftWithRepeats == 0
            ? text
            : $"{text} {table.AircraftWithRepeats} {Plural(table.AircraftWithRepeats, "aircraft", "aircraft")} set a code more than once.";
    }

    private static string Minutes(double minutes)
    {
        var rounded = (int)Math.Round(minutes);
        return $"{rounded} {Plural(rounded, "minute")}";
    }

    private static string Plural(int n, string one, string? many = null) => n == 1 ? one : many ?? one + "s";
}
