using System.Threading.Channels;

namespace AltusIQ.Api.Investigation;

public interface IInvestigationQueue
{
    void Enqueue(Guid eventId);
    ChannelReader<Guid> Reader { get; }
}

public sealed class InvestigationQueue : IInvestigationQueue
{
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>(
        new UnboundedChannelOptions { SingleReader = true });

    public void Enqueue(Guid eventId) => _channel.Writer.TryWrite(eventId);

    public ChannelReader<Guid> Reader => _channel.Reader;
}
