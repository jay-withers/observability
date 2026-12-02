# shellcheck shell=bash
# shellcheck disable=SC2154 # tmp, out, err, status: set by lib.sh's setup and run
# scripts/post-ops-events.sh against a stubbed `az` (the token) and `curl`.

# stub_curl <http-code> [response-body]: answers with that code, and keeps
# its arguments one per line in $tmp/curl-args.
stub_curl() {
  stub az <<'SH'
echo token-abc
SH
  printf '%s' "${2:-}" >"$tmp/curl-body"
  stub curl <<SH
printf '%s\n' "\$@" >"$tmp/curl-args"
while ((\$#)); do
  if [[ "\$1" == -o ]]; then cat "$tmp/curl-body" >"\$2"; fi
  shift
done
printf '%s' "$1"
SH
  echo '[{"Name": "a"}, {"Name": "b"}]' >"$tmp/rows.json"
  export EVENTS_INGESTION_ENDPOINT=https://dce.example.ingest.monitor.azure.com/
  export EVENTS_DCR_IMMUTABLE_ID=dcr-123
}

test_post_usage() {
  run "$ROOT/scripts/post-ops-events.sh"
  assert_eq "$status" 2 "status with no arguments"
  run "$ROOT/scripts/post-ops-events.sh" a b c
  assert_eq "$status" 2 "status with three arguments"
}

test_post_needs_the_ingestion_settings() {
  stub_curl 204
  unset EVENTS_DCR_IMMUTABLE_ID

  run "$ROOT/scripts/post-ops-events.sh" "$tmp/rows.json"
  assert_eq "$status" 1 status
  assert_contains "$err" "is not set" stderr
  [[ ! -f "$tmp/curl-args" ]] || fail "posted without the settings"
}

test_post_defaults_to_ops_events() {
  stub_curl 204

  run "$ROOT/scripts/post-ops-events.sh" "$tmp/rows.json"
  assert_eq "$status" 0 status
  grep -qxF \
    "https://dce.example.ingest.monitor.azure.com/dataCollectionRules/dcr-123/streams/Custom-OpsEvents_CL?api-version=2023-01-01" \
    "$tmp/curl-args" || fail "URL (trailing slash trimmed, OpsEvents_CL stream): $(cat "$tmp/curl-args")"
  grep -qxF "Authorization: Bearer token-abc" "$tmp/curl-args" || fail "no bearer token header"
  grep -qxF "@$tmp/rows.json" "$tmp/curl-args" || fail "rows not sent as the body"
  assert_contains "$err" "recorded 2 OpsEvents_CL row(s)" stderr
}

test_post_names_the_table() {
  stub_curl 204

  run "$ROOT/scripts/post-ops-events.sh" "$tmp/rows.json" Costs_CL
  assert_eq "$status" 0 status
  grep -q '/streams/Custom-Costs_CL?' "$tmp/curl-args" || fail "not posted to the Costs_CL stream"
  assert_contains "$err" "recorded 2 Costs_CL row(s)" stderr
}

test_post_fails_on_an_error_response() {
  stub_curl 400 '{"error": "bad row"}'

  run "$ROOT/scripts/post-ops-events.sh" "$tmp/rows.json"
  assert_eq "$status" 1 status
  assert_contains "$err" 'HTTP 400: {"error": "bad row"}' stderr
}

test_post_treats_200_as_failure() {
  stub_curl 200

  run "$ROOT/scripts/post-ops-events.sh" "$tmp/rows.json"
  assert_eq "$status" 1 "status (204 is the only success)"
}

# stub_curl_log <code-per-call>...: each call answers with the next code (the
# last repeating) and appends its body to $tmp/bodies, one per line.
stub_curl_log() {
  stub az <<'SH'
echo token-abc
SH
  printf '%s\n' "$@" >"$tmp/codes"
  stub curl <<SH
n=\$(( \$(cat "$tmp/count" 2>/dev/null || echo 0) + 1 ))
echo "\$n" >"$tmp/count"
total=\$(wc -l <"$tmp/codes")
while ((\$#)); do
  case "\$1" in
    -o) : >"\$2" ;;
    --data) jq -c . "\${2#@}" >>"$tmp/bodies" ;;
  esac
  shift
done
sed -n "\$(( n < total ? n : total ))p" "$tmp/codes" | tr -d '\n'
SH
  export EVENTS_INGESTION_ENDPOINT=https://dce.example/ EVENTS_DCR_IMMUTABLE_ID=dcr-123
}

# The Logs Ingestion API takes 1 MB a request: a larger file goes in chunks
# of whole rows, each under the limit, every row once and in order.
test_post_splits_a_large_file_into_chunks() {
  stub_curl_log 204
  jq -cn '[range(10) | {Name: "row-\(.)", Detail: ("x" * 40)}]' >"$tmp/big.json"
  export POST_MAX_BYTES=200

  run "$ROOT/scripts/post-ops-events.sh" "$tmp/big.json" Vulnerabilities_CL
  assert_eq "$status" 0 status
  (($(wc -l <"$tmp/bodies") > 1)) || fail "posted in one request"
  while read -r body; do
    (($(printf '%s' "$body" | wc -c) <= 200)) || fail "a chunk over the limit: $body"
  done <"$tmp/bodies"
  assert_eq "$(jq -sc 'add | map(.Name)' "$tmp/bodies")" "$(jq -c 'map(.Name)' "$tmp/big.json")" "every row, once, in order"
  assert_contains "$err" "recorded 10 Vulnerabilities_CL row(s) in $(wc -l <"$tmp/bodies") posts" stderr
}

# A refused chunk fails the run at once, so the workflow's feed row reads
# `failed` rather than `ok`.
test_post_stops_at_the_first_refused_chunk() {
  stub_curl_log 204 413 204
  jq -cn '[range(10) | {Name: "row-\(.)", Detail: ("x" * 40)}]' >"$tmp/big.json"
  export POST_MAX_BYTES=200

  run "$ROOT/scripts/post-ops-events.sh" "$tmp/big.json"
  assert_eq "$status" 1 status
  assert_eq "$(wc -l <"$tmp/bodies" | tr -d ' ')" 2 "posts tried"
  assert_contains "$err" "HTTP 413" stderr
}
