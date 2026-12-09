# shellcheck shell=bash
# shellcheck disable=SC2154 # owner and work: set by the script that sources this
# Sourced by the feeds so an off source, a failed call and the token are handled alike.

feed="$(basename "$0" .sh)"

if [[ -z "${GH_TOKEN:-}" ]]; then
  echo "$feed: GH_TOKEN is not set." >&2
  exit 1
fi

# An empty list fails the run, rather than reading every repo as having nothing.
list_repos() {
  local names
  names="$(gh repo list "$owner" --no-archived --limit 1000 --json name | jq -r '.[].name' | sort)"
  if [[ -z "$names" ]]; then
    echo "$feed: gh lists no repositories for $owner; refusing to read every repo as clean" >&2
    return 1
  fi
  printf '%s\n' "$names"
}

# GitHub's answers when a source is off; any other refusal fails the run.
disabled='no analysis found|Advanced Security must be enabled|Code scanning is not enabled|Dependabot alerts are disabled|Dependabot alerts are not enabled'

# alerts <repo> <code-scanning|dependabot> <filter>: every page as one array, or `off`.
alerts() {
  local pages
  if pages="$(gh api --paginate "repos/$owner/$1/$2/alerts?$3&per_page=100" 2>"$work/gh-err")"; then
    jq -cs 'add // []' <<<"$pages"
  elif grep -qE 'HTTP 40[34]' "$work/gh-err" && printf '%s\n%s' "$pages" "$(cat "$work/gh-err")" | grep -qiE "$disabled"; then
    echo "$feed: $1: $2 is off ($(head -n 1 "$work/gh-err")); skipped." >&2
    echo off
  else
    echo "$feed: $1: $2 failed: $(cat "$work/gh-err")" >&2
    return 1
  fi
}

# The token goes in GIT_CONFIG_* in git's environment, never its arguments or .git/config.
github_git() {
  local repo="$1" auth why
  shift
  auth="$(printf 'x-access-token:%s' "$GH_TOKEN" | base64 | tr -d '\n')"
  if ! GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=http.https://github.com/.extraHeader \
    GIT_CONFIG_VALUE_0="Authorization: basic $auth" git "$@" 2>"$work/git-err"; then
    why="$(cat "$work/git-err")"
    why="${why//$GH_TOKEN/***}"
    echo "$feed: $repo: git $([[ "$1" == clone ]] && echo clone || echo read) failed: ${why//$auth/***}" >&2
    return 1
  fi
}
