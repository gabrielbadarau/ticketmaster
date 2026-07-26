#!/usr/bin/env bash
# Fires a variety of real HTTP requests through the API Gateway -- successes,
# 401s, 403s, 404s, 409s, and a burst that trips the 429 rate limiter -- so
# Grafana actually has something interesting to look at: multiple services,
# multiple status codes, a couple of genuine multi-hop traces (Gateway ->
# Booking/Event Service), all sharing correlation ids you can search on.
#
# Requires: start-all.sh already running (Gateway + all four services +
# Loki/Tempo/Grafana), and `jq` (brew install jq if you don't have it).
set -uo pipefail

GATEWAY="http://localhost:5269"
STAMP=$(date +%s)

if ! curl -s -o /dev/null --max-time 3 "$GATEWAY/events/search"; then
    echo "Gateway not reachable at $GATEWAY -- run ./scripts/start-all.sh first."
    exit 1
fi

# Every call goes through this so each line prints "METHOD path -> status";
# the response body lands in a tmp file for jq to pick fields out of, and the
# response headers land in another so we can grab X-Correlation-Id for free
# without firing a second request just to read it.
BODY_FILE=$(mktemp)
HEADER_FILE=$(mktemp)
trap 'rm -f "$BODY_FILE" "$HEADER_FILE"' EXIT

last_correlation_id=""
last_status=""
req() {
    local method=$1 path=$2 data=${3:-} auth=${4:-}
    local args=(-s -o "$BODY_FILE" -D "$HEADER_FILE" -w "%{http_code}" -X "$method" "$GATEWAY$path")
    [ -n "$data" ] && args+=(-H "Content-Type: application/json" -d "$data")
    [ -n "$auth" ] && args+=(-H "Authorization: Bearer $auth")
    last_status=$(curl "${args[@]}")
    echo "    $method $path -> $last_status"
    local cid
    cid=$(grep -i '^x-correlation-id:' "$HEADER_FILE" | awk '{print $2}' | tr -d '\r')
    [ -n "$cid" ] && last_correlation_id="$cid"
}

# The Gateway's dev rate limit is 30 requests / 10s per IP (see
# ApiGateway/appsettings.Development.json) -- everything except the
# deliberate burst at the end uses this paced variant so it demonstrates
# real request/response variety instead of tripping 429 immediately.
preq() {
    req "$@"
    sleep 0.5
}

echo "==> Auth: register, duplicate register, login, wrong password"
user1_email="loadtest-$STAMP-1@example.com"
user2_email="loadtest-$STAMP-2@example.com"
password="SuperSecret123!"

preq POST /auth/register "{\"email\":\"$user1_email\",\"password\":\"$password\"}"
preq POST /auth/register "{\"email\":\"$user1_email\",\"password\":\"$password\"}"   # expect 409 -- duplicate
preq POST /auth/register "{\"email\":\"$user2_email\",\"password\":\"$password\"}"

preq POST /auth/login "{\"email\":\"$user1_email\",\"password\":\"WrongPassword\"}" # expect 401

preq POST /auth/login "{\"email\":\"$user1_email\",\"password\":\"$password\"}"
token1=$(jq -r '.token' "$BODY_FILE")
preq POST /auth/login "{\"email\":\"$user2_email\",\"password\":\"$password\"}"
token2=$(jq -r '.token' "$BODY_FILE")

echo "==> Event Service: search variations, single-event lookups"
preq GET "/events/search"
preq GET "/events/search?keyword=eras"
preq GET "/events/search?keyword=nomatch"
preq GET "/events/search?start=2026-08-01&end=2026-10-01"
preq GET "/events/search?pageSize=2&page=2"

preq GET "/events/search?pageSize=20"
candidate_ids=()
while IFS= read -r line; do
    candidate_ids+=("$line")
done < <(jq -r '.[].id' "$BODY_FILE")

# Tickets fill up as this script (and manual testing) gets re-run against the
# same persistent dev database, so the first event returned isn't guaranteed
# to still have an Available (TicketStatus 0, not booked) seat -- walk the
# search results until one does.
event_id="" ticket_id=""
for candidate in "${candidate_ids[@]}"; do
    preq GET "/events/$candidate"
    found=$(jq -r '[.tickets[] | select(.status == 0)][0].id // empty' "$BODY_FILE")
    if [ -n "$found" ]; then
        event_id="$candidate"
        ticket_id="$found"
        break
    fi
done

preq GET "/events/00000000-0000-0000-0000-000000000001"   # expect 404 -- valid guid, no such event

# Grab this one specifically: GetById always runs a real EF Core query
# (even on a miss), so Event Service actually logs something under this
# CorrelationId -- unlike, say, the queue endpoints below, which touch only
# Redis and produce no per-request log line of their own (Microsoft.AspNetCore's
# built-in request logging is turned down to Warning in every service's
# appsettings.json). That makes this the best one to hand the reader as a
# guaranteed cross-service (ApiGateway + EventService) example.
showcase_correlation_id="$last_correlation_id"

echo "==> Booking Service: reserve (incl. Redis lock conflict), pay, ownership check"
preq POST "/bookings/reserve" "{\"ticketIds\":[\"$ticket_id\"]}"   # expect 401 -- no token

if [ "$ticket_id" != "null" ] && [ -n "$ticket_id" ]; then
    preq POST "/bookings/reserve" "{\"ticketIds\":[\"$ticket_id\"]}" "$token1"
    booking_id=""
    [ "$last_status" = "200" ] && booking_id=$(jq -r '.bookingId' "$BODY_FILE")

    preq POST "/bookings/reserve" "{\"ticketIds\":[\"$ticket_id\"]}" "$token2"   # expect 409 -- already locked (by user1, or -- if user1's own reserve above hit a lock still held from a previous run within its 10-minute TTL -- by whoever ran it last)

    if [ -n "$booking_id" ]; then
        preq POST "/bookings/$booking_id/pay" "" "$token2"   # expect 403 -- not the owner
        preq POST "/bookings/$booking_id/pay" "" "$token1"   # expect 200 -- creates+confirms the Stripe PaymentIntent
    else
        echo "    (user1's reserve didn't return a fresh booking -- likely still locked from a previous run -- skipping pay)"
    fi
else
    echo "    (no Available ticket found on that event -- skipping reserve/pay)"
fi

echo "==> Virtual waiting queue: enable, join, status"
preq POST "/queue/$event_id/enable" "" "$token1"
preq POST "/queue/$event_id/join" "" "$token2"
preq GET "/queue/$event_id/status" "" "$token2"

echo "==> Rate limiter: bursting past the Gateway's per-IP limit (expect a 429 near the end)"
for i in $(seq 1 40); do
    req GET "/events/search"
done

echo ""
echo "==> Done. In Grafana (http://localhost:3001):"
echo "    Explore -> Loki   -> filter on: CorrelationId = \`$showcase_correlation_id\`"
echo "    Explore -> Tempo  -> search recent traces for service.name = ApiGateway"
