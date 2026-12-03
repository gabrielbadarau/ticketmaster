# Ticketmaster Clone: distributed ticket booking (.NET 10 microservices)

A ticket booking platform built as four .NET microservices. It handles double-booking prevention with Redis locks, a Stripe webhook as the source of truth for payments, a virtual waiting queue, live seat updates over SSE, and Elasticsearch search kept in sync with Postgres through CDC. Everything runs locally and costs nothing.

The design follows the [HelloInterview Ticketmaster breakdown](https://www.hellointerview.com/learn/system-design/problem-breakdowns/ticketmaster) as the reference spec. I deviate from it where noted and document why.

## What this demonstrates

| Problem | Solution |
|---|---|
| Two users must not buy the same seat | Redis `SET key NX EX 600` lock per ticket, taken in sequence with rollback for multi-ticket requests. The DB is checked as a second layer |
| Who confirms a payment? | The Stripe webhook, not the client. The signature is verified, and an atomic conditional `UPDATE ... WHERE Status != Confirmed` makes it idempotent under duplicate deliveries |
| Traffic spikes on hot events | Virtual waiting queue in Redis (sorted set). A background loop admits users in order for events that enable it |
| Seat map must update live | Server-Sent Events fan-out via `System.Threading.Channels`. Reservation timeouts are detected through Redis keyspace notifications |
| Search must reflect the DB without batch reindexing | Elasticsearch fed by Postgres logical replication (CDC with `pgoutput`), plus a backfill on startup |
| Auth across services | RS256 JWT. Only Auth Service holds the private key, and the other services validate with the public key only |
| Debugging across services | `X-Correlation-Id` + OpenTelemetry. Logs go to Loki and traces to Tempo, queried in Grafana |
| One entry point | YARP gateway with per-IP rate limiting, active health checks, CORS and correlation ids |

## Architecture

```mermaid
graph TD
    FE["Frontend<br/>React + Vite :5173"] --> GW["API Gateway (YARP)<br/>:5269<br/>rate limit, health checks, CORS"]
    GW --> AUTH["Auth Service :5003<br/>register, login, RS256 JWT"]
    GW --> EVENT["Event Service :5049<br/>events, search, CDC sync"]
    GW --> BOOK["Booking Service :5290<br/>reserve, pay, queue, SSE"]

    AUTH --> PG[("PostgreSQL<br/>shared DB, separate migration histories")]
    EVENT --> PG
    BOOK --> PG
    PG -. "logical replication (WAL)" .-> EVENT
    EVENT --> ES[("Elasticsearch")]
    BOOK --> REDIS[("Redis<br/>locks, queue, keyspace events")]
    BOOK --> STRIPE["Stripe (test mode)"]
    STRIPE -. "webhook" .-> BOOK
```

| Service | Port | Responsibility |
|---|---|---|
| API Gateway | 5269 | Routing (YARP), rate limiting, active health checks, CORS, correlation ids |
| Auth Service | 5003 | Register and login, issues RSA-signed JWTs |
| Event Service | 5049 | Event, venue and performer read model, Elasticsearch search, Postgres → ES sync |
| Booking Service | 5290 | Reservations, payments, waiting queue, live seat updates (JWT-protected) |

## The booking flow

```mermaid
sequenceDiagram
    participant U as User
    participant B as Booking Service
    participant R as Redis
    participant D as PostgreSQL
    participant S as Stripe

    U->>B: POST /bookings/reserve (JWT)
    B->>R: queue admission check (only if the event enabled the queue)
    B->>R: SET ticket-lock:{id} userId NX EX 600 (per ticket, rollback on failure)
    B->>D: verify tickets still Available, create Booking (InProgress)
    B-->>U: 201 + SSE "Reserved" to everyone watching the event
    U->>B: POST /bookings/{id}/pay
    B->>B: ownership check (booking.UserId == JWT sub)
    B->>S: create + confirm PaymentIntent
    S-->>B: webhook payment_intent.succeeded
    B->>B: verify signature, atomic UPDATE Booking to Confirmed (first delivery wins)
    B->>D: tickets to Booked
    B->>R: release lock
    B-->>U: SSE "Booked"
```

If the user never pays, the lock expires. Redis publishes a keyspace `expired` event and the listener broadcasts `"Available"`. An explicit `DEL` (payment or rollback) emits a different event, so it can never trigger a false "Available".

## Design decisions and trade-offs

| Decision | Why | Trade-off I accepted |
|---|---|---|
| Redis TTL lock instead of a DB lock or cron cleanup | Atomic, self-expiring and fast | Reservation state lives only in Redis until payment is confirmed |
| Webhook as source of truth | The client can lie or disconnect | Needs `stripe listen` locally to confirm payments |
| CDC (logical replication) instead of batch reindex | Search updates in about 2 s with no polling | The sync runs inside Event Service's process. A real deployment would make it a separate worker |
| Search lives in Event Service, not its own service | There is no independent scaling need yet | Revisit if the traffic profiles diverge |
| One shared Postgres | Keeps the focus on booking concurrency | Database-per-service is a deliberate future refactor |
| `Ticket` model duplicated in Booking Service | No compile-time coupling between deployables | Duplicate schema knowledge |
| RS256 instead of a shared secret | A compromised validating service can't mint tokens | Public key is pasted into config. A JWKS endpoint would allow rotation |
| SSE with in-memory pub/sub | Simple, and fine for one Booking instance | Horizontal scaling would need a broker (e.g. Redis Pub/Sub) |

## Bugs found by testing against the running system

- **Duplicate webhook delivery:** the idempotency check was check-then-act (`read Status` → `write Status`). Two near-simultaneous deliveries both proceeded and published `"Booked"` twice. I found it because a stale `stripe listen` was double-forwarding. The fix is one atomic `ExecuteUpdateAsync` conditional update. I verified it by deliberately running two `stripe listen` processes: both got `200`, and tickets were updated once.
- **Silent missing API key:** registering the Stripe client as the concrete type instead of `IStripeClient` made DI fall back to the parameterless constructor. It only failed at request time with "No API key provided".
- **Claims remapping:** the JWT `sub` claim read as `null` because ASP.NET Core remaps claim names by default. Fixed with `MapInboundClaims = false`.
- **CDC type mismatch:** `pgoutput` streams values as text, so reading a `uuid` as `Guid` threw. Fixed by reading a string and parsing it.
- **Duplicated response header:** YARP's append-style header copy duplicated `X-Correlation-Id`. Fixed by setting it in `Response.OnStarting`.

## Known limitations

- Each gateway cluster has a single destination, so active health checks show up in the logs but can't reroute traffic yet.
- No JWKS endpoint (key rotation is manual).
- The seat-update bus is in-memory (single Booking instance only).
- Queue position is poll-based, not pushed.

## Stack

.NET 10 (ASP.NET Core, EF Core), PostgreSQL (logical replication), Redis, Elasticsearch 8, YARP, Stripe (test mode), OpenTelemetry + Grafana/Loki/Tempo, React + Vite + TypeScript + Tailwind v4 + shadcn/ui + TanStack Query, Docker Compose.

## Run it

Prerequisites: .NET 10 SDK, Docker, Node.js and npm. The Stripe CLI and a free Stripe test account are only needed for the payment flow.

```bash
# 1. Infrastructure (once per reboot)
docker compose up -d postgres redis elasticsearch loki tempo grafana

# 2. Tooling
dotnet tool restore
```

**3. Secrets** (never committed). Auth Service holds the private key. Booking Service needs your Stripe test keys.

```bash
cd src/AuthService
dotnet user-secrets init
dotnet user-secrets set "Auth:JwtPrivateKey" "$(cat /path/to/private.pem)"

cd ../BookingService
dotnet user-secrets init
dotnet user-secrets set "Stripe:SecretKey" "sk_test_..."
dotnet user-secrets set "Stripe:WebhookSecret" "whsec_..."
```

To generate a fresh key pair, run `openssl genrsa -out private.pem 2048` and `openssl rsa -in private.pem -pubout -out public.pem`. Put the private key in Auth Service's user secrets and the public key in `src/BookingService/appsettings.json` (`Auth:JwtPublicKey`).

**4. Run everything**

```bash
./scripts/start-all.sh    # infra + 4 services (+ stripe listen if the CLI is installed)
./scripts/stop-all.sh
```

**5. Frontend**

```bash
cd frontend && npm install && npm run dev   # http://localhost:5173
```

Migrations apply automatically on startup in Development.

## Try it

- **API docs (Scalar):** `http://localhost:5049/scalar/v1` (Event), `:5290/scalar/v1` (Booking), `:5003/scalar/v1` (Auth)
- **Live seats:** `curl -N http://localhost:5290/seat-updates/{eventId}`, then reserve a ticket in another terminal
- **Traces and logs:** Grafana at `http://localhost:3001`. Run `./scripts/generate-traffic.sh`, paste the printed `CorrelationId` into Explore, and you get the logs of every service for that one request plus its Tempo trace
- **Request files:** each service has an `.http` file (VS Code REST Client)

## Project structure

```
Ticketmaster.slnx          Solution (.NET 10 .slnx format)
docker-compose.yml         Postgres (wal_level=logical), Redis, Elasticsearch, Loki, Tempo, Grafana
observability/             Loki/Tempo config, Grafana datasource provisioning
scripts/                   start-all.sh, stop-all.sh, generate-traffic.sh
src/
  ApiGateway/              YARP: routing, rate limiting, CORS, health checks
  AuthService/             Register/login, JWT issuance
  EventService/            Events, venues, performers, search (Elasticsearch + CDC)
  BookingService/          Reservations, payments, queue, SSE seat updates
frontend/                  React UI, talks only to the gateway
```

Detailed build log with every decision and gotcha: [`CLAUDE.md`](CLAUDE.md).
