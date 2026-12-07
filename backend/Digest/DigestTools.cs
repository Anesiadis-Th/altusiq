using System.Text.Json;
using System.Text.Json.Nodes;
using AltusIQ.Api.Investigation;
using AltusIQ.Api.Llm;
using AltusIQ.Api.Models;

namespace AltusIQ.Api.Digest;

public static class DigestToolNames
{
    public const string GetEvent = "get_event";
}

/// <summary>
/// Details come from what each event stored when it happened, never from live sources:
/// a live trail or weather report for yesterday's event would describe a different moment.
/// </summary>
public sealed class DigestToolRun
{
    public const int MaxLookups = 4;
    public const int TrailSamples = 12;
    private const int NearestAirports = 3;

    public static readonly IReadOnlyList<ToolDefinition> Definitions =
    [
        new(DigestToolNames.GetEvent,
            "Stored details for one candidate event: positions, a sampled trail of [unix_ts, lon, lat, alt_m], nearest airports with distance_km and bearing_deg from the aircraft, the weather report at the time, the listed route and the OpenSky leg.",
            """{"type":"object","properties":{"event_id":{"type":"string","description":"An event_id from the candidates"}},"required":["event_id"]}""")
    ];

    private readonly IReadOnlyDictionary<Guid, AnomalyEvent> _candidates;
    private readonly List<string> _calls = [];
    private readonly Dictionary<string, string> _outputs = new();
    private int _lookups;

    public DigestToolRun(IReadOnlyDictionary<Guid, AnomalyEvent> candidates)
    {
        _candidates = candidates;
    }

    public IReadOnlyList<string> Calls => _calls;
    public IReadOnlyDictionary<string, string> Outputs => _outputs;

    public string Execute(ToolCall call)
    {
        _calls.Add(call.Name);

        if (call.Name != DigestToolNames.GetEvent)
            return Error($"unknown tool {call.Name}");

        var idText = EventId(call.ArgumentsJson);
        if (!Guid.TryParse(idText, out var id) || !_candidates.TryGetValue(id, out var evt))
            return Error($"\"{idText}\" is not a candidate event_id");

        if (_outputs.TryGetValue(id.ToString(), out var earlier))
            return earlier;

        if (_lookups >= MaxLookups)
            return Error($"all {MaxLookups} lookups are used; write the digest now");

        _lookups++;
        var output = Details(evt);
        _outputs[id.ToString()] = output;
        return output;
    }

    public static string Details(AnomalyEvent evt)
    {
        var outputs = ToolOutputs(evt.InvestigationTraceJson);

        var details = new JsonObject
        {
            ["event_id"] = evt.Id.ToString(),
            ["icao24"] = evt.Icao24,
            ["callsign"] = evt.Callsign,
            ["squawk"] = evt.Squawk,
            ["first_seen_at"] = evt.FirstSeenAt.ToString("O"),
            ["last_seen_at"] = evt.LastSeenAt.ToString("O"),
            ["first_position"] = Position(evt.FirstLatitude, evt.FirstLongitude, evt.FirstAltitude),
            ["last_position"] = Position(evt.LastLatitude, evt.LastLongitude, evt.LastAltitude),
            ["leg"] = evt.LegFirstSeenAt is null ? null : new JsonObject
            {
                ["first_seen_at"] = evt.LegFirstSeenAt.Value.ToString("O"),
                ["last_seen_at"] = evt.LegLastSeenAt?.ToString("O"),
                ["departure"] = evt.LegDepartureAirport,
                ["arrival"] = evt.LegArrivalAirport
            },
            ["route"] = Route(outputs.GetValueOrDefault(ToolNames.GetRoute)),
            ["trail"] = Trail(outputs.GetValueOrDefault(ToolNames.GetTrail)),
            ["nearest_airports"] = Nearest(outputs.GetValueOrDefault(ToolNames.NearestAirports)),
            ["weather"] = Weather(outputs.GetValueOrDefault(ToolNames.GetMetar))
        };

        return details.ToJsonString();
    }

    private static string Error(string message) => JsonSerializer.Serialize(new { error = message });

    private static string? EventId(string argumentsJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("event_id", out var id)
                   && id.ValueKind == JsonValueKind.String
                ? id.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonObject? Position(double? lat, double? lon, double? alt) =>
        lat is null || lon is null
            ? null
            : new JsonObject
            {
                ["lat"] = Math.Round(lat.Value, 4),
                ["lon"] = Math.Round(lon.Value, 4),
                ["alt_m"] = alt is null ? null : Math.Round(alt.Value)
            };

    private static Dictionary<string, string> ToolOutputs(string? traceJson)
    {
        var outputs = new Dictionary<string, string>();
        if (Parse(traceJson) is JsonObject trace && trace["tool_outputs"] is JsonObject tools)
        {
            foreach (var (name, value) in tools)
            {
                if (value is JsonValue v && v.TryGetValue<string>(out var text))
                    outputs[name] = text;
            }
        }

        return outputs;
    }

    private static JsonNode? Route(string? output)
    {
        if (Parse(output) is not JsonObject route
            || route["origin"] is not JsonObject origin
            || route["destination"] is not JsonObject destination)
            return null;

        return new JsonObject
        {
            ["origin"] = origin["icao"]?.DeepClone(),
            ["origin_name"] = origin["name"]?.DeepClone(),
            ["destination"] = destination["icao"]?.DeepClone(),
            ["destination_name"] = destination["name"]?.DeepClone()
        };
    }

    private static JsonNode? Trail(string? output)
    {
        if (Parse(output) is not JsonObject trail || trail["points"] is not JsonArray points || points.Count == 0)
            return null;

        var step = Math.Max(1, (int)Math.Ceiling(points.Count / (double)TrailSamples));
        var picked = Enumerable.Range(0, points.Count).Where(i => i % step == 0).ToList();
        if (picked[^1] != points.Count - 1)
            picked.Add(points.Count - 1);

        var sampled = new JsonArray();
        foreach (var i in picked)
        {
            if (points[i] is JsonArray row && row.Count >= 4)
                sampled.Add(new JsonArray(row[0]?.DeepClone(), row[1]?.DeepClone(), row[2]?.DeepClone(), row[3]?.DeepClone()));
        }

        return new JsonObject
        {
            ["point_count"] = points.Count,
            ["columns"] = new JsonArray("unix_ts", "lon", "lat", "alt_m"),
            ["points"] = sampled
        };
    }

    private static JsonNode? Nearest(string? output)
    {
        if (Parse(output) is not JsonArray airports)
            return null;

        var nearest = new JsonArray();
        foreach (var airport in airports.Take(NearestAirports).OfType<JsonObject>())
        {
            nearest.Add(new JsonObject
            {
                ["icao"] = airport["icao"]?.DeepClone(),
                ["name"] = airport["name"]?.DeepClone(),
                ["distance_km"] = airport["distance_km"]?.DeepClone(),
                ["bearing_deg"] = airport["bearing_deg"]?.DeepClone()
            });
        }

        return nearest;
    }

    private static JsonNode? Weather(string? output)
    {
        if (Parse(output) is not JsonObject metar || metar["raw"] is null)
            return null;

        return new JsonObject
        {
            ["station"] = metar["station"]?.DeepClone(),
            ["raw"] = metar["raw"]?.DeepClone(),
            ["report_time"] = metar["report_time"]?.DeepClone()
        };
    }

    private static JsonNode? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
