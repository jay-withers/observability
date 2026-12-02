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
        Assert.Contains("No rows from the vulnerability feed", html, StringComparison.Ordinal);
        Assert.Contains("No passive ZAP scan logged", html, StringComparison.Ordinal);
        Assert.Contains("No findings recorded", Tiles(await Text(client, "/"))[4], StringComparison.Ordinal);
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
        using var app = new TestApp { Source = Only("Vulnerabilities_CL", rows), Clock = Clocks.At("2026-12-02T12:00:00Z") };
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
        List<Row> rows = [VulnerabilitiesTests.Row("health", "none", "", hoursAgo: 3)];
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
}
