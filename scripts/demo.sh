#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

BASE_URL="${HOOKBASTION_URL:-http://127.0.0.1:8081}"

for cmd in bash curl docker jq; do
  if ! command -v "$cmd" >/dev/null 2>&1; then
    printf 'error: required command not found: %s\n' "$cmd" >&2
    exit 1
  fi
done

umask 077
TMP_DIR="$(mktemp -d)"
chmod 700 "$TMP_DIR"

ADMIN_KEY_ID=""
PUBLISH_KEY_ID=""
ADMIN_HDR="$TMP_DIR/admin.hdr"
PUBLISH_HDR="$TMP_DIR/publish.hdr"

cleanup() {
  if [[ -n "$ADMIN_KEY_ID" ]]; then
    docker compose run --rm -T app keys revoke "$ADMIN_KEY_ID" >/dev/null 2>&1 || true
  fi
  if [[ -n "$PUBLISH_KEY_ID" ]]; then
    docker compose run --rm -T app keys revoke "$PUBLISH_KEY_ID" >/dev/null 2>&1 || true
  fi
  rm -rf "$TMP_DIR"
}
trap cleanup EXIT

wait_for_app() {
  local deadline=$((SECONDS + 45))
  while (( SECONDS < deadline )); do
    if curl -fsS "$BASE_URL/health/ready" >/dev/null 2>&1; then
      return 0
    fi
    sleep 1
  done
  printf 'error: app did not become ready within 45s\n' >&2
  return 1
}

wait_for_receiver() {
  local deadline=$((SECONDS + 30))
  while (( SECONDS < deadline )); do
    if docker compose logs --since "$1" receiver 2>/dev/null | grep -q "Now listening on"; then
      return 0
    fi
    sleep 0.5
  done
  printf 'error: receiver did not start listening within 30s\n' >&2
  return 1
}

create_key() {
  local name="$1"
  local scope="$2"
  local hdr_file="$3"
  local out_file="$TMP_DIR/$name.out" raw_key key_id

  # `keys create` prints the raw key once, as hb_<keyId>_<secret>.
  if ! docker compose run --rm -T app keys create --name "$name" --scope "$scope" > "$out_file" 2> "$TMP_DIR/err"; then
    cat "$TMP_DIR/err" >&2
    return 1
  fi
  raw_key="$(grep -oE '^hb_[a-z2-7]{8}_[A-Za-z0-9_-]{43}$' "$out_file" || true)"
  key_id="${raw_key:3:8}"
  if [[ -z "$raw_key" ]]; then
    printf 'error: no key in the output of keys create for %s\n' "$name" >&2
    return 1
  fi

  printf 'Authorization: Bearer %s\n' "$raw_key" > "$hdr_file"
  rm -f "$out_file"
  printf '%s' "$key_id"
}

wait_for_app

ADMIN_KEY_ID="$(create_key "demo-admin-$$" "admin" "$ADMIN_HDR")"
PUBLISH_KEY_ID="$(create_key "demo-publish-$$" "publish" "$PUBLISH_HDR")"

# Remove earlier demo endpoints so the script is idempotent across runs.
existing_ids="$(
  curl -fsS -H @"$ADMIN_HDR" "$BASE_URL/api/v1/endpoints" |
    jq -r '.items[]? | select(.description == "hookbastion-demo-receiver" or .description == "hookbastion-demo-reject") | .id'
)"
for eid in $existing_ids; do
  curl -fsS -X DELETE -H @"$ADMIN_HDR" "$BASE_URL/api/v1/endpoints/$eid" >/dev/null
done

# 1. Metadata address SSRF check
meta_resp="$TMP_DIR/meta.json"
meta_code="$(
  curl -sS -o "$meta_resp" -w '%{http_code}' \
    -X POST -H @"$ADMIN_HDR" -H 'Content-Type: application/json' \
    -d '{"url":"http://169.254.169.254/latest/meta-data/","eventTypes":["demo.ping"],"description":"demo-meta"}' \
    "$BASE_URL/api/v1/endpoints"
)"
if [[ "$meta_code" != "400" ]] || [[ "$(jq -r '.type // empty' "$meta_resp")" != */ssrf-blocked ]]; then
  printf 'error: expected 400 ssrf-blocked for metadata URL, got %s\n' "$meta_code" >&2
  exit 1
fi
printf 'ok - metadata address refused (400 ssrf-blocked)\n'

# 2. Mapped loopback SSRF check
loop_resp="$TMP_DIR/loop.json"
loop_code="$(
  curl -sS -o "$loop_resp" -w '%{http_code}' \
    -X POST -H @"$ADMIN_HDR" -H 'Content-Type: application/json' \
    -d '{"url":"http://[::ffff:127.0.0.1]/","eventTypes":["demo.ping"],"description":"demo-loopback"}' \
    "$BASE_URL/api/v1/endpoints"
)"
if [[ "$loop_code" != "400" ]] || [[ "$(jq -r '.type // empty' "$loop_resp")" != */ssrf-blocked ]]; then
  printf 'error: expected 400 ssrf-blocked for mapped loopback, got %s\n' "$loop_code" >&2
  exit 1
fi
printf 'ok - mapped loopback refused (400 ssrf-blocked)\n'

# 3. Register demo receiver endpoint and hand secret to receiver via tmpfs
ep_resp="$TMP_DIR/ep.json"
ep_code="$(
  curl -sS -o "$ep_resp" -w '%{http_code}' \
    -X POST -H @"$ADMIN_HDR" -H 'Content-Type: application/json' \
    -d '{"url":"http://receiver:8080/webhooks","eventTypes":["demo.ping"],"description":"hookbastion-demo-receiver"}' \
    "$BASE_URL/api/v1/endpoints"
)"
if [[ "$ep_code" != "201" ]]; then
  printf 'error: failed to register receiver endpoint (HTTP %s)\n' "$ep_code" >&2
  exit 1
fi
EP_ID="$(jq -r '.id' "$ep_resp")"
SECRET="$(jq -r '.secret' "$ep_resp")"
rm -f "$ep_resp"

restarted_at="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
docker compose restart -t 2 receiver >/dev/null 2>&1
printf '%s' "$SECRET" | docker compose exec -T receiver sh -c 'umask 077; cat > /run/hookbastion/secret.tmp && mv /run/hookbastion/secret.tmp /run/hookbastion/secret'
unset SECRET
wait_for_receiver "$restarted_at"

# Publish event and wait for 2 failed attempts (503) + 1 success
pub_resp="$TMP_DIR/pub.json"
pub_code="$(
  curl -sS -o "$pub_resp" -w '%{http_code}' \
    -X POST -H @"$PUBLISH_HDR" -H 'Content-Type: application/json' \
    -d '{"eventType":"demo.ping","payload":{"hello":"world"}}' \
    "$BASE_URL/api/v1/messages"
)"
if [[ "$pub_code" != "202" ]]; then
  printf 'error: failed to publish event (HTTP %s)\n' "$pub_code" >&2
  exit 1
fi
DELIVERY_ID="$(jq -r --arg eid "$EP_ID" '.deliveries[]? | select(.endpointId == $eid) | .id' "$pub_resp")"
if [[ -z "$DELIVERY_ID" ]]; then
  printf 'error: no delivery created for receiver endpoint\n' >&2
  exit 1
fi

detail_resp="$TMP_DIR/detail.json"
deadline=$((SECONDS + 60))
delivered=0
while (( SECONDS < deadline )); do
  curl -fsS -H @"$ADMIN_HDR" "$BASE_URL/api/v1/deliveries/$DELIVERY_ID" > "$detail_resp"
  status="$(jq -r '.status' "$detail_resp")"
  if [[ "$status" == "Succeeded" ]]; then
    delivered=1
    break
  fi
  sleep 1
done
if (( delivered == 0 )); then
  printf 'error: delivery %s did not reach Succeeded within 60s\n' "$DELIVERY_ID" >&2
  exit 1
fi

attempt_count="$(jq '.attempts | length' "$detail_resp")"
err_count="$(jq '[.attempts[] | select(.outcome == "HttpError" and .httpStatus == 503)] | length' "$detail_resp")"
ok_count="$(jq '[.attempts[] | select(.outcome == "Success")] | length' "$detail_resp")"
if [[ "$attempt_count" != "3" || "$err_count" != "2" || "$ok_count" != "1" ]]; then
  printf 'error: expected 3 attempts (2x 503 HttpError, 1x Success), got %s/%s/%s\n' "$attempt_count" "$err_count" "$ok_count" >&2
  exit 1
fi
printf 'ok - delivered after 2 failed attempts\n'

# 4. Dead-letter after 400
rej_resp="$TMP_DIR/rej.json"
rej_code="$(
  curl -sS -o "$rej_resp" -w '%{http_code}' \
    -X POST -H @"$ADMIN_HDR" -H 'Content-Type: application/json' \
    -d '{"url":"http://receiver:8080/webhooks/reject","eventTypes":["demo.reject"],"description":"hookbastion-demo-reject"}' \
    "$BASE_URL/api/v1/endpoints"
)"
if [[ "$rej_code" != "201" ]]; then
  printf 'error: failed to register reject endpoint (HTTP %s)\n' "$rej_code" >&2
  exit 1
fi
REJ_EP_ID="$(jq -r '.id' "$rej_resp")"
rm -f "$rej_resp"

pub2_resp="$TMP_DIR/pub2.json"
pub2_code="$(
  curl -sS -o "$pub2_resp" -w '%{http_code}' \
    -X POST -H @"$PUBLISH_HDR" -H 'Content-Type: application/json' \
    -d '{"eventType":"demo.reject","payload":{"reject":true}}' \
    "$BASE_URL/api/v1/messages"
)"
if [[ "$pub2_code" != "202" ]]; then
  printf 'error: failed to publish reject event (HTTP %s)\n' "$pub2_code" >&2
  exit 1
fi
REJ_DELIVERY_ID="$(jq -r --arg eid "$REJ_EP_ID" '.deliveries[]? | select(.endpointId == $eid) | .id' "$pub2_resp")"

deadline=$((SECONDS + 30))
dead_lettered=0
while (( SECONDS < deadline )); do
  curl -fsS -H @"$ADMIN_HDR" "$BASE_URL/api/v1/deliveries/$REJ_DELIVERY_ID" > "$detail_resp"
  if [[ "$(jq -r '.status' "$detail_resp")" == "DeadLettered" ]]; then
    dead_lettered=1
    break
  fi
  sleep 1
done
if (( dead_lettered == 0 )); then
  printf 'error: delivery %s did not reach DeadLettered within 30s\n' "$REJ_DELIVERY_ID" >&2
  exit 1
fi
printf 'ok - dead-lettered after a 400\n'

# 5. Replay accepted (202)
replay_code="$(
  curl -sS -o /dev/null -w '%{http_code}' \
    -X POST -H @"$ADMIN_HDR" \
    "$BASE_URL/api/v1/deliveries/$REJ_DELIVERY_ID/replay"
)"
if [[ "$replay_code" != "202" ]]; then
  printf 'error: expected 202 on replay, got %s\n' "$replay_code" >&2
  exit 1
fi
printf 'ok - replay accepted (202)\n'
