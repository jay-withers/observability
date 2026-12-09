#!/usr/bin/env bash
# Prints every repo's open security findings and checkov skips as Vulnerabilities_CL rows:
#   check-vulnerabilities.sh <owner> [run-url]
# A repo with no rows gets a `none` row, so clean reads apart from never reached.
# Only "no analysis"/"feature off" answers skip a source; any other failure fails the run.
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

# The jq that reads one file's checkov skips, as {path, line, id, reason}.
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

# A symlink is never followed out of the clone.
skips() {
  local dir="$work/clone/$1" sha f
  rm -rf "$dir"
  github_git "$1" clone --depth 1 --quiet "https://github.com/$owner/$1.git" "$dir"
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
  # Files, not arguments: one repo's alerts can pass Linux's 128 KB single-argument limit.
  alerts "$r" code-scanning state=open >"$work/code.json"
  alerts "$r" dependabot state=open >"$work/deps.json"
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

# Readers take only a run with this row as complete.
jq -cn --arg time "$time" --arg run "$run_url" '[{TimeGenerated: $time, Repo: "", Tool: "run-complete",
  Severity: "", State: "", RuleId: "", CveId: "", Package: "", Fixable: false, Location: "", Summary: "",
  AlertUrl: "", CreatedAt: null, RunUrl: $run}]' >>"$work/rows.jsonl"

# Printed only once every repo is read: a failed run prints nothing to post.
rows="$(jq -cs 'add // []' "$work/rows.jsonl")"
jq -rf "$(dirname "${BASH_SOURCE[0]}")/vulnerabilities-summary.jq" <<<"$rows" >&2
printf '%s\n' "$rows"
