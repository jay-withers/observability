using System.Net;

namespace Obsview.Tests;

public partial class RoutesTests
{
    private static readonly string[] DeliveryPaths = ["/delivery", "/delivery/shipped", "/delivery/fixes"];

    [Fact]
    public async Task Delivery_pages_need_a_session()
    {
        using var app = new TestApp();
        using var client = app.Browser();
        foreach (var path in DeliveryPaths)
        {
            using var response = await Get(client, path);
            Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        }
    }

    [Fact]
    public async Task Delivery_is_two_tiles_opening_their_pages()
    {
        using var app = new TestApp();
        using var client = await app.SignedIn();
        var html = await Text(client, "/delivery?days=30");
        Assert.Equal(["/delivery/shipped?days=30", "/delivery/fixes?days=30"], NavTileHref().Matches(html).Select(m => m.Groups[1].Value));
        Assert.Contains("aria-current=\"page\">Delivery", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", html, StringComparison.Ordinal);
        // The windows are fixed, so there is no range to pick.
        Assert.DoesNotContain("class=\"range\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/delivery?days=30\"", Tiles(await Text(client, "/?days=30"))[5], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Shipped_charts_the_weeks_and_links_each_change()
    {
        using var app = new TestApp();
        using var client = await app.SignedIn();
        var html = await Text(client, "/delivery/shipped");
        Assert.Contains("data-chart=\"shipped\"", html, StringComparison.Ordinal);
        Assert.Contains("\"shipped\":{\"weeks\":[", html, StringComparison.Ordinal);
        Assert.Contains("not live yet</span>", html, StringComparison.Ordinal);
        Assert.Contains("not released yet</span>", html, StringComparison.Ordinal);
        Assert.Single(html.Split("no deploy needed").Skip(1));
        Assert.Contains("<a href=\"https://github.com/jay-withers/health/pull/", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Lock file maintenance", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Time_to_fix_charts_deploys_and_vulnerabilities()
    {
        using var app = new TestApp();
        using var client = await app.SignedIn();
        var html = await Text(client, "/delivery/fixes");
        Assert.Contains("data-group=\"deploys\" data-chart=\"lead\"", html, StringComparison.Ordinal);
        Assert.Contains("data-group=\"vulns\" data-chart=\"lead\"", html, StringComparison.Ordinal);
        Assert.Contains("\"name\":\"Vulnerabilities\"", html, StringComparison.Ordinal);
        Assert.Contains("bulk clean-ups skew", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Delivery_says_no_data_rather_than_zero()
    {
        using var app = new TestApp { Source = new FakeSource() };
        using var client = await app.SignedIn();
        foreach (var path in DeliveryPaths)
        {
            var html = await Text(client, path);
            Assert.Contains("<strong>No data.</strong>", html, StringComparison.Ordinal);
            Assert.DoesNotContain("<div class=\"value\">0</div>", html, StringComparison.Ordinal);
        }

        Assert.Contains("No feed data in 3 days", Tiles(await Text(client, "/"))[5], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Delivery_renders_around_failed_queries()
    {
        using var app = new TestApp { Source = new FakeSource { FailAll = true } };
        using var client = await app.SignedIn();
        foreach (var path in DeliveryPaths)
        {
            Assert.Contains("Couldn't read the delivery feed just now", await Text(client, path), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Shipped_promises_nothing_else_on_the_page_when_its_feed_fails()
    {
        using var app = new TestApp { Source = new FakeSource { FailAll = true } };
        using var client = await app.SignedIn();
        Assert.DoesNotContain("rest of the page", await Text(client, "/delivery/shipped"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Shipped_dates_by_release_when_no_deploy_is_recorded_at_all()
    {
        var html = await DeliveryPage("/delivery/shipped", [DeliveryTests.Row("finances", "feat", 2, "v1.0.0", 2)]);
        Assert.Contains("<strong>No deploys recorded.</strong>", html, StringComparison.Ordinal);
        Assert.Equal("1", Figures(html)["Features"]);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/delivery")]
    [InlineData("/delivery/shipped")]
    public async Task Every_count_of_what_shipped_says_when_there_are_no_deploys_to_go_by(string path)
    {
        Assert.DoesNotContain("Deploys unavailable<", await DeliveryWithout("nothing", path), StringComparison.Ordinal);
        Assert.Matches("Deploys unavailable\\.?</(span|strong)>", await DeliveryWithout("Deployments_CL", path));

        var none = await DeliveryPage(path, [DeliveryTests.Row("finances", "feat", 2, "v1.0.0", 2)]);
        Assert.Matches("No deploys recorded\\.?</(span|strong)>", none);
        Assert.DoesNotContain("0 still to go out", none, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/delivery")]
    [InlineData("/delivery/fixes")]
    public async Task Delivery_warns_as_security_does_when_the_vulnerability_feed_is_old_or_incomplete(string path)
    {
        List<Row> feed = [DeliveryTests.Row("health", "feat", 1)];
        var stale = VulnerabilitiesTests.Complete([VulnerabilitiesTests.Row("health", "trivy", "high", cve: "CVE-1", fixable: true, hoursAgo: 30)]);
        var html = await DeliveryPage(path, feed, vulns: stale);
        Assert.Contains("<strong>Stale.</strong>", html, StringComparison.Ordinal);
        Assert.Contains("<code>vuln-feed</code>", html, StringComparison.Ordinal);

        const string newer = "https://github.com/jay-withers/observability/actions/runs/77";
        var partial = VulnerabilitiesTests.Complete([VulnerabilitiesTests.Row("health", "trivy", "high", cve: "CVE-1", fixable: true, hoursAgo: 10)]);
        html = await DeliveryPage(path, feed, vulns: [.. partial, VulnerabilitiesTests.Row("health", "trivy", "high", run: newer, hoursAgo: 1)]);
        Assert.Contains("<strong>Incomplete run.</strong>", html, StringComparison.Ordinal);
        Assert.Contains("<code>vuln-feed</code>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Shipped_says_when_the_deploys_cant_be_read()
    {
        List<Row> rows = [DeliveryTests.Row("health", "feat", 1, "v9.0.0", 1, url: "https://evil.example/x"), DeliveryTests.Done()];
        var source = Only("Delivery_CL", rows);
        source.Failing.Add("Deployments_CL");
        using var app = new TestApp { Source = source, Clock = Clocks.At("2026-12-03T12:00:00Z") };
        using var client = await app.SignedIn();
        var html = await Text(client, "/delivery/shipped");
        Assert.Contains("<strong>Deploys unavailable.</strong>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("not live yet", html, StringComparison.Ordinal);
        Assert.DoesNotContain("evil.example", html, StringComparison.Ordinal);
    }
}
