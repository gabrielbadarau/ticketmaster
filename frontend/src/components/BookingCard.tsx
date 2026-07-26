import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { toast } from 'sonner'
import { api, ApiError, BookingStatus } from '@/lib/api'
import { useAuth } from '@/context/AuthContext'
import { Card, CardContent } from '@/components/ui/card'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'

interface BookingCardProps {
  bookingId: string
  eventName: string
  ticketCount: number
  status: BookingStatus
}

// `status` is the real, authoritative field from GET /bookings -- it only
// ever flips to Confirmed once the Stripe webhook processes the payment,
// which can take a moment (or never happen at all without `stripe listen`
// running locally). `justPaid` is separate, purely local, session-only
// state: "this component successfully called Pay", not "the booking is
// actually confirmed" -- conflating the two would misrepresent the real
// async confirmation model this backend deliberately implements.
export function BookingCard({ bookingId, eventName, ticketCount, status }: BookingCardProps) {
  const { user } = useAuth()
  const queryClient = useQueryClient()
  const [justPaid, setJustPaid] = useState(false)

  const payMutation = useMutation({
    mutationFn: () => api.pay(bookingId, user!.token),
    onSuccess: () => {
      setJustPaid(true)
      toast.success(
        "Payment succeeded -- needs 'stripe listen' running locally for the webhook to actually confirm it",
      )
      queryClient.invalidateQueries({ queryKey: ['bookings', user!.userId] })
    },
    onError: (err) => toast.error(err instanceof ApiError ? err.message : 'Payment failed'),
  })

  const confirmed = status === BookingStatus.Confirmed

  return (
    <Card>
      <CardContent className="flex items-center justify-between py-4">
        <div>
          <div className="font-medium">{eventName}</div>
          <div className="text-sm text-muted-foreground">
            {ticketCount} ticket{ticketCount > 1 ? 's' : ''} -- booking {bookingId.slice(0, 8)}…
          </div>
        </div>
        {confirmed ? (
          <Badge className="border-transparent bg-emerald-500/10 text-emerald-600 dark:text-emerald-400">
            Paid
          </Badge>
        ) : justPaid ? (
          <Badge variant="secondary">Payment sent -- awaiting webhook</Badge>
        ) : (
          <Button size="sm" onClick={() => payMutation.mutate()} disabled={payMutation.isPending}>
            {payMutation.isPending ? 'Paying…' : 'Pay now'}
          </Button>
        )}
      </CardContent>
    </Card>
  )
}
