import { useState } from 'react'
import { Link } from 'react-router-dom'
import { useQuery } from '@tanstack/react-query'
import { api } from '@/lib/api'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Card, CardHeader, CardTitle, CardDescription, CardContent } from '@/components/ui/card'
import { Skeleton } from '@/components/ui/skeleton'

const PAGE_SIZE = 9

export default function EventsPage() {
  const [keyword, setKeyword] = useState('')
  const [start, setStart] = useState('')
  const [end, setEnd] = useState('')
  const [page, setPage] = useState(1)

  // Deliberately submit-triggered, not search-as-you-type: the Gateway's dev
  // rate limit is 5 requests / 10s per IP, which a keystroke-per-request
  // search would blow through almost instantly.
  const [appliedFilters, setAppliedFilters] = useState({ keyword: '', start: '', end: '' })

  const { data, isLoading, isError, isFetching } = useQuery({
    queryKey: ['events', appliedFilters, page],
    queryFn: () =>
      api.searchEvents({
        keyword: appliedFilters.keyword || undefined,
        start: appliedFilters.start || undefined,
        end: appliedFilters.end || undefined,
        page,
        pageSize: PAGE_SIZE,
      }),
  })

  const handleSearch = (e: React.FormEvent) => {
    e.preventDefault()
    setPage(1)
    setAppliedFilters({ keyword, start, end })
  }

  const events = data ?? []
  const hasNextPage = events.length === PAGE_SIZE

  return (
    <div className="flex flex-col gap-6">
      <div>
        <h1 className="font-heading text-2xl font-semibold tracking-tight">Events</h1>
        <p className="text-sm text-muted-foreground">
          Backed by Elasticsearch -- search matches name, description, venue, and performer.
        </p>
      </div>

      <form onSubmit={handleSearch} className="flex flex-wrap items-end gap-3">
        <div className="flex flex-1 min-w-48 flex-col gap-2">
          <Label htmlFor="keyword">Keyword</Label>
          <Input
            id="keyword"
            placeholder="e.g. eras, jazz, arena…"
            value={keyword}
            onChange={(e) => setKeyword(e.target.value)}
          />
        </div>
        <div className="flex flex-col gap-2">
          <Label htmlFor="start">From</Label>
          <Input id="start" type="date" value={start} onChange={(e) => setStart(e.target.value)} />
        </div>
        <div className="flex flex-col gap-2">
          <Label htmlFor="end">To</Label>
          <Input id="end" type="date" value={end} onChange={(e) => setEnd(e.target.value)} />
        </div>
        <Button type="submit" disabled={isFetching}>
          {isFetching ? 'Searching…' : 'Search'}
        </Button>
      </form>

      {isLoading && (
        <div className="grid grid-cols-1 gap-4 sm:grid-cols-2 lg:grid-cols-3">
          {Array.from({ length: 6 }).map((_, i) => (
            <Skeleton key={i} className="h-36 rounded-xl" />
          ))}
        </div>
      )}

      {isError && <p className="text-sm text-destructive">Couldn't load events. Is the Gateway running?</p>}

      {!isLoading && !isError && events.length === 0 && (
        <p className="text-sm text-muted-foreground">No events match those filters.</p>
      )}

      <div className="grid grid-cols-1 gap-4 sm:grid-cols-2 lg:grid-cols-3">
        {events.map((event) => (
          <Link key={event.id} to={`/events/${event.id}`}>
            <Card className="h-full transition-shadow hover:shadow-md">
              <CardHeader>
                <CardTitle>{event.name}</CardTitle>
                <CardDescription>
                  {new Date(event.date).toLocaleDateString(undefined, {
                    weekday: 'short',
                    month: 'short',
                    day: 'numeric',
                    year: 'numeric',
                  })}
                </CardDescription>
              </CardHeader>
              <CardContent className="flex flex-col gap-1 text-sm text-muted-foreground">
                <span>{event.venue.name}</span>
                <span>{event.performer.name}</span>
              </CardContent>
            </Card>
          </Link>
        ))}
      </div>

      {events.length > 0 && (
        <div className="flex items-center justify-center gap-3">
          <Button variant="outline" size="sm" disabled={page <= 1} onClick={() => setPage((p) => p - 1)}>
            Previous
          </Button>
          <span className="text-sm text-muted-foreground">Page {page}</span>
          <Button variant="outline" size="sm" disabled={!hasNextPage} onClick={() => setPage((p) => p + 1)}>
            Next
          </Button>
        </div>
      )}
    </div>
  )
}
