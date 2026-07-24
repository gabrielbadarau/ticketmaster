using System.Collections.Concurrent;
using System.Threading.Channels;

namespace BookingService.RealTime;

public record SeatUpdateMessage(Guid TicketId, string Status);

// In-memory pub/sub for the live seat-status SSE stream -- deliberately not
// Redis Pub/Sub or any external broker. Fine as long as Booking Service runs
// as a single instance (true for this project); a horizontally-scaled
// deployment would need a real message bus so a publish on one instance
// still reaches a subscriber whose SSE connection landed on a different
// instance -- this in-memory version only ever sees subscribers connected to
// itself.
public class SeatUpdatePublisher
{
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, Channel<SeatUpdateMessage>>> _subscribersByEvent = new();

    public (Guid SubscriberId, ChannelReader<SeatUpdateMessage> Reader) Subscribe(Guid eventId)
    {
        var subscriberId = Guid.NewGuid();
        var channel = Channel.CreateUnbounded<SeatUpdateMessage>();

        var subscribers = _subscribersByEvent.GetOrAdd(eventId, _ => new ConcurrentDictionary<Guid, Channel<SeatUpdateMessage>>());
        subscribers[subscriberId] = channel;

        return (subscriberId, channel.Reader);
    }

    public void Unsubscribe(Guid eventId, Guid subscriberId)
    {
        if (_subscribersByEvent.TryGetValue(eventId, out var subscribers))
        {
            subscribers.TryRemove(subscriberId, out _);
        }
    }

    // Fire-and-forget by design: if nobody's watching this event right now,
    // there's nothing to notify and that's not an error.
    public void Publish(Guid eventId, Guid ticketId, string status)
    {
        if (!_subscribersByEvent.TryGetValue(eventId, out var subscribers))
        {
            return;
        }

        var message = new SeatUpdateMessage(ticketId, status);
        foreach (var channel in subscribers.Values)
        {
            channel.Writer.TryWrite(message);
        }
    }
}
