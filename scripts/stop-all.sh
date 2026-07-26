#!/usr/bin/env bash
# Stops all four .NET services started by start-all.sh. Deliberately does NOT
# touch Postgres/Redis/Elasticsearch (docker compose down) -- those are meant
# to stay up across sessions; run that yourself if you actually want them down.
#
# Resolves each service purely by which process is actually bound to its
# port right now, rather than a PID captured at start time: `dotnet run`
# doesn't exec into the compiled app, it stays running as a separate wrapper
# process that forks the real app as its own child, so a PID captured at
# start would be the wrapper's, not the one actually holding the port.
set -euo pipefail

stop_port() {
    local name=$1
    local port=$2
    local pids
    pids=$(lsof -ti ":$port" 2>/dev/null || true)

    if [ -n "$pids" ]; then
        echo "==> Stopping $name (pid(s) $pids, port $port)"
        kill -9 $pids 2>/dev/null || true
    else
        echo "==> $name not running (port $port already free)"
    fi
}

stop_port "api-gateway" 5269
stop_port "booking-service" 5290
stop_port "event-service" 5049
stop_port "auth-service" 5003

# stripe listen doesn't bind a local port, so it can't be resolved by
# lsof like the four services above -- matched by command line instead.
stripe_pids=$(pgrep -f "stripe listen --forward-to" 2>/dev/null || true)
if [ -n "$stripe_pids" ]; then
    echo "==> Stopping stripe listen (pid(s) $stripe_pids)"
    kill -9 $stripe_pids 2>/dev/null || true
else
    echo "==> stripe listen not running"
fi

echo ""
echo "All four .NET services stopped. Postgres/Redis/Elasticsearch left running --"
echo "docker compose down if you want those stopped too."
