import { useEffect, useState } from 'react'
import { api } from '@/lib/api'

// SeatUpdatesController writes `JsonSerializer.Serialize(message)` directly
// (not through MVC's configured JSON options), so this comes over the wire
// PascalCase -- {"TicketId":"...","Status":"Reserved"} -- unlike every other
// response in this app, which is camelCase via the MVC pipeline.
interface RawSeatUpdate {
  TicketId: string
  Status: string
}

export type LiveSeatStatus = 'Available' | 'Reserved' | 'Booked'

// One connection per event detail page view -- reconnects automatically if
// eventId changes, and closes on unmount so a left-open tab doesn't keep a
// dangling SSE connection to Booking Service.
export function useSeatUpdates(eventId: string | undefined) {
  const [statuses, setStatuses] = useState<Record<string, LiveSeatStatus>>({})

  useEffect(() => {
    if (!eventId) return
    setStatuses({})

    const source = new EventSource(api.seatUpdatesUrl(eventId))
    source.onmessage = (event) => {
      try {
        const data = JSON.parse(event.data) as RawSeatUpdate
        setStatuses((current) => ({ ...current, [data.TicketId]: data.Status as LiveSeatStatus }))
      } catch {
        // Ignore a malformed message rather than tearing down the stream.
      }
    }

    return () => source.close()
  }, [eventId])

  return statuses
}
