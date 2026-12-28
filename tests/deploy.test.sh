# shellcheck shell=bash
# shellcheck disable=SC2154 # tmp, out, err, status: set by lib.sh's setup and run
# `make deploy` against a stubbed `terraform` and `az`. An output is a file under $tmp/outputs.

deploy_setup() {
  mkdir "$tmp/outputs"
  for name in container_app_name resource_group_name workspace_id identity_client_id mcp_token url \
    microsoft_client_id microsoft_tenant_id microsoft_allowed_object_ids session_key_secret; do
    echo -n "the-$name" >"$tmp/outputs/$name"
  done
  stub terraform <<SH
[[ "\$2" == output ]] || exit 0
cat "$tmp/outputs/\$4"
SH
  stub az <<SH
printf '%s\n' "\$@" >"$tmp/az"
SH
}

test_deploy_sets_every_variable() {
  deploy_setup
  run make -C "$ROOT" deploy IMAGE_TAG=v9.9.9
  assert_eq "$status" 0 status
  for pair in IMAGE_TAG=v9.9.9 ENVIRONMENT=dev PORT=8000 WORKSPACE_ID=the-workspace_id \
    AZURE_CLIENT_ID=the-identity_client_id APP_PASSCODE=secretref:passcode MCP_TOKEN=secretref:mcp-token \
    PUBLIC_URL=the-url MICROSOFT_CLIENT_ID=the-microsoft_client_id MICROSOFT_TENANT_ID=the-microsoft_tenant_id \
    MICROSOFT_ALLOWED_OBJECT_IDS=the-microsoft_allowed_object_ids SESSION_KEY=secretref:the-session_key_secret; do
    grep -qxF -- "$pair" "$tmp/az" || fail "$pair isn't set"
  done
  [[ "$out$err" != *the-microsoft_allowed_object_ids* ]] || fail "the object IDs are in the log"
}

test_deploy_goes_ahead_with_microsoft_off() {
  deploy_setup
  : >"$tmp/outputs/microsoft_client_id"
  run make -C "$ROOT" deploy IMAGE_TAG=v9.9.9
  assert_eq "$status" 0 status
  ! grep -q ^MICROSOFT_CLIENT_ID "$tmp/az" || fail "an empty client ID is set"
  grep -qx MICROSOFT_TENANT_ID=the-microsoft_tenant_id "$tmp/az" || fail "the rest isn't set"
}

test_deploy_stops_on_a_missing_output() {
  deploy_setup
  for name in "$tmp"/outputs/*; do
    mv "$name" "$tmp/aside"
    run make -C "$ROOT" deploy IMAGE_TAG=v9.9.9
    assert_contains "$err" "terraform output $(basename "$name") is missing" "the error"
    [[ "$status" != 0 && ! -e "$tmp/az" ]] || fail "deployed without $(basename "$name")"
    mv "$tmp/aside" "$name"
  done
}
