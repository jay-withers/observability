#!/usr/bin/env bash
# Prints one OpsEvents_CL row per host's TLS certificate:
#   check-expiry.sh <hosts-file> [run-url]
# "host at server" asks that server for the host's certificate instead.
# A TLS handshake only, never an HTTP request, so a scale-to-zero app is not woken.
set -euo pipefail

if [[ $# -lt 1 ]]; then
  echo "usage: $0 <hosts-file> [run-url]" >&2
  exit 2
fi
hosts="$1" run_url="${2:-}"
warn_days="${EXPIRY_WARN_DAYS:-21}"
now="$(date -u +%s)"
time="$(date -u +%Y-%m-%dT%H:%M:%SZ)"

rows=()
while read -r line; do
  read -r host at server _ <<<"${line%%#*}" || true
  [[ -z "$host" ]] && continue
  name="$host"
  if [[ "$at" == at ]]; then name="$host at $server"; else server="$host"; fi

  if end="$(echo | timeout 20 openssl s_client -connect "$server:443" -servername "$host" 2>/dev/null \
    | openssl x509 -noout -enddate -checkhost "$host" 2>/dev/null)" && [[ "$end" == *"does match certificate"* ]]; then
    end="${end%%$'\n'*}"
    end="${end#notAfter=}"
    days=$(( ($(date -u -d "$end" +%s) - now) / 86400 ))
    if (( days < warn_days )); then status=expiring; else status=ok; fi
    detail="Certificate expires $(date -u -d "$end" +%Y-%m-%d) ($days days)."
  else
    status=failed
    detail="No TLS certificate for $host from $server:443."
  fi
  echo "$name: $status - $detail" >&2

  rows+=("$(jq -cn --arg time "$time" --arg name "$name" --arg status "$status" \
    --arg detail "$detail" --arg run "$run_url" \
    '{TimeGenerated: $time, Repo: "observability", Environment: "dev", Kind: "expiry",
      Name: $name, Status: $status, Detail: $detail, RunUrl: $run}')")
done < "$hosts"

printf '%s\n' "${rows[@]}" | jq -cs .
