using System.Net;
using AltusIQ.Api.Services;

namespace AltusIQ.Api.Tests.Fakes;

/// <summary>Scripted steps answer calls in order; after that, Default answers.</summary>
internal sealed class FakeOpenSkyFlightsClient : IOpenSkyFlightsClient
{
    private readonly Queue<Func<IReadOnlyList<OpenSkyFlightInfo>>> _script = new();
    private readonly TimeProvider _clock;

    public FakeOpenSkyFlightsClient(TimeProvider clock) => _clock = clock;

    public List<DateTimeOffset> CallTimes { get; } = [];
    public IReadOnlyList<OpenSkyFlightInfo> Default { get; set; } = [];

    public FakeOpenSkyFlightsClient Then(Func<IReadOnlyList<OpenSkyFlightInfo>> step)
    {
        _script.Enqueue(step);
        return this;
    }

    public FakeOpenSkyFlightsClient ThenLegs(params OpenSkyFlightInfo[] legs) => Then(() => legs);
    public FakeOpenSkyFlightsClient ThenThrow(Exception ex) => Then(() => throw ex);
    public FakeOpenSkyFlightsClient ThenStatus(HttpStatusCode status) =>
        ThenThrow(new HttpRequestException($"scripted {(int)status}", null, status));

    public Task<IReadOnlyList<OpenSkyFlightInfo>> GetAllFlightsAsync(
        long beginUnix, long endUnix, CancellationToken cancellationToken = default)
    {
        CallTimes.Add(_clock.GetUtcNow());
        var step = _script.Count > 0 ? _script.Dequeue() : () => Default;

        try
        {
            return Task.FromResult(step());
        }
        catch (Exception ex)
        {
            return Task.FromException<IReadOnlyList<OpenSkyFlightInfo>>(ex);
        }
    }
}
