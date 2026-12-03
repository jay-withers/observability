# shellcheck shell=bash
# shellcheck disable=SC2154 # tmp, out, err, status: set by lib.sh's setup and run
# scripts/check-delivery.sh against a stubbed `gh` and real git history: `git
# clone` is answered from a repository the test builds under $tmp/src.

delivery=("$ROOT/scripts/check-delivery.sh" jay-withers https://run.example/1)

# stub_delivery <repo>...: `gh repo list` names the repos; `gh api` answers
# $tmp/gh/<repo>/<kind>[-<severity>].json, or fails as gh does with the
# .status beside it ("<code> <message>"). No file is an empty page.
stub_delivery() {
  export GH_TOKEN=ghs_secret-token
  # The tests' own commits need an author and no signing or templates.
  export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_SYSTEM=/dev/null
  real_git="$(command -v git)"
  jq -cn '$ARGS.positional | map({name: .})' --args "$@" >"$tmp/repos.json"
  mkdir -p "$tmp/gh" "$tmp/src"
  stub gh <<SH
printf '%s\n' "\$*" >>"$tmp/gh-calls"
if [[ "\$1 \$2" == "repo list" ]]; then cat "$tmp/repos.json"; exit 0; fi
url="\${@: -1}"
IFS=/ read -r _ _ repo kind _ <<<"\${url%%\?*}"
f="$tmp/gh/\$repo/\$kind"
if [[ -f "\$f.status" ]]; then
  read -r code message <"\$f.status"
  echo "gh: \$message (HTTP \$code)" >&2
  exit 1
fi
[[ "\$url" =~ severity=(critical|high)\& && -f "\$f-\${BASH_REMATCH[1]}.json" ]] && f+="-\${BASH_REMATCH[1]}"
if [[ -f "\$f.json" ]]; then cat "\$f.json"; else echo '[]'; fi
SH
  stub git <<SH
if [[ "\$1" == clone ]]; then
  printf '%s\n' "\$*" >>"$tmp/clone-args"
  url="\${@: -2:1}" dir="\${@: -1}"
  src="$tmp/src/\$(basename "\$url" .git)"
  [[ -d "\$src" ]] || "$real_git" init --quiet "\$src"
  if [[ -f "\$src.fail" ]]; then
    echo "fatal: could not read from \$url with \$GH_TOKEN and \${GIT_CONFIG_VALUE_0:-}" >&2
    exit 128
  fi
  exec "$real_git" clone --quiet --no-checkout "\$src" "\$dir"
fi
exec "$real_git" "\$@"
SH
}

# commit <repo> <days-ago> <title> [file] [author]: a commit on the repo's
# default branch, writing its title to the file.
commit() {
  local dir="$tmp/src/$1" at
  at="$(date -u -d "$2 days ago" +%Y-%m-%dT%H:%M:%SZ)"
  [[ -d "$dir" ]] || "$real_git" init --quiet "$dir"
  mkdir -p "$(dirname "$dir/${4:-README.md}")"
  echo "$3" >>"$dir/${4:-README.md}"
  "$real_git" -C "$dir" add .
  GIT_AUTHOR_NAME="${5:-jay}" GIT_AUTHOR_EMAIL=a@example.com GIT_COMMITTER_NAME=GitHub GIT_COMMITTER_EMAIL=b@example.com \
    GIT_AUTHOR_DATE="2020-01-01T00:00:00Z" GIT_COMMITTER_DATE="$at" "$real_git" -C "$dir" commit --quiet -m "$3"
}

tag() {
  "$real_git" -C "$tmp/src/$1" tag "$2"
}

# shows <filter>: each row, its run-complete row left out, as one line.
shows() {
  field "map(select(.Kind != \"run-complete\") | $1) | join(\"; \")"
}

# alert <id> <severity> <created> <fixed> <url>: a fixed code scanning alert,
# each time in days ago; an open one when <fixed> is `open`.
alert() {
  local fixed=""
  [[ "$4" == open ]] || fixed="$(date -u -d "$4 days ago" +%FT%TZ)"
  jq -cn --arg id "$1" --arg severity "$2" --arg created "$(date -u -d "$3 days ago" +%FT%TZ)" \
    --arg fixed "$fixed" --arg url "$5" \
    '{tool: {name: "Trivy"}, rule: {id: $id, security_severity_level: $severity}, created_at: $created, html_url: $url,
      state: (if $fixed == "" then "open" else "fixed" end), fixed_at: (if $fixed == "" then null else $fixed end)}'
}

test_delivery_usage() {
  run "$ROOT/scripts/check-delivery.sh"
  assert_eq "$status" 2 status
}

test_delivery_needs_a_token() {
  stub_delivery health
  unset GH_TOKEN
  run "${delivery[@]}"
  assert_eq "$status" 1 status
  assert_contains "$err" "GH_TOKEN is not set" stderr
}

test_delivery_no_repos_fails() {
  stub_delivery
  run "${delivery[@]}"
  assert_eq "$status" 1 status
  assert_eq "$out" "" stdout
}

test_delivery_reads_commit_titles() {
  stub_delivery workflows
  commit workflows 100 "feat: too old (#1)"
  commit workflows 9 "feat: plain (#2)"
  commit workflows 8 "fix(api)!: scoped and breaking (#3)"
  commit workflows 7 "fix(deps): left out (#4)"
  commit workflows 6 "feat(deps-dev): left out (#5)"
  commit workflows 5 "docs: left out (#6)"
  commit workflows 4 "feature: left out (#7)"
  commit workflows 3 "fix(deps): update x (#8)" README.md "renovate[bot]"
  commit workflows 2 "feat: pushed, \"quoted\" and é"

  run "${delivery[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(shows '"\(.Kind) \(.Summary)"')" \
    'feat feat: pushed, "quoted" and é; renovate fix(deps): update x (#8); fix fix(api)!: scoped and breaking (#3); feat feat: plain (#2)' rows
  assert_eq "$(field '.[1].Url')" https://github.com/jay-withers/workflows/pull/8 "the PR"
  assert_contains "$(field '.[0].Url')" https://github.com/jay-withers/workflows/commit/ "no PR: the commit"
  assert_eq "$(field '.[0].HappenedAt[:10]')" "$(date -u -d "2 days ago" +%F)" "committer date, not author's"
  assert_eq "$(field '.[0] | "\(.Version)|\(.ReleasedAt)"')" "|null" "not tagged"
}

test_delivery_version_is_the_lowest_release_holding_the_commit() {
  stub_delivery workflows
  commit workflows 9 "feat: one (#1)"
  commit workflows 8 "docs: released (#2)"
  tag workflows v1.9.0
  tag workflows v1
  tag workflows v1.8.0-rc1
  commit workflows 7 "fix: two (#3)"
  tag workflows v1.10.0
  tag workflows v1.10.1
  commit workflows 6 "fix: three (#4)"

  run "${delivery[@]}"
  assert_eq "$(shows '"\(.Summary): \(.Version)"')" "fix: three (#4): ; fix: two (#3): v1.10.0; feat: one (#1): v1.9.0" versions
  assert_eq "$(field '.[2].ReleasedAt[:10]')" "$(date -u -d "8 days ago" +%F)" "the tagged commit's date"
}

# A commit that changes nothing in the image is released, with no version to
# wait for a deploy of.
test_delivery_a_change_outside_the_image_has_no_version() {
  stub_delivery health
  local workflow=.github/workflows/cd-tag.yml
  mkdir -p "$tmp/src"
  commit health 9 "chore: start"
  mkdir -p "$tmp/src/health/.github/workflows"
  # shellcheck disable=SC2016 # the workflow's own text
  echo '          elif git diff --quiet "$prev_tag"..HEAD -- src/ Dockerfile; then' >"$tmp/src/health/$workflow"
  commit health 8 "feat: in the image (#1)" src/app.py
  commit health 7 "fix: a doc (#2)" docs/a.md
  commit health 6 "fix: the image's build (#3)" Dockerfile
  tag health v0.2.0

  run "${delivery[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(shows '"\(.Summary): \(.Version) \(.ReleasedAt != null)"')" \
    "fix: the image's build (#3): v0.2.0 true; fix: a doc (#2):  true; feat: in the image (#1): v0.2.0 true" versions
}

test_delivery_an_empty_repo_is_read() {
  stub_delivery new
  run "${delivery[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(field length)" 1 "only the run-complete row"
}

test_delivery_groups_fixed_alerts() {
  stub_delivery health
  mkdir -p "$tmp/gh/health"
  # Two pages; the same CVE in both, worse in one.
  { alert CVE-1 critical 20 10 u1 | jq -s .; alert CVE-OLD critical 200 95 u0 | jq -s .; } >"$tmp/gh/health/code-scanning-critical.json"
  alert CVE-1 high 30 12 u2 | jq -s . >"$tmp/gh/health/code-scanning-high.json"
  jq -cn --arg at "$(date -u -d "3 days ago" +%FT%TZ)" '[{state: "fixed", created_at: $at, fixed_at: $at, html_url: "u3",
    security_advisory: {ghsa_id: "GHSA-1", cve_id: null, severity: "high"}}]' >"$tmp/gh/health/dependabot.json"

  run "${delivery[@]}"
  assert_eq "$status" 0 status
  assert_contains "$(cat "$tmp/gh-calls")" "api --paginate repos/jay-withers/health/code-scanning/alerts?severity=high&per_page=100" "paginated, one severity"
  assert_eq "$(shows '"\(.Kind) \(.Summary) \(.Severity) \(.StartedAt[:10]) \(.HappenedAt[:10]) \(.Url)"')" \
    "vuln-fixed CVE-1 critical $(date -u -d "30 days ago" +%F) $(date -u -d "10 days ago" +%F) u1; vuln-fixed GHSA-1 high $(date -u -d "3 days ago" +%F) $(date -u -d "3 days ago" +%F) u3" \
    "one row per CVE, its earliest opening to its latest fix"
}

# Fixed in one place and still open in another is not fixed.
test_delivery_leaves_out_a_cve_that_is_still_open() {
  stub_delivery health
  mkdir -p "$tmp/gh/health"
  alert CVE-1 critical 20 10 u1 | jq -s . >"$tmp/gh/health/code-scanning-critical.json"
  # Open under the other severity: the same CVE all the same.
  { alert CVE-1 high 15 open u2; alert CVE-2 high 20 10 u3; } | jq -s . >"$tmp/gh/health/code-scanning-high.json"
  jq -cn --arg at "$(date -u -d "3 days ago" +%FT%TZ)" '[
    {state: "open", created_at: $at, fixed_at: null, html_url: "u4", security_advisory: {ghsa_id: "GHSA-1", cve_id: "CVE-2", severity: "high"}},
    {state: "open", created_at: $at, fixed_at: null, html_url: "u5", security_advisory: {ghsa_id: "GHSA-2", cve_id: "CVE-3", severity: "high"}},
    {state: "fixed", created_at: $at, fixed_at: $at, html_url: "u6", security_advisory: {ghsa_id: "GHSA-2", cve_id: "CVE-3", severity: "high"}}
  ]' >"$tmp/gh/health/dependabot.json"

  run "${delivery[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(shows '"\(.Summary) \(.Url)"')" "CVE-2 u3" "only Trivy's CVE-2: Dependabot's is another tool's"
}

test_delivery_a_cve_that_came_back_is_a_row_each_time() {
  stub_delivery health
  mkdir -p "$tmp/gh/health"
  {
    alert CVE-1 high 80 78 u1 # fixed in two days
    alert CVE-1 high 20 15 u2 # back, fixed in two overlapping parts
    alert CVE-1 high 17 10 u3
    alert CVE-1 high 120 100 u0 # a period that ended before the window
  } | jq -s . >"$tmp/gh/health/code-scanning-high.json"

  run "${delivery[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(shows '"\(.StartedAt[:10]) \(.HappenedAt[:10]) \(.Url)"')" \
    "$(date -u -d "80 days ago" +%F) $(date -u -d "78 days ago" +%F) u1; $(date -u -d "20 days ago" +%F) $(date -u -d "10 days ago" +%F) u3" \
    "one row per period"
}

# The page says a CVE counts "again if it came back": being open again now
# doesn't undo the time its earlier, finished period took.
test_delivery_a_cve_open_again_keeps_its_earlier_fix() {
  stub_delivery health
  mkdir -p "$tmp/gh/health"
  { alert CVE-1 high 80 78 u1; alert CVE-1 high 2 open u2; } | jq -s . >"$tmp/gh/health/code-scanning-high.json"

  run "${delivery[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(shows '"\(.Summary) \(.Url)"')" "CVE-1 u1" "the period that was fixed"
}

test_delivery_a_disabled_source_is_skipped() {
  stub_delivery health
  mkdir -p "$tmp/gh/health"
  echo "403 Dependabot alerts are disabled for this repository." >"$tmp/gh/health/dependabot.status"
  echo "404 no analysis found" >"$tmp/gh/health/code-scanning.status"
  run "${delivery[@]}"
  assert_eq "$status" 0 status
  assert_contains "$err" "health: dependabot is off" stderr
}

test_delivery_other_refusals_fail_the_run() {
  stub_delivery health
  mkdir -p "$tmp/gh/health"
  echo "403 Resource not accessible by integration" >"$tmp/gh/health/dependabot.status"
  run "${delivery[@]}"
  assert_eq "$status" 1 status
  assert_eq "$out" "" stdout
  assert_contains "$err" "check-delivery: health: dependabot failed" stderr
}

test_delivery_a_failed_clone_fails_the_run_without_the_token() {
  stub_delivery health
  mkdir -p "$tmp/src/health"
  touch "$tmp/src/health.fail"
  run "${delivery[@]}"
  assert_eq "$status" 1 status
  assert_eq "$out" "" stdout
  assert_contains "$err" "health: git clone failed" stderr
  [[ "$err$(cat "$tmp/clone-args")" != *secret-token* ]] || fail "the token was printed"
  [[ "$err" != *"$(printf 'x-access-token:%s' "$GH_TOKEN" | base64)"* ]] || fail "the encoded token was printed"
}

# Git's background maintenance, started by a fetch in the clone, was still
# writing there when the first live run deleted it, which failed the run.
test_delivery_no_background_maintenance_in_the_clone() {
  stub_delivery health
  commit health 3 "feat: one (#1)"
  run "${delivery[@]}"
  assert_eq "$status" 0 status
  assert_contains "$(cat "$tmp/clone-args")" "--config maintenance.auto=false" "clone arguments"
}

test_delivery_rows_are_the_tables_columns_and_end_with_a_sentinel() {
  stub_delivery health workflows
  commit health 3 "feat: one (#1)"
  commit workflows 3 "feat: two (#1)"
  run "${delivery[@]}"
  assert_eq "$(field '[.[] | keys | join(",")] | unique | join(" ")')" \
    "HappenedAt,Kind,ReleasedAt,Repo,RunUrl,Severity,StartedAt,Summary,TimeGenerated,Url,Version" "Delivery_CL's columns"
  assert_eq "$(field '[.[].TimeGenerated] | unique | length')" 1 "one TimeGenerated"
  assert_eq "$(field '[.[].RunUrl] | unique | join(",")')" https://run.example/1 RunUrl
  assert_eq "$(field '.[-1] | "\(.Kind)|\(.Repo)"')" "run-complete|" "last row"
}
