using AltusIQ.Api.Models;

namespace AltusIQ.Api.Investigation;

public interface IAnomalyEventStore
{
    Task<AnomalyEvent?> GetAsync(Guid id, CancellationToken ct);
    Task SaveInvestigationAsync(Guid id, InvestigationResult result, CancellationToken ct);

    /// <summary>Open or pending events left by an earlier process, for the startup sweep.</summary>
    Task<IReadOnlyList<AnomalyEvent>> GetUnfinishedAsync(DateTime createdBefore, CancellationToken ct);

    /// <summary>No-op when the event is already closed.</summary>
    Task CloseOrphanAsync(Guid id, DateTime closedAt, CancellationToken ct);
}
