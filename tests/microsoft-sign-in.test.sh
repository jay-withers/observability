# shellcheck shell=bash
# shellcheck disable=SC2154 # tmp, out, err, status: set by lib.sh's setup and run
# scripts/microsoft-sign-in.sh, and the commands it prints run against a stubbed `az`.

tenant=22222222-bbbb-4bbb-8bbb-222222222222
principal=66666666-ffff-4fff-8fff-666666666666
url=https://observability.jaywithers.uk

# Each call is a line of its arguments, joined by `|`.
stub_az() {
  stub az <<SH
(IFS='|'; echo "\$*") >>"$tmp/calls"
case "\$1 \$2 \$3" in
  "account show --query") echo "${1:-$tenant}" ;;
  "ad app create") echo the-app ;;
  "ad sp create") echo the-sp ;;
  "ad signed-in-user show") echo the-owner ;;
esac
SH
}

test_microsoft_prints_and_never_runs() {
  stub_az
  run "$ROOT/scripts/microsoft-sign-in.sh" "$tenant" "$principal" "$url"
  assert_eq "$status" 0 status
  [[ ! -e "$tmp/calls" ]] || fail "az was run"
  assert_contains "$err" "environments/dev.tfvars" "what to do next"
}

test_microsoft_commands_do_the_setup() {
  stub_az
  run "$ROOT/scripts/microsoft-sign-in.sh" "$tenant" "$principal" "$url"
  run bash -c "$out"
  assert_eq "$status" 0 status
  assert_eq "$out" 'microsoft_client_id = "the-app"' "the tfvars line"
  calls="$(cat "$tmp/calls")"
  assert_contains "$calls" "--sign-in-audience|AzureADMyOrg|--web-redirect-uris|$url/login/microsoft/callback" "the app"
  assert_contains "$calls" "ad|sp|create|--id|the-app" "the service principal"
  assert_contains "$calls" "servicePrincipals/the-sp|--body|{\"appRoleAssignmentRequired\":true}" "assignment required"
  assert_contains "$calls" '{"principalId":"the-owner","resourceId":"the-sp","appRoleId":"00000000-0000-0000-0000-000000000000"}' "the owner"
  assert_contains "$calls" "ad|app|permission|grant|--id|the-app|--api|00000003-0000-0000-c000-000000000000|--scope|openid|profile" consent
  credential="$(grep federated-credential "$tmp/calls")"
  assert_eq "$(jq -r '[.issuer, .subject, .audiences[]] | join(" ")' <<<"${credential##*--parameters|}")" \
    "https://login.microsoftonline.com/$tenant/v2.0 $principal api://AzureADTokenExchange" "the federated credential"
}

test_microsoft_commands_stop_in_another_tenant() {
  stub_az 99999999-9999-4999-8999-999999999999
  run "$ROOT/scripts/microsoft-sign-in.sh" "$tenant" "$principal" "$url"
  run bash -c "$out"
  assert_eq "$(wc -l <"$tmp/calls")" 1 "az calls"
  assert_contains "$err" stopped
}

refused() {
  run "$ROOT/scripts/microsoft-sign-in.sh" "$@"
  assert_eq "$status" 2 "status for $*"
  assert_eq "$out" "" "output for $*"
}

test_microsoft_refuses_what_could_break_out_of_the_commands() {
  refused "$tenant"
  refused "x'$tenant'" "$principal" "$url"
  refused "$tenant" "\$(id)" "$url"
  refused "$tenant" "$principal" http://observability.jaywithers.uk
  refused "$tenant" "$principal" "https://x/';id;'"
}
