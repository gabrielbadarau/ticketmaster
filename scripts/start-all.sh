#!/usr/bin/env bash
# Starts infrastructure (Postgres, Redis, Elasticsearch) + all four .NET
# services in the background, each logging to its own file under logs/.
# Run from anywhere -- it cds to the repo root itself.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

LOG_DIR="$REPO_ROOT/logs"
mkdir -p "$LOG_DIR"

echo "==> Starting infrastructure (Postgres, Redis, Elasticsearch, Loki, Tempo, Grafana)..."
docker compose up -d postgres redis elasticsearch loki tempo grafana

echo "==> Waiting for infrastructure to accept connections..."
sleep 8

# Kills whatever's currently bound to a port before starting fresh -- a
# leftover process from a previous run (crashed, or left running after a
# terminal closed) would otherwise either fail the new one to bind, or worse,
# keep silently serving stale code.
kill_stale_port() {
    local port=$1
    local pid
    pid=$(lsof -ti ":$port" 2>/dev/null || true)
    if [ -n "$pid" ]; then
        echo "    Killing stale process on port $port (pid $pid)"
        kill -9 $pid 2>/dev/null || true
        sleep 1
    fi
}

# Starts one service in the background, disowned so it survives after this
# script (and the terminal that ran it) exits. Deliberately doesn't try to
# track dotnet run's PID for later use -- `dotnet run` doesn't exec into the
# compiled app itself, it stays running as a separate wrapper process that
# forks the actual app as its own child, so the PID captured here (`$!`)
# would be the wrapper's, not the one actually bound to the port. stop-all.sh
# resolves the real process by port instead, which is reliable regardless of
# that wrapper/child relationship.
start_service() {
    local name=$1
    local dir=$2
    local port=$3

    kill_stale_port "$port"
    echo "==> Starting $name (port $port)..."
    (cd "$REPO_ROOT/$dir" && dotnet run > "$LOG_DIR/$name.log" 2>&1) &
    disown
}

# Auth/Event/Booking have no startup-order dependency on each other -- only
# on the infrastructure above already being up.
start_service "auth-service" "src/AuthService" 5003
start_service "event-service" "src/EventService" 5049
start_service "booking-service" "src/BookingService" 5290

echo "==> Waiting for backend services to come up..."
sleep 10

# Gateway last: its active health checks immediately start probing the
# other three, so starting it after they're already up avoids a burst of
# "Unhealthy"/connection-refused noise in its own log.
start_service "api-gateway" "src/ApiGateway" 5269

echo "==> Waiting for the Gateway to come up..."
sleep 5

# Stripe CLI forwards webhook events to Booking Service -- Stripe's servers
# can't reach localhost directly, so without this, payments still succeed on
# Stripe's side but the booking never actually gets confirmed locally (only
# the webhook flips Ticket.Status/Booking.Status). Optional: skipped with a
# warning if the CLI isn't installed, since everything else works without it.
start_stripe_listen() {
    if ! command -v stripe &> /dev/null; then
        echo "==> Stripe CLI not found -- skipping webhook forwarding (payments will succeed on Stripe's side but never confirm locally; see README to install)."
        return
    fi

    # No fixed port to check like the .NET services above -- stripe listen
    # doesn't bind one, so a stale instance has to be found by command line
    # instead of lsof.
    local pid
    pid=$(pgrep -f "stripe listen --forward-to" || true)
    if [ -n "$pid" ]; then
        echo "    Killing stale stripe listen process (pid $pid)"
        kill -9 $pid 2>/dev/null || true
        sleep 1
    fi

    echo "==> Starting stripe listen (forwarding webhooks to Booking Service)..."
    (stripe listen --forward-to localhost:5290/webhooks/stripe > "$LOG_DIR/stripe-listen.log" 2>&1) &
    disown
    sleep 2
}

start_stripe_listen

echo ""
echo "==> Status:"

check_health() {
    local label=$1
    local url=$2
    local code
    code=$(curl -s -o /dev/null -w "%{http_code}" --max-time 3 "$url" 2>/dev/null || echo "unreachable")
    echo "    $label $url -> $code"
}

check_health "Auth Service    (health):" "http://localhost:5003/health"
check_health "Event Service   (health):" "http://localhost:5049/health"
check_health "Booking Service (health):" "http://localhost:5290/health"
check_health "API Gateway     (routed):" "http://localhost:5269/events/search"

echo ""
echo "Logs:            tail -f logs/<service-name>.log"
echo "Scalar API docs: http://localhost:5049/scalar/v1  (also :5290, :5003)"
echo "Grafana:         http://localhost:3001  (logs in Loki, traces in Tempo)"
if pgrep -f "stripe listen --forward-to" > /dev/null 2>&1; then
    echo "Stripe webhooks: forwarding via stripe listen (logs/stripe-listen.log) -- payments now confirm locally"
fi
echo "Stop everything: ./scripts/stop-all.sh"
