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
#     CVEs do), else its plain severity (error high, warning medium, note
#     note). Trivy's message names the package and any fixed version, so a
#     Trivy row says whether a fix exists; for other tools Fixable is false.
#   - Dependabot's open alerts, one row each (moderate is read as medium).
#   - checkov's skips, State `accepted` and Severity `waived`, one row per
#     skip: inline `checkov:skip=` comments in *.tf, `skip-check` in
#     .checkov.yaml/.yml, and `--skip-check` in scripts/checkov*.sh and
#     .pre-commit-config.yaml. Only skips: the pre-commit gate blocks any
#     other failing check from merging, so a skip is the only way a checkov
#     finding reaches main. Read from a shallow clone of the default branch.
#   - A repo with no rows at all gets one Tool `none` row, so a clean repo
#     reads differently from one the feed never reached.
#
# Code scanning answers 404 where nothing has been analysed and 403 where it
# is off, as Dependabot does when its alerts are disabled: that source is
# skipped for the repo (and said on stderr). Any other failure fails the run.
#
# Needs GH_TOKEN with read access to metadata, contents, code scanning alerts
# and Dependabot alerts on every repo: the workflow mints one from the
# jay-withers-security-feed GitHub App. The token goes to git only inside the
# clone URL, and is masked out of any error git prints.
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

# alerts <repo> <code-scanning|dependabot>: the open alerts as one JSON array
# (every page), or [] when the endpoint answers 403 or 404.
alerts() {
  local pages
  if pages="$(gh api --paginate "repos/$owner/$1/$2/alerts?state=open&per_page=100" 2>"$work/gh-err")"; then
    jq -cs 'add // []' <<<"$pages"
  elif grep -qE 'HTTP 40[34]' "$work/gh-err"; then
    echo "check-vulnerabilities: $1: $2 not readable ($(head -n 1 "$work/gh-err")); skipped." >&2
    echo '[]'
  else
    echo "check-vulnerabilities: $1: $2 failed: $(cat "$work/gh-err")" >&2
    return 1
  fi
}

# skips <repo>: every checkov skip on the default branch, as {path, line, id, reason}.
skips() {
  local dir="$work/clone/$1" sha
  rm -rf "$dir"
  if ! git clone --depth 1 --quiet "https://x-access-token:${GH_TOKEN}@github.com/$owner/$1.git" "$dir" 2>"$work/git-err"; then
    local why
    why="$(cat "$work/git-err")"
    echo "check-vulnerabilities: $1: git clone failed: ${why//$GH_TOKEN/***}" >&2
    return 1
  fi
  # An empty repository clones with no HEAD: no skips, and no commit to link to.
  sha="$(git -C "$dir" rev-parse HEAD 2>/dev/null || echo HEAD)"
  {
    # Inline: `# checkov:skip=CKV_AZURE_42: reason`.
    (cd "$dir" && grep -rnE --include='*.tf' 'checkov:skip=CKV' . || true) | jq -cR '
      capture("^\\./(?<path>[^:]+):(?<line>[0-9]+):.*checkov:skip=(?<id>CKV2?_[A-Z0-9_]+)(:(?<reason>.*))?")
      | {path, line: (.line | tonumber), id, reason: ((.reason // "") | gsub("^\\s+|\\s+$"; ""))}'
    # Config and wrappers: the IDs on a skip-check line, and on the list
    # items under it. The reason is the line's own comment, else the first
    # whole-line comment in the file that names the check.
    for f in .checkov.yaml .checkov.yml .pre-commit-config.yaml scripts/checkov*.sh; do
      [[ -f "$dir/$f" ]] || continue
      jq -cRs --arg path "$f" '
        [split("\n") | to_entries[]
         | {n: (.key + 1), code: (.value | sub("#.*$"; "")),
            comment: ((.value | capture("#\\s*(?<c>.*)$").c // "") | gsub("\\s+$"; ""))}] as $lines
        | reduce $lines[] as $l ({out: [], open: false};
            if ($l.code | test("skip[-_]check")) then
              .out += [$l.code | scan("CKV2?_[A-Z0-9_]+") | {line: $l.n, id: ., reason: $l.comment}] | .open = true
            elif .open and ($l.code | test("^\\s*(-\\s*)?[\"'"'"']?CKV2?_")) then
              .out += [$l.code | scan("CKV2?_[A-Z0-9_]+") | {line: $l.n, id: ., reason: $l.comment}]
            elif .open and ($l.code | test("^\\s*$")) then .
            else .open = false end)
        | .out[] | .id as $id
        | {path: $path, line, id,
           reason: (if .reason != "" then .reason
                    else (first($lines[] | select((.code | test("^\\s*$")) and (.comment | contains($id))) | .comment) // "") end)}' \
        "$dir/$f"
    done
  } | jq -cs --arg sha "$sha" '{sha: $sha, skips: .}'
  rm -rf "$dir"
}

for r in $repos; do
  code="$(alerts "$r" code-scanning)"
  deps="$(alerts "$r" dependabot)"
  waived="$(skips "$r")"
  jq -cn --arg time "$time" --arg run "$run_url" --arg owner "$owner" --arg repo "$r" \
    --argjson code "$code" --argjson deps "$deps" --argjson waived "$waived" '
    def row: {TimeGenerated: $time, Repo: $repo, Tool: "", Severity: "", State: "open",
              RuleId: "", CveId: "", Package: "", Fixable: false, Location: "", Summary: "",
              AlertUrl: "", CreatedAt: null, RunUrl: $run} + .;
    ([$code[]
      | ((.tool.name // "unknown") | ascii_downcase) as $tool
      # Only Trivy writes "Package:" and "Fixed Version:" lines.
      | (if $tool == "trivy" then .most_recent_instance.message.text // "" else "" end) as $msg
      | (.most_recent_instance.location // {}) as $loc
      | {Tool: $tool,
         Severity: (.rule.security_severity_level
                    // ({error: "high", warning: "medium", note: "note"}[.rule.severity // ""])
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
    | if length == 0 then [{Tool: "none"} | row] else . end' >>"$work/rows.jsonl"
done

# Printed only once every repo is read: a failed run prints nothing to post.
jq -cs 'add // []' "$work/rows.jsonl" \
  | tee >(jq -r '"\(map(.Repo) | unique | length) repo(s): \(map(select(.State == "open" and .Severity == "critical")) | length) critical, \(map(select(.State == "open" and .Severity == "high")) | length) high open; \(map(select(.State == "accepted")) | length) waiver(s)"' >&2)
