#!/usr/bin/env bash
# Prints one OpsEvents_CL `heartbeat` row per Container Apps job, daily check and the deploy feed:
#   check-heartbeats.sh <workspace-customer-id> <subscription-id> [run-url]
# A job's cadence is learned from 30 days of logs: overdue past 1.5x its longest gap (2-hour floor).
# A deleted job or repo still gets a `removed` row, so its last `overdue` row stops being the latest
# and the alert clears. Needs Reader on the subscription: read on the workspace alone isn't enough.
set -euo pipefail

if [[ $# -lt 2 ]]; then
  echo "usage: $0 <workspace-customer-id> <subscription-id> [run-url]" >&2
  exit 2
fi
workspace="$1" subscription="$2" run_url="${3:-}"

graph="$(jq -n --arg s "$subscription" '{subscriptions: [$s],
  query: "resources | where type =~ \"microsoft.app/jobs\" | project name",
  options: {resultFormat: "objectArray", "$top": 1000}}')"
live="$(az rest --method post \
  --url "https://management.azure.com/providers/Microsoft.ResourceGraph/resources?api-version=2022-10-01" \
  --body "$graph" | jq -c '[.data[].name]')"
if [[ "$live" == "[]" ]]; then
  echo "Resource Graph lists no Container Apps jobs in $subscription; refusing to mark every job removed" >&2
  exit 1
fi

owner="${GITHUB_REPOSITORY_OWNER:-jay-withers}"
# A repo tagged `gcp` posts no drift rows any more, so it counts as gone.
# A GitHub outage shouldn't cost the job heartbeats: without the list, no drift root reads `removed`.
repos_known=true
if ! repos="$(gh repo list "$owner" --no-archived --limit 1000 --json name,repositoryTopics |
  jq -c '[.[] | select(any(.repositoryTopics[]?; .name == "gcp") | not) | .name]')"; then
  echo "gh repo list $owner failed; no drift root is marked removed this run" >&2
  repos_known=false repos='[]'
elif [[ "$repos" == "[]" ]]; then
  echo "gh lists no repositories for $owner; refusing to mark every drift root removed" >&2
  exit 1
fi

read -r -d '' query <<'KQL' || true
let starts = ContainerAppSystemLogs_CL
  | where isnotempty(JobName_s) and Reason_s == "SuccessfulCreate"
  | summarize start = min(TimeGenerated) by JobName_s, ExecutionName_s;
let gaps = starts
  | order by JobName_s asc, start asc
  | extend gap = iff(prev(JobName_s) == JobName_s, start - prev(start), timespan(null))
  | summarize maxgap = max(gap) by JobName_s;
let jobs = ContainerAppSystemLogs_CL
  | where isnotempty(JobName_s) and Reason_s == "Completed"
  | summarize completions = dcount(ExecutionName_s), lastok = max(TimeGenerated) by JobName_s
  | where completions >= 2
  | join kind=inner gaps on JobName_s
  | extend allowed = max_of(coalesce(maxgap, 0s) * 1.5, 2h)
  | extend removed = JobName_s !in~ (live)
  | project Name = JobName_s,
      Status = case(removed, "removed", now() - lastok > allowed, "overdue", "ok"),
      Detail = iff(removed,
        strcat("No longer exists. Last success ", format_datetime(lastok, "yyyy-MM-dd HH:mm"),
          " UTC; listed until it ages out of 30 days of logs."),
        strcat("Last success ", format_datetime(lastok, "yyyy-MM-dd HH:mm"),
          " UTC. Overdue after ", round(allowed / 1h, 1), "h (1.5x its longest gap in 30 days, at least 2h)."));
let deploys = Deployments_CL
  | summarize lastdeploy = max(TimeGenerated)
  | project Name = "Deployments_CL",
      Status = iff(isnull(lastdeploy) or now() - lastdeploy > 14d, "overdue", "ok"),
      Detail = iff(isnull(lastdeploy), "No deploy rows in 30 days.",
        strcat("Last deploy row ", format_datetime(lastdeploy, "yyyy-MM-dd HH:mm"), " UTC. Overdue after 14 days."));
let checks = OpsEvents_CL
  | where Kind in ("drift", "cost-feed", "vuln-feed", "delivery-feed", "expiry", "session")
  | extend Check = iff(Kind == "drift", strcat("drift ", Name), Kind),
      removed = repos_known and Kind == "drift" and tostring(split(Name, "/")[0]) !in~ (repos)
  | summarize lastrow = max(TimeGenerated) by Check, removed
  | project Name = strcat("check: ", Check),
      Status = case(removed, "removed", now() - lastrow > 36h, "overdue", "ok"),
      Detail = iff(removed,
        strcat("Its repo has left Azure or no longer exists under that name. Last row ", format_datetime(lastrow, "yyyy-MM-dd HH:mm"),
          " UTC; listed until it ages out of 30 days of rows."),
        strcat("Last row ", format_datetime(lastrow, "yyyy-MM-dd HH:mm"),
          " UTC. Overdue after 36h (a daily check)."));
union jobs, deploys, checks
| order by Name asc
KQL

# The live names go in as a KQL dynamic literal: JSON is valid there.
body="$(jq -n --arg q "let live = dynamic($live);"$'\n'"let repos = dynamic($repos);"$'\n'"let repos_known = $repos_known;"$'\n'"$query" '{query: $q, timespan: "P30D"}')"
result="$(az rest --method post \
  --url "https://api.loganalytics.io/v1/workspaces/$workspace/query" \
  --resource https://api.loganalytics.io --body "$body")"

time="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
jq -c --arg time "$time" --arg run "$run_url" '
  .tables[0] as $t
  | [$t.rows[] | [$t.columns[].name] as $c | [$c, .] | transpose | map({(.[0]): .[1]}) | add
     | {TimeGenerated: $time, Repo: "observability", Environment: "dev", Kind: "heartbeat",
        Name, Status, Detail, RunUrl: $run}]' <<<"$result" \
  | tee >(jq -r '.[] | "\(.Name): \(.Status) - \(.Detail)"' >&2)
