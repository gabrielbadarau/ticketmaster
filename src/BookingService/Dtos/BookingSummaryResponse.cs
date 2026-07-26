using BookingService.Models;

namespace BookingService.Dtos;

public record BookingTicketSummary(Guid TicketId, Guid EventId, decimal Price);

public record BookingSummaryResponse(
    Guid Id,
    BookingStatus Status,
    decimal TotalPrice,
    DateTime CreatedAt,
    IReadOnlyList<BookingTicketSummary> Tickets);
