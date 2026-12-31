#!/usr/bin/env bash
# Prints one OpsEvents_CL `heartbeat` row per Container Apps job, daily check and the deploy feed:
#   check-heartbeats.sh <workspace-customer-id> <subscription-id> [run-url]
# A job's cadence is learned from 30 days of logs: overdue past 1.5x its longest gap (2-hour floor).
# security-testing's two ZAP jobs are the exception, as each deploy's self-check completes them
# without scanning: the passive one is judged on its own weekly scans, the active one not at all.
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

# The passive scan is weekly (`-zap`), the active one is only ever started by hand (`-zapfull`).
weekly="$(jq -c '[.[] | select(test("^caj-sectest-.+-zap$"))]' <<<"$live")"
manual="$(jq -c '[.[] | select(test("^caj-sectest-.+-zapfull$"))]' <<<"$live")"

owner="${GITHUB_REPOSITORY_OWNER:-jay-withers}"
# A repo tagged `gcp` or `aws` posts no drift rows any more, so it counts as gone. health's Azure
# standby still does, so the query keeps that root by name.
# A GitHub outage shouldn't cost the job heartbeats: without the list, no drift root reads `removed`.
repos_known=true
if ! repos="$(gh repo list "$owner" --no-archived --limit 1000 --json name,repositoryTopics |
  jq -c '[.[] | select(any(.repositoryTopics[]?; .name == "gcp" or .name == "aws") | not) | .name]')"; then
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
  | where JobName_s !in~ (weekly) and JobName_s !in~ (manual)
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
// The scanner logs `run_complete` only when it scans, so a self-check doesn't count.
let scans = union isfuzzy=true ContainerAppConsoleLogs_CL,
    (datatable(TimeGenerated: datetime, ContainerJobName_s: string, Log_s: string)[])
  | extend Job = column_ifexists("ContainerJobName_s", "")
  | where Job in~ (weekly) and Log_s has "run_complete"
  | extend line = parse_json(Log_s)
  | where tostring(line.event) == "run_complete" and toint(line.errored) == 0
  | summarize lastok = max(TimeGenerated) by Name = tolower(Job);
let scheduled = print Name = weekly
  | mv-expand Name to typeof(string)
  | where isnotempty(Name)
  | join kind=leftouter scans on Name
  // 7.5 days: a week, and time for a late Monday run before the next daily check.
  | project Name,
      Status = iff(isnull(lastok) or now() - lastok > 180h, "overdue", "ok"),
      Detail = iff(isnull(lastok), "No completed scan in 30 days of logs.",
        strcat("Last completed scan ", format_datetime(lastok, "yyyy-MM-dd HH:mm"),
          " UTC. Overdue after 7.5 days (it scans weekly)."));
let on_demand = print Name = manual
  | mv-expand Name to typeof(string)
  | where isnotempty(Name)
  | project Name, Status = "ok", Detail = "Run by hand, so no run is expected.";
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
        and Name !in~ ("health/terraform/standby")
  | summarize lastrow = max(TimeGenerated) by Check, removed
  | project Name = strcat("check: ", Check),
      Status = case(removed, "removed", now() - lastrow > 36h, "overdue", "ok"),
      Detail = iff(removed,
        strcat("Its repo has left Azure or no longer exists under that name. Last row ", format_datetime(lastrow, "yyyy-MM-dd HH:mm"),
          " UTC; listed until it ages out of 30 days of rows."),
        strcat("Last row ", format_datetime(lastrow, "yyyy-MM-dd HH:mm"),
          " UTC. Overdue after 36h (a daily check)."));
union jobs, scheduled, on_demand, deploys, checks
| order by Name asc
KQL

# The live names go in as a KQL dynamic literal: JSON is valid there.
body="$(jq -n --arg q "let live = dynamic($live);"$'\n'"let weekly = dynamic($weekly);"$'\n'"let manual = dynamic($manual);"$'\n'"let repos = dynamic($repos);"$'\n'"let repos_known = $repos_known;"$'\n'"$query" '{query: $q, timespan: "P30D"}')"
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
