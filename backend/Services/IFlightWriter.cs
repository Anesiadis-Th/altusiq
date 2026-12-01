using AltusIQ.Api.Models;

namespace AltusIQ.Api.Services;

public interface IFlightWriter
{
    Task WriteAsync(IReadOnlyList<Flight> flights, CancellationToken ct);
}
