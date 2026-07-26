# Ticketmaster Clone

A Ticketmaster-style ticket booking platform, built as a learning project for **.NET and system design**. Follows the [HelloInterview Ticketmaster breakdown](https://www.hellointerview.com/learn/system-design/problem-breakdowns/ticketmaster) as its reference spec — functional/non-functional requirements, data model, and the deep dives (booking concurrency, real-time seat updates, search) all come from there unless noted as a deliberate deviation.

Local-only, zero-cost: everything runs on your own machine via Docker, no cloud services required.

## Tech stack

- **.NET 10** — ASP.NET Core Web API, 4 services
- **PostgreSQL** — primary datastore, shared across services
- **Redis** — distributed locks (ticket reservations), the virtual waiting queue, keyspace-notification-driven events
- **Elasticsearch** — full-text event search, kept in sync with Postgres via CDC (logical replication)
- **Stripe** (test mode) — payment processing
- **YARP** — the API Gateway's reverse proxy
- **OpenTelemetry + Grafana/Loki/Tempo** — logs and traces, exported from every service
- **React** (Vite + TypeScript) — frontend, styled with Tailwind CSS + shadcn/ui, TanStack Query for server state

## Architecture

```
       ┌──────────────┐
       │   Frontend   │  :5173 (React + Vite)
       └──────┬───────┘
              │
              ▼
        ┌──────────────┐
        │  API Gateway │  :5269
   curl▶│    (YARP)    │
        └──────┬───────┘
              ┌────────────────┼────────────────┐
              ▼                ▼                ▼
       ┌─────────────┐  ┌─────────────┐  ┌─────────────┐
       │Event Service│  │  Booking    │  │Auth Service │
       │   :5049     │  │  Service    │  │   :5003     │
       │             │  │   :5290     │  │             │
       └──────┬──────┘  └──────┬──────┘  └──────┬──────┘
              │                │                │
              ▼                ▼                ▼
       ┌────────────────────────────────────────────┐
       │         PostgreSQL (shared database)        │
       └────────────────────────────────────────────┘
              │                │
              ▼                ▼
       ┌─────────────┐  ┌─────────────┐       ┌────────┐
       │Elasticsearch│  │    Redis    │       │ Stripe │
       │ (search idx)│  │(locks/queue)│       │  (API) │
       └─────────────┘  └─────────────┘       └────────┘
```

| Service | Port | Responsibility |
|---|---|---|
| **API Gateway** | 5269 | Routing (YARP), rate limiting, active health checks, CORS, correlation ids |
| **Auth Service** | 5003 | Register/login, issues RSA-signed (RS256) JWTs |
| **Event Service** | 5049 | Event/venue/performer read model, full-text search (Elasticsearch + CDC) |
| **Booking Service** | 5290 | Reservation + purchase flow, Redis locks, Stripe integration, virtual waiting queue, real-time seat updates (SSE), JWT-protected |

All four are independent ASP.NET Core processes — there's no persistent "server," each is only reachable while its own `dotnet run` is alive.

## Features

- **Event search** — keyword + date-range search backed by Elasticsearch, kept live-synced with Postgres via logical replication (CDC), not batch reindexing
- **Booking with real concurrency control** — Redis `SET NX EX` locks prevent double-booking a ticket; Stripe webhook (not the client) is the actual source of truth for confirming a sale
- **Virtual waiting queue** — Redis sorted sets, a background admission loop lets users through in order for events that opt in
- **Real-time seat updates** — Server-Sent Events push `Reserved` / `Booked` / `Available` status changes live to anyone watching an event's seat map, including detecting reservation timeouts via Redis keyspace notifications
- **JWT auth with asymmetric signing** — RSA (RS256), not a shared secret; only Auth Service ever holds the private key
- **API Gateway** — YARP-based routing, per-IP rate limiting, active health checks across backends, CORS, request correlation ids for cross-service log tracing
- **Interactive API docs** — Scalar (`/scalar/v1`) on each backend service, generated live from the running app
- **Centralized observability** — every service exports logs and traces via OpenTelemetry into Grafana (Loki + Tempo), queryable by the same correlation id that ties a request together across services
- **Frontend** — a real React app exercising every endpoint: auth, event search/browse with live SSE seat status, reserve/pay (including the Redis-lock conflict and ownership-check paths) with a server-backed "My Bookings" list, and the virtual waiting queue

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Docker (this project uses [Rancher Desktop](https://rancherdesktop.io/) locally, but Docker Desktop or any Docker-compatible engine works)
- [Node.js](https://nodejs.org/) + npm (only needed to run the frontend)
- [Stripe CLI](https://stripe.com/docs/stripe-cli) (only needed to test the payment flow end-to-end) + a free Stripe account in test mode
- `openssl` (only needed if generating a new JWT signing key pair — see below)

## Getting started

### 1. Start infrastructure

```bash
docker compose up -d postgres redis elasticsearch loki tempo grafana
```

Only needed once per reboot/container restart — these stay up in the background afterward.

### 2. Restore EF Core tooling

```bash
dotnet tool restore
```

### 3. Set up secrets

Two services need local secrets that are **never committed to the repo**:

**Auth Service** — the RSA private key used to sign JWTs:
```bash
cd src/AuthService
dotnet user-secrets init   # only if not already initialized
dotnet user-secrets set "Auth:JwtPrivateKey" "$(cat /path/to/private.pem)"
```
The matching **public** key already lives committed in `src/BookingService/appsettings.json` (`Auth:JwtPublicKey`) — safe to publish, since a public key can only verify a token, never forge one. If you don't have the original private key (e.g. setting this up fresh on a different machine), generate a **new pair** and update *both* sides so they match:
```bash
openssl genrsa -out private.pem 2048
openssl rsa -in private.pem -pubout -out public.pem
# paste private.pem's contents into Auth Service's user secret above
# paste public.pem's contents into BookingService/appsettings.json's Auth:JwtPublicKey
```

**Booking Service** — your own Stripe test-mode keys:
```bash
cd src/BookingService
dotnet user-secrets init   # only if not already initialized
dotnet user-secrets set "Stripe:SecretKey" "sk_test_..."
dotnet user-secrets set "Stripe:WebhookSecret" "whsec_..."
```
The webhook secret comes from running `stripe listen` (see below) — it prints one each time, usually stable across restarts.

### 4. Run the services

**Quick start — one command for everything** (infra + all four services):
```bash
./scripts/start-all.sh
```
Starts all infrastructure (including Grafana/Loki/Tempo), then Auth/Event/Booking/Gateway in order, each logging to its own file under `logs/` (gitignored). Also starts `stripe listen` automatically (needs the Stripe CLI installed and `stripe login` done once — see step 3) so payments confirm for real without a separate terminal; skipped with a warning if the CLI isn't installed. Prints a health-check summary when done. Safe to re-run — it kills anything already on those ports first, so it never leaves a stale build silently serving old code. Stop everything with:
```bash
./scripts/stop-all.sh
```
This only stops the four .NET services — infrastructure is left running (it's meant to stay up across sessions); `docker compose down` if you actually want it stopped too.

**Or, run services individually** — each from its own folder, in its own terminal, useful when actively working on just one:
```bash
cd src/EventService && dotnet run     # http://localhost:5049
cd src/BookingService && dotnet run   # http://localhost:5290
cd src/AuthService && dotnet run      # http://localhost:5003
cd src/ApiGateway && dotnet run       # http://localhost:5269
```

Migrations apply automatically on startup in Development for Event, Booking, and Auth Service — no manual `dotnet ef database update` needed. The Gateway needs the other three already running to actually proxy anywhere. To use Booking Service's protected endpoints, Auth Service needs to be running too, so you can register/log in and get a token.

If you're running services individually rather than via `start-all.sh`, also run this in its own terminal to test the payment flow end-to-end:
```bash
stripe listen --forward-to localhost:5290/webhooks/stripe
```
Without it, payments still succeed on Stripe's side, but the booking never gets confirmed locally — that only happens via the webhook.

Leave terminals running while testing; `Ctrl+C` to stop. VS Code's Run/Debug panel (`F5`) works too — pick which project to launch, since there's more than one.

### 5. Run the frontend

```bash
cd frontend
npm install   # only needed once per clone, or after package.json changes
npm run dev
```
Opens on `http://localhost:5173`. Needs the Gateway (and whatever it proxies to) already running — the frontend never talks to a service directly. `frontend/.npmrc` pins this folder to the public npm registry, in case your machine's global npm config points somewhere else (e.g. a corporate registry) — safe to ignore if that doesn't apply to you.

## Testing the API

**Interactive docs (Scalar)** — the easiest way to explore and try endpoints, once a service is running:
```
http://localhost:5049/scalar/v1   (Event Service)
http://localhost:5290/scalar/v1   (Booking Service)
http://localhost:5003/scalar/v1   (Auth Service)
```
Each page lists every real endpoint with its parameters and response shapes, and has a built-in "Test Request" panel to fire real requests from the browser — including a spot to paste a Bearer token for Booking Service's protected endpoints (get one from Auth Service's `/scalar/v1` page first, via `POST /auth/login`).

**`.http` files** — each service has one (`EventService.http`, `BookingService.http`, `AuthService.http`, `ApiGateway.http`), runnable via VS Code's [REST Client](https://marketplace.visualstudio.com/items?itemName=humao.rest-client) extension. Once the Gateway's running, prefer hitting it (`:5269`) over individual services to actually exercise the routing. `BookingService.http` has `@token` variables at the top — get real values from `AuthService.http` first.

**Live seat updates**, via `curl`:
```bash
curl -N http://localhost:5290/seat-updates/{eventId}
```
Leave this open, then reserve/pay for a ticket on that event in another terminal — you'll see `Reserved` and `Booked` messages arrive live.

**Plain `curl`** works anywhere, against any service directly or through the Gateway.

**Grafana** (`http://localhost:3001`, anonymous admin access — no login needed) — logs (Loki) and traces (Tempo) from every service, already provisioned as datasources. Grab a response's `X-Correlation-Id` header and search for it in Grafana's Explore view to see every log line across every service for that one request; the same request's trace (including the Gateway's outbound call to whichever backend handled it) is queryable in Tempo.

**Generating sample traffic for Grafana** — rather than clicking through requests by hand, run:
```bash
./scripts/generate-traffic.sh
```
Fires a realistic mix of requests through the Gateway (register/login, event search/lookup, reserve/pay, the waiting queue, and a burst that trips the rate limiter), covering 200/401/403/404/409/429 across all four services, and prints a `CorrelationId` you can paste straight into Grafana's Explore view.

## Project structure

```
Ticketmaster.slnx          Solution file (.NET 10's newer XML-based format)
docker-compose.yml         Postgres, Redis, Elasticsearch, Loki, Tempo, Grafana
observability/             Loki/Tempo config, Grafana datasource provisioning
scripts/                   start-all.sh / stop-all.sh / generate-traffic.sh convenience scripts
CLAUDE.md                  Detailed build log / architecture rationale (development context)
src/
  ApiGateway/              YARP reverse proxy — routing, rate limiting, CORS, health checks
  AuthService/             Register/login, JWT issuance
  EventService/            Event/venue/performer data, search (Elasticsearch + CDC)
  BookingService/          Reservations, payments, waiting queue, real-time seat updates
frontend/                  React + Vite + TypeScript UI, talks only to the API Gateway
```

Each service follows the same internal shape: `Controllers/`, `Models/`, `Dtos/`, `Data/` (DbContext + migrations), `Program.cs` for startup/DI wiring.

See `CLAUDE.md` for the full build history, every design decision's reasoning, and known limitations in more depth.
