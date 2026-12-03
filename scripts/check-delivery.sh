#!/usr/bin/env bash
# Reads what every repository shipped, and which serious vulnerabilities it
# fixed, over the last 90 days, and prints them as Delivery_CL rows in a JSON
# array, for schedule-delivery.yml to post:
#
#   check-delivery.sh <owner> [run-url]
#
# Per repository (`gh repo list`, archived ones left out):
#
#   - The default branch's commits (first parent, so one per merged PR): a row
#     each, Kind `feat` or `fix` by its title's type, `deps` scopes left out,
#     or `renovate` when Renovate wrote it, whatever the title. Any other
#     commit is left out. Version is the lowest release tag holding it, and
#     ReleasedAt when that tag's own commit merged, which is when cd-tag
#     tagged it (the tags are lightweight, so have no date of their own).
#   - Critical and high alerts closed as fixed, from code scanning (Trivy,
#     CodeQL) and Dependabot: one `vuln-fixed` row for each period a tool's
#     CVE or rule was open, from its first alert opening to its last closing.
#     Alerts open at the same time are one period, and one that came back later
#     is another. A period with an alert still open isn't fixed, so has no row;
#     any finished before it keeps its own. An alert GitHub reopened keeps its first opening date and only its
#     last fix, so that one can't be told from a single long period. A source
#     that is off for the repo is skipped, as in check-vulnerabilities.sh.
#
# **A released commit that changes nothing in an app's image has no Version**,
# only a ReleasedAt: cd-tag publishes a release only when the paths it diffs
# changed, so a docs or CI fix may never be deployed, and waiting for a deploy
# would show it as "not live yet" for good. Those paths are read from the
# repo's own cd-tag.yml (a repo whose cd-tag.yml names none, as every one but
# the apps, has a Version on each released commit). They are today's, so a
# commit from before an app's source moved counts as released, not deployed.
#
# The last row is Kind `run-complete`, Repo empty: post-ops-events.sh posts
# chunks in order and stops at the first refused, so it lands only if every
# row before it did, and readers take only a run that has it.
#
# Needs GH_TOKEN with read access to metadata, contents, code scanning alerts
# and Dependabot alerts on every repo, as check-vulnerabilities.sh does.
set -euo pipefail
# A failure inside $(...) fails the run, not just the substitution.
shopt -s inherit_errexit

if [[ $# -lt 1 ]]; then
  echo "usage: $0 <owner> [run-url]" >&2
  exit 2
fi
owner="$1" run_url="${2:-}"

time="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# shellcheck source=scripts/github-feed.sh
source "$(dirname "${BASH_SOURCE[0]}")/github-feed.sh"
repos="$(list_repos)"

# history <repo>: writes $work/log (the default branch's commits, newest
# first, one line each with its release tags) and $work/image (the commits
# that change the app's image, or `all` for a repo that publishes none).
history() {
  local dir="$work/clone/$1" workflow=.github/workflows/cd-tag.yml text paths=()
  : >"$work/log"
  echo all >"$work/image"
  # Commits and trees only: no file's content is needed but cd-tag.yml's. Git
  # fetches that one on demand, and would start its background maintenance,
  # which can still be writing to the clone while it is deleted below.
  github_git "$1" clone --quiet --no-checkout --filter=blob:none --config maintenance.auto=false "https://github.com/$owner/$1.git" "$dir"
  # An empty repository has no HEAD, and nothing to read.
  if git -C "$dir" rev-parse --quiet --verify HEAD >/dev/null; then
    TZ=UTC git -C "$dir" log --first-parent --decorate=full --decorate-refs=refs/tags/ \
      --date=format-local:%Y-%m-%dT%H:%M:%SZ \
      --format='%H%x1f%cd%x1f%an <%ae>%x1f%D%x1f%s' >"$work/log"
    if [[ -n "$(git -C "$dir" ls-tree HEAD -- "$workflow")" ]]; then
      text="$(github_git "$1" -C "$dir" show "HEAD:$workflow")"
      # cd-tag's `changes` job: git diff --quiet "$prev_tag"..HEAD -- <paths>; then
      read -ra paths < <(sed -n 's/.*git diff --quiet .*\.\.HEAD -- \([^;]*\);.*/\1/p' <<<"$text") || true
      if ((${#paths[@]})); then
        git -C "$dir" log --first-parent --format=%H -- "${paths[@]}" >"$work/image"
      fi
    fi
  fi
  rm -rf "$dir"
}

for r in $repos; do
  # Each source goes to jq as a file, never on its command line, which Linux
  # caps at 128 KB an argument. Code scanning takes one severity at a time
  # (without the filter, one repo alone has over 11,000 fixed alerts), and
  # every state when none is named.
  alerts "$r" code-scanning severity=critical >"$work/critical.json"
  alerts "$r" code-scanning severity=high >"$work/high.json"
  alerts "$r" dependabot "state=open,fixed&severity=critical,high" >"$work/deps.json"
  for source in critical high deps; do
    if grep -qx off "$work/$source.json"; then
      echo '[]' >"$work/$source.json"
    fi
  done
  history "$r"
  jq -cn --arg time "$time" --arg run "$run_url" --arg repo "$r" --arg url "https://github.com/$owner/$r" \
    --rawfile log "$work/log" --rawfile image "$work/image" \
    --slurpfile critical "$work/critical.json" --slurpfile high "$work/high.json" --slurpfile deps "$work/deps.json" '
    ($time | fromdate - 90 * 86400 | todate) as $since
    | def row: {TimeGenerated: $time, Repo: $repo, Kind: "", Summary: "", Severity: "", Version: "",
                StartedAt: null, HappenedAt: null, ReleasedAt: null, Url: "", RunUrl: $run} + .;
      def lines: split("\n") | map(select(. != ""));
      # A release tag as numbers, to sort by; nothing for any other tag (v1).
      def semver: capture("^v?(?<a>\\d+)\\.(?<b>\\d+)\\.(?<c>\\d+)$") | [.a, .b, .c | tonumber];
      ($image | lines) as $images
    | (if $images == ["all"] then null else INDEX($images[]; .) end) as $built
    | ([foreach ($log | lines[] | split("\u001f")
                 | {sha: .[0], at: .[1], author: .[2], tags: .[3], title: (.[4:] | join(" "))}) as $c
          # Newest first, so the lowest tag so far is the first holding it.
          ({tag: null};
           .tag = ([.tag // empty,
                    ($c.tags | scan("refs/tags/([^, ]+)")[0] | {name: ., v: semver, at: $c.at})]
                   | min_by(.v)) | .commit = $c;
           .tag as $tag | .commit
           | select(.at >= $since)
           | (if .author | test("renovate"; "i") then "renovate"
              else (.title | capture("^(?<type>feat|fix)(\\((?<scope>[^)]*)\\))?!?:")
                    | select(.scope // "" | startswith("deps") | not) | .type) end) as $kind
           | {Kind: $kind, Summary: .title, HappenedAt: .at, ReleasedAt: $tag.at,
              Version: (if $built == null or $built[.sha] then $tag.name // "" else "" end),
              Url: ((.title | capture("\\(#(?<n>\\d+)\\)$") | "\($url)/pull/\(.n)") // "\($url)/commit/\(.sha)")})]
       + ([($critical[0][], $high[0][]
            | {tool: .tool.name, id: .rule.id, severity: .rule.security_severity_level,
               state, created_at, fixed_at, html_url}),
           ($deps[0][]
            | {tool: "dependabot", id: (.security_advisory | .cve_id // .ghsa_id),
               severity: .security_advisory.severity, state, created_at, fixed_at, html_url})]
          | group_by([.tool, .id])
          # A dismissed alert was never fixed, and is not open either.
          | map(map(select(.state == "open" or .state == "fixed")) | sort_by(.created_at)
                # Each period is the alerts in it: one joins the last period
                # if it opened before that one was all fixed, which a period
                # with an open alert never is.
                | reduce .[] as $alert ([];
                    if length > 0 and (.[-1] | any(.state == "open") or $alert.created_at <= (map(.fixed_at) | max))
                    then .[-1] += [$alert] else . + [[$alert]] end)
                | .[] | select((any(.state == "open") | not) and (map(.fixed_at) | max) >= $since))
          | map(max_by(.fixed_at) as $last
                | {Kind: "vuln-fixed", Summary: $last.id, HappenedAt: $last.fixed_at, Url: $last.html_url,
                   Severity: (if any(.severity == "critical") then "critical" else "high" end),
                   StartedAt: (map(.created_at) | min)})))
    | map(row)' >>"$work/rows.jsonl"
done

# The run's last row: posted only if every chunk before it was.
jq -cn --arg time "$time" --arg run "$run_url" '[{TimeGenerated: $time, Repo: "", Kind: "run-complete",
  Summary: "", Severity: "", Version: "", StartedAt: null, HappenedAt: null, ReleasedAt: null,
  Url: "", RunUrl: $run}]' >>"$work/rows.jsonl"

# Printed only once every repo is read: a failed run prints nothing to post.
jq -cs 'add' "$work/rows.jsonl" >"$work/rows.json"
jq -r 'map(select(.Repo != "") | .Kind) | group_by(.) | map("\(length) \(.[0])") | join(", ")' "$work/rows.json" >&2
cat "$work/rows.json"
