namespace Obsview.Tests;

public class VulnerabilitiesTests
{
    private static readonly DateTimeOffset Now = R.At("2026-12-02T12:00:00Z");

    private const string Run1 = "https://github.com/jay-withers/observability/actions/runs/1";
    private const string Run2 = "https://github.com/jay-withers/observability/actions/runs/2";

    internal static Row Row(
        string repo,
        string tool,
        string severity,
        string state = "open",
        bool fixable = false,
        string run = Run2,
        double hoursAgo = 3,
        string rule = "R-1",
        string cve = "",
        string summary = "",
        string url = "https://github.com/jay-withers/x/security/1") => R.Of(
            ("TimeGenerated", Now.AddHours(-hoursAgo)),
            ("Repo", repo),
            ("Tool", tool),
            ("Severity", severity),
            ("State", state),
            ("RuleId", rule),
            ("CveId", cve),
            ("Package", "pkg"),
            ("Fixable", fixable),
            ("Location", "a/b.tf:3"),
            ("Summary", summary),
            ("AlertUrl", url),
            ("CreatedAt", Now.AddDays(-5)),
            ("RunUrl", run));

    /// <summary>A run's closing row, as check-vulnerabilities.sh writes it last.</summary>
    internal static Row Done(string run = Run2, double hoursAgo = 3) => R.Of(
        ("TimeGenerated", Now.AddHours(-hoursAgo)),
        ("Repo", ""),
        ("Tool", Vulnerabilities.RunComplete),
        ("RunUrl", run));

    /// <summary>The rows, each of their runs closed as a complete run is.</summary>
    internal static List<Row> Complete(IEnumerable<Row> rows)
    {
        var list = rows.ToList();
        var runs = list.Select(r => (Run: r.Text("RunUrl"), When: Times.Parse(r.Get("TimeGenerated"))!.Value)).Distinct().ToList();
        return [.. list, .. runs.Select(r => R.Of(("TimeGenerated", r.When), ("Repo", ""), ("Tool", Vulnerabilities.RunComplete), ("RunUrl", r.Run)))];
    }

    private static SecurityView Build(params Row[] rows) => Vulnerabilities.Build(Vulnerabilities.Parse(Complete(rows)), Now);

    private static SecurityView BuildRaw(params Row[] rows) => Vulnerabilities.Build(Vulnerabilities.Parse(rows), Now);

    [Fact]
    public void Only_the_latest_run_estate_wide_is_read()
    {
        var view = Build(
            Row("health", "dependabot", "critical", run: Run1, hoursAgo: 27), // fixed since
            Row("archived", "none", "", run: Run1, hoursAgo: 27), // archived since
            Row("health", "codeql", "note", run: Run2));
        Assert.Equal(["health"], view.Repos.Select(r => r.Repo));
        Assert.Equal("note", view.Repos[0].Worst);
        Assert.Equal(Run2, view.RunUrl);
        Assert.Equal(Now.AddHours(-3), view.Read);
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://github.com/someone-else/observability/actions/runs/9")]
    [InlineData("https://evil.example/jay-withers/observability/actions/runs/9")]
    public void Rows_from_anywhere_but_the_feeds_own_runs_are_ignored(string run)
    {
        var view = Build(
            Row("health", "dependabot", "critical", run: run, hoursAgo: 1),
            Row("finances", "dependabot", "low", run: Run1, hoursAgo: 27));
        Assert.Equal(["finances"], view.Repos.Select(r => r.Repo));
        Assert.Null(view.Unfinished);
    }

    [Fact]
    public void A_run_without_its_closing_row_is_passed_over_and_said()
    {
        var view = BuildRaw(
            Row("health", "dependabot", "high", run: Run1, hoursAgo: 27),
            Done(Run1, hoursAgo: 27),
            Row("finances", "dependabot", "critical", run: Run2, hoursAgo: 3)); // never closed
        Assert.Equal(["health"], view.Repos.Select(r => r.Repo));
        Assert.Equal(Now.AddHours(-27), view.Read);
        Assert.Equal(Now.AddHours(-3), view.Unfinished);
        Assert.Equal(0, view.Critical);
    }

    [Fact]
    public void No_complete_run_at_all_is_an_empty_view_that_says_the_run_did_not_finish()
    {
        var view = BuildRaw(Row("health", "dependabot", "high"));
        Assert.Empty(view.Repos);
        Assert.Null(view.Read);
        Assert.Equal(Now.AddHours(-3), view.Unfinished);
    }

    [Fact]
    public void The_closing_row_is_no_repo_and_counts_nothing()
    {
        var view = Build(Row("health", "none", ""));
        Assert.Equal(["health"], view.Repos.Select(r => r.Repo));
        Assert.Null(view.Unfinished);
    }

    [Fact]
    public void A_rerun_attempt_does_not_add_to_the_first()
    {
        // Two attempts of one run: each its own URL and time. Only the newer is read.
        const string first = Run2 + "/attempts/1";
        const string second = Run2 + "/attempts/2";
        var view = Build(
            Row("health", "dependabot", "high", run: first, hoursAgo: 5),
            Row("health", "dependabot", "high", run: second, hoursAgo: 3));
        Assert.Equal(1, view.High);
        Assert.Equal(second, view.RunUrl);
    }

    [Fact]
    public void A_run_is_its_url_and_its_time_together()
    {
        // Same URL, older time: rows the latest run's closing row doesn't cover.
        var view = BuildRaw(
            Row("health", "dependabot", "high", run: Run2, hoursAgo: 5),
            Row("finances", "none", "", run: Run2, hoursAgo: 3),
            Done(Run2, hoursAgo: 3));
        Assert.Equal(["finances"], view.Repos.Select(r => r.Repo));
    }

    [Fact]
    public void An_unscanned_repo_is_never_clean_and_sorts_between_findings_and_clean()
    {
        var view = Build(
            Row("career", "none", ""),
            Row("toolchain", Vulnerabilities.Unscanned, ""),
            Row("health", "codeql", "note"));
        Assert.Equal(["health", "toolchain", "career"], view.Repos.Select(r => r.Repo));
        var toolchain = view.Repos[1];
        Assert.True(toolchain.Unscanned);
        Assert.Empty(toolchain.Open);
        Assert.Equal(Vulnerabilities.Unscanned, toolchain.Worst);
        Assert.Equal("not scanned", toolchain.Label);
        Assert.Equal(1, view.Unscanned);
    }

    [Theory]
    [InlineData("Health")]
    [InlineData("HEALTH")]
    [InlineData("health")]
    public void Repos_are_found_whatever_the_case(string name) =>
        Assert.Equal("health", Build(Row("health", "none", "")).Find(name)?.Repo);

    [Fact]
    public void Repos_are_worst_first_then_by_critical_and_high_counts()
    {
        var view = Build(
            Row("career", "none", ""),
            Row("health", "codeql", "medium"),
            Row("finances", "dependabot", "high"),
            Row("finances", "dependabot", "high"),
            Row("market-agent", "dependabot", "high"),
            Row("dev-containers", "trivy", "critical", fixable: true),
            Row("dev-containers", "trivy", "low", fixable: true));
        Assert.Equal(["dev-containers", "finances", "market-agent", "health", "career"], view.Repos.Select(r => r.Repo));
        Assert.Equal(1, view.Critical);
        Assert.Equal(3, view.High);
    }

    [Fact]
    public void Open_findings_are_worst_first_and_count_by_severity_tool_and_fix()
    {
        var repo = Build(
            Row("dev-containers", "trivy", "low", fixable: true),
            Row("dev-containers", "trivy", "critical", fixable: true),
            Row("dev-containers", "codeql", "high"),
            Row("dev-containers", "dependabot", "high", fixable: true)).Repos.Single();
        Assert.Equal(["critical", "high", "high", "low"], repo.Open.Select(f => f.Severity));
        // Of equal severity, the fixable one first.
        Assert.Equal("dependabot", repo.Open[1].Tool);
        Assert.Equal(3, repo.Fixable);
        Assert.Equal(2, repo.ActionableCount("high"));
        Assert.Equal(2, repo.ByTool["trivy"]);
        Assert.Equal("critical", repo.Worst);
    }

    [Theory]
    [InlineData("trivy", false, true)]
    [InlineData("trivy", true, false)]
    [InlineData("codeql", false, false)]
    [InlineData("dependabot", false, false)]
    [InlineData("sometool", false, false)]
    public void Only_a_trivy_finding_with_no_fix_is_waiting_upstream(string tool, bool fixable, bool waiting) =>
        Assert.Equal(waiting, Build(Row("health", tool, "high", fixable: fixable, cve: "CVE-2026-1")).Repos.Single().Open.Single().WaitingUpstream);

    /// <summary>
    /// Trivy's secret and misconfiguration findings have no fixed version
    /// either, but no CVE: a key baked into an image is to act on, never
    /// waiting upstream.
    /// </summary>
    [Fact]
    public void A_trivy_finding_with_no_cve_is_actionable_not_waiting()
    {
        var repo = Build(Row("health", "trivy", "critical", rule: "aws-access-key-id")).Repos.Single();
        Assert.False(repo.Open.Single().WaitingUpstream);
        Assert.Single(repo.Actionable);
        Assert.Equal("critical", repo.Worst);
    }

    [Fact]
    public void Open_findings_split_into_actionable_and_waiting_upstream()
    {
        var view = Build(
            Row("dev-containers", "trivy", "critical", fixable: true),
            Row("dev-containers", "trivy", "critical", cve: "CVE-2026-9"),
            Row("dev-containers", "trivy", "high", cve: "CVE-2026-9"),
            Row("dev-containers", "trivy", "high", cve: "CVE-2026-9"),
            Row("dev-containers", "dependabot", "high"),
            Row("dev-containers", "codeql", "medium"));
        var repo = view.Repos.Single();
        Assert.Equal(6, repo.Open.Count);
        Assert.Equal(["critical", "high", "medium"], repo.Actionable.Select(f => f.Severity));
        Assert.Equal(["critical", "high", "high"], repo.Waiting.Select(f => f.Severity));
        Assert.Equal((1, 1), (repo.ActionableCount("critical"), repo.ActionableCount("high")));
        Assert.Equal((1, 2), (repo.WaitingCount("critical"), repo.WaitingCount("high")));
        Assert.Equal("critical", repo.Worst);
        Assert.Equal((1, 1), (view.Critical, view.High));
        Assert.Equal((1, 2, 3), (view.WaitingCritical, view.WaitingHigh, view.Waiting));
    }

    [Fact]
    public void The_badge_is_the_worst_actionable_severity_not_the_worst_waiting()
    {
        var repo = Build(
            Row("dev-containers", "trivy", "critical", cve: "CVE-2026-9"),
            Row("dev-containers", "dependabot", "low")).Repos.Single();
        Assert.Equal("low", repo.Worst);
        Assert.Equal("worst low", repo.Label);
    }

    [Fact]
    public void A_repo_with_only_findings_waiting_upstream_reads_waiting_not_critical()
    {
        var repo = Build(Row("dev-containers", "trivy", "critical", cve: "CVE-2026-9"), Row("dev-containers", "trivy", "high", cve: "CVE-2026-9")).Repos.Single();
        Assert.Empty(repo.Actionable);
        Assert.Equal(Vulnerabilities.Waiting, repo.Worst);
        Assert.Equal("waiting upstream", repo.Label);
        Assert.Equal("sev-waiting", Vulnerabilities.Tone(repo.Worst));
    }

    /// <summary>The split follows <c>Open</c>, in a <c>with</c> copy too.</summary>
    [Fact]
    public void The_split_follows_open_in_a_copy()
    {
        var repo = Build(Row("health", "trivy", "critical", cve: "CVE-2026-9"), Row("health", "dependabot", "high")).Repos.Single();
        var copy = repo with { Open = [repo.Open[1]] };
        Assert.Single(copy.Actionable);
        Assert.Empty(copy.Waiting);
        Assert.Equal(Vulnerabilities.Waiting, (repo with { Open = [repo.Open[0]] }).Worst);
    }

    /// <summary>The badge and the order read unscanned before waiting, so they agree.</summary>
    [Fact]
    public void An_unscanned_repo_with_waiting_findings_reads_and_sorts_as_unscanned()
    {
        var view = Build(
            Row("toolchain", Vulnerabilities.Unscanned, ""),
            Row("toolchain", "trivy", "critical", cve: "CVE-2026-9"),
            Row("other", Vulnerabilities.Unscanned, ""),
            Row("waiting", "trivy", "critical", cve: "CVE-2026-9"));
        var toolchain = view.Find("toolchain")!;
        Assert.Equal(Vulnerabilities.Unscanned, toolchain.Worst);
        Assert.Equal("not scanned", toolchain.Label);
        Assert.Equal(["toolchain", "other", "waiting"], view.Repos.Select(r => r.Repo));
    }

    [Fact]
    public void Repos_sort_by_actionable_severity_then_by_what_is_waiting()
    {
        var view = Build(
            Row("clean", "none", ""),
            Row("toolchain", Vulnerabilities.Unscanned, ""),
            Row("few-waiting", "trivy", "high", cve: "CVE-2026-9"),
            Row("many-waiting", "trivy", "critical", cve: "CVE-2026-9"),
            Row("many-waiting", "trivy", "high", cve: "CVE-2026-9"),
            Row("low-only", "codeql", "low"),
            Row("high-a", "dependabot", "high"),
            Row("high-b", "dependabot", "high"),
            Row("high-b", "trivy", "critical", cve: "CVE-2026-9"));
        // high-b's waiting critical breaks its tie with high-a, but never lifts it above an actionable critical.
        Assert.Equal(["high-b", "high-a", "low-only", "toolchain", "many-waiting", "few-waiting", "clean"], view.Repos.Select(r => r.Repo));
    }

    [Theory]
    [InlineData(0, 0, "")]
    [InlineData(2, 0, "2 critical")]
    [InlineData(0, 3, "3 high")]
    [InlineData(1, 4, "1 critical|4 high")]
    public void The_critical_and_high_split_names_only_non_zero_parts(int critical, int high, string parts) =>
        Assert.Equal(parts.Length == 0 ? [] : parts.Split('|'), Vulnerabilities.CriticalHigh(critical, high));

    [Fact]
    public void A_none_row_is_a_clean_repo_not_a_finding()
    {
        var repo = Build(Row("career", "none", "")).Repos.Single();
        Assert.Empty(repo.Open);
        Assert.Empty(repo.Waivers);
        Assert.Equal(Vulnerabilities.Clean, repo.Worst);
        Assert.Equal("Career", repo.Title);
    }

    [Fact]
    public void Waivers_are_apart_and_never_raise_the_worst_severity()
    {
        var view = Build(
            Row("market-agent", "checkov", "waived", state: "accepted", rule: "CKV_AZURE_42", summary: "deliberately off"),
            Row("market-agent", "checkov", "waived", state: "accepted", rule: "CKV_AZURE_206", summary: Vulnerabilities.NoReason),
            Row("market-agent", "checkov", "critical", state: "accepted", rule: "CKV_X", summary: "odd but accepted"),
            Row("market-agent", "codeql", "note"));
        var repo = view.Repos.Single();
        Assert.Equal("note", repo.Worst);
        Assert.Single(repo.Open);
        Assert.Equal(3, repo.Waivers.Count);
        Assert.Equal(1, repo.Unreasoned);
        Assert.Equal(0, view.Critical);
        Assert.Equal(3, view.Waivers);
    }

    [Fact]
    public void A_repo_that_is_no_app_keeps_its_own_name()
    {
        Assert.Equal("dev-containers", Build(Row("dev-containers", "none", "")).Repos[0].Title);
        Assert.Equal("Market agent", Build(Row("market-agent", "none", "")).Repos[0].Title);
    }

    [Theory]
    [InlineData(35, false)]
    [InlineData(37, true)]
    public void The_view_is_stale_once_the_latest_run_is_over_36_hours_old(double hoursAgo, bool stale) =>
        Assert.Equal(stale, Build(Row("health", "none", "", hoursAgo: hoursAgo)).Stale);

    [Fact]
    public void No_rows_is_an_empty_view_not_stale()
    {
        var view = Build();
        Assert.Empty(view.Repos);
        Assert.Null(view.Read);
        Assert.False(view.Stale);
        Assert.Null(view.Unfinished);
    }

    [Fact]
    public void Parse_lower_cases_tool_severity_and_state_and_reads_fixable_as_given()
    {
        var f = Vulnerabilities.Parse([
            R.Of(("TimeGenerated", "2026-12-02T09:00:00Z"), ("Repo", "health"), ("Tool", "Trivy"), ("Severity", "HIGH"),
                ("State", "Open"), ("Fixable", "true"), ("CveId", "CVE-1"), ("RuleId", "R")),
            R.Of(("TimeGenerated", "not a time"), ("Repo", "health")),
            R.Of(("TimeGenerated", "2026-12-02T09:00:00Z"), ("Repo", "")),
        ]).Single();
        Assert.Equal(("trivy", "high", "open", true), (f.Tool, f.Severity, f.State, f.Fixable));
        Assert.Equal("CVE-1", f.Id);
    }

    [Theory]
    [InlineData("https://github.com/jay-withers/x/security/1", true)]
    [InlineData("https://evil.example/https://github.com/", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("http://github.com/jay-withers/x", false)]
    [InlineData("", false)]
    public void Only_github_urls_are_links(string url, bool linked) =>
        Assert.Equal(linked ? url : null, Vulnerabilities.SafeLink(url));

    // --- DAST -----------------------------------------------------------------

    private static Row Scan(string target, double hoursAgo, string profile = "passive", string risks = """{"Informational":1,"Low":0,"Medium":0,"High":0}""", string status = "completed", string job = "caj-sectest-dev-zap") =>
        R.Of(("TimeGenerated", Now.AddHours(-hoursAgo)), ("Job", job), ("Log_s",
            $$"""{"source":"sectest","event":"scan_finished","target":"{{target}}","url":"https://x","profile":"{{profile}}","mode":"baseline","status":"{{status}}","risks":{{risks}},"report":"r","over_threshold":false}"""));

    [Fact]
    public void Scans_are_each_targets_latest_passive_one_worst_first()
    {
        var scans = Vulnerabilities.ParseScans(environment: "dev", rows: [
            Scan("ca-gymlog-dev", 200, risks: """{"High":1}"""), // older
            Scan("ca-gymlog-dev", 30, risks: """{"Medium":2,"Low":3}"""),
            Scan("ca-finances-dev", 20, profile: "active", risks: """{"High":4}"""), // active: not shown
            Scan("ca-finances-dev", 40),
            Scan("ca-someone-else", 40, risks: """{"Low":1}"""),
            Scan("ca-observability-dev", 40, risks: "{}"),
        ]);
        Assert.Equal(["Health", "ca-someone-else", "Finances", "Observability"], scans.Select(s => s.Title));
        Assert.Equal(("Medium", 2, 3), (scans[0].Worst, scans[0].Count("Medium"), scans[0].Count("Low")));
        Assert.Equal(Now.AddHours(-30), scans[0].When);
        Assert.Equal("Informational", scans[2].Worst);
        Assert.Equal(Vulnerabilities.Clean, scans[3].Worst);
    }

    [Theory]
    [InlineData("INFO: not json at all")]
    [InlineData("{\"source\":\"sectest\",\"event\":\"scan_started\",\"target\":\"ca-gymlog-dev\"}")]
    [InlineData("{\"source\":\"other\",\"event\":\"scan_finished\",\"target\":\"ca-gymlog-dev\",\"profile\":\"passive\"}")]
    [InlineData("{\"source\":\"sectest\",\"event\":\"scan_finished\",\"profile\":\"passive\"}")]
    [InlineData("[1, 2]")]
    [InlineData("{\"source\":\"sectest\",")]
    public void Lines_that_are_no_scan_result_are_ignored(string line) =>
        Assert.Empty(Vulnerabilities.ParseScans(environment: "dev", rows: [R.Of(("TimeGenerated", Now), ("Job", "caj-sectest-dev-zap"), ("Log_s", line))]));

    [Fact]
    public void Malformed_risk_counts_are_skipped_not_fatal()
    {
        var scan = Vulnerabilities.ParseScans(environment: "dev", rows: [Scan("ca-gymlog-dev", 1, risks: """{"High":"lots","Medium":1}""")]).Single();
        Assert.Equal(0, scan.Count("High"));
        Assert.Equal("Medium", scan.Worst);
    }

    [Fact]
    public void A_scan_with_no_status_reads_unknown_not_blank()
    {
        var line = """{"source":"sectest","event":"scan_finished","target":"ca-gymlog-dev","profile":"passive","risks":{}}""";
        Assert.Equal("unknown", Vulnerabilities.ParseScans(environment: "dev", rows: [R.Of(("TimeGenerated", Now), ("Job", "caj-sectest-dev-zap"), ("Log_s", line))]).Single().Status);
    }

    /// <summary>Any app can print a line that looks like a scan result: only security-testing's ZAP jobs count.</summary>
    [Theory]
    [InlineData("caj-gymlog-dev-garmin")]
    [InlineData("ca-finances-dev")]
    [InlineData("")]
    [InlineData("caj-sectest-prod-zap")]
    public void A_scan_line_from_any_other_workload_is_ignored(string job)
    {
        Assert.Empty(Vulnerabilities.ParseScans([Scan("ca-gymlog-dev", 1, risks: """{"High":9}""", job: job)], "dev"));
        Assert.Single(Vulnerabilities.ParseScans([Scan("ca-gymlog-dev", 1, job: "caj-sectest-dev-zapfull", profile: "passive")], "dev"));
    }

    [Fact]
    public void The_scan_query_reads_only_security_testings_jobs()
    {
        var kql = Vulnerabilities.ZapKql("dev");
        Assert.Contains("| where Job in (\"caj-sectest-dev-zap\", \"caj-sectest-dev-zapfull\")", kql, StringComparison.Ordinal);
        Assert.Contains("column_ifexists(\"ContainerJobName_s\", \"\")", kql, StringComparison.Ordinal);
    }

    [Fact]
    public void The_feed_query_reads_a_missing_table_as_empty()
    {
        Assert.StartsWith("union isfuzzy=true Vulnerabilities_CL,", Vulnerabilities.Kql, StringComparison.Ordinal);
        Assert.Contains("datatable(", Vulnerabilities.Kql, StringComparison.Ordinal);
    }

    /// <summary>A scan that didn't complete needs action before any finding: it sorts first.</summary>
    [Fact]
    public void A_failed_scan_sorts_before_scans_with_findings()
    {
        var scans = Vulnerabilities.ParseScans(
            [
                Scan("ca-gymlog-dev", 1, risks: """{"High":3}"""),
                Scan("ca-finances-dev", 1, risks: "{}", status: "error"),
                Scan("ca-observability-dev", 1),
            ],
            "dev");
        Assert.Equal(["Finances", "Health", "Observability"], scans.Select(s => s.Title));
    }
}
