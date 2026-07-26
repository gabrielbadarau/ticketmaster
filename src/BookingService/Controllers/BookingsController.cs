using BookingService.Data;
using BookingService.Dtos;
using BookingService.Extensions;
using BookingService.Models;
using BookingService.RealTime;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;
using Stripe;

namespace BookingService.Controllers;

[ApiController]
[Route("[controller]")]
[Authorize]
public class BookingsController(
    BookingDbContext db,
    IConnectionMultiplexer redis,
    PaymentIntentService payments,
    SeatUpdatePublisher seatUpdates) : ControllerBase
{
    private static readonly TimeSpan LockTtl = TimeSpan.FromMinutes(10);

    // Ticket carries EventId/Price but not the event's name/venue -- that's
    // Event Service's data, deliberately not duplicated here beyond what
    // Reserve/Pay already need. A caller wanting a nicer display joins these
    // ids against GET /events/{id} itself, same as the frontend does.
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<BookingSummaryResponse>>> GetMine()
    {
        var userId = User.GetUserId();

        var bookings = await db.Bookings
            .Where(b => b.UserId == userId)
            .OrderByDescending(b => b.CreatedAt)
            .Include(b => b.BookingTickets)
            .ToListAsync();

        var ticketIds = bookings.SelectMany(b => b.BookingTickets.Select(bt => bt.TicketId)).ToList();
        var tickets = await db.Tickets
            .Where(t => ticketIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id);

        return bookings.Select(b => new BookingSummaryResponse(
                b.Id,
                b.Status,
                b.TotalPrice,
                b.CreatedAt,
                b.BookingTickets.Select(bt =>
                {
                    var ticket = tickets[bt.TicketId];
                    return new BookingTicketSummary(bt.TicketId, ticket.EventId, ticket.Price);
                }).ToList()))
            .ToList();
    }

    [HttpPost("reserve")]
    public async Task<ActionResult<ReserveBookingResponse>> Reserve(ReserveBookingRequest request)
    {
        if (request.TicketIds.Length == 0)
        {
            return BadRequest("At least one ticket id is required.");
        }

        var userId = User.GetUserId();
        var redisDb = redis.GetDatabase();
        var acquiredLockKeys = new List<string>();

        foreach (var ticketId in request.TicketIds)
        {
            var lockKey = $"ticket-lock:{ticketId}";
            var acquired = await redisDb.StringSetAsync(
                lockKey, userId.ToString(), LockTtl, When.NotExists);

            if (!acquired)
            {
                await ReleaseLocksAsync(redisDb, acquiredLockKeys);
                return Conflict($"Ticket {ticketId} is currently locked by another booking attempt.");
            }

            acquiredLockKeys.Add(lockKey);
        }

        var tickets = await db.Tickets
            .Where(t => request.TicketIds.Contains(t.Id))
            .ToListAsync();

        if (tickets.Count != request.TicketIds.Length || tickets.Any(t => t.Status == TicketStatus.Booked))
        {
            await ReleaseLocksAsync(redisDb, acquiredLockKeys);
            return Conflict("One or more tickets are unavailable.");
        }

        // Most events never call /queue/{eventId}/enable, so this check is a
        // no-op for them. Only events with the virtual waiting queue turned on
        // require the reserving user to have been admitted from it first.
        foreach (var eventId in tickets.Select(t => t.EventId).Distinct())
        {
            var queueEnabled = await redisDb.SetContainsAsync("queue-enabled-events", eventId.ToString());
            if (!queueEnabled)
            {
                continue;
            }

            var admitted = await redisDb.KeyExistsAsync($"admitted:{eventId}:{userId}");
            if (!admitted)
            {
                await ReleaseLocksAsync(redisDb, acquiredLockKeys);
                return StatusCode(403, $"Join the queue for event {eventId} and wait to be admitted before booking.");
            }
        }

        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Status = BookingStatus.InProgress,
            TotalPrice = tickets.Sum(t => t.Price),
            BookingTickets = request.TicketIds.Select(id => new BookingTicket { TicketId = id }).ToList()
        };

        db.Bookings.Add(booking);
        await db.SaveChangesAsync();

        foreach (var ticket in tickets)
        {
            seatUpdates.Publish(ticket.EventId, ticket.Id, "Reserved");
        }

        return new ReserveBookingResponse(booking.Id);
    }

    // Stands in for what a real frontend would do with Stripe.js/Elements:
    // collect card details, then confirm the payment client-side. We have no
    // frontend yet, so this creates AND confirms the PaymentIntent server-side
    // in one call, using Stripe's dedicated always-succeeds test card token.
    // The response here is purely informational — the webhook below is the
    // actual source of truth that flips the booking to Confirmed.
    [HttpPost("{id:guid}/pay")]
    public async Task<ActionResult<PayBookingResponse>> Pay(Guid id)
    {
        var booking = await db.Bookings.FirstOrDefaultAsync(b => b.Id == id);

        if (booking is null)
        {
            return NotFound();
        }

        // Being authenticated only proves who you are, not that you're
        // allowed to pay for THIS booking -- without this check, anyone with
        // a valid token could pay for any booking just by guessing/knowing
        // its id.
        if (booking.UserId != User.GetUserId())
        {
            return Forbid();
        }

        if (booking.Status == BookingStatus.Confirmed)
        {
            return BadRequest("This booking is already confirmed.");
        }

        var paymentIntent = await payments.CreateAsync(new PaymentIntentCreateOptions
        {
            Amount = (long)(booking.TotalPrice * 100), // Stripe amounts are in cents, not dollars
            Currency = "usd",
            PaymentMethod = "pm_card_visa", // Stripe's built-in always-succeeds test card
            PaymentMethodTypes = ["card"],
            Confirm = true,
            Metadata = new Dictionary<string, string> { ["bookingId"] = booking.Id.ToString() }
        });

        return new PayBookingResponse(paymentIntent.Id, paymentIntent.Status);
    }

    private static async Task ReleaseLocksAsync(IDatabase redisDb, IEnumerable<string> lockKeys)
    {
        foreach (var key in lockKeys)
        {
            await redisDb.KeyDeleteAsync(key);
        }
    }
}
