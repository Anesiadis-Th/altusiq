using AltusIQ.Api.Data;
using AltusIQ.Api.Models;

namespace AltusIQ.Api.Services;

public class EfAnomalyEventWriter : IAnomalyEventWriter
{
    private readonly IServiceScopeFactory _scopeFactory;

    public EfAnomalyEventWriter(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task UpsertAsync(AnomalyEvent anomalyEvent, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AltusIqDbContext>();

        var existing = await db.AnomalyEvents.FindAsync([anomalyEvent.Id], ct);

        if (existing is null)
        {
            db.AnomalyEvents.Add(anomalyEvent);
        }
        else
        {
            // Detector-owned columns only; the investigator writes the rest of the row.
            existing.Callsign = anomalyEvent.Callsign;
            existing.LastSeenAt = anomalyEvent.LastSeenAt;
            existing.ClosedAt = anomalyEvent.ClosedAt;
            existing.Status = anomalyEvent.Status;
            existing.LastLongitude = anomalyEvent.LastLongitude;
            existing.LastLatitude = anomalyEvent.LastLatitude;
            existing.LastAltitude = anomalyEvent.LastAltitude;
            existing.EvidenceJson = anomalyEvent.EvidenceJson;
        }

        await db.SaveChangesAsync(ct);
    }
}
