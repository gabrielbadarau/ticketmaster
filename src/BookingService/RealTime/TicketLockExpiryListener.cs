using BookingService.Data;
using BookingService.Models;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;

namespace BookingService.RealTime;

// Reserve never touches Postgres -- a reservation is purely a Redis key
// (ticket-lock:{ticketId}) with a TTL. If the user never pays, that key just
// silently expires with nobody told, and anyone watching the SSE stream
// would keep seeing "Reserved" forever. This listens for Redis's own
// keyspace notification of that expiry (not something our own code
// triggers) and publishes "Available" so the seat map actually corrects
// itself. Manual deletes of the same key (a rollback, or the Stripe webhook
// after a real payment) fire a distinct "del" keyevent, not "expired" -- so
// this never fires for those cases, which is exactly what we want, since
// "Booked" (or nothing at all, for a rollback) is already the right message.
public class TicketLockExpiryListener(
    IConnectionMultiplexer redis,
    IServiceScopeFactory scopeFactory,
    SeatUpdatePublisher seatUpdates,
    ILogger<TicketLockExpiryListener> logger) : BackgroundService
{
    private const string LockKeyPrefix = "ticket-lock:";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var subscriber = redis.GetSubscriber();
        var channel = RedisChannel.KeyEvent(KeyNotificationType.Expired, 0);
        var queue = await subscriber.SubscribeAsync(channel);

        logger.LogInformation("Listening for expired ticket-lock keys via Redis keyspace notifications.");

        await foreach (var message in queue.WithCancellation(stoppingToken))
        {
            var expiredKey = message.Message.ToString();

            if (expiredKey is null || !expiredKey.StartsWith(LockKeyPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            if (!Guid.TryParse(expiredKey.AsSpan(LockKeyPrefix.Length), out var ticketId))
            {
                continue;
            }

            await HandleExpiredLockAsync(ticketId, stoppingToken);
        }
    }

    private async Task HandleExpiredLockAsync(Guid ticketId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BookingDbContext>();

        var ticket = await db.Tickets.AsNoTracking().FirstOrDefaultAsync(t => t.Id == ticketId, ct);

        if (ticket is null || ticket.Status == TicketStatus.Booked)
        {
            // Booked (or gone) in the meantime -- don't announce "Available"
            // for a ticket that isn't actually available.
            return;
        }

        seatUpdates.Publish(ticket.EventId, ticket.Id, "Available");
        logger.LogInformation("Ticket-lock for {TicketId} expired; published Available.", ticketId);
    }
}
