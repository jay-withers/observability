# shellcheck shell=bash
# shellcheck disable=SC2154 # tmp, out, err, status: set by lib.sh's setup and run
# scripts/check-vulnerabilities.sh against a stubbed `gh` (the repo list and
# the alerts API) and `git` (the clone, from a fixture directory per repo).

vulns=("$ROOT/scripts/check-vulnerabilities.sh" jay-withers https://run.example/1)

# stub_github <repo>...: `gh repo list` names the repos; `gh api` answers each
# repos/jay-withers/<repo>/<kind>/alerts with $tmp/gh/<repo>/<kind>.json
# (printed as is, so two arrays are two pages), or, with
# $tmp/gh/<repo>/<kind>.status, fails with that HTTP status. No file at all
# is an empty page. `git clone` copies $tmp/src/<repo> (an empty repo when
# missing), and HEAD is abc123.
stub_github() {
  export GH_TOKEN=ghs_secret-token
  jq -cn '$ARGS.positional | map({name: .})' --args "$@" >"$tmp/repos.json"
  mkdir -p "$tmp/gh" "$tmp/src"
  stub gh <<SH
printf '%s\n' "\$*" >>"$tmp/gh-calls"
if [[ "\$1 \$2" == "repo list" ]]; then cat "$tmp/repos.json"; exit 0; fi
path="\${@: -1}"
path="\${path%%\?*}"
repo="\$(cut -d/ -f3 <<<"\$path")" kind="\$(cut -d/ -f4 <<<"\$path")"
f="$tmp/gh/\$repo/\$kind"
if [[ -f "\$f.status" ]]; then
  echo "gh: Something (HTTP \$(cat "\$f.status"))" >&2
  exit 1
fi
if [[ -f "\$f.json" ]]; then cat "\$f.json"; else echo '[]'; fi
SH
  stub git <<SH
if [[ "\$1" == clone ]]; then
  url="\${@: -2:1}" dir="\${@: -1}"
  echo "\$url" >>"$tmp/clone-urls"
  repo="\$(basename "\$url" .git)"
  mkdir -p "\$dir"
  if [[ -f "$tmp/src/\$repo.fail" ]]; then echo "fatal: could not read from \$url" >&2; exit 128; fi
  [[ -d "$tmp/src/\$repo" ]] && cp -r "$tmp/src/\$repo/." "\$dir/"
  exit 0
fi
if [[ "\$1" == -C && "\$3 \$4" == "rev-parse HEAD" ]]; then echo abc123; exit 0; fi
exit 1
SH
}

# A Trivy image alert (its message names the package and fixed version), a
# CodeQL note, and a rule with only a plain severity.
code_alerts() {
  cat <<'JSON'
[{"tool": {"name": "Trivy"}, "html_url": "https://github.com/jay-withers/health/security/code-scanning/1",
  "created_at": "2026-11-30T10:00:00Z",
  "rule": {"id": "CVE-2026-1234", "severity": "error", "security_severity_level": "critical",
           "description": "openssl: buffer overflow"},
  "most_recent_instance": {"location": {"path": "library/openssl", "start_line": 1},
    "message": {"text": "Package: libssl3\nInstalled Version: 3.0.2\nVulnerability CVE-2026-1234\nSeverity: CRITICAL\nFixed Version: 3.0.13\nLink: x"}}}]
[{"tool": {"name": "CodeQL"}, "html_url": "https://github.com/jay-withers/health/security/code-scanning/2",
  "created_at": "2026-11-29T10:00:00Z",
  "rule": {"id": "cs/useless-assignment", "severity": "note", "description": "Useless assignment"},
  "most_recent_instance": {"location": {"path": "app/src/A.cs", "start_line": 42}, "message": {"text": "x"}}},
 {"tool": {"name": "CodeQL"}, "html_url": "u", "created_at": "2026-11-29T10:00:00Z",
  "rule": {"id": "cs/warn", "severity": "warning", "description": "Warn"},
  "most_recent_instance": {"location": {"path": "b.cs"}, "message": {"text": "Fixed Version: 1"}}}]
JSON
}

dependabot_alerts() {
  cat <<'JSON'
[{"html_url": "https://github.com/jay-withers/health/security/dependabot/7", "created_at": "2026-11-28T10:00:00Z",
  "dependency": {"package": {"name": "requests"}, "manifest_path": "uv.lock"},
  "security_advisory": {"ghsa_id": "GHSA-aaaa-bbbb-cccc", "cve_id": "CVE-2026-9", "severity": "moderate", "summary": "Leaks headers"},
  "security_vulnerability": {"first_patched_version": {"identifier": "2.33.0"}}},
 {"html_url": "https://github.com/jay-withers/health/security/dependabot/8", "created_at": "2026-11-28T10:00:00Z",
  "dependency": {"package": {"name": "left-pad"}, "manifest_path": "package-lock.json"},
  "security_advisory": {"ghsa_id": "GHSA-dddd-eeee-ffff", "cve_id": null, "severity": "high", "summary": "Pads wrong"},
  "security_vulnerability": {"first_patched_version": null}}]
JSON
}

test_vulns_usage() {
  run "$ROOT/scripts/check-vulnerabilities.sh"
  assert_eq "$status" 2 status
}

test_vulns_needs_a_token() {
  stub_github health
  unset GH_TOKEN
  run "${vulns[@]}"
  assert_eq "$status" 1 status
  assert_contains "$err" "GH_TOKEN is not set" stderr
}

test_vulns_no_repos_fails() {
  stub_github
  run "${vulns[@]}"
  assert_eq "$status" 1 status
  assert_eq "$out" "" stdout
  assert_contains "$err" "lists no repositories for jay-withers" stderr
}

test_vulns_maps_code_scanning_alerts_across_pages() {
  stub_github health
  mkdir -p "$tmp/gh/health"
  code_alerts >"$tmp/gh/health/code-scanning.json"

  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_contains "$(cat "$tmp/gh-calls")" "api --paginate repos/jay-withers/health/code-scanning/alerts?state=open&per_page=100" "paginated, open only"
  assert_eq "$(field length)" 3 "both pages' rows"
  assert_eq "$(field '.[0] | [.Tool, .Severity, .State, .RuleId, .CveId, .Package, .Fixable, .Location, .Summary, .AlertUrl, .CreatedAt] | map(tostring) | join("|")')" \
    "trivy|critical|open|CVE-2026-1234|CVE-2026-1234|libssl3|true|library/openssl:1|openssl: buffer overflow|https://github.com/jay-withers/health/security/code-scanning/1|2026-11-30T10:00:00Z" "Trivy row"
  assert_eq "$(field '.[1] | [.Tool, .Severity, .CveId, .Package, .Fixable, .Location] | map(tostring) | join("|")')" \
    "codeql|note|||false|app/src/A.cs:42" "CodeQL note: no CVE, no package, not fixable"
  assert_eq "$(field '.[2] | [.Severity, .Location, .Fixable] | map(tostring) | join("|")')" "medium|b.cs|false" \
    "warning read as medium; Fixable only from a Trivy message"
}

test_vulns_maps_dependabot_alerts() {
  stub_github health
  mkdir -p "$tmp/gh/health"
  dependabot_alerts >"$tmp/gh/health/dependabot.json"

  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(field '.[0] | [.Tool, .Severity, .RuleId, .CveId, .Package, .Fixable, .Location, .Summary] | map(tostring) | join("|")')" \
    "dependabot|medium|GHSA-aaaa-bbbb-cccc|CVE-2026-9|requests|true|uv.lock|Leaks headers" "moderate as medium, patched"
  assert_eq "$(field '.[1] | [.Severity, .CveId, .Fixable] | map(tostring) | join("|")')" \
    "high|GHSA-dddd-eeee-ffff|false" "no CVE: the GHSA; no patch: not fixable"
}

test_vulns_every_row_shares_the_run() {
  stub_github health finances
  mkdir -p "$tmp/gh/health"
  dependabot_alerts >"$tmp/gh/health/dependabot.json"

  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(field '[.[].TimeGenerated] | unique | length')" 1 "one TimeGenerated"
  assert_eq "$(field '[.[].RunUrl] | unique | join(",")')" https://run.example/1 RunUrl
  assert_eq "$(field '[.[].Repo] | unique | join(",")')" finances,health "both repos"
  assert_eq "$(field '[.[] | keys | join(",")] | unique | length')" 1 "every row has the same columns"
}

test_vulns_403_and_404_skip_that_source() {
  stub_github health
  mkdir -p "$tmp/gh/health"
  echo 403 >"$tmp/gh/health/dependabot.status"
  echo 404 >"$tmp/gh/health/code-scanning.status"

  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_contains "$err" "health: dependabot not readable" stderr
  assert_contains "$err" "health: code-scanning not readable" stderr
  assert_eq "$(field '.[0].Tool')" none "read as no findings"
}

test_vulns_other_api_failures_fail_the_run() {
  stub_github health
  mkdir -p "$tmp/gh/health"
  echo 502 >"$tmp/gh/health/dependabot.status"

  run "${vulns[@]}"
  assert_eq "$status" 1 status
  assert_eq "$out" "" stdout
  assert_contains "$err" "health: dependabot failed" stderr
}

test_vulns_a_clean_repo_gets_a_none_row() {
  stub_github career

  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(field length)" 1 "one row"
  assert_eq "$(field '.[0] | [.Repo, .Tool, .Severity, .State] | join("|")')" "career|none||open" "none row"
}

test_vulns_reads_checkov_skips_from_all_three_places() {
  stub_github market-agent
  local src="$tmp/src/market-agent"
  mkdir -p "$src/terraform/modules" "$src/scripts"
  cat >"$src/terraform/main.tf" <<'TF'
resource "x" "y" {
  # checkov:skip=CKV_AZURE_42: purge protection deliberately off
  #checkov:skip=CKV2_AZURE_1
}
TF
  cat >"$src/terraform/modules/kv.tf" <<'TF'
  # checkov:skip=CKV_TF_1:pinned by semver
TF
  cat >"$src/.checkov.yaml" <<'YAML'
framework: terraform
skip-check:
  - CKV_AZURE_59  # public access stays on
  - CKV_AZURE_33
quiet: true
YAML
  cat >"$src/scripts/checkov-per-env.sh" <<'SH'
# --skip-check CKV_GIT_1 ("repository should be private"): every repo is public.
checkov -d terraform --quiet --skip-check CKV_GIT_1
SH
  cat >"$src/.pre-commit-config.yaml" <<'YAML'
      - id: terraform_checkov
        args:
          - --args=--skip-check CKV_AZURE_206,CKV_AZURE_190
YAML

  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(field '[.[] | select(.Tool == "checkov") | .RuleId] | sort | join(",")')" \
    "CKV2_AZURE_1,CKV_AZURE_190,CKV_AZURE_206,CKV_AZURE_33,CKV_AZURE_42,CKV_AZURE_59,CKV_GIT_1,CKV_TF_1" "every skip"
  assert_eq "$(field '[.[] | [.State, .Severity, (.Fixable | tostring)] | join("|")] | unique | join(",")')" \
    "accepted|waived|false" "accepted, waived, not fixable"
  assert_eq "$(field '.[] | select(.RuleId == "CKV_AZURE_42") | [.Summary, .Location, .AlertUrl] | join("|")')" \
    "purge protection deliberately off|terraform/main.tf:2|https://github.com/jay-withers/market-agent/blob/abc123/terraform/main.tf#L2" "inline skip"
  assert_eq "$(field '.[] | select(.RuleId == "CKV2_AZURE_1") | .Summary')" "no reason given" "inline skip with no reason"
  assert_eq "$(field '.[] | select(.RuleId == "CKV_TF_1") | .Summary')" "pinned by semver" "reason with no space"
  assert_eq "$(field '.[] | select(.RuleId == "CKV_AZURE_59") | [.Summary, .Location] | join("|")')" \
    "public access stays on|.checkov.yaml:3" "config skip with a comment"
  assert_eq "$(field '.[] | select(.RuleId == "CKV_AZURE_33") | .Summary')" "no reason given" "config skip with none"
  assert_eq "$(field '.[] | select(.RuleId == "CKV_GIT_1") | [.Summary, .Location] | join("|")')" \
    '--skip-check CKV_GIT_1 ("repository should be private"): every repo is public.|scripts/checkov-per-env.sh:2' \
    "wrapper skip: the comment that names it, not counted twice"
  assert_eq "$(field '.[] | select(.RuleId == "CKV_AZURE_206") | .Location')" ".pre-commit-config.yaml:3" "pre-commit skip"
}

test_vulns_never_prints_the_token() {
  stub_github health
  touch "$tmp/src/health.fail"

  run "${vulns[@]}"
  assert_eq "$status" 1 status
  assert_contains "$(cat "$tmp/clone-urls")" "https://x-access-token:ghs_secret-token@github.com/jay-withers/health.git" "clone URL"
  assert_contains "$err" "health: git clone failed" stderr
  [[ "$err$out" != *ghs_secret-token* ]] || fail "the token was printed: $err"
}
