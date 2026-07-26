import { Link } from 'react-router-dom'
import { useQuery } from '@tanstack/react-query'
import { RefreshCw } from 'lucide-react'
import { useAuth } from '@/context/AuthContext'
import { api } from '@/lib/api'
import { BookingCard } from '@/components/BookingCard'
import { Button } from '@/components/ui/button'
import { Skeleton } from '@/components/ui/skeleton'

export default function BookingsPage() {
  const { user } = useAuth()

  const {
    data: bookings,
    isLoading,
    isError,
    isFetching,
    refetch,
  } = useQuery({
    queryKey: ['bookings', user?.userId],
    // GET /bookings only returns ticket/event ids, not names -- enrich with
    // a real GET /events/{id} per distinct event, same join a real client
    // would do rather than Booking Service duplicating Event Service's data.
    queryFn: async () => {
      const results = await api.getBookings(user!.token)
      const eventIds = [...new Set(results.flatMap((b) => b.tickets.map((t) => t.eventId)))]
      const events = await Promise.all(eventIds.map((id) => api.getEvent(id)))
      const nameById = new Map(events.map((e) => [e.id, e.name]))
      return results.map((b) => ({
        ...b,
        eventNames: [...new Set(b.tickets.map((t) => nameById.get(t.eventId) ?? 'Unknown event'))].join(
          ', ',
        ),
      }))
    },
    enabled: !!user,
  })

  if (!user) {
    return (
      <p className="text-sm text-muted-foreground">
        <Link to="/auth" className="text-foreground underline underline-offset-4">
          Log in
        </Link>{' '}
        to see your bookings.
      </p>
    )
  }

  return (
    <div className="flex flex-col gap-6">
      <div className="flex items-center justify-between">
        <div>
          <h1 className="font-heading text-2xl font-semibold tracking-tight">My Bookings</h1>
          <p className="text-sm text-muted-foreground">Fetched live from Booking Service.</p>
        </div>
        <Button variant="outline" size="sm" onClick={() => refetch()} disabled={isFetching}>
          <RefreshCw className={`size-4 ${isFetching ? 'animate-spin' : ''}`} />
          Refresh
        </Button>
      </div>

      {isLoading && (
        <div className="flex flex-col gap-3">
          <Skeleton className="h-20 w-full" />
          <Skeleton className="h-20 w-full" />
        </div>
      )}

      {isError && <p className="text-sm text-destructive">Couldn't load your bookings.</p>}

      {bookings && bookings.length === 0 && (
        <p className="text-sm text-muted-foreground">
          No reservations yet -- reserve a ticket from an event page to see it here.
        </p>
      )}

      {bookings && bookings.length > 0 && (
        <div className="flex flex-col gap-3">
          {bookings.map((booking) => (
            <BookingCard
              key={booking.id}
              bookingId={booking.id}
              eventName={booking.eventNames}
              ticketCount={booking.tickets.length}
              status={booking.status}
            />
          ))}
        </div>
      )}
    </div>
  )
}
