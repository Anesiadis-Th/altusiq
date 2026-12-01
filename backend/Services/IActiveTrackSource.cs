using AltusIQ.Api.Models.Dtos;

namespace AltusIQ.Api.Services;

public interface IActiveTrackSource
{
    Task<FlightTrackDto?> GetActiveTrackAsync(string icao24, CancellationToken ct);
}
