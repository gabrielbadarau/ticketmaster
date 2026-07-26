import { useState } from 'react'
import { Link, useParams } from 'react-router-dom'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { toast } from 'sonner'
import { api, ApiError, BookingStatus, TicketStatus, type TicketResponse } from '@/lib/api'
import { useAuth } from '@/context/AuthContext'
import { useSeatUpdates, type LiveSeatStatus } from '@/lib/useSeatUpdates'
import { BookingCard } from '@/components/BookingCard'
import { QueuePanel } from '@/components/QueuePanel'
import { Badge } from '@/components/ui/badge'
import { Card, CardContent } from '@/components/ui/card'
import { Skeleton } from '@/components/ui/skeleton'
import { Separator } from '@/components/ui/separator'
import { Checkbox } from '@/components/ui/checkbox'
import { Button } from '@/components/ui/button'

interface JustReserved {
  bookingId: string
  ticketCount: number
}

// Merges the ticket's last-fetched status with anything the SSE stream has
// said since -- reserve/pay never touch Ticket.Status in Postgres (see
// CLAUDE.md), so "Reserved" only ever exists as this live, in-memory state,
// never in the REST response itself.
function resolveStatus(ticket: TicketResponse, live: Record<string, LiveSeatStatus>): LiveSeatStatus {
  return live[ticket.id] ?? (ticket.status === TicketStatus.Available ? 'Available' : 'Booked')
}

export function statusBadgeClass(status: LiveSeatStatus) {
  switch (status) {
    case 'Available':
      return 'border-transparent bg-emerald-500/10 text-emerald-600 dark:text-emerald-400'
    case 'Reserved':
      return 'border-transparent bg-amber-500/10 text-amber-600 dark:text-amber-400'
    case 'Booked':
      return 'border-transparent bg-muted text-muted-foreground'
  }
}

export default function EventDetailPage() {
  const { id } = useParams<{ id: string }>()
  const { user } = useAuth()
  const queryClient = useQueryClient()
  const [selected, setSelected] = useState<Set<string>>(new Set())
  const [justReserved, setJustReserved] = useState<JustReserved | null>(null)
  const liveStatuses = useSeatUpdates(id)

  const {
    data: event,
    isLoading,
    isError,
  } = useQuery({
    queryKey: ['event', id],
    queryFn: () => api.getEvent(id!),
    enabled: !!id,
  })

  const reserveMutation = useMutation({
    mutationFn: () => api.reserve(Array.from(selected), user!.token),
    onSuccess: (data) => {
      setJustReserved({ bookingId: data.bookingId, ticketCount: selected.size })
      setSelected(new Set())
      toast.success('Tickets reserved -- pay within 10 minutes or the lock expires')
      // My Bookings fetches from the server now (see BookingsPage) -- make
      // sure it doesn't show stale data if the user navigates there next.
      queryClient.invalidateQueries({ queryKey: ['bookings', user!.userId] })
    },
    onError: (err) => toast.error(err instanceof ApiError ? err.message : 'Reserve failed'),
  })

  if (isLoading) {
    return (
      <div className="flex flex-col gap-4">
        <Skeleton className="h-10 w-2/3" />
        <Skeleton className="h-24 w-full" />
        <Skeleton className="h-64 w-full" />
      </div>
    )
  }

  if (isError || !event) {
    return <p className="text-sm text-destructive">Couldn't load this event -- it may not exist.</p>
  }

  const toggle = (ticketId: string, checked: boolean) => {
    setSelected((current) => {
      const next = new Set(current)
      if (checked) next.add(ticketId)
      else next.delete(ticketId)
      return next
    })
  }

  return (
    <div className="flex flex-col gap-6">
      <div>
        <Link to="/events" className="text-sm text-muted-foreground hover:text-foreground">
          ← Back to events
        </Link>
        <h1 className="font-heading mt-1 text-2xl font-semibold tracking-tight">{event.name}</h1>
        {event.description && <p className="mt-1 text-sm text-muted-foreground">{event.description}</p>}
      </div>

      <Card>
        <CardContent className="grid grid-cols-1 gap-4 text-sm sm:grid-cols-3">
          <div>
            <div className="text-muted-foreground">Date</div>
            <div className="font-medium">
              {new Date(event.date).toLocaleString(undefined, {
                dateStyle: 'medium',
                timeStyle: 'short',
              })}
            </div>
          </div>
          <div>
            <div className="text-muted-foreground">Venue</div>
            <div className="font-medium">{event.venue.name}</div>
            <div className="text-muted-foreground">{event.venue.address}</div>
          </div>
          <div>
            <div className="text-muted-foreground">Performer</div>
            <div className="font-medium">{event.performer.name}</div>
            <div className="text-muted-foreground">{event.performer.type}</div>
          </div>
        </CardContent>
      </Card>

      {justReserved && (
        <div>
          <h2 className="font-heading mb-3 text-lg font-medium">Just reserved</h2>
          <BookingCard
            bookingId={justReserved.bookingId}
            eventName={event.name}
            ticketCount={justReserved.ticketCount}
            status={BookingStatus.InProgress}
          />
        </div>
      )}

      <div>
        <div className="mb-3 flex items-center justify-between">
          <div className="flex items-center gap-2">
            <h2 className="font-heading text-lg font-medium">Tickets</h2>
            <span className="flex items-center gap-1 text-xs text-muted-foreground">
              <span className="size-1.5 animate-pulse rounded-full bg-emerald-500" />
              Live
            </span>
          </div>
          {!user && (
            <Link to="/auth" className="text-sm text-muted-foreground hover:text-foreground">
              Log in to reserve tickets
            </Link>
          )}
        </div>
        <Card>
          <CardContent className="flex flex-col">
            {event.tickets.map((ticket, i) => {
              const status = resolveStatus(ticket, liveStatuses)
              const isAvailable = status === 'Available'
              return (
                <div key={ticket.id}>
                  {i > 0 && <Separator />}
                  <div className="flex items-center justify-between py-3">
                    <div className="flex items-center gap-3">
                      {user && (
                        <Checkbox
                          disabled={!isAvailable}
                          checked={selected.has(ticket.id)}
                          onCheckedChange={(checked) => toggle(ticket.id, checked)}
                        />
                      )}
                      <div>
                        <div className="font-medium">Seat {ticket.seat}</div>
                        <div className="text-sm text-muted-foreground">${ticket.price.toFixed(2)}</div>
                      </div>
                    </div>
                    <Badge className={statusBadgeClass(status)}>{status}</Badge>
                  </div>
                </div>
              )
            })}
          </CardContent>
        </Card>

        {user && (
          <div className="mt-4 flex justify-end">
            <Button
              disabled={selected.size === 0 || reserveMutation.isPending}
              onClick={() => reserveMutation.mutate()}
            >
              {reserveMutation.isPending
                ? 'Reserving…'
                : `Reserve ${selected.size > 0 ? `(${selected.size})` : ''}`}
            </Button>
          </div>
        )}
      </div>

      <QueuePanel eventId={event.id} />
    </div>
  )
}
