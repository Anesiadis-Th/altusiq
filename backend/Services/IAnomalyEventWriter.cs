using AltusIQ.Api.Models;

namespace AltusIQ.Api.Services;

/// <summary>Upsert: the id is deterministic, so a retried write lands on the same row.</summary>
public interface IAnomalyEventWriter
{
    Task UpsertAsync(AnomalyEvent anomalyEvent, CancellationToken ct);
}
