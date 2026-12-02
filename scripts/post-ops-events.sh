#!/usr/bin/env bash
# Posts a JSON array of rows through the Logs Ingestion API, for the
# schedule-* workflows. The stream defaults to OpsEvents_CL; schedule-costs
# names Costs_CL:
#
#   post-ops-events.sh <rows.json> [table]
#
# The API takes at most 1 MB per request, so a larger file is posted in
# chunks of whole rows, each under POST_MAX_BYTES (default 900000, a margin
# under the limit), one after another; the first chunk refused fails the run.
# A chunk already posted stays posted: the readers take the latest run's
# rows, and a failed run's feed row says so.
#
# Needs an `az` login with Monitoring Metrics Publisher on the platform's
# events rule, and EVENTS_INGESTION_ENDPOINT and EVENTS_DCR_IMMUTABLE_ID in the
# environment (set on `dev` by github-repos for `send_events`). Fails loudly:
# a silent gap here would look exactly like a healthy night.
set -euo pipefail

if [[ $# -lt 1 || $# -gt 2 ]]; then
  echo "usage: $0 <rows.json> [table]" >&2
  exit 2
fi
rows="$1" table="${2:-OpsEvents_CL}"

if [[ -z "${EVENTS_INGESTION_ENDPOINT:-}" || -z "${EVENTS_DCR_IMMUTABLE_ID:-}" ]]; then
  echo "post-ops-events: EVENTS_INGESTION_ENDPOINT or EVENTS_DCR_IMMUTABLE_ID is not set." >&2
  exit 1
fi

token="$(az account get-access-token --resource https://monitor.azure.com --query accessToken -o tsv)"
max="${POST_MAX_BYTES:-900000}"
out="$(mktemp)" parts="$(mktemp -d)"
trap 'rm -rf "$out" "$parts"' EXIT
if (($(wc -c <"$rows") <= max)); then
  bodies=("$rows")
else
  # Greedy: each row joins the current chunk unless that would pass the limit.
  # A single row over it goes alone, and the API refuses it.
  jq -c --argjson max "$max" '
    reduce .[] as $r ({chunks: [[]], size: 2};
      (($r | tojson | utf8bytelength) + 1) as $n
      | if .size + $n > $max and (.chunks[-1] | length) > 0
        then .chunks += [[$r]] | .size = 2 + $n
        else .chunks[-1] += [$r] | .size += $n end)
    | .chunks[]' "$rows" | split -l 1 -a 4 - "$parts/chunk-"
  bodies=("$parts"/chunk-*)
fi

for body in "${bodies[@]}"; do
  code="$(curl -sS -o "$out" -w '%{http_code}' -X POST \
    "${EVENTS_INGESTION_ENDPOINT%/}/dataCollectionRules/${EVENTS_DCR_IMMUTABLE_ID}/streams/Custom-${table}?api-version=2023-01-01" \
    -H "Authorization: Bearer $token" -H "Content-Type: application/json" \
    --data @"$body")"
  # 204 is the only success: the API accepts a batch whole or not at all.
  if [[ "$code" != "204" ]]; then
    echo "post-ops-events: HTTP $code: $(cat "$out")" >&2
    exit 1
  fi
done
echo "post-ops-events: recorded $(jq length "$rows") $table row(s)$( ((${#bodies[@]} > 1)) && echo " in ${#bodies[@]} posts")." >&2
