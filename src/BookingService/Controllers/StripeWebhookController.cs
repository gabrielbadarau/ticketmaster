using BookingService.Data;
using BookingService.Models;
using BookingService.RealTime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;
using Stripe;

namespace BookingService.Controllers;

[ApiController]
[Route("webhooks/stripe")]
public class StripeWebhookController(
    BookingDbContext db,
    IConnectionMultiplexer redis,
    IConfiguration config,
    SeatUpdatePublisher seatUpdates) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Handle()
    {
        using var reader = new StreamReader(Request.Body);
        var json = await reader.ReadToEndAsync();

        Event stripeEvent;
        try
        {
            stripeEvent = EventUtility.ConstructEvent(
                json,
                Request.Headers["Stripe-Signature"],
                config["Stripe:WebhookSecret"],
                throwOnApiVersionMismatch: false);
        }
        catch (StripeException)
        {
            return BadRequest("Invalid Stripe signature.");
        }

        if (stripeEvent.Type != "payment_intent.succeeded")
        {
            // We don't care about other event types, but Stripe expects a 2xx
            // response regardless, or it will keep retrying delivery.
            return Ok();
        }

        var paymentIntent = (PaymentIntent)stripeEvent.Data.Object;

        if (!paymentIntent.Metadata.TryGetValue("bookingId", out var bookingIdText) ||
            !Guid.TryParse(bookingIdText, out var bookingId))
        {
            return Ok();
        }

        // Atomic claim: the WHERE clause + conditional update run as one statement
        // at the database level, so of two near-simultaneous deliveries for the
        // same event (Stripe's "at least once" semantics, or any other duplicate
        // delivery), only the one that actually flips InProgress -> Confirmed gets
        // claimedRows == 1; the other sees 0 and stops here. A plain "read Status,
        // check it, then write" (the previous version of this code) can't
        // guarantee that — both requests can read InProgress before either
        // commits, and both proceed to double-process the same payment.
        var claimedRows = await db.Bookings
            .Where(b => b.Id == bookingId && b.Status != BookingStatus.Confirmed)
            .ExecuteUpdateAsync(setters => setters.SetProperty(b => b.Status, BookingStatus.Confirmed));

        if (claimedRows == 0)
        {
            // Already handled by a concurrent/duplicate delivery, or refers to a
            // booking we don't know about — either way, nothing left to do.
            return Ok();
        }

        var booking = await db.Bookings.AsNoTracking().FirstAsync(b => b.Id == bookingId);

        var ticketIds = await db.BookingTickets
            .Where(bt => bt.BookingId == booking.Id)
            .Select(bt => bt.TicketId)
            .ToListAsync();

        var tickets = await db.Tickets
            .Where(t => ticketIds.Contains(t.Id))
            .ToListAsync();

        foreach (var ticket in tickets)
        {
            ticket.Status = TicketStatus.Booked;
            ticket.UserId = booking.UserId;
        }

        await db.SaveChangesAsync();

        foreach (var ticket in tickets)
        {
            seatUpdates.Publish(ticket.EventId, ticket.Id, "Booked");
        }

        var redisDb = redis.GetDatabase();
        foreach (var ticketId in ticketIds)
        {
            await redisDb.KeyDeleteAsync($"ticket-lock:{ticketId}");
        }

        return Ok();
    }
}
