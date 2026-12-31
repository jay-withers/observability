# shellcheck shell=bash
# shellcheck disable=SC2154 # tmp, out, err, status: set by lib.sh's setup and run
# stub_az <rows-json> [live-jobs-json] [live-repos-json]
stub_az() {
  export GITHUB_REPOSITORY_OWNER=jay-withers
  jq -cn --argjson names "${3:-[\"health\", \"observability\"]}" '[$names[] | {name: .}]' >"$tmp/repos.json"
  stub gh <<SH
printf '%s\n' "\$*" >"$tmp/gh-args"
cat "$tmp/repos.json"
SH
  jq -cn --argjson rows "$1" '{tables: [{name: "PrimaryResult",
    columns: [{name: "Name"}, {name: "Status"}, {name: "Detail"}], rows: $rows}]}' >"$tmp/result.json"
  jq -cn --argjson names "${2:-[\"caj-gymlog-sync-dev\"]}" '{data: [$names[] | {name: .}]}' >"$tmp/graph.json"
  stub az <<SH
while ((\$#)); do
  case "\$1" in
    --url) url="\$2" ;;
    --body) body="\$2" ;;
  esac
  shift
done
case "\$url" in
  *ResourceGraph*) printf '%s' "\$body" >"$tmp/graph-body"; cat "$tmp/graph.json" ;;
  *) echo "\$url" >"$tmp/url"; printf '%s' "\$body" >"$tmp/body"; cat "$tmp/result.json" ;;
esac
SH
}

test_heartbeats_usage() {
  run "$ROOT/scripts/check-heartbeats.sh" ws-123
  assert_eq "$status" 2 status
}

test_heartbeats_request() {
  stub_az '[]'

  run "$ROOT/scripts/check-heartbeats.sh" ws-123 sub-1
  assert_eq "$status" 0 status
  assert_eq "$(cat "$tmp/url")" https://api.loganalytics.io/v1/workspaces/ws-123/query URL
  assert_eq "$(jq -r .timespan "$tmp/body")" P30D timespan
  assert_contains "$(jq -r .query "$tmp/body")" "union jobs, scheduled, on_demand, deploys, checks" query
  assert_eq "$(jq -c .subscriptions "$tmp/graph-body")" '["sub-1"]' "graph subscriptions"
  assert_contains "$(jq -r .query "$tmp/graph-body")" 'microsoft.app/jobs' "graph query"
}

test_heartbeats_passes_live_jobs_to_kql() {
  stub_az '[]' '["caj-gymlog-sync-dev", "caj-marketagent-dev-agent-sp500"]'

  run "$ROOT/scripts/check-heartbeats.sh" ws-123 sub-1
  assert_eq "$status" 0 status
  assert_eq "$(jq -r .query "$tmp/body" | head -1)" \
    'let live = dynamic(["caj-gymlog-sync-dev","caj-marketagent-dev-agent-sp500"]);' "first KQL line"
  assert_contains "$(jq -r .query "$tmp/body")" '!in~ (live)' "jobs filtered on live"
}

test_heartbeats_passes_live_repos_to_kql() {
  stub_az '[]' '["caj-gymlog-sync-dev"]' '["health", "observability"]'

  run "$ROOT/scripts/check-heartbeats.sh" ws-123 sub-1
  assert_eq "$status" 0 status
  assert_contains "$(cat "$tmp/gh-args")" "repo list jay-withers --no-archived" "gh repo list"
  assert_eq "$(jq -r .query "$tmp/body" | sed -n 4,5p)" \
    $'let repos = dynamic(["health","observability"]);\nlet repos_known = true;' "fourth and fifth KQL lines"
}

# A deploy's self-check completes both ZAP jobs, so their completions say nothing about a scan.
test_heartbeats_judges_the_zap_jobs_apart() {
  stub_az '[]' '["caj-sectest-dev-zap", "caj-sectest-dev-zapfull", "caj-career-dev-backup"]'

  run "$ROOT/scripts/check-heartbeats.sh" ws-123 sub-1
  assert_eq "$status" 0 status
  local query
  query="$(jq -r .query "$tmp/body")"
  assert_eq "$(sed -n 2,3p <<<"$query")" \
    $'let weekly = dynamic(["caj-sectest-dev-zap"]);\nlet manual = dynamic(["caj-sectest-dev-zapfull"]);' \
    "second and third KQL lines"
  assert_contains "$query" 'JobName_s !in~ (weekly) and JobName_s !in~ (manual)' "left out of learned cadences"
  assert_contains "$query" 'tostring(line.event) == "run_complete" and toint(line.errored) == 0' "real scans only"
  assert_contains "$query" 'now() - lastok > 180h' "weekly allowance"
}

# A repo on Google Cloud or AWS posts no drift rows, so its old ones must not read overdue.
test_heartbeats_leaves_out_repos_off_azure() {
  stub_az '[]'
  stub gh <<'SH'
printf '[{"name":"health","repositoryTopics":[{"name":"gcp"}]},{"name":"career","repositoryTopics":[{"name":"azure"}]},{"name":"renovate","repositoryTopics":null},{"name":"repo-agent","repositoryTopics":[{"name":"aws"}]}]'
SH

  run "$ROOT/scripts/check-heartbeats.sh" ws-123 sub-1
  assert_eq "$status" 0 status
  assert_eq "$(jq -r .query "$tmp/body" | sed -n 4p)" 'let repos = dynamic(["career","renovate"]);' repos
}

# health is tagged gcp, but its standby's nightly check still posts here.
test_heartbeats_keeps_watching_healths_standby() {
  stub_az '[]'

  run "$ROOT/scripts/check-heartbeats.sh" ws-123 sub-1
  assert_contains "$(jq -r .query "$tmp/body")" \
    'and Name !in~ ("health/terraform/standby")' "the standby's root is never removed"
}

test_heartbeats_lists_the_owners_repos() {
  stub_az '[]'
  export GITHUB_REPOSITORY_OWNER=someone-else

  run "$ROOT/scripts/check-heartbeats.sh" ws-123 sub-1
  assert_contains "$(cat "$tmp/gh-args")" "repo list someone-else " "gh repo list owner"
}

test_heartbeats_gh_failure_skips_removed_roots() {
  stub_az '[]'
  stub gh <<'SH'
exit 1
SH

  run "$ROOT/scripts/check-heartbeats.sh" ws-123 sub-1
  assert_eq "$status" 0 status
  assert_contains "$(jq -r .query "$tmp/body")" 'let repos_known = false;' "repos_known"
  assert_contains "$err" "gh repo list jay-withers failed" stderr
}

test_heartbeats_drift_of_a_gone_repo_reads_removed() {
  stub_az '[]'

  run "$ROOT/scripts/check-heartbeats.sh" ws-123 sub-1
  local checks
  checks="$(jq -r .query "$tmp/body" | sed -n '/^let checks/,/^union/p')"
  assert_contains "$checks" \
    'removed = repos_known and Kind == "drift" and tostring(split(Name, "/")[0]) !in~ (repos)' \
    "only a drift root, by its repo, against the live repos"
  assert_contains "$checks" 'case(removed, "removed"' "removed before overdue"
}

test_heartbeats_no_live_repos_fails() {
  stub_az '[]' '["caj-gymlog-sync-dev"]' '[]'

  run "$ROOT/scripts/check-heartbeats.sh" ws-123 sub-1
  assert_eq "$status" 1 status
  assert_eq "$out" "" stdout
  assert_contains "$err" "lists no repositories" stderr
}

test_heartbeats_no_live_jobs_fails() {
  stub_az '[]' '[]'

  run "$ROOT/scripts/check-heartbeats.sh" ws-123 sub-1
  assert_eq "$status" 1 status
  assert_eq "$out" "" stdout
  assert_contains "$err" "lists no Container Apps jobs" stderr
}

test_heartbeats_maps_rows() {
  stub_az '[
    ["caj-gymlog-sync-dev", "ok", "Last success 2026-11-05 09:00 UTC."],
    ["Deployments_CL", "overdue", "No deploy rows in 30 days."]]'

  run "$ROOT/scripts/check-heartbeats.sh" ws-123 sub-1 https://run.example/1
  assert_eq "$status" 0 status
  assert_eq "$(field length)" 2 "row count"
  assert_eq "$(field '.[0] | "\(.Name)|\(.Status)|\(.Detail)"')" \
    "caj-gymlog-sync-dev|ok|Last success 2026-11-05 09:00 UTC." "first row"
  assert_eq "$(field '.[1].Status')" overdue "second row's Status"
  assert_eq "$(field '[.[] | .Kind, .Repo, .Environment, .RunUrl] | unique | join(",")')" \
    "dev,heartbeat,https://run.example/1,observability" "Kind, Repo, Environment and RunUrl"
}

test_heartbeats_no_rows() {
  stub_az '[]'

  run "$ROOT/scripts/check-heartbeats.sh" ws-123 sub-1
  assert_eq "$out" "[]" stdout
}

# The Kinds are listed, not derived: a new daily check goes in that list.
test_heartbeats_covers_every_daily_check() {
  stub_az '[]'

  run "$ROOT/scripts/check-heartbeats.sh" ws-123 sub-1
  local checks
  checks="$(jq -r .query "$tmp/body" | sed -n '/^let checks/,/^union/p')"
  assert_contains "$checks" \
    'where Kind in ("drift", "cost-feed", "vuln-feed", "delivery-feed", "expiry", "session")' "daily checks"
  assert_contains "$checks" 'now() - lastrow > 36h, "overdue"' "overdue after 36h"
}
