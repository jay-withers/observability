# shellcheck shell=bash
# shellcheck disable=SC2154 # tmp, out, err, status: set by lib.sh's setup and run
# scripts/check-vulnerabilities.sh against a stubbed `gh` (the repo list and
# the alerts API) and `git` (the clone, from a fixture directory per repo).

vulns=("$ROOT/scripts/check-vulnerabilities.sh" jay-withers https://run.example/1)

# stub_github <repo>...: `gh repo list` names the repos; `gh api` answers each
# repos/jay-withers/<repo>/<kind>/alerts with $tmp/gh/<repo>/<kind>.json
# (printed as is, so two arrays are two pages), or, with
# $tmp/gh/<repo>/<kind>.status ("<code> <message>"), fails as gh does: the
# message and code on stderr. No file at all is an empty page. `git clone`
# copies $tmp/src/<repo> (an empty repo when missing), keeps the
# .git/config real git would write (the URL it was given) in
# $tmp/git-configs, and its auth header in $tmp/git-auth; HEAD is abc123.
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
  read -r code message <"\$f.status"
  echo "gh: \$message (HTTP \$code)" >&2
  exit 1
fi
if [[ -f "\$f.json" ]]; then cat "\$f.json"; else echo '[]'; fi
SH
  stub git <<SH
if [[ "\$1" == clone ]]; then
  url="\${@: -2:1}" dir="\${@: -1}"
  printf '%s\n' "\$*" >>"$tmp/clone-args"
  echo "\${GIT_CONFIG_KEY_0:-}=\${GIT_CONFIG_VALUE_0:-}" >>"$tmp/git-auth"
  repo="\$(basename "\$url" .git)"
  mkdir -p "\$dir/.git"
  printf '[remote "origin"]\n\turl = %s\n' "\$url" >"\$dir/.git/config"
  cat "\$dir/.git/config" >>"$tmp/git-configs"
  if [[ -f "$tmp/src/\$repo.fail" ]]; then
    echo "fatal: could not read from \$url with GH_TOKEN=\$GH_TOKEN and \${GIT_CONFIG_VALUE_0:-}" >&2
    exit 128
  fi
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

# rows: the last run's stdout without its run-complete row.
rows() {
  jq -c 'map(select(.Tool != "run-complete"))' <<<"$out"
}

# rfield <jq-filter>: field, over rows.
rfield() {
  jq -r "$1" <<<"$(rows)"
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
  assert_eq "$(rfield length)" 3 "both pages' rows"
  assert_eq "$(rfield '.[0] | [.Tool, .Severity, .State, .RuleId, .CveId, .Package, .Fixable, .Location, .Summary, .AlertUrl, .CreatedAt] | map(tostring) | join("|")')" \
    "trivy|critical|open|CVE-2026-1234|CVE-2026-1234|libssl3|true|library/openssl:1|openssl: buffer overflow|https://github.com/jay-withers/health/security/code-scanning/1|2026-11-30T10:00:00Z" "Trivy row"
  assert_eq "$(rfield '.[1] | [.Tool, .Severity, .CveId, .Package, .Fixable, .Location] | map(tostring) | join("|")')" \
    "codeql|note|||false|app/src/A.cs:42" "CodeQL note: no CVE, no package, not fixable"
  assert_eq "$(rfield '.[2] | [.Severity, .Location, .Fixable] | map(tostring) | join("|")')" "note|b.cs|false" \
    "a quality warning reads as note; Fixable only from a Trivy message"
}

test_vulns_maps_dependabot_alerts() {
  stub_github health
  mkdir -p "$tmp/gh/health"
  dependabot_alerts >"$tmp/gh/health/dependabot.json"

  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(rfield '.[0] | [.Tool, .Severity, .RuleId, .CveId, .Package, .Fixable, .Location, .Summary] | map(tostring) | join("|")')" \
    "dependabot|medium|GHSA-aaaa-bbbb-cccc|CVE-2026-9|requests|true|uv.lock|Leaks headers" "moderate as medium, patched"
  assert_eq "$(rfield '.[1] | [.Severity, .CveId, .Fixable] | map(tostring) | join("|")')" \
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
  assert_eq "$(rfield '[.[].Repo] | unique | join(",")')" finances,health "both repos"
  assert_eq "$(field '[.[] | keys | join(",")] | unique | length')" 1 "every row has the same columns"
}

# GitHub's own "this is off" answers skip that source for the repo.
test_vulns_a_disabled_source_is_skipped() {
  stub_github health finances
  mkdir -p "$tmp/gh/health" "$tmp/gh/finances"
  echo "403 Dependabot alerts are disabled for this repository." >"$tmp/gh/health/dependabot.status"
  echo "404 no analysis found" >"$tmp/gh/finances/code-scanning.status"

  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_contains "$err" "health: dependabot is off" stderr
  assert_contains "$err" "finances: code-scanning is off" stderr
  assert_eq "$(rfield '[.[] | "\(.Repo):\(.Tool)"] | join(",")')" "finances:none,health:none" "one source left: read as no findings"
}

# Both off: nothing was scanned, which is not clean.
test_vulns_both_sources_off_is_unscanned() {
  stub_github health
  mkdir -p "$tmp/gh/health"
  echo "403 Advanced Security must be enabled for this repository to use code scanning." >"$tmp/gh/health/code-scanning.status"
  echo "403 Dependabot alerts are not enabled for this repository." >"$tmp/gh/health/dependabot.status"

  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(rfield '[.[] | .Tool] | join(",")')" unscanned "unscanned, not none"
}

# Any other 403 (the App lacks a permission, a rate limit) or 404 fails the
# run: read as "off", it would hide every finding behind a clean tile.
test_vulns_other_403s_fail_the_run() {
  local message
  for message in "403 Resource not accessible by integration" "403 API rate limit exceeded" "404 Not Found"; do
    stub_github health
    mkdir -p "$tmp/gh/health"
    echo "$message" >"$tmp/gh/health/dependabot.status"

    run "${vulns[@]}"
    assert_eq "$status" 1 "status for $message"
    assert_eq "$out" "" "stdout for $message"
    assert_contains "$err" "health: dependabot failed" "stderr for $message"
  done
}

test_vulns_other_api_failures_fail_the_run() {
  stub_github health
  mkdir -p "$tmp/gh/health"
  echo "502 Bad Gateway" >"$tmp/gh/health/dependabot.status"

  run "${vulns[@]}"
  assert_eq "$status" 1 status
  assert_eq "$out" "" stdout
  assert_contains "$err" "health: dependabot failed" stderr
}

test_vulns_a_clean_repo_gets_a_none_row() {
  stub_github career

  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(rfield length)" 1 "one row"
  assert_eq "$(rfield '.[0] | [.Repo, .Tool, .Severity, .State] | join("|")')" "career|none||open" "none row"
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
  assert_eq "$(rfield '[.[] | [.State, .Severity, (.Fixable | tostring)] | join("|")] | unique | join(",")')" \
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
  assert_contains "$err" "health: git clone failed" stderr
  local auth
  auth="$(printf 'x-access-token:ghs_secret-token' | base64 | tr -d '\n')"
  [[ "$err$out" != *ghs_secret-token* && "$err$out" != *"$auth"* ]] || fail "the token was printed: $err"
}

# The token reaches git in its environment only: never in its arguments, and
# so never in the URL the clone's .git/config keeps.
test_vulns_the_token_is_not_in_the_clone() {
  stub_github health

  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_contains "$(cat "$tmp/clone-args")" "https://github.com/jay-withers/health.git" "clone URL"
  [[ "$(cat "$tmp/clone-args" "$tmp/git-configs")" != *ghs_secret-token* ]] || fail "token in argv or .git/config"
  assert_eq "$(cat "$tmp/git-auth")" \
    "http.https://github.com/.extraHeader=Authorization: basic $(printf 'x-access-token:ghs_secret-token' | base64 | tr -d '\n')" "auth header"
}

# The run ends with one run-complete row, Repo empty, the run's time and URL:
# post-ops-events posts it last, so it lands only if every row before did.
test_vulns_the_run_ends_with_a_sentinel() {
  stub_github health finances

  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(field '.[-1] | [.Tool, .Repo, .RunUrl] | join("|")')" "run-complete||https://run.example/1" "last row"
  assert_eq "$(field '[.[] | select(.Tool == "run-complete")] | length')" 1 "one sentinel"
  assert_eq "$(field '[.[].TimeGenerated] | unique | length')" 1 "same time as the rest"
  assert_contains "$err" "2 repo(s): 0 critical" "the summary leaves it out"
}

# The summary goes to stderr before the JSON, never into it.
test_vulns_stdout_is_only_the_json() {
  stub_github health

  run "${vulns[@]}"
  assert_eq "$status" 0 status
  jq -e 'type == "array"' <<<"$out" >/dev/null || fail "stdout is not one JSON array: $out"
  assert_contains "$err" "1 repo(s):" stderr
}

# A CodeQL quality alert has no security severity, and its plain one says
# nothing about risk: error reads low. A security query keeps its own.
test_vulns_codeql_quality_alerts_are_not_high() {
  stub_github health
  mkdir -p "$tmp/gh/health"
  cat >"$tmp/gh/health/code-scanning.json" <<'JSON'
[{"tool": {"name": "CodeQL"}, "html_url": "u1", "created_at": "2026-11-29T10:00:00Z",
  "rule": {"id": "cs/quality-error", "severity": "error", "description": "Quality"},
  "most_recent_instance": {"location": {"path": "a.cs"}}},
 {"tool": {"name": "CodeQL"}, "html_url": "u2", "created_at": "2026-11-29T10:00:00Z",
  "rule": {"id": "cs/sql-injection", "severity": "error", "security_severity_level": "high", "description": "SQLi"},
  "most_recent_instance": {"location": {"path": "b.cs"}}}]
JSON

  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(rfield '[.[] | "\(.RuleId)=\(.Severity)"] | join(",")')" "cs/quality-error=low,cs/sql-injection=high" severities
}

# Inline skips are read from Dockerfiles and YAML (Kubernetes, GitHub
# Actions) as well as Terraform.
test_vulns_inline_skips_in_dockerfiles_and_yaml() {
  stub_github health
  local src="$tmp/src/health"
  mkdir -p "$src/app" "$src/k8s"
  printf 'FROM x\n# checkov:skip=CKV_DOCKER_2: no HEALTHCHECK, the platform probes it\n' >"$src/app/Dockerfile"
  printf 'kind: Pod\n# checkov:skip=CKV_K8S_8: liveness from the mesh\n' >"$src/k8s/pod.yaml"
  printf 'on: push\n# checkov:skip=CKV_GHA_7\n' >"$src/k8s/wf.yml"

  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(rfield '[.[] | "\(.RuleId)@\(.Location)"] | sort | join(",")')" \
    "CKV_DOCKER_2@app/Dockerfile:2,CKV_GHA_7@k8s/wf.yml:2,CKV_K8S_8@k8s/pod.yaml:2" "every inline skip"
}

# A reason over several comment lines is one line, up to the next skip, and
# cut at 300 characters.
test_vulns_a_reason_carries_on_over_comment_lines() {
  stub_github health
  local src="$tmp/src/health"
  mkdir -p "$src/terraform"
  cat >"$src/terraform/main.tf" <<'TF'
resource "x" "y" {
  # checkov:skip=CKV_AZURE_189: public access stays enabled. Restricting it needs a
  #   private endpoint, which costs more
  # than the data is worth.
  # checkov:skip=CKV2_AZURE_32: no private endpoint, as above.
  name = "y"
  # an unrelated comment
}
TF
  {
    printf '  # checkov:skip=CKV_TF_1: %s\n' "$(printf 'a%.0s' {1..200})"
    printf '  # %s\n' "$(printf 'b%.0s' {1..200})"
  } >"$src/terraform/long.tf"

  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(rfield '.[] | select(.RuleId == "CKV_AZURE_189") | .Summary')" \
    "public access stays enabled. Restricting it needs a private endpoint, which costs more than the data is worth." "joined"
  assert_eq "$(rfield '.[] | select(.RuleId == "CKV2_AZURE_32") | .Summary')" "no private endpoint, as above." "stops at code"
  assert_eq "$(rfield '.[] | select(.RuleId == "CKV_TF_1") | .Summary | length')" 300 "capped"
}

# A symlink in the clone, to a file or a directory, is never followed out of
# it: a repo can't make the feed read files elsewhere on the runner.
test_vulns_symlinks_are_not_followed() {
  stub_github health
  local src="$tmp/src/health" outside="$tmp/outside"
  mkdir -p "$src" "$outside/scripts"
  printf '# checkov:skip=CKV_OUT_1: outside\n' >"$outside/secret.tf"
  printf 'skip-check:\n  - CKV_OUT_2\n' >"$outside/checkov.yaml"
  printf 'checkov --skip-check CKV_OUT_3\n' >"$outside/scripts/checkov.sh"
  ln -s "$outside/secret.tf" "$src/linked.tf"
  ln -s "$outside" "$src/linked-dir"
  ln -s "$outside/checkov.yaml" "$src/.checkov.yaml"
  ln -s "$outside/scripts" "$src/scripts"

  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(rfield '[.[] | .Tool] | join(",")')" none "nothing read through a link"
}

# One repo's alerts can be far over Linux's 128 KB limit on a single
# argument (MAX_ARG_STRLEN): the first real run died with "Argument list too
# long" passing them to jq on its command line. Every source goes in by file.
test_vulns_a_repo_with_more_than_128kb_of_alerts() {
  stub_github health
  mkdir -p "$tmp/gh/health"
  jq -cn '[range(800) | {html_url: "https://github.com/jay-withers/health/security/dependabot/\(.)",
    created_at: "2026-11-28T10:00:00Z",
    dependency: {package: {name: "pkg-\(.)"}, manifest_path: "uv.lock"},
    security_advisory: {ghsa_id: "GHSA-\(.)", cve_id: "CVE-2026-\(.)", severity: "high", summary: ("x" * 200)},
    security_vulnerability: {first_patched_version: null}}]' >"$tmp/gh/health/dependabot.json"
  jq -c '[.[] | {tool: {name: "Trivy"}, html_url: .html_url, created_at: .created_at,
    rule: {id: .security_advisory.cve_id, security_severity_level: "high", description: .security_advisory.summary},
    most_recent_instance: {location: {path: "img"}, message: {text: "Package: p\nFixed Version: 1"}}}]' \
    "$tmp/gh/health/dependabot.json" >"$tmp/gh/health/code-scanning.json"
  (($(wc -c <"$tmp/gh/health/dependabot.json") > 131072)) || fail "fixture under 128 KB"
  local src="$tmp/src/health"
  mkdir -p "$src/terraform"
  for i in $(seq 1 1500); do
    printf '  # checkov:skip=CKV_AZURE_%d: %s\n' "$i" "$(printf 'reason %.0s' {1..20})"
  done >"$src/terraform/main.tf"

  run "${vulns[@]}"
  assert_eq "$status" 0 "status ($err)"
  assert_eq "$(rfield '[.[] | select(.Tool == "dependabot")] | length')" 800 "every Dependabot alert"
  assert_eq "$(rfield '[.[] | select(.Tool == "trivy")] | length')" 800 "every code scanning alert"
  assert_eq "$(rfield '[.[] | select(.Tool == "checkov")] | length')" 1500 "every skip"
}

# The summary counts what obsview's Security page does: a Trivy CVE with no
# fixed version is waiting upstream; a Trivy secret, which has no fixed version
# either, and every other tool's finding are to act on.
test_vulns_summary_splits_waiting_upstream() {
  local rows
  rows="$(jq -cn '
    def r: {Repo: "health", Tool: "trivy", State: "open", Severity: "critical", CveId: "CVE-2026-1", Fixable: false} + .;
    [({} | r), ({Severity: "medium"} | r),
     ({Fixable: true} | r),
     ({CveId: ""} | r),
     ({Tool: "codeql", CveId: "", Severity: "high"} | r),
     ({Tool: "dependabot", Severity: "high"} | r),
     ({Tool: "checkov", State: "accepted", Severity: "waived", CveId: ""} | r),
     ({Repo: "toolchain", Tool: "unscanned", Severity: "", CveId: ""} | r),
     ({Repo: "", Tool: "run-complete", State: "", Severity: "", CveId: ""} | r)]')"
  assert_eq "$(jq -rf "$ROOT/scripts/vulnerabilities-summary.jq" <<<"$rows")" \
    "2 repo(s): 2 critical and 2 high to act on; 2 more waiting upstream (1 critical); 1 waiver(s); 1 unscanned" summary
}
