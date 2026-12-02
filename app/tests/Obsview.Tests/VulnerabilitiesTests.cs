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

    private static SecurityView Build(params Row[] rows) => Vulnerabilities.Build(Vulnerabilities.Parse(rows), Now);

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

    [Fact]
    public void A_run_with_no_url_is_told_apart_by_its_time()
    {
        var view = Build(
            Row("health", "dependabot", "high", run: "", hoursAgo: 27),
            Row("finances", "dependabot", "low", run: "", hoursAgo: 3));
        Assert.Equal(["finances"], view.Repos.Select(r => r.Repo));
    }

    [Fact]
    public void Repos_are_worst_first_then_by_critical_and_high_counts()
    {
        var view = Build(
            Row("career", "none", ""),
            Row("health", "codeql", "medium"),
            Row("finances", "dependabot", "high"),
            Row("finances", "dependabot", "high"),
            Row("market-agent", "dependabot", "high"),
            Row("dev-containers", "trivy", "critical"),
            Row("dev-containers", "trivy", "low"));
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
        Assert.Equal(2, repo.Count("high"));
        Assert.Equal(2, repo.ByTool["trivy"]);
        Assert.Equal("critical", repo.Worst);
    }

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

    private static Row Scan(string target, double hoursAgo, string profile = "passive", string risks = """{"Informational":1,"Low":0,"Medium":0,"High":0}""", string status = "completed") =>
        R.Of(("TimeGenerated", Now.AddHours(-hoursAgo)), ("Log_s",
            $$"""{"source":"sectest","event":"scan_finished","target":"{{target}}","url":"https://x","profile":"{{profile}}","mode":"baseline","status":"{{status}}","risks":{{risks}},"report":"r","over_threshold":false}"""));

    [Fact]
    public void Scans_are_each_targets_latest_passive_one_worst_first()
    {
        var scans = Vulnerabilities.ParseScans([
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
        Assert.Empty(Vulnerabilities.ParseScans([R.Of(("TimeGenerated", Now), ("Log_s", line))]));

    [Fact]
    public void Malformed_risk_counts_are_skipped_not_fatal()
    {
        var scan = Vulnerabilities.ParseScans([Scan("ca-gymlog-dev", 1, risks: """{"High":"lots","Medium":1}""")]).Single();
        Assert.Equal(0, scan.Count("High"));
        Assert.Equal("Medium", scan.Worst);
    }

    [Fact]
    public void A_scan_with_no_status_reads_unknown_not_blank()
    {
        var line = """{"source":"sectest","event":"scan_finished","target":"ca-gymlog-dev","profile":"passive","risks":{}}""";
        Assert.Equal("unknown", Vulnerabilities.ParseScans([R.Of(("TimeGenerated", Now), ("Log_s", line))]).Single().Status);
    }
}
