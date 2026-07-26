// Every call goes through the API Gateway (never a service directly) --
// same convention the backend's own .http files follow, so this frontend
// actually exercises routing/CORS/rate-limiting instead of bypassing them.
const BASE_URL = import.meta.env.VITE_API_BASE_URL ?? 'http://localhost:5269'

export class ApiError extends Error {
  status: number
  constructor(status: number, message: string) {
    super(message)
    this.status = status
  }
}

function defaultMessageFor(status: number): string {
  switch (status) {
    case 401:
      return 'You need to be logged in to do that.'
    case 403:
      return "You don't have permission to do that."
    case 404:
      return 'Not found.'
    case 429:
      return 'Too many requests -- slow down a little.'
    default:
      return 'Something went wrong.'
  }
}

// Auth/Booking/Queue controllers return errors via Conflict("message"),
// Unauthorized("message"), BadRequest("message") -- ASP.NET serializes a
// bare string as a JSON string body. Forbid()/NotFound() (no args) have no
// body at all, so we fall back to a generic message for those.
async function request<T>(path: string, options: RequestInit = {}, token?: string): Promise<T> {
  const headers = new Headers(options.headers)
  if (options.body) headers.set('Content-Type', 'application/json')
  if (token) headers.set('Authorization', `Bearer ${token}`)

  const res = await fetch(`${BASE_URL}${path}`, { ...options, headers })

  const text = await res.text()
  let data: unknown = undefined
  if (text) {
    try {
      data = JSON.parse(text)
    } catch {
      data = text
    }
  }

  if (!res.ok) {
    const message = typeof data === 'string' ? data : defaultMessageFor(res.status)
    throw new ApiError(res.status, message)
  }

  return data as T
}

// ---- Auth ----

export interface RegisterRequest {
  email: string
  password: string
}

export interface RegisterResponse {
  userId: string
}

export interface LoginRequest {
  email: string
  password: string
}

export interface LoginResponse {
  token: string
  expiresAt: string
}

// ---- Events ----

export interface VenueResponse {
  id: string
  name: string
  address: string
  capacity: number
}

export interface PerformerResponse {
  id: string
  name: string
  type: string
}

// Backend enum (Models/TicketStatus.cs) with no JsonStringEnumConverter
// configured -- System.Text.Json serializes it as its underlying number,
// Available = 0, Booked = 1, not as the string you'd get from most JSON
// APIs. Confirmed empirically against the real running Event Service.
// (A plain object + derived type, not a TS `enum` -- this project's
// erasableSyntaxOnly tsconfig option forbids enums, since they compile to
// real runtime code that isn't just erased away like a type.)
export const TicketStatus = {
  Available: 0,
  Booked: 1,
} as const

export type TicketStatus = (typeof TicketStatus)[keyof typeof TicketStatus]

export interface TicketResponse {
  id: string
  seat: string
  price: number
  status: TicketStatus
}

export interface EventResponse {
  id: string
  name: string
  description: string | null
  date: string
  venue: VenueResponse
  performer: PerformerResponse
  tickets: TicketResponse[]
}

export interface EventSummaryResponse {
  id: string
  name: string
  description: string | null
  date: string
  venue: VenueResponse
  performer: PerformerResponse
}

export interface EventSearchParams {
  keyword?: string
  start?: string
  end?: string
  page?: number
  pageSize?: number
}

// ---- Booking ----

export interface ReserveBookingResponse {
  bookingId: string
}

export interface PayBookingResponse {
  paymentIntentId: string
  status: string
}

// Same story as TicketStatus: no JsonStringEnumConverter on Booking Service
// either, so this is the raw underlying number -- InProgress = 0, Confirmed = 1.
export const BookingStatus = {
  InProgress: 0,
  Confirmed: 1,
} as const

export type BookingStatus = (typeof BookingStatus)[keyof typeof BookingStatus]

export interface BookingTicketSummary {
  ticketId: string
  eventId: string
  price: number
}

export interface BookingSummaryResponse {
  id: string
  status: BookingStatus
  totalPrice: number
  createdAt: string
  tickets: BookingTicketSummary[]
}

// ---- Queue ----

export interface JoinQueueResponse {
  position: number
  queueSize: number
}

export interface QueueStatusResponse {
  admitted: boolean
  position: number | null
  queueSize: number | null
}

export const api = {
  register: (body: RegisterRequest) =>
    request<RegisterResponse>('/auth/register', { method: 'POST', body: JSON.stringify(body) }),

  login: (body: LoginRequest) =>
    request<LoginResponse>('/auth/login', { method: 'POST', body: JSON.stringify(body) }),

  getEvent: (id: string) => request<EventResponse>(`/events/${id}`),

  searchEvents: (params: EventSearchParams) => {
    const query = new URLSearchParams()
    if (params.keyword) query.set('keyword', params.keyword)
    if (params.start) query.set('start', params.start)
    if (params.end) query.set('end', params.end)
    if (params.page) query.set('page', String(params.page))
    if (params.pageSize) query.set('pageSize', String(params.pageSize))
    const qs = query.toString()
    return request<EventSummaryResponse[]>(`/events/search${qs ? `?${qs}` : ''}`)
  },

  reserve: (ticketIds: string[], token: string) =>
    request<ReserveBookingResponse>(
      '/bookings/reserve',
      { method: 'POST', body: JSON.stringify({ ticketIds }) },
      token,
    ),

  pay: (bookingId: string, token: string) =>
    request<PayBookingResponse>(`/bookings/${bookingId}/pay`, { method: 'POST' }, token),

  getBookings: (token: string) => request<BookingSummaryResponse[]>('/bookings', {}, token),

  enableQueue: (eventId: string, token: string) =>
    request<void>(`/queue/${eventId}/enable`, { method: 'POST' }, token),

  joinQueue: (eventId: string, token: string) =>
    request<JoinQueueResponse>(`/queue/${eventId}/join`, { method: 'POST' }, token),

  queueStatus: (eventId: string, token: string) =>
    request<QueueStatusResponse>(`/queue/${eventId}/status`, {}, token),

  seatUpdatesUrl: (eventId: string) => `${BASE_URL}/seat-updates/${eventId}`,
}
