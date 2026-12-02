using System.Net;

namespace Obsview.Tests;

/// <summary>
/// The Security area's second-round states, through the routes: not scanned,
/// an unfinished feed run, case-insensitive repo URLs, no feed data, a failed
/// ZAP scan and scan lines from other workloads. Rows are written raw here
/// (no automatic run-complete row), so each test says which runs finished.
/// </summary>
public partial class RoutesTests
{
    private const string FeedRuns = "https://github.com/jay-withers/observability/actions/runs/";

    /// <summary>A run's closing row, as check-vulnerabilities.sh writes it last.</summary>
    private static Row Closed(string run, double hoursAgo = 1) =>
        R.Of(
            ("TimeGenerated", R.At(SecNow).AddHours(-hoursAgo)),
            ("Repo", ""),
            ("Tool", "run-complete"),
            ("Severity", ""),
            ("State", ""),
            ("Fixable", false),
            ("RunUrl", run));

    /// <summary>Exactly these rows for the feed, these lines for ZAP.</summary>
    private static FakeSource RawSecurity(List<Row> vulns, List<Row>? scans = null) => new()
    {
        Rows = (kql, _) => kql.Contains("scan_finished", StringComparison.Ordinal) ? scans ?? []
            : kql.Split('\n')[0].Contains("Vulnerabilities_CL", StringComparison.Ordinal) ? vulns
            : [],
    };

    private static Row JobLine(string job, string target, string status = "completed", int medium = 0, string profile = "passive") =>
        R.Of(
            ("TimeGenerated", R.At(SecNow).AddDays(-1)),
            ("Job", job),
            ("Log_s", System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["source"] = "sectest",
                ["event"] = "scan_finished",
                ["target"] = target,
                ["profile"] = profile,
                ["status"] = status,
                ["risks"] = new Dictionary<string, int> { ["High"] = 0, ["Medium"] = medium, ["Low"] = 0, ["Informational"] = 0 },
            })));

    private static string Dast(string html) => html[html.IndexOf("id=\"dast\"", StringComparison.Ordinal)..];

    // --- not scanned -----------------------------------------------------------

    [Fact]
    public async Task Round2_a_repo_with_no_scanning_reads_not_scanned_everywhere_never_clean()
    {
        var run = FeedRuns + "5/attempts/1";
        List<Row> rows =
        [
            Vuln("dark", "unscanned", "", run: run),
            Waiver("dark", "CKV_AZURE_1", "accepted"),
            Vuln("clean", "none", "", run: run),
            Vuln("lowish", "codeql", "low", rule: "js/x", run: run),
            Closed(run),
        ];
        rows[1]["RunUrl"] = run;
        using var app = new TestApp { Source = RawSecurity(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();

        var html = await Text(client, "/security");
        Assert.Equal(["/security/lowish", "/security/dark", "/security/clean"], RepoTileHrefs(html).Select(h => h.Split('?')[0]));
        var dark = RepoTile(html, "dark");
        Assert.Contains("not scanned", dark, StringComparison.Ordinal);
        Assert.DoesNotContain(">clean<", dark, StringComparison.Ordinal);
        Assert.DoesNotContain("No open findings", dark, StringComparison.Ordinal);
        Assert.Contains("1 waiver", dark, StringComparison.Ordinal);

        var page = await Text(client, "/security/dark");
        Assert.Contains("not scanned", page, StringComparison.Ordinal);
        Assert.DoesNotContain("badge sev-clean", page, StringComparison.Ordinal);
        Assert.DoesNotContain("No open code scanning or Dependabot alerts.", page, StringComparison.Ordinal);
        Assert.Contains("CKV_AZURE_1", WaiverSection(page), StringComparison.Ordinal);

        Assert.Contains("1 not scanned", HomeSecurityTile(await Text(client, "/")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Round2_when_every_repo_is_unscanned_the_home_tile_is_not_all_clear()
    {
        // Nothing was looked at, so "no critical or high" with a clean badge
        // would read as all clear.
        var run = FeedRuns + "6/attempts/1";
        List<Row> rows = [Vuln("a", "unscanned", "", run: run), Vuln("b", "unscanned", "", run: run), Closed(run)];
        using var app = new TestApp { Source = RawSecurity(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var tile = HomeSecurityTile(await Text(client, "/"));
        Assert.Contains("2 not scanned", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("badge sev-clean", tile, StringComparison.Ordinal);
    }

    // --- an unfinished run ---------------------------------------------------------

    [Fact]
    public async Task Round2_an_unfinished_run_is_skipped_with_a_banner_on_every_surface()
    {
        var done = FeedRuns + "10/attempts/1";
        var partial = FeedRuns + "11/attempts/1";
        List<Row> rows =
        [
            Vuln("bravo", "dependabot", "high", cve: "CVE-DONE", run: done, hoursAgo: 25),
            Vuln("charlie", "none", "", run: done, hoursAgo: 25),
            Closed(done, hoursAgo: 25),
            Vuln("bravo", "trivy", "critical", cve: "CVE-PARTIAL", run: partial, hoursAgo: 1),
        ];
        using var app = new TestApp { Source = RawSecurity(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();

        var index = await Text(client, "/security");
        Assert.Contains("Incomplete run.", index, StringComparison.Ordinal);
        Assert.Contains("showing the run from 2026-12-01 11:00 UTC", index, StringComparison.Ordinal);
        Assert.Contains("worst high", RepoTile(index, "bravo"), StringComparison.Ordinal);
        Assert.Contains("/security/charlie?", index, StringComparison.Ordinal);

        var page = await Text(client, "/security/bravo");
        Assert.Contains("Incomplete run.", page, StringComparison.Ordinal);
        Assert.Contains("CVE-DONE", page, StringComparison.Ordinal);
        Assert.DoesNotContain("CVE-PARTIAL", page, StringComparison.Ordinal);

        var tile = HomeSecurityTile(await Text(client, "/"));
        Assert.Contains("last run incomplete", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("1 critical", tile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Round2_a_re_run_attempt_that_finished_replaces_the_one_that_did_not()
    {
        var first = FeedRuns + "12/attempts/1";
        var second = FeedRuns + "12/attempts/2";
        List<Row> rows =
        [
            Vuln("bravo", "trivy", "critical", cve: "CVE-ATTEMPT1", run: first, hoursAgo: 3),
            Vuln("bravo", "dependabot", "high", cve: "CVE-ATTEMPT2", run: second, hoursAgo: 1),
            Closed(second, hoursAgo: 1),
        ];
        using var app = new TestApp { Source = RawSecurity(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var page = await Text(client, "/security/bravo");
        Assert.Contains("CVE-ATTEMPT2", page, StringComparison.Ordinal);
        Assert.DoesNotContain("CVE-ATTEMPT1", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Incomplete run.", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Round2_only_an_unfinished_run_shows_messages_not_errors()
    {
        var partial = FeedRuns + "13/attempts/1";
        List<Row> rows = [Vuln("bravo", "trivy", "critical", cve: "CVE-PARTIAL", run: partial)];
        using var app = new TestApp { Source = RawSecurity(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();

        var index = await Text(client, "/security");
        Assert.Contains("Incomplete run.", index, StringComparison.Ordinal);
        Assert.Contains("No complete run", index, StringComparison.Ordinal);
        Assert.Empty(RepoTileHrefs(index));

        using var page = await Get(client, "/security/bravo");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("Incomplete run.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("CVE-PARTIAL", html, StringComparison.Ordinal);

        var tile = HomeSecurityTile(await Text(client, "/"));
        Assert.Contains("no data", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("no critical or high", tile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Round2_a_finished_run_that_is_old_is_stale_even_with_a_newer_unfinished_one()
    {
        var done = FeedRuns + "14/attempts/1";
        var partial = FeedRuns + "15/attempts/1";
        List<Row> rows =
        [
            Vuln("bravo", "none", "", run: done, hoursAgo: 60),
            Closed(done, hoursAgo: 60),
            Vuln("bravo", "none", "", run: partial, hoursAgo: 1),
        ];
        using var app = new TestApp { Source = RawSecurity(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var html = await Text(client, "/security");
        Assert.Contains("<strong>Stale.</strong>", html, StringComparison.Ordinal);
        Assert.Contains("Incomplete run.", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://evil.example/actions/runs/1")]
    [InlineData("https://github.com/jay-withers/health/actions/runs/1")]
    [InlineData("")]
    public async Task Round2_rows_and_closing_rows_not_from_the_feeds_workflow_are_ignored(string foreign)
    {
        var ours = FeedRuns + "20/attempts/1";
        List<Row> rows =
        [
            Vuln("bravo", "dependabot", "high", cve: "CVE-OURS", run: ours, hoursAgo: 5),
            Closed(ours, hoursAgo: 5),
            Vuln("bravo", "trivy", "critical", cve: "CVE-FOREIGN", run: foreign, hoursAgo: 1),
            Vuln("intruder", "trivy", "critical", cve: "CVE-FOREIGN2", run: foreign, hoursAgo: 1),
            Closed(foreign, hoursAgo: 1),
        ];
        using var app = new TestApp { Source = RawSecurity(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var index = await Text(client, "/security");
        Assert.DoesNotContain("intruder", index, StringComparison.Ordinal);
        Assert.DoesNotContain("Incomplete run.", index, StringComparison.Ordinal);
        var page = await Text(client, "/security/bravo");
        Assert.Contains("CVE-OURS", page, StringComparison.Ordinal);
        Assert.DoesNotContain("CVE-FOREIGN", page, StringComparison.Ordinal);
    }

    // --- case-insensitive repo URLs ---------------------------------------------------

    [Theory]
    [InlineData("/security/BRAVO")]
    [InlineData("/security/Bravo?days=30")]
    [InlineData("/security/git-demo")]
    [InlineData("/security/GIT-DEMO")]
    public async Task Round2_repo_urls_match_whatever_the_case(string path)
    {
        var run = FeedRuns + "30/attempts/1";
        List<Row> rows =
        [
            Vuln("bravo", "dependabot", "high", cve: "CVE-BRAVO", run: run),
            Vuln("Git-Demo", "dependabot", "high", cve: "CVE-GITDEMO", run: run),
            Closed(run),
        ];
        using var app = new TestApp { Source = RawSecurity(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        using var response = await Get(client, path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains(path.Contains("bravo", StringComparison.OrdinalIgnoreCase) ? "CVE-BRAVO" : "CVE-GITDEMO", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Round2_with_data_a_repo_not_in_the_run_is_still_404()
    {
        var run = FeedRuns + "31/attempts/1";
        List<Row> rows = [Vuln("bravo", "none", "", run: run), Closed(run)];
        using var app = new TestApp { Source = RawSecurity(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        using var response = await Get(client, "/security/charlie");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // --- no feed data -------------------------------------------------------------------

    [Fact]
    public async Task Round2_with_no_feed_data_the_repo_page_is_a_message_and_home_is_not_all_clear()
    {
        using var app = new TestApp { Source = new FakeSource(), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        using var page = await Get(client, "/security/health");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("No complete run of the vulnerability feed", html, StringComparison.Ordinal);
        Assert.DoesNotContain("badge sev-clean", html, StringComparison.Ordinal);

        var tile = HomeSecurityTile(await Text(client, "/"));
        Assert.Contains("no data", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("badge sev-clean", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("No findings", tile, StringComparison.Ordinal);
    }

    // --- ZAP ------------------------------------------------------------------------------

    [Fact]
    public async Task Round2_a_failed_zap_scan_shows_as_scan_error()
    {
        List<Row> scans = [JobLine("caj-sectest-dev-zap", "ca-finances-dev", status: "error")];
        using var app = new TestApp { Source = RawSecurity([], scans), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var dast = Dast(await Text(client, "/security"));
        Assert.Contains("scan error", dast, StringComparison.Ordinal);
        Assert.DoesNotContain("no alerts", dast, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ca-finances-dev")] // an app printing a look-alike line
    [InlineData("caj-sectest-dev-other")]
    [InlineData("caj-sectest-prod-zap")] // another environment's scanner
    [InlineData("caj-sectest-dev-zap-evil")]
    [InlineData("CAJ-SECTEST-DEV-ZAP")]
    [InlineData("")]
    public async Task Round2_a_scan_line_from_any_other_workload_is_ignored(string job)
    {
        List<Row> scans =
        [
            JobLine("caj-sectest-dev-zap", "ca-finances-dev", medium: 1),
            JobLine(job, "ca-health-dev", medium: 7),
        ];
        using var app = new TestApp { Source = RawSecurity([], scans), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var dast = Dast(await Text(client, "/security"));
        Assert.Contains("ca-finances-dev", dast, StringComparison.Ordinal);
        Assert.DoesNotContain("ca-health-dev", dast, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Round2_a_scan_line_with_no_job_column_is_ignored()
    {
        List<Row> scans =
        [
            R.Of(("TimeGenerated", R.At(SecNow).AddDays(-1)), ("Log_s", "{\"source\":\"sectest\",\"event\":\"scan_finished\",\"target\":\"ca-health-dev\",\"profile\":\"passive\",\"status\":\"completed\",\"risks\":{}}")),
        ];
        using var app = new TestApp { Source = RawSecurity([], scans), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        Assert.DoesNotContain("ca-health-dev", Dast(await Text(client, "/security")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Round2_the_scan_query_asks_only_for_this_environments_zap_jobs()
    {
        var source = RawSecurity([]);
        using var app = new TestApp { Source = source, Clock = Clocks.At(SecNow), Settings = new Settings { Passcode = TestApp.Passcode, Environment = "prod" } };
        using var client = await app.SignedIn();
        await Text(client, "/security");
        var kql = source.Calls.Select(c => c.Kql).Single(k => k.Contains("scan_finished", StringComparison.Ordinal));
        Assert.Contains("caj-sectest-prod-zap", kql, StringComparison.Ordinal);
        Assert.DoesNotContain("-dev-", kql, StringComparison.Ordinal);
    }

    // --- demo ------------------------------------------------------------------------------

    [Fact]
    public async Task Round2_demo_shows_the_new_states()
    {
        using var app = new TestApp();
        using var client = await app.SignedIn();
        var index = await Text(client, "/security");
        Assert.Contains("not scanned", index, StringComparison.Ordinal);
        Assert.Contains("scan error", Dast(index), StringComparison.Ordinal);
    }
}
