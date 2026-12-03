# One line summing up the Vulnerabilities_CL rows check-vulnerabilities.sh
# prints: on its stderr, and in schedule-vulnerabilities.yml's step summary.
# Critical and high are counted as obsview's Security page counts them: a Trivy
# CVE with no fixed version is waiting upstream, not to act on. Keep `waiting`
# the same as Finding.WaitingUpstream (app/src/Obsview/Vulnerabilities.cs).
def waiting: .Tool == "trivy" and .CveId != "" and (.Fixable | not);
def count(f): map(select(f)) | length;
# " (2 critical, 1 high)", naming only what is there.
def split_of:
  [count(.Severity == "critical"), count(.Severity == "high")] as [$c, $h]
  | [(select($c > 0) | "\($c) critical"), (select($h > 0) | "\($h) high")]
  | if length > 0 then " (\(join(", ")))" else "" end;
# The run-complete row (Repo empty) is no repo.
map(select(.Repo != ""))
| map(select(.State == "open")) as $open
| ($open | map(select(waiting | not))) as $act
| ($open | map(select(waiting))) as $wait
| "\(map(.Repo) | unique | length) repo(s): "
  + "\($act | count(.Severity == "critical")) critical and \($act | count(.Severity == "high")) high to act on; "
  + "\($wait | length) more waiting upstream\($wait | split_of); "
  + "\(count(.State == "accepted")) waiver(s); \(count(.Tool == "unscanned")) unscanned"
