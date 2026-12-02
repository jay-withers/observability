#!/usr/bin/env bash
# Reads every repository's open security findings from GitHub, and its
# accepted checkov skips, and prints them as Vulnerabilities_CL rows in a JSON
# array, for schedule-vulnerabilities.yml to post:
#
#   check-vulnerabilities.sh <owner> [run-url]
#
# Per repository (`gh repo list`, archived ones left out; an empty list fails
# the run rather than reading every repo as clean):
#
#   - Code scanning's open alerts (Trivy, CodeQL, any other tool), one row
#     each. Severity is the rule's security severity when it has one (Trivy's
#     CVEs and CodeQL's security queries do), else its plain one, which for a
#     quality alert says nothing about risk: error low, warning and note
#     note. Trivy's message names the package and any fixed version, so a
#     Trivy row says whether a fix exists; for other tools Fixable is false.
#   - Dependabot's open alerts, one row each (moderate is read as medium).
#   - checkov's skips, State `accepted` and Severity `waived`, one row per
#     skip: inline `checkov:skip=` comments in *.tf, Dockerfile* and YAML,
#     `skip-check` in .checkov.yaml/.yml, and `--skip-check` in
#     scripts/checkov*.sh and .pre-commit-config.yaml. Only skips: the
#     pre-commit gate blocks any other failing check from merging, so a skip
#     is the only way a checkov finding reaches main. Read from a shallow
#     clone of the default branch.
#   - A repo with no rows at all gets one Tool `none` row, so a clean repo
#     reads differently from one the feed never reached. One where code
#     scanning and Dependabot are both off gets a Tool `unscanned` row.
#
# Code scanning answers 404 "no analysis found" where nothing has been
# analysed, and 403 when Advanced Security is off; Dependabot 403 when its
# alerts are disabled. Only those answers skip a source for the repo (and say
# so on stderr). Any other failure fails the run.
#
# The last row is Tool `run-complete`, Repo empty: post-ops-events.sh posts
# chunks in order and stops at the first refused, so it lands only if every
# row before it did, and readers take only a run that has it.
#
# Needs GH_TOKEN with read access to metadata, contents, code scanning alerts
# and Dependabot alerts on every repo: the workflow mints one from the
# jay-withers-security-feed GitHub App. The token goes to git only in its
# environment, and is masked out of any error git prints.
set -euo pipefail
# A failure inside $(...) fails the run, not just the substitution.
shopt -s inherit_errexit

if [[ $# -lt 1 ]]; then
  echo "usage: $0 <owner> [run-url]" >&2
  exit 2
fi
owner="$1" run_url="${2:-}"

if [[ -z "${GH_TOKEN:-}" ]]; then
  echo "check-vulnerabilities: GH_TOKEN is not set." >&2
  exit 1
fi

repos="$(gh repo list "$owner" --no-archived --limit 1000 --json name | jq -r '.[].name' | sort)"
if [[ -z "$repos" ]]; then
  echo "gh lists no repositories for $owner; refusing to read every repo as clean" >&2
  exit 1
fi

time="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# What GitHub answers, with a 403 or 404, when a source is off for a repo.
# Any other refusal (a permission the App lacks, "Resource not accessible by
# integration", a rate limit) fails the run.
disabled='no analysis found|Advanced Security must be enabled|Code scanning is not enabled|Dependabot alerts are disabled|Dependabot alerts are not enabled'

# alerts <repo> <code-scanning|dependabot>: the open alerts as one JSON array
# (every page), or `off` when the source is disabled for the repo.
alerts() {
  local pages
  if pages="$(gh api --paginate "repos/$owner/$1/$2/alerts?state=open&per_page=100" 2>"$work/gh-err")"; then
    jq -cs 'add // []' <<<"$pages"
  elif grep -qE 'HTTP 40[34]' "$work/gh-err" && printf '%s\n%s' "$pages" "$(cat "$work/gh-err")" | grep -qiE "$disabled"; then
    echo "check-vulnerabilities: $1: $2 is off ($(head -n 1 "$work/gh-err")); skipped." >&2
    echo off
  else
    echo "check-vulnerabilities: $1: $2 failed: $(cat "$work/gh-err")" >&2
    return 1
  fi
}

# The jq that reads one file's checkov skips, as {path, line, id, reason}.
# $mode `inline`: `checkov:skip=CKV_X: reason` comments (Terraform, Dockerfile,
# YAML). $mode `config`: the IDs on a skip-check line and on the list items
# under it, with the line's own comment as the reason, else the first
# whole-line comment naming that exact ID. A reason carries on over the
# whole-line comments straight after it (up to one naming another skip), and
# is cut at 300 characters.
read -r -d '' skips_jq <<'JQ' || true
def ckv: "CKV2?_[A-Z0-9_]+";
def names($id): test("(^|[^A-Za-z0-9_])" + $id + "([^A-Za-z0-9_]|$)");
[split("\n") | to_entries[]
 | {n: (.key + 1), raw: .value,
    whole: (.value | test("^\\s*(#|//)")),
    code: (.value | sub("#.*$"; "")),
    comment: ((.value | capture("(#|//)\\s*(?<c>.*)$").c // "") | gsub("\\s+$"; ""))}] as $lines
| def more($i):
    reduce $lines[$i + 1:][] as $l ({done: false, out: []};
      if .done then .
      elif $l.whole and $l.comment != "" and ($l.raw | test("checkov:skip=|skip[-_]check") | not)
      then .out += [$l.comment] else .done = true end) | .out;
  def reason($first; $i):
    if $first == "" then "" else [$first] + more($i) | join(" ") | gsub("\\s+"; " ")
      | if length > 300 then .[:299] + "…" else . end end;
  if $mode == "inline" then
    $lines | to_entries[] | .key as $i | .value
    | (.raw | capture("checkov:skip=(?<id>" + ckv + ")(:(?<r>.*))?")) as $m
    | {path: $path, line: .n, id: $m.id, reason: reason(($m.r // "") | gsub("^\\s+|\\s+$"; ""); $i)}
  else
    (reduce ($lines | to_entries[]) as $e ({out: [], open: false};
      $e.value as $l
      | if ($l.code | test("skip[-_]check")) then
          .out += [$l.code | scan(ckv) | {line: $l.n, id: ., reason: $l.comment}] | .open = true
        elif .open and ($l.code | test("^\\s*(-\\s*)?[\"']?" + ckv)) then
          .out += [$l.code | scan(ckv) | {line: $l.n, id: ., reason: $l.comment}]
        elif .open and ($l.code | test("^\\s*$")) then .
        else .open = false end) | .out[])
    | .id as $id
    | {path: $path, line, id,
       reason: (if .reason != "" then .reason
                else (first($lines | to_entries[] | select(.value.whole and (.value.comment | names($id))))
                      | reason(.value.comment; .key)) // "" end)}
  end
JQ

# skips <repo>: every checkov skip on the default branch, as {sha, skips}.
# The token reaches git through GIT_CONFIG_* in its environment, never its
# arguments or the clone's .git/config. A symlink, to a file or a directory,
# is never followed out of the clone.
skips() {
  local dir="$work/clone/$1" sha f auth
  rm -rf "$dir"
  auth="$(printf 'x-access-token:%s' "$GH_TOKEN" | base64 | tr -d '\n')"
  if ! GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=http.https://github.com/.extraHeader \
    GIT_CONFIG_VALUE_0="Authorization: basic $auth" \
    git clone --depth 1 --quiet "https://github.com/$owner/$1.git" "$dir" 2>"$work/git-err"; then
    local why
    why="$(cat "$work/git-err")"
    why="${why//$GH_TOKEN/***}"
    echo "check-vulnerabilities: $1: git clone failed: ${why//$auth/***}" >&2
    return 1
  fi
  # An empty repository clones with no HEAD: no skips, and no commit to link to.
  sha="$(git -C "$dir" rev-parse HEAD 2>/dev/null || echo HEAD)"
  {
    # grep -r (not -R) skips the symlinks it meets.
    (cd "$dir" && grep -rlE --include='*.tf' --include='Dockerfile*' --include='*.yml' --include='*.yaml' \
      'checkov:skip=CKV' . || true) | while IFS= read -r f; do
      jq -cRs --arg path "${f#./}" --arg mode inline "$skips_jq" "$dir/$f"
    done
    for f in .checkov.yaml .checkov.yml .pre-commit-config.yaml scripts/checkov*.sh; do
      [[ -f "$dir/$f" && "$(realpath "$dir/$f")" == "$(realpath "$dir")/$f" ]] || continue
      jq -cRs --arg path "$f" --arg mode config "$skips_jq" "$dir/$f"
    done
  } | jq -cs --arg sha "$sha" '{sha: $sha, skips: .}'
  rm -rf "$dir"
}

for r in $repos; do
  # Each source goes to jq as a file, never on its command line: one repo's
  # alerts can pass Linux's 128 KB limit on a single argument
  # (MAX_ARG_STRLEN), which fails the exec with "Argument list too long".
  alerts "$r" code-scanning >"$work/code.json"
  alerts "$r" dependabot >"$work/deps.json"
  skips "$r" >"$work/waived.json"
  # Both sources off: nothing was scanned, which must never read as clean.
  unscanned=false
  if grep -qx off "$work/code.json" && grep -qx off "$work/deps.json"; then
    unscanned=true
  fi
  for source in code deps; do
    if grep -qx off "$work/$source.json"; then
      echo '[]' >"$work/$source.json"
    fi
  done
  jq -cn --arg time "$time" --arg run "$run_url" --arg owner "$owner" --arg repo "$r" \
    --slurpfile code "$work/code.json" --slurpfile deps "$work/deps.json" \
    --slurpfile waived "$work/waived.json" --argjson unscanned "$unscanned" '
    $code[0] as $code | $deps[0] as $deps | $waived[0] as $waived
    | def row: {TimeGenerated: $time, Repo: $repo, Tool: "", Severity: "", State: "open",
              RuleId: "", CveId: "", Package: "", Fixable: false, Location: "", Summary: "",
              AlertUrl: "", CreatedAt: null, RunUrl: $run} + .;
    ([$code[]
      | ((.tool.name // "unknown") | ascii_downcase) as $tool
      # Only Trivy writes "Package:" and "Fixed Version:" lines.
      | (if $tool == "trivy" then .most_recent_instance.message.text // "" else "" end) as $msg
      | (.most_recent_instance.location // {}) as $loc
      | {Tool: $tool,
         # A security query has a security severity (Trivy CVEs, CodeQL
         # security queries). A quality alert has only its plain one, which
         # says nothing about risk: error low, warning and note note.
         Severity: (.rule.security_severity_level
                    // ({error: "low", warning: "note", note: "note"}[.rule.severity // ""])
                    // (.rule.severity // "")),
         RuleId: (.rule.id // ""),
         CveId: (if (.rule.id // "") | test("^(CVE|GHSA)-"; "i") then .rule.id else "" end),
         Package: (($msg | capture("Package: (?<p>[^\\n]+)").p // "") | gsub("^\\s+|\\s+$"; "")),
         Fixable: (($msg | capture("Fixed Version: (?<v>[^\\n]*)").v // "") | test("\\S")),
         Location: (($loc.path // "") + (if $loc.start_line then ":\($loc.start_line)" else "" end)),
         Summary: (.rule.description // ""),
         AlertUrl: (.html_url // ""), CreatedAt: .created_at} | row]
     + [$deps[]
      | {Tool: "dependabot",
         Severity: ((.security_advisory.severity // "") | if . == "moderate" then "medium" else . end),
         RuleId: (.security_advisory.ghsa_id // ""),
         CveId: (.security_advisory.cve_id // .security_advisory.ghsa_id // ""),
         Package: (.dependency.package.name // ""),
         Fixable: (.security_vulnerability.first_patched_version != null),
         Location: (.dependency.manifest_path // ""),
         Summary: (.security_advisory.summary // ""),
         AlertUrl: (.html_url // ""), CreatedAt: .created_at} | row]
     + [$waived.skips[]
      | {Tool: "checkov", Severity: "waived", State: "accepted", RuleId: .id,
         Location: "\(.path):\(.line)",
         Summary: (if .reason == "" then "no reason given" else .reason end),
         AlertUrl: "https://github.com/\($owner)/\($repo)/blob/\($waived.sha)/\(.path)#L\(.line)"} | row])
    | if $unscanned then . + [{Tool: "unscanned"} | row]
      elif length == 0 then [{Tool: "none"} | row] else . end' >>"$work/rows.jsonl"
done

# The run's last row: posted only if every chunk before it was, so a reader
# takes a run with this row as complete and passes over one without.
jq -cn --arg time "$time" --arg run "$run_url" '[{TimeGenerated: $time, Repo: "", Tool: "run-complete",
  Severity: "", State: "", RuleId: "", CveId: "", Package: "", Fixable: false, Location: "", Summary: "",
  AlertUrl: "", CreatedAt: null, RunUrl: $run}]' >>"$work/rows.jsonl"

# Printed only once every repo is read: a failed run prints nothing to post.
rows="$(jq -cs 'add // []' "$work/rows.jsonl")"
jq -r 'map(select(.Repo != "")) | "\(map(.Repo) | unique | length) repo(s): \(map(select(.State == "open" and .Severity == "critical")) | length) critical, \(map(select(.State == "open" and .Severity == "high")) | length) high open; \(map(select(.State == "accepted")) | length) waiver(s); \(map(select(.Tool == "unscanned")) | length) unscanned"' <<<"$rows" >&2
printf '%s\n' "$rows"
