#!/usr/bin/env bash
# Prints what every repo shipped, and the serious vulnerabilities it fixed, over 90 days as Delivery_CL rows:
#   check-delivery.sh <owner> [run-url]
# A released commit that changes nothing in an app's image has no Version: cd-tag
# publishes only when its paths change, so it may never be deployed.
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

# history <repo>: writes $work/log (commits with their tags) and $work/image (commits touching the image, or `all`).
history() {
  local dir="$work/clone/$1" workflow=.github/workflows/cd-tag.yml text paths=()
  : >"$work/log"
  echo all >"$work/image"
  # No blobs but cd-tag.yml's, and no background maintenance still writing while the clone is deleted.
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
  # Files, not arguments (Linux caps an argument at 128 KB). One severity at a time: unfiltered, one repo has over 11,000 fixed alerts.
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
