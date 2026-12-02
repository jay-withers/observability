using System.Net;

namespace Obsview.Tests;

public partial class RoutesTests
{
    [Theory]
    [InlineData("/security")]
    [InlineData("/security/health")]
    public async Task Security_pages_need_a_session(string path)
    {
        using var app = new TestApp();
        using var client = app.Browser();
        using var response = await Get(client, path);
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal("/login", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Security_renders_demo_data_worst_first_with_dast_tiles()
    {
        using var app = new TestApp();
        using var client = await app.SignedIn();
        using var response = await Get(client, "/security?days=30");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        var hrefs = NavTileHref().Matches(html).Select(m => m.Groups[1].Value).ToList();
        // Today's run only: gym-log was in yesterday's and is gone.
        Assert.Equal("/security/dev-containers?days=30", hrefs[0]);
        Assert.Contains("/security/career?days=30", hrefs);
        Assert.DoesNotContain("/security/gym-log?days=30", hrefs);
        Assert.Contains("worst critical", html, StringComparison.Ordinal);
        Assert.Contains("id=\"dast\"", html, StringComparison.Ordinal);
        Assert.Contains("worst medium", html, StringComparison.Ordinal);
        Assert.Contains("aria-current=\"page\">Security", html, StringComparison.Ordinal);
        // No charts, so no scripts at all.
        Assert.DoesNotContain("<script", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Security_repo_page_lists_findings_and_waivers_apart()
    {
        using var app = new TestApp();
        using var client = await app.SignedIn();
        var html = await Text(client, "/security/market-agent");
        Assert.Contains("id=\"waivers\"", html, StringComparison.Ordinal);
        Assert.Contains("CKV_AZURE_42", html, StringComparison.Ordinal);
        Assert.Contains("no reason given</span>", html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://github.com/jay-withers/market-agent/blob/abc1234/terraform/main.key-vault.tf#L9\"", html, StringComparison.Ordinal);
        Assert.Contains("No open code scanning or Dependabot alerts.", html, StringComparison.Ordinal);

        var image = await Text(client, "/security/dev-containers");
        Assert.Contains("CVE-2026-31337", image, StringComparison.Ordinal);
        Assert.Contains("libssl3", image, StringComparison.Ordinal);
        Assert.Contains("No checkov checks skipped.", image, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/security/nope")]
    [InlineData("/security/gym-log")] // only in an older run
    [InlineData("/security/a%20b")]
    public async Task Unknown_security_repo_is_404(string path)
    {
        using var app = new TestApp();
        using var client = await app.SignedIn();
        using var response = await Get(client, path);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Security_renders_around_failed_queries()
    {
        using var app = new TestApp { Source = new FakeSource { FailAll = true } };
        using var client = await app.SignedIn();
        using var index = await Get(client, "/security");
        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
        var html = await index.Content.ReadAsStringAsync();
        Assert.Contains("Couldn't read the vulnerability feed just now", html, StringComparison.Ordinal);
        Assert.Contains("Couldn't read the ZAP scans just now", html, StringComparison.Ordinal);

        using var repo = await Get(client, "/security/health");
        Assert.Equal(HttpStatusCode.OK, repo.StatusCode);
        Assert.Contains("Couldn't read the vulnerability feed just now", await repo.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Security_says_when_the_feed_has_no_rows()
    {
        using var app = new TestApp { Source = new FakeSource() };
        using var client = await app.SignedIn();
        var html = await Text(client, "/security");
        Assert.Contains("No complete run of the vulnerability feed", html, StringComparison.Ordinal);
        Assert.Contains("No passive ZAP scan logged", html, StringComparison.Ordinal);
        var tile = Tiles(await Text(client, "/"))[4];
        Assert.Contains("No feed data in 7 days", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("no critical or high", tile, StringComparison.Ordinal);
        // With nothing to look a repo up in, its page says so rather than 404.
        using var repo = await Get(client, "/security/health");
        Assert.Equal(HttpStatusCode.OK, repo.StatusCode);
        Assert.Contains("No complete run of the vulnerability feed", await repo.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_github_alert_urls_become_links()
    {
        List<Row> rows =
        [
            VulnerabilitiesTests.Row("health", "dependabot", "high", cve: "CVE-1", url: "https://evil.example/x"),
            VulnerabilitiesTests.Row("health", "dependabot", "high", cve: "CVE-2", url: "javascript:alert(1)"),
            VulnerabilitiesTests.Row("health", "trivy", "critical", cve: "CVE-3", url: "https://github.com/jay-withers/health/security/code-scanning/9"),
        ];
        // Rows of the latest run, as now as the clock.
        using var app = new TestApp { Source = Only("Vulnerabilities_CL", VulnerabilitiesTests.Complete(rows)), Clock = Clocks.At("2026-12-02T12:00:00Z") };
        using var client = await app.SignedIn();
        var html = await Text(client, "/security/health");
        Assert.DoesNotContain("evil.example", html, StringComparison.Ordinal);
        Assert.DoesNotContain("javascript:", html, StringComparison.Ordinal);
        Assert.Contains("CVE-1", html, StringComparison.Ordinal);
        Assert.Contains("<a href=\"https://github.com/jay-withers/health/security/code-scanning/9\" rel=\"noopener\" target=\"_blank\">CVE-3</a>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stale_feed_says_so()
    {
        var rows = VulnerabilitiesTests.Complete([VulnerabilitiesTests.Row("health", "none", "", hoursAgo: 3)]);
        using var app = new TestApp { Source = Only("Vulnerabilities_CL", rows), Clock = Clocks.At("2026-12-04T12:00:00Z") };
        using var client = await app.SignedIn();
        Assert.Contains("<strong>Stale.</strong>", await Text(client, "/security"), StringComparison.Ordinal);
        Assert.Contains(">stale</span>", Tiles(await Text(client, "/"))[4], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Home_security_tile_counts_critical_and_high()
    {
        using var app = new TestApp();
        using var client = await app.SignedIn();
        var tile = Tiles(await Text(client, "/"))[4];
        // Demo: one critical (Trivy) and two highs (Dependabot) in today's run.
        Assert.Contains("1 critical</span>", tile, StringComparison.Ordinal);
        Assert.Contains("<div class=\"value\">3</div>", tile, StringComparison.Ordinal);
        Assert.Contains("3 waivers", tile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unfinished_run_is_said_and_the_last_complete_one_shown()
    {
        List<Row> rows =
        [
            VulnerabilitiesTests.Row("health", "dependabot", "high", run: "https://github.com/jay-withers/observability/actions/runs/1", hoursAgo: 27),
            VulnerabilitiesTests.Done("https://github.com/jay-withers/observability/actions/runs/1", hoursAgo: 27),
            VulnerabilitiesTests.Row("health", "dependabot", "critical", cve: "CVE-HALF", hoursAgo: 3),
        ];
        using var app = new TestApp { Source = Only("Vulnerabilities_CL", rows), Clock = Clocks.At("2026-12-02T12:00:00Z") };
        using var client = await app.SignedIn();
        foreach (var path in new[] { "/security", "/security/health" })
        {
            var html = await Text(client, path);
            Assert.Contains("The latest feed run, from 2026-12-02 09:00 UTC, didn't finish; showing the run from 2026-12-01 09:00 UTC.", html, StringComparison.Ordinal);
            Assert.DoesNotContain("CVE-HALF", html, StringComparison.Ordinal);
        }

        Assert.Contains("last run incomplete", Tiles(await Text(client, "/"))[4], StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unscanned_repo_reads_not_scanned_never_clean()
    {
        var rows = VulnerabilitiesTests.Complete([VulnerabilitiesTests.Row("toolchain", Vulnerabilities.Unscanned, "")]);
        using var app = new TestApp { Source = Only("Vulnerabilities_CL", rows), Clock = Clocks.At("2026-12-02T12:00:00Z") };
        using var client = await app.SignedIn();
        var tile = Tiles(await Text(client, "/security")).Single(t => t.Contains("/security/toolchain?", StringComparison.Ordinal));
        Assert.Contains("not scanned</span>", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("clean", tile, StringComparison.Ordinal);
        var page = await Text(client, "/security/toolchain");
        Assert.Contains("Not scanned: code scanning and Dependabot are both off", page, StringComparison.Ordinal);
        Assert.DoesNotContain("No open code scanning or Dependabot alerts.", page, StringComparison.Ordinal);
        Assert.Contains("1 not scanned", Tiles(await Text(client, "/"))[4], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/security/Market-Agent")]
    [InlineData("/security/MARKET-AGENT")]
    public async Task A_repo_is_found_whatever_the_case(string path)
    {
        using var app = new TestApp();
        using var client = await app.SignedIn();
        using var response = await Get(client, path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("CKV_AZURE_42", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Demo_shows_a_failed_scan_and_never_another_apps_line()
    {
        using var app = new TestApp();
        using var client = await app.SignedIn();
        var html = await Text(client, "/security");
        var dast = html[html.IndexOf("id=\"dast\"", StringComparison.Ordinal)..];
        Assert.Contains("scan error", dast, StringComparison.Ordinal);
        Assert.Contains("didn't finish", html, StringComparison.Ordinal);
        Assert.Contains("not scanned", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Home_says_not_scanned_rather_than_clean_when_some_repos_are_unscanned()
    {
        var rows = VulnerabilitiesTests.Complete([
            VulnerabilitiesTests.Row("health", "codeql", "low"),
            VulnerabilitiesTests.Row("toolchain", Vulnerabilities.Unscanned, ""),
        ]);
        using var app = new TestApp { Source = Only("Vulnerabilities_CL", rows), Clock = Clocks.At("2026-12-02T12:00:00Z") };
        using var client = await app.SignedIn();
        var tile = Tiles(await Text(client, "/"))[4];
        Assert.Contains("<span class=\"badge sev-unscanned\">1 not scanned</span>", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("no critical or high", tile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Home_still_says_critical_first_when_repos_are_also_unscanned()
    {
        var rows = VulnerabilitiesTests.Complete([
            VulnerabilitiesTests.Row("health", "trivy", "critical", fixable: true),
            VulnerabilitiesTests.Row("toolchain", Vulnerabilities.Unscanned, ""),
        ]);
        using var app = new TestApp { Source = Only("Vulnerabilities_CL", rows), Clock = Clocks.At("2026-12-02T12:00:00Z") };
        using var client = await app.SignedIn();
        var tile = Tiles(await Text(client, "/"))[4];
        Assert.Contains("<span class=\"badge sev-critical\">1 critical</span>", tile, StringComparison.Ordinal);
        Assert.Contains("1 not scanned", tile, StringComparison.Ordinal);
    }

    /// <summary>The demo's unfinished run and its feed check agree: Platform shows the feed failed.</summary>
    [Fact]
    public async Task Demo_feed_check_fails_with_the_unfinished_run()
    {
        using var app = new TestApp();
        using var client = await app.SignedIn();
        Assert.Contains("didn't finish", await Text(client, "/security"), StringComparison.Ordinal);
        var platform = await Text(client, "/platform?days=7");
        Assert.Contains("Vulnerabilities_CL <small>vuln-feed</small>", platform, StringComparison.Ordinal);
        Assert.Contains("Reading or posting the findings failed", platform, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Demo_feed_check_was_ok_before_the_unfinished_run()
    {
        var rows = await new DemoLogs(DateTimeOffset.UtcNow).QueryAsync(Ops.Kql("dev"), TimeSpan.FromDays(7));
        var feed = Ops.Parse(rows).Where(e => e.Kind == "vuln-feed").OrderBy(e => e.When).ToList();
        Assert.Equal("failed", feed[^1].Status);
        Assert.All(feed[..^1], e => Assert.Equal("ok", e.Status));
    }
}
