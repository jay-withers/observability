# shellcheck shell=bash
# shellcheck disable=SC2154 # tmp, out, err, status: set by lib.sh's setup and run
# More of scripts/check-vulnerabilities.sh's edges, from the request's side:
# waiver reasons as people write them, and code scanning rows' fix and ID.
# Reuses check-vulnerabilities.test.sh's stub_github and $vulns, which
# tests/run.sh has sourced already (this file sorts after it).

test_vulns_waivers_unicode_reasons_survive() {
  stub_github health
  local src="$tmp/src/health"
  mkdir -p "$src/terraform"
  cat >"$src/terraform/main.tf" <<'TF'
  # checkov:skip=CKV_AZURE_42: purge protection deliberately off — see below.
  # checkov:skip=CKV_AZURE_109: résumé of the décision: näive ✓
TF
  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(field '.[] | select(.RuleId == "CKV_AZURE_42") | .Summary')" "purge protection deliberately off — see below." "em dash"
  assert_eq "$(field '.[] | select(.RuleId == "CKV_AZURE_109") | .Summary')" "résumé of the décision: näive ✓" "accents"
}

test_vulns_waivers_a_config_skip_does_not_borrow_a_longer_ids_reason() {
  # CKV_AZURE_1 has no comment of its own. The only whole-line comment naming
  # anything is about CKV_AZURE_189, which contains "CKV_AZURE_1" as text:
  # that is not CKV_AZURE_1's reason, so it must read as no reason given.
  stub_github health
  local src="$tmp/src/health"
  mkdir -p "$src"
  cat >"$src/.checkov.yaml" <<'YAML'
# CKV_AZURE_189: public access stays enabled for the app.
skip-check:
  - CKV_AZURE_189
  - CKV_AZURE_1
YAML
  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(field '.[] | select(.RuleId == "CKV_AZURE_189") | .Summary')" "CKV_AZURE_189: public access stays enabled for the app." "its own reason"
  assert_eq "$(field '.[] | select(.RuleId == "CKV_AZURE_1") | .Summary')" "no reason given" "not CKV_AZURE_189's reason"
}

test_vulns_waivers_checkov_yml_with_underscore_and_a_flow_list() {
  stub_github health
  local src="$tmp/src/health"
  mkdir -p "$src"
  cat >"$src/.checkov.yml" <<'YAML'
skip_check: [CKV_AZURE_1, CKV2_AZURE_2]  # both accepted for dev
YAML
  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(field '[.[] | select(.Tool == "checkov") | .RuleId] | sort | join(",")')" "CKV2_AZURE_2,CKV_AZURE_1" "both IDs"
  assert_eq "$(field '[.[] | select(.Tool == "checkov") | .Summary] | unique | join(",")')" "both accepted for dev" "the line's comment"
  assert_eq "$(field '[.[] | select(.Tool == "none")] | length')" 0 "waivers only: no none row"
}

test_vulns_waivers_trivy_with_no_fixed_version_is_not_fixable() {
  stub_github health
  mkdir -p "$tmp/gh/health"
  cat >"$tmp/gh/health/code-scanning.json" <<'JSON'
[{"tool": {"name": "Trivy"}, "html_url": "https://github.com/jay-withers/health/security/code-scanning/3",
  "created_at": "2026-11-30T10:00:00Z",
  "rule": {"id": "GHSA-xxxx-yyyy-zzzz", "severity": "warning", "security_severity_level": "high", "description": "d"},
  "most_recent_instance": {"location": {"path": "img"}, "message": {"text": "Package:   zlib1g  \nInstalled Version: 1\nFixed Version: \nLink: x"}}}]
JSON
  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(field '.[0] | [.Severity, .CveId, .Package, (.Fixable | tostring)] | join("|")')" "high|GHSA-xxxx-yyyy-zzzz|zlib1g|false" "Trivy row"
}

test_vulns_waivers_dependabot_critical_and_low_pass_through() {
  stub_github health
  mkdir -p "$tmp/gh/health"
  cat >"$tmp/gh/health/dependabot.json" <<'JSON'
[{"html_url": "h1", "dependency": {"package": {"name": "a"}, "manifest_path": "m"},
  "security_advisory": {"ghsa_id": "GHSA-1", "cve_id": "CVE-1", "severity": "critical", "summary": "s"},
  "security_vulnerability": {"first_patched_version": {"identifier": "2"}}},
 {"html_url": "h2", "dependency": {"package": {"name": "b"}, "manifest_path": "m"},
  "security_advisory": {"ghsa_id": "GHSA-2", "cve_id": null, "severity": "low", "summary": "s"},
  "security_vulnerability": {"first_patched_version": null}}]
JSON
  run "${vulns[@]}"
  assert_eq "$status" 0 status
  assert_eq "$(field '[.[] | select(.Tool != "run-complete") | .Severity] | join(",")')" "critical,low" severities
}
