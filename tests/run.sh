#!/usr/bin/env bash
# Runs every test_* function in tests/*.test.sh, each in its own subshell with a fresh scratch dir.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
export ROOT
# A commit hook sets GIT_DIR and GIT_INDEX_FILE, which a test's own git would use instead of its scratch repo.
while read -r var; do
  unset "$var"
done < <(git rev-parse --local-env-vars)
# shellcheck source=tests/lib.sh
source "$ROOT/tests/lib.sh"

passed=0 failed=0
for file in "$ROOT"/tests/*.test.sh; do
  # shellcheck source=/dev/null
  source "$file"
  for t in $(declare -F | awk '$3 ~ /^test_/ {print $3}'); do
    set +e
    (set -e; setup; "$t")
    rc=$?
    set -e
    if ((rc == 0)); then
      passed=$((passed + 1))
      echo "ok   $(basename "$file") $t"
    else
      failed=$((failed + 1))
      echo "FAIL $(basename "$file") $t"
    fi
    unset -f "$t"
  done
done

echo "$passed passed, $failed failed"
((failed == 0))
