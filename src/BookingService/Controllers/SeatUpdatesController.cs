using System.Text.Json;
using BookingService.RealTime;
using Microsoft.AspNetCore.Mvc;

namespace BookingService.Controllers;

// Deliberately anonymous, no [Authorize] -- watching an event's live ticket
// status is a read-only view, the same category as Event Service's fully
// public search/browse endpoints, not a mutating action that needs a caller
// identity.
[ApiController]
[Route("seat-updates")]
public class SeatUpdatesController(SeatUpdatePublisher publisher) : ControllerBase
{
    [HttpGet("{eventId:guid}")]
    public async Task Stream(Guid eventId, CancellationToken ct)
    {
        Response.Headers.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";

        var (subscriberId, reader) = publisher.Subscribe(eventId);
        try
        {
            await foreach (var message in reader.ReadAllAsync(ct))
            {
                await Response.WriteAsync($"data: {JsonSerializer.Serialize(message)}\n\n", ct);
                await Response.Body.FlushAsync(ct);
            }
        }
        finally
        {
            publisher.Unsubscribe(eventId, subscriberId);
        }
    }
}
