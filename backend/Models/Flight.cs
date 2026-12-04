using NetTopologySuite.Geometries;

namespace AltusIQ.Api.Models;

public class Flight
{
    /// <summary>OpenSky gives airfields without an ICAO code longer identifiers, such as "SE-0123".</summary>
    public const int AirportCodeMaxLength = 16;

    public Guid Id { get; set; }
    public required string Icao24 { get; set; }
    public string? Callsign { get; set; }
    public string? OriginCountry { get; set; }
    public DateTime OpenedAt { get; set; }
    public DateTime? ClosedAt { get; set; }
    public Point? LastPosition { get; set; }
    public double? LastAltitude { get; set; }
    public double? MaxAltitude { get; set; }
    public List<TrackPoint> TrackPoints { get; set; } = [];
    public string? DepartureAirport { get; set; }
    public string? ArrivalAirport { get; set; }
    public DateTime? EnrichedAt { get; set; }
    public int EnrichmentAttempts { get; set; }
}