# shellcheck shell=bash
# shellcheck disable=SC2154 # owner and work: set by the script that sources this
# Reading GitHub for the daily feeds, sourced by check-vulnerabilities.sh and
# check-delivery.sh so a source that is off, a failed call and the token are
# treated the same in both. The caller sets $owner and $work (a scratch
# directory), and has GH_TOKEN in its environment.

feed="$(basename "$0" .sh)"

if [[ -z "${GH_TOKEN:-}" ]]; then
  echo "$feed: GH_TOKEN is not set." >&2
  exit 1
fi

# list_repos: every repository of $owner's but the archived ones. An empty
# list fails the run, rather than reading every repo as having nothing.
list_repos() {
  local names
  names="$(gh repo list "$owner" --no-archived --limit 1000 --json name | jq -r '.[].name' | sort)"
  if [[ -z "$names" ]]; then
    echo "$feed: gh lists no repositories for $owner; refusing to read every repo as clean" >&2
    return 1
  fi
  printf '%s\n' "$names"
}

# What GitHub answers, with a 403 or 404, when a source is off for a repo.
# Any other refusal (a permission the App lacks, "Resource not accessible by
# integration", a rate limit) fails the run.
disabled='no analysis found|Advanced Security must be enabled|Code scanning is not enabled|Dependabot alerts are disabled|Dependabot alerts are not enabled'

# alerts <repo> <code-scanning|dependabot> <filter>: the alerts matching the
# filter (`state=open`) as one JSON array (every page), or `off` when the
# source is disabled for the repo.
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

# github_git <repo> <git arguments...>: git, signed in to GitHub. The token
# goes in GIT_CONFIG_* in git's environment, never its arguments or the
# clone's .git/config, and is masked out of any error git prints.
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
