using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Obsview.Tests;

/// <summary>
/// The Security area as the request and its acceptance criteria describe it,
/// through the routes only: tiles per repo worst first, a per-repo page,
/// waivers apart, ZAP per app, the feed's health on Platform, the passcode,
/// graceful failure, safe links and demo data.
/// </summary>
public partial class RoutesTests
{
    private const string SecNow = "2026-12-02T12:00:00Z";

    /// <summary>A Vulnerabilities_CL row as check-vulnerabilities.sh writes it, in the run "run-1" an hour before <see cref="SecNow"/>.</summary>
    private static Row Vuln(
        string repo,
        string tool,
        string severity,
        string state = "open",
        string rule = "",
        string cve = "",
        string package = "",
        bool fixable = false,
        string location = "",
        string summary = "",
        string url = "",
        string run = "https://github.com/jay-withers/observability/actions/runs/1",
        double hoursAgo = 1) =>
        R.Of(
            ("TimeGenerated", R.At(SecNow).AddHours(-hoursAgo)),
            ("Repo", repo),
            ("Tool", tool),
            ("Severity", severity),
            ("State", state),
            ("RuleId", rule),
            ("CveId", cve),
            ("Package", package),
            ("Fixable", fixable),
            ("Location", location),
            ("Summary", summary),
            ("AlertUrl", url),
            ("CreatedAt", null),
            ("RunUrl", run));

    private static Row Waiver(string repo, string rule, string reason, string url = "") =>
        Vuln(repo, "checkov", "waived", state: "accepted", rule: rule, location: "terraform/main.tf:3", summary: reason, url: url);

    private static Row ScanLine(string target, string status = "completed", int high = 0, int medium = 0, int low = 0, int info = 0, string profile = "passive", double daysAgo = 2) =>
        R.Of(
            ("TimeGenerated", R.At(SecNow).AddDays(-daysAgo)),
            ("Job", "caj-sectest-dev-zap"),
            ("Log_s", JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["source"] = "sectest",
                ["event"] = "scan_finished",
                ["target"] = target,
                ["url"] = $"https://{target}.example.io",
                ["profile"] = profile,
                ["mode"] = "baseline",
                ["status"] = status,
                ["risks"] = new Dictionary<string, int> { ["High"] = high, ["Medium"] = medium, ["Low"] = low, ["Informational"] = info },
                ["over_threshold"] = high > 0,
            })));

    /// <summary>
    /// Vulnerability rows for the feed's query and scan lines for ZAP's;
    /// nothing else. Each run the rows name is closed with its run-complete
    /// row, as the feed does when every chunk posts.
    /// </summary>
    private static FakeSource SecuritySource(List<Row> vulns, List<Row>? scans = null)
    {
        var complete = VulnerabilitiesTests.Complete(vulns);
        return new()
        {
            Rows = (kql, _) => kql.Contains("scan_finished", StringComparison.Ordinal) ? scans ?? []
                : kql.Split('\n')[0].Contains("Vulnerabilities_CL", StringComparison.Ordinal) ? complete
                : [],
        };
    }

    private static List<string> RepoTileHrefs(string html) =>
        [.. NavTileHref().Matches(html).Select(m => m.Groups[1].Value).Where(h => h.StartsWith("/security/", StringComparison.Ordinal))];

    private static string RepoTile(string html, string repo) =>
        Tiles(html).Single(t => t.Contains($"href=\"/security/{repo}?", StringComparison.Ordinal));

    private static string HomeSecurityTile(string html) =>
        Tiles(html).Single(t => t.Contains("href=\"/security?", StringComparison.Ordinal));

    /// <summary>The page between the open-findings heading and the waivers heading.</summary>
    private static string OpenSection(string html)
    {
        var start = html.IndexOf("id=\"findings\"", StringComparison.Ordinal);
        var end = html.IndexOf("id=\"waivers\"", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "no open-findings section before the waivers");
        return html[start..end];
    }

    private static string WaiverSection(string html)
    {
        var start = html.IndexOf("id=\"waivers\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "no accepted-waivers section");
        return html[start..];
    }

    // --- navigation and sign-in --------------------------------------------

    [Fact]
    public async Task Acceptance_security_is_in_the_header_of_every_page()
    {
        using var app = new TestApp();
        using var client = await app.SignedIn();
        foreach (var path in new[] { "/", "/apps", "/slo", "/platform", "/overall", "/security", "/security/dev-containers" })
        {
            var html = await Text(client, path);
            Assert.Matches("<a href=\"/security\\?days=\\d+\"[^>]*>Security</a>", html);
        }
    }

    [Fact]
    public async Task Acceptance_home_has_a_security_tile_that_opens_security()
    {
        using var app = new TestApp();
        using var client = await app.SignedIn();
        var tile = HomeSecurityTile(await Text(client, "/"));
        Assert.Contains("Security", tile, StringComparison.Ordinal);
        var href = Regex.Match(tile, "href=\"([^\"]+)\"").Groups[1].Value;
        using var response = await Get(client, href);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("/security")]
    [InlineData("/security?days=7")]
    [InlineData("/security/dev-containers")]
    [InlineData("/security/market-agent?days=30")]
    [InlineData("/security/no-such-repo")]
    public async Task Acceptance_security_pages_redirect_to_login_without_the_passcode_session(string path)
    {
        using var app = new TestApp();
        using var client = app.Browser();
        using var response = await Get(client, path);
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal("/login", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Acceptance_a_wrong_passcode_does_not_open_security()
    {
        using var app = new TestApp();
        using var client = app.Browser();
        using var login = await TestApp.LogIn(client, "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        using var response = await Get(client, "/security");
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
    }

    // --- the index: a tile per repo, worst first ---------------------------

    [Fact]
    public async Task Acceptance_repo_tiles_are_worst_first_and_clean_repos_are_shown_as_clean()
    {
        List<Row> rows =
        [
            Vuln("alpha", "dependabot", "medium", cve: "CVE-2026-1"),
            Vuln("bravo", "trivy", "critical", cve: "CVE-2026-2", fixable: true),
            Vuln("charlie", "none", ""),
            Vuln("delta", "dependabot", "high", cve: "CVE-2026-3"),
            Vuln("delta", "dependabot", "high", cve: "CVE-2026-4", fixable: true),
            Vuln("echo", "codeql", "low", rule: "js/xss"),
        ];
        using var app = new TestApp { Source = SecuritySource(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        using var response = await Get(client, "/security");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        var hrefs = RepoTileHrefs(html).Select(h => h.Split('?')[0]).ToList();
        Assert.Equal(["/security/bravo", "/security/delta", "/security/alpha", "/security/echo", "/security/charlie"], hrefs);

        var charlie = RepoTile(html, "charlie");
        Assert.Contains("clean", charlie, StringComparison.Ordinal);
        Assert.Contains("No open findings", charlie, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Acceptance_a_repo_tile_leads_with_what_can_be_acted_on()
    {
        List<Row> rows =
        [
            Vuln("bravo", "trivy", "critical", cve: "CVE-2026-1", fixable: true),
            Vuln("bravo", "trivy", "critical", cve: "CVE-2026-2", fixable: false), // waiting upstream
            Vuln("bravo", "dependabot", "high", cve: "CVE-2026-3", fixable: true),
            Vuln("bravo", "dependabot", "medium", cve: "CVE-2026-4", fixable: true),
            Vuln("bravo", "codeql", "note", rule: "py/unused-import"),
        ];
        using var app = new TestApp { Source = SecuritySource(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var tile = RepoTile(await Text(client, "/security"), "bravo");
        Assert.Contains("<div class=\"value\">4</div>", tile, StringComparison.Ordinal);
        Assert.Contains("to act on · 1 critical · 1 high", tile, StringComparison.Ordinal);
        Assert.Contains("1 waiting upstream · 1 critical · 0 high", tile, StringComparison.Ordinal);
        Assert.Contains("worst critical", tile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Acceptance_severity_is_counted_whatever_its_case()
    {
        List<Row> rows =
        [
            Vuln("bravo", "trivy", "CRITICAL", cve: "CVE-2026-1", fixable: true),
            Vuln("bravo", "dependabot", "High", cve: "CVE-2026-2"),
        ];
        using var app = new TestApp { Source = SecuritySource(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var tile = RepoTile(await Text(client, "/security"), "bravo");
        Assert.Contains("1 critical", tile, StringComparison.Ordinal);
        Assert.Contains("1 high", tile, StringComparison.Ordinal);
        var home = HomeSecurityTile(await Text(client, "/"));
        Assert.Contains("<div class=\"value\">2</div>", home, StringComparison.Ordinal);
    }

    // --- waivers -------------------------------------------------------------

    [Fact]
    public async Task Acceptance_waivers_never_count_as_open_or_make_a_tile_look_worse()
    {
        // A repo with only waivers reads exactly as clean as a repo with nothing,
        // and sorts with the clean ones, below a repo with a single low.
        List<Row> rows =
        [
            Waiver("waived", "CKV_AZURE_1", "accepted for a reason"),
            Waiver("waived", "CKV_AZURE_2", "no reason given"),
            // A waiver that somehow carries a real severity still never counts.
            Vuln("waived", "checkov", "critical", state: "accepted", rule: "CKV_AZURE_3", summary: "odd but accepted"),
            Vuln("clean", "none", ""),
            Vuln("lowish", "codeql", "low", rule: "js/thing"),
        ];
        using var app = new TestApp { Source = SecuritySource(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var html = await Text(client, "/security");
        var hrefs = RepoTileHrefs(html).Select(h => h.Split('?')[0]).ToList();
        Assert.Equal("/security/lowish", hrefs[0]);

        var waived = RepoTile(html, "waived");
        Assert.Contains("No open findings", waived, StringComparison.Ordinal);
        Assert.Contains("clean", waived, StringComparison.Ordinal);
        Assert.DoesNotContain("critical", waived, StringComparison.Ordinal);
        Assert.Contains("3 waivers", waived, StringComparison.Ordinal);

        var home = HomeSecurityTile(await Text(client, "/"));
        Assert.Contains("<div class=\"value\">0</div>", home, StringComparison.Ordinal);
        Assert.Contains("no critical or high", home, StringComparison.Ordinal);
        Assert.Contains("0 fixable", home, StringComparison.Ordinal);

        var page = await Text(client, "/security/waived");
        Assert.Contains("No open code scanning or Dependabot alerts.", OpenSection(page), StringComparison.Ordinal);
        var waivers = WaiverSection(page);
        Assert.Contains("CKV_AZURE_1", waivers, StringComparison.Ordinal);
        Assert.Contains("CKV_AZURE_3", waivers, StringComparison.Ordinal);
        Assert.DoesNotContain("CKV_AZURE_", OpenSection(page), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("no reason given")]
    [InlineData("")]
    public async Task Acceptance_a_waiver_with_no_reason_is_flagged(string reason)
    {
        List<Row> rows =
        [
            Waiver("tf", "CKV_AZURE_9", reason),
            Waiver("tf", "CKV_AZURE_8", "purge protection off: dev only"),
        ];
        using var app = new TestApp { Source = SecuritySource(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var waivers = WaiverSection(await Text(client, "/security/tf"));
        var flagged = Regex.Match(waivers, "<tr>\\s*<td>CKV_AZURE_9</td>.*?</tr>", RegexOptions.Singleline).Value;
        Assert.Contains("<span class=\"badge", flagged, StringComparison.Ordinal);
        Assert.Contains("no reason given", flagged, StringComparison.Ordinal);
        var fine = Regex.Match(waivers, "<tr>\\s*<td>CKV_AZURE_8</td>.*?</tr>", RegexOptions.Singleline).Value;
        Assert.Contains("purge protection off: dev only", fine, StringComparison.Ordinal);
        Assert.DoesNotContain("<span class=\"badge", fine, StringComparison.Ordinal);
        Assert.Contains("(1 with no reason)", RepoTile(await Text(client, "/security"), "tf"), StringComparison.Ordinal);
    }

    // --- the per-repo page -----------------------------------------------------

    [Fact]
    public async Task Acceptance_repo_page_lists_each_finding_with_every_column()
    {
        List<Row> rows =
        [
            Vuln("bravo", "trivy", "critical", rule: "CVE-2026-31337", cve: "CVE-2026-31337", package: "libssl3", fixable: true,
                location: "ghcr.io/jay-withers/bravo: libssl3", summary: "heap overflow", url: "https://github.com/jay-withers/bravo/security/code-scanning/41"),
            Vuln("bravo", "codeql", "medium", rule: "js/reflected-xss", location: "src/app.ts:12", summary: "Reflected XSS",
                url: "https://github.com/jay-withers/bravo/security/code-scanning/42"),
            Vuln("bravo", "dependabot", "high", rule: "GHSA-aaaa-bbbb-cccc", cve: "GHSA-aaaa-bbbb-cccc", package: "lodash", fixable: false,
                location: "package-lock.json", summary: "Prototype pollution", url: "https://github.com/jay-withers/bravo/security/dependabot/7"),
        ];
        using var app = new TestApp { Source = SecuritySource(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        using var response = await Get(client, "/security/bravo");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var open = OpenSection(await response.Content.ReadAsStringAsync());
        foreach (var header in new[] { "Severity", "Tool", "CVE or rule", "Package", "Fix", "Location" })
        {
            Assert.Contains($">{header}</th>", open, StringComparison.Ordinal);
        }

        var body = Regex.Matches(open, "<tr>.*?</tr>", RegexOptions.Singleline).Select(m => m.Value).Skip(1).ToList();
        Assert.Equal(3, body.Count);
        // Worst first.
        Assert.Contains("CVE-2026-31337", body[0], StringComparison.Ordinal);
        Assert.Contains("GHSA-aaaa-bbbb-cccc", body[1], StringComparison.Ordinal);
        Assert.Contains("js/reflected-xss", body[2], StringComparison.Ordinal);

        Assert.Contains("critical", body[0], StringComparison.Ordinal);
        Assert.Contains("<td>trivy</td>", body[0], StringComparison.Ordinal);
        Assert.Contains("<td>libssl3</td>", body[0], StringComparison.Ordinal);
        Assert.Contains("<td>yes</td>", body[0], StringComparison.Ordinal);
        Assert.Contains("ghcr.io/jay-withers/bravo: libssl3", body[0], StringComparison.Ordinal);
        Assert.Contains("href=\"https://github.com/jay-withers/bravo/security/code-scanning/41\"", body[0], StringComparison.Ordinal);

        Assert.Contains("<td>no</td>", body[1], StringComparison.Ordinal);
        Assert.Contains("href=\"https://github.com/jay-withers/bravo/security/dependabot/7\"", body[1], StringComparison.Ordinal);
        Assert.Contains("src/app.ts:12", body[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Acceptance_a_clean_repo_has_a_page_that_says_it_is_clean()
    {
        List<Row> rows = [Vuln("charlie", "none", ""), Vuln("bravo", "trivy", "high", cve: "CVE-1")];
        using var app = new TestApp { Source = SecuritySource(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        using var response = await Get(client, "/security/charlie");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("clean", html, StringComparison.Ordinal);
        Assert.Contains("No open code scanning or Dependabot alerts.", html, StringComparison.Ordinal);
        Assert.Contains("No checkov checks skipped.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("CVE-1", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Acceptance_only_the_latest_run_is_shown()
    {
        const string old = "https://github.com/jay-withers/observability/actions/runs/1";
        const string latest = "https://github.com/jay-withers/observability/actions/runs/2";
        List<Row> rows =
        [
            Vuln("bravo", "trivy", "critical", cve: "CVE-OLD", run: old, hoursAgo: 25),
            Vuln("archived", "dependabot", "high", cve: "CVE-GONE", run: old, hoursAgo: 25),
            Vuln("bravo", "none", "", run: latest, hoursAgo: 1),
        ];
        using var app = new TestApp { Source = SecuritySource(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var html = await Text(client, "/security");
        Assert.Equal(["/security/bravo"], RepoTileHrefs(html).Select(h => h.Split('?')[0]));
        Assert.DoesNotContain("CVE-OLD", await Text(client, "/security/bravo"), StringComparison.Ordinal);
        using var gone = await Get(client, "/security/archived");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    // --- safe output ---------------------------------------------------------

    [Theory]
    [InlineData("https://evil.example/alert")]
    [InlineData("http://github.com/jay-withers/bravo/security/dependabot/1")]
    [InlineData("javascript:alert(document.cookie)")]
    [InlineData("https://github.com.evil.example/x")]
    [InlineData("https://github.com@evil.example/x")]
    [InlineData("//evil.example/x")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    public async Task Acceptance_a_link_that_is_not_githubs_is_not_rendered_as_a_link(string url)
    {
        List<Row> rows =
        [
            Vuln("bravo", "dependabot", "high", cve: "CVE-2026-77", url: url),
            Waiver("bravo", "CKV_AZURE_77", "reason", url: url),
        ];
        using var app = new TestApp { Source = SecuritySource(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var html = await Text(client, "/security/bravo");
        Assert.Contains("CVE-2026-77", html, StringComparison.Ordinal);
        Assert.Contains("CKV_AZURE_77", html, StringComparison.Ordinal);
        var main = html[html.IndexOf("id=\"findings\"", StringComparison.Ordinal)..];
        Assert.DoesNotContain("evil.example", main, StringComparison.Ordinal);
        Assert.DoesNotContain("javascript:", main, StringComparison.Ordinal);
        Assert.DoesNotContain("data:text", main, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"http://", main, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Acceptance_a_run_url_that_is_not_githubs_is_not_linked()
    {
        List<Row> rows = [Vuln("bravo", "none", "", run: "https://evil.example/run")];
        using var app = new TestApp { Source = SecuritySource(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        Assert.DoesNotContain("evil.example", await Text(client, "/security"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Acceptance_row_text_is_encoded_not_rendered_as_html()
    {
        const string evil = "<img src=x onerror=alert(1)>";
        List<Row> rows =
        [
            Vuln("bravo", evil, evil, rule: evil, package: evil, location: evil, summary: evil, url: "https://github.com/jay-withers/bravo/\"><script>alert(1)</script>"),
            Waiver("bravo", evil, evil),
        ];
        using var app = new TestApp { Source = SecuritySource(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var page = await Text(client, "/security/bravo");
        var index = await Text(client, "/security");
        foreach (var html in new[] { page, index })
        {
            Assert.DoesNotContain("<img src=x", html, StringComparison.Ordinal);
            Assert.DoesNotContain("<script>alert", html, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("/security/%3Cscript%3E")]
    [InlineData("/security/..%2Fplatform")]
    [InlineData("/security/a%20b")]
    public async Task Acceptance_a_repo_name_that_cannot_be_a_repo_is_404(string path)
    {
        using var app = new TestApp();
        using var client = await app.SignedIn();
        using var response = await Get(client, path);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // --- graceful degradation -----------------------------------------------

    [Fact]
    public async Task Acceptance_failed_queries_degrade_on_every_security_surface()
    {
        using var app = new TestApp { Source = new FakeSource { FailAll = true }, Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        foreach (var path in new[] { "/", "/security", "/security/bravo" })
        {
            using var response = await Get(client, path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Contains("unavailable", HomeSecurityTile(await Text(client, "/")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Acceptance_only_the_zap_query_failing_still_shows_the_repos()
    {
        var source = SecuritySource([Vuln("bravo", "trivy", "high", cve: "CVE-1")]);
        source.Failing.Add("scan_finished");
        using var app = new TestApp { Source = source, Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var html = await Text(client, "/security");
        Assert.Contains("/security/bravo?", html, StringComparison.Ordinal);
        Assert.Contains("Couldn't read the ZAP scans", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Acceptance_only_the_feed_query_failing_still_shows_zap()
    {
        var source = SecuritySource([], [ScanLine("ca-finances-dev", medium: 2)]);
        source.Failing.Add("Vulnerabilities_CL");
        using var app = new TestApp { Source = source, Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var html = await Text(client, "/security");
        Assert.Contains("Couldn't read the vulnerability feed", html, StringComparison.Ordinal);
        Assert.Contains("ca-finances-dev", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Acceptance_no_data_degrades_rather_than_errors()
    {
        using var app = new TestApp { Source = new FakeSource(), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        using var index = await Get(client, "/security");
        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
        using var home = await Get(client, "/");
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        // With no rows at all, the home tile must not read as "nothing found"
        // (all clear); it says there is no data.
        var tile = HomeSecurityTile(await home.Content.ReadAsStringAsync());
        Assert.DoesNotContain("no critical or high", tile, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/security?days=abc")]
    [InlineData("/security?days=-5")]
    [InlineData("/security?days=100000")]
    [InlineData("/security/dev-containers?days=abc")]
    public async Task Acceptance_a_bad_range_does_not_break_the_security_pages(string path)
    {
        using var app = new TestApp();
        using var client = await app.SignedIn();
        using var response = await Get(client, path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // --- ZAP -------------------------------------------------------------------

    [Fact]
    public async Task Acceptance_zap_results_are_shown_per_scanned_app()
    {
        List<Row> scans =
        [
            ScanLine("ca-finances-dev", medium: 2, low: 1, info: 3),
            ScanLine("ca-finances-dev", high: 4, daysAgo: 9), // older passive scan: superseded
            ScanLine("ca-observability-dev"),
        ];
        using var app = new TestApp { Source = SecuritySource([], scans), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var html = await Text(client, "/security");
        var dast = html[html.IndexOf("id=\"dast\"", StringComparison.Ordinal)..];
        var cards = dast.Split("<div class=\"card nav-tile\">").Skip(1).ToList();
        Assert.Equal(2, cards.Count);
        Assert.Contains("ca-finances-dev", cards[0], StringComparison.Ordinal);
        Assert.Contains("worst medium", cards[0], StringComparison.Ordinal);
        Assert.DoesNotContain("over threshold", cards[0], StringComparison.Ordinal);
        Assert.Contains("no alerts", cards[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("timeout")]
    public async Task Acceptance_a_failed_zap_scan_does_not_read_as_clean(string status)
    {
        List<Row> scans = [ScanLine("ca-finances-dev", status: status)];
        using var app = new TestApp { Source = SecuritySource([], scans), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var html = await Text(client, "/security");
        var dast = html[html.IndexOf("id=\"dast\"", StringComparison.Ordinal)..];
        Assert.Contains($"scan {status}", dast, StringComparison.Ordinal);
        Assert.DoesNotContain("no alerts", dast, StringComparison.Ordinal);
    }

    // --- the feed's health on Platform ---------------------------------------

    [Fact]
    public async Task Acceptance_a_failed_feed_is_a_problem_on_platform()
    {
        var now = DateTimeOffset.UtcNow;
        List<Row> rows =
        [
            R.Of(("TimeGenerated", now), ("Kind", "vuln-feed"), ("Name", "Vulnerabilities_CL"), ("Status", "failed"), ("Detail", "Reading or posting the findings failed: see the run.")),
            R.Of(("TimeGenerated", now), ("Kind", "session"), ("Name", "vm"), ("Status", "ok"), ("Detail", "")),
            R.Of(("TimeGenerated", now), ("Kind", "cost-feed"), ("Name", "Costs_CL"), ("Status", "ok"), ("Detail", "")),
        ];
        using var app = new TestApp { Source = Only("OpsEvents_CL", rows) };
        using var client = await app.SignedIn();
        var html = await Text(client, "/platform");
        Assert.DoesNotContain("All clear", html, StringComparison.Ordinal);
        Assert.Contains("Vulnerability feed", html, StringComparison.Ordinal);
        Assert.Contains("Reading or posting the findings failed", html, StringComparison.Ordinal);
        // And the home page's platform tile counts it.
        var platform = Tiles(await Text(client, "/")).Single(t => t.Contains("href=\"/platform?", StringComparison.Ordinal));
        Assert.DoesNotContain(">0<", platform, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Acceptance_a_feed_that_never_reported_is_a_problem_on_platform()
    {
        var now = DateTimeOffset.UtcNow;
        List<Row> rows =
        [
            R.Of(("TimeGenerated", now), ("Kind", "session"), ("Name", "vm"), ("Status", "ok"), ("Detail", "")),
            R.Of(("TimeGenerated", now), ("Kind", "cost-feed"), ("Name", "Costs_CL"), ("Status", "ok"), ("Detail", "")),
        ];
        using var app = new TestApp { Source = Only("OpsEvents_CL", rows) };
        using var client = await app.SignedIn();
        var html = await Text(client, "/platform");
        Assert.DoesNotContain("All clear", html, StringComparison.Ordinal);
        Assert.Contains("Vulnerability feed", html, StringComparison.Ordinal);
    }

    // --- demo data shows all of the above -------------------------------------

    [Fact]
    public async Task Acceptance_demo_shows_every_source_waivers_clean_repos_and_zap()
    {
        using var app = new TestApp();
        using var client = await app.SignedIn();
        var index = await Text(client, "/security");
        Assert.Contains("worst critical", index, StringComparison.Ordinal);
        Assert.Contains("No open findings", index, StringComparison.Ordinal);
        Assert.Contains("with no reason", index, StringComparison.Ordinal);
        Assert.Contains("id=\"dast\"", index, StringComparison.Ordinal);
        Assert.Contains("ca-", index[index.IndexOf("id=\"dast\"", StringComparison.Ordinal)..], StringComparison.Ordinal);

        var pages = new List<string>();
        foreach (var href in RepoTileHrefs(index))
        {
            using var response = await Get(client, href);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            pages.Add(await response.Content.ReadAsStringAsync());
        }

        var all = string.Join("\n", pages);
        foreach (var tool in new[] { "<td>trivy</td>", "<td>codeql</td>", "<td>dependabot</td>" })
        {
            Assert.Contains(tool, all, StringComparison.Ordinal);
        }

        Assert.Contains("<td>yes</td>", all, StringComparison.Ordinal);
        Assert.Contains("<td>no</td>", all, StringComparison.Ordinal);
        Assert.Contains("CKV_", all, StringComparison.Ordinal);
        Assert.Contains("no reason given</span>", all, StringComparison.Ordinal);
        Assert.Contains("href=\"https://github.com/", all, StringComparison.Ordinal);
        Assert.Contains("Demo", index, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Acceptance_demo_platform_lists_the_vulnerability_feed()
    {
        using var app = new TestApp();
        using var client = await app.SignedIn();
        Assert.Contains("Vulnerability feed", await Text(client, "/platform"), StringComparison.Ordinal);
    }

    // --- from the diff -----------------------------------------------------------

    [Fact]
    public async Task Diff_a_finding_with_no_severity_reads_unknown_and_still_outranks_clean()
    {
        List<Row> rows = [Vuln("odd", "sometool", "", rule: "R1"), Vuln("clean", "none", "")];
        using var app = new TestApp { Source = SecuritySource(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var html = await Text(client, "/security");
        Assert.Equal("/security/odd", RepoTileHrefs(html)[0].Split('?')[0]);
        Assert.Contains("worst unknown", RepoTile(html, "odd"), StringComparison.Ordinal);
        Assert.Contains("unknown", OpenSection(await Text(client, "/security/odd")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Diff_the_home_tile_shows_high_when_there_is_no_critical()
    {
        List<Row> rows = [Vuln("a", "dependabot", "high", cve: "CVE-1", fixable: true), Vuln("b", "dependabot", "high", cve: "CVE-2")];
        using var app = new TestApp { Source = SecuritySource(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var tile = HomeSecurityTile(await Text(client, "/"));
        Assert.Contains("2 high</span>", tile, StringComparison.Ordinal);
        Assert.Contains("<div class=\"value\">2</div>", tile, StringComparison.Ordinal);
        Assert.Contains("1 fixable", tile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Diff_a_stale_run_says_so_on_the_repo_page_too()
    {
        List<Row> rows = [Vuln("bravo", "trivy", "high", cve: "CVE-1", hoursAgo: 40)];
        using var app = new TestApp { Source = SecuritySource(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        Assert.Contains("<strong>Stale.</strong>", await Text(client, "/security/bravo"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Diff_a_run_with_no_url_is_read_by_its_time()
    {
        List<Row> rows =
        [
            Vuln("bravo", "trivy", "critical", cve: "CVE-OLD", run: "", hoursAgo: 30),
            Vuln("bravo", "none", "", run: "", hoursAgo: 2),
        ];
        using var app = new TestApp { Source = SecuritySource(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        Assert.DoesNotContain("CVE-OLD", await Text(client, "/security/bravo"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Diff_a_repo_of_an_app_is_titled_and_linked_to_its_app_page()
    {
        List<Row> rows = [Vuln("finances", "dependabot", "high", cve: "CVE-1")];
        using var app = new TestApp { Source = SecuritySource(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var page = await Text(client, "/security/finances");
        Assert.Contains("href=\"/apps/finances?", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Diff_zap_ignores_active_scans_other_sources_and_junk_and_flags_over_threshold()
    {
        List<Row> scans =
        [
            ScanLine("ca-finances-dev", high: 1),
            ScanLine("ca-observability-dev", high: 9, profile: "active", daysAgo: 1),
            R.Of(("TimeGenerated", R.At(SecNow).AddDays(-1)), ("Log_s", "{\"source\":\"other\",\"event\":\"scan_finished\",\"target\":\"ca-health-dev\",\"profile\":\"passive\"}")),
            R.Of(("TimeGenerated", R.At(SecNow).AddDays(-1)), ("Log_s", "scan_finished but not json")),
            R.Of(("TimeGenerated", R.At(SecNow).AddDays(-1)), ("Log_s", "[1,2,3] scan_finished")),
        ];
        using var app = new TestApp { Source = SecuritySource([], scans), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        using var response = await Get(client, "/security");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        var dast = html[html.IndexOf("id=\"dast\"", StringComparison.Ordinal)..];
        var cards = dast.Split("<div class=\"card nav-tile\">").Skip(1).ToList();
        Assert.Single(cards);
        Assert.Contains("worst high", cards[0], StringComparison.Ordinal);
        Assert.Contains("over threshold", cards[0], StringComparison.Ordinal);
        Assert.DoesNotContain("ca-health-dev", dast, StringComparison.Ordinal);
        Assert.DoesNotContain("ca-observability-dev", dast, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Diff_the_range_picker_is_hidden_and_queries_ignore_the_range()
    {
        var source = SecuritySource([Vuln("bravo", "none", "")]);
        using var app = new TestApp { Source = source, Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        await Text(client, "/security?days=1");
        await Text(client, "/security?days=90");
        var windows = source.Calls.Where(c => c.Kql.Contains("Vulnerabilities_CL", StringComparison.Ordinal)).Select(c => c.Window).Distinct().ToList();
        Assert.Single(windows);
    }
}
