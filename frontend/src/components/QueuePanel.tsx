import { useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import { toast } from 'sonner'
import { api, ApiError } from '@/lib/api'
import { useAuth } from '@/context/AuthContext'
import { Card, CardContent } from '@/components/ui/card'
import { Button } from '@/components/ui/button'
import { Badge } from '@/components/ui/badge'

function errorMessage(err: unknown, fallback: string) {
  return err instanceof ApiError ? err.message : fallback
}

// Most events never turn this on (Reserve skips the admission check entirely
// for them) -- this panel stands in for the spec's "admin-enabled" framing,
// since there's no real admin/auth role system yet to gate "Enable" behind.
export function QueuePanel({ eventId }: { eventId: string }) {
  const { user } = useAuth()
  const [joined, setJoined] = useState(false)

  const enableMutation = useMutation({
    mutationFn: () => api.enableQueue(eventId, user!.token),
    onSuccess: () => toast.success('Queue enabled for this event'),
    onError: (err) => toast.error(errorMessage(err, 'Enable failed')),
  })

  const joinMutation = useMutation({
    mutationFn: () => api.joinQueue(eventId, user!.token),
    onSuccess: (data) => {
      toast.success(`Joined the queue -- position ${data.position} of ${data.queueSize}`)
      setJoined(true)
    },
    onError: (err) => toast.error(errorMessage(err, 'Join failed')),
  })

  const statusQuery = useQuery({
    queryKey: ['queue-status', eventId, user?.userId],
    queryFn: () => api.queueStatus(eventId, user!.token),
    enabled: joined && !!user,
    // Stop polling once admitted -- there's nothing left to wait for.
    refetchInterval: (query) => (query.state.data?.admitted ? false : 3000),
  })

  if (!user) return null

  return (
    <div>
      <h2 className="font-heading mb-3 text-lg font-medium">Waiting Queue</h2>
      <Card>
        <CardContent className="flex flex-col gap-4">
          <p className="text-sm text-muted-foreground">
            Most events skip this entirely -- it only matters if "Enable" below has been called for
            this specific event, or if Reserve just told you to join.
          </p>
          <div className="flex flex-wrap gap-2">
            <Button
              variant="outline"
              size="sm"
              disabled={enableMutation.isPending}
              onClick={() => enableMutation.mutate()}
            >
              {enableMutation.isPending ? 'Enabling…' : 'Enable queue for this event'}
            </Button>
            <Button size="sm" disabled={joinMutation.isPending} onClick={() => joinMutation.mutate()}>
              {joinMutation.isPending ? 'Joining…' : 'Join queue'}
            </Button>
          </div>

          {joined && statusQuery.data && (
            <div className="flex items-center gap-3">
              {statusQuery.data.admitted ? (
                <Badge className="border-transparent bg-emerald-500/10 text-emerald-600 dark:text-emerald-400">
                  Admitted -- you can reserve now
                </Badge>
              ) : (
                <Badge variant="secondary">
                  Position {statusQuery.data.position} of {statusQuery.data.queueSize}
                </Badge>
              )}
            </div>
          )}
        </CardContent>
      </Card>
    </div>
  )
}
