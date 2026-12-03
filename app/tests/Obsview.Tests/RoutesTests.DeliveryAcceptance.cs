using System.Net;
using System.Text.RegularExpressions;

namespace Obsview.Tests;

/// <summary>The Delivery pages against what was asked for, through the app: each test feeds rows in and reads the page.</summary>
public partial class RoutesTests
{
    private const string DeliveryNow = "2026-12-03T12:00:00Z";

    [GeneratedRegex("""<div class="label">([^<]+)</div><div class="value">([^<]+)</div>""")]
    private static partial Regex Figure();

    [GeneratedRegex("""<div class="what wraps">""")]
    private static partial Regex ListedChange();

    private static async Task<string> DeliveryPage(string path, List<Row> feed, List<Row>? deploys = null, List<Row>? vulns = null)
    {
        var source = new FakeSource
        {
            Rows = (kql, _) => kql.Split('\n')[0] switch
            {
                var t when t.Contains("Delivery_CL", StringComparison.Ordinal) => feed.Count == 0 ? [] : [.. feed, DeliveryTests.Done()],
                var t when t.Contains("Deployments_CL", StringComparison.Ordinal) => deploys ?? [],
                var t when t.Contains("Vulnerabilities_CL", StringComparison.Ordinal) => vulns ?? [],
                _ => [],
            },
        };
        using var app = new TestApp { Source = source, Clock = Clocks.At(DeliveryNow) };
        using var client = await app.SignedIn();
        return await Text(client, path);
    }

    /// <summary>The headline figures of one section of a page, by label.</summary>
    private static Dictionary<string, string> Figures(string html) =>
        Figure().Matches(html).ToDictionary(m => m.Groups[1].Value, m => WebUtility.HtmlDecode(m.Groups[2].Value), StringComparer.Ordinal);

    private static string Section(string html, string id, string? until = null)
    {
        var start = html.IndexOf($"id=\"{id}\"", StringComparison.Ordinal);
        Assert.True(start >= 0, $"no section {id}");
        return until is null ? html[start..] : html[start..html.IndexOf($"id=\"{until}\"", StringComparison.Ordinal)];
    }

    private static List<int> Weekly(string html, string series) =>
        [.. Payload(html).GetProperty("groups").GetProperty("shipped").GetProperty("shipped").GetProperty(series).EnumerateArray().Select(n => n.GetInt32())];

    // --- shipped ---------------------------------------------------------------

    [Theory]
    [InlineData("success", "v1.1.0", true)]
    [InlineData("success", "v1.10.0", true)] // a later release includes it: 10 is above 1, not below 2
    [InlineData("success", "v1.0.0", false)] // an older release doesn't
    [InlineData("failed", "v1.1.0", false)]
    [InlineData("rolled_back", "v1.1.0", false)]
    public async Task Acceptance_an_apps_change_ships_only_with_a_good_deploy_that_includes_it(string outcome, string version, bool live)
    {
        var html = await DeliveryPage(
            "/delivery/shipped",
            [DeliveryTests.Row("finances", "feat", 5, "v1.1.0", 5)],
            [DeliveryTests.Deployed("finances", 30, "v0.9.0"), DeliveryTests.Deployed("finances", 2, version, outcome)]);
        Assert.Equal(live ? "1" : "0", Figures(html)["Features"]);
        Assert.Equal(!live, html.Contains("not live yet</span>", StringComparison.Ordinal));
        Assert.Equal(live ? 1 : 0, Weekly(html, "features").Sum());
    }

    [Fact]
    public async Task Acceptance_an_app_whose_only_deploy_failed_is_not_live()
    {
        var html = await DeliveryPage(
            "/delivery/shipped",
            [DeliveryTests.Row("career", "fix", 3, "v0.1.0", 3, "fix: y (#2)")],
            [DeliveryTests.Deployed("career", 2, "v0.1.0", "failed")]);
        Assert.Contains("not live yet</span>", html, StringComparison.Ordinal);
        Assert.Equal("0", Figures(html)["Fixes"]);
    }

    [Fact]
    public async Task Acceptance_an_app_with_no_recorded_deploy_is_not_live()
    {
        // Other apps have deploys; this one has been released and never deployed.
        var html = await DeliveryPage(
            "/delivery/shipped",
            [DeliveryTests.Row("career", "feat", 3, "v0.1.0", 3)],
            [DeliveryTests.Deployed("finances", 2, "v1.0.0")]);
        Assert.Contains("not live yet</span>", html, StringComparison.Ordinal);
        Assert.Equal("0", Figures(html)["Features"]);
    }

    [Fact]
    public async Task Acceptance_a_renamed_apps_old_deploys_still_count_for_it()
    {
        var html = await DeliveryPage(
            "/delivery/shipped",
            [DeliveryTests.Row("health", "feat", 5, "v1.1.0", 5)],
            [DeliveryTests.Deployed("gym-log", 30, "v1.0.0"), DeliveryTests.Deployed("gym-log", 4, "v1.1.0")]);
        Assert.Equal("1", Figures(html)["Features"]);
        Assert.DoesNotContain("not live yet", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Acceptance_a_change_ships_in_the_week_it_went_live_not_the_week_it_merged()
    {
        // Merged 3 weeks ago, deployed on Tuesday of this week.
        var html = await DeliveryPage(
            "/delivery/shipped",
            [DeliveryTests.Row("finances", "feat", 21, "v1.1.0", 21)],
            [DeliveryTests.Deployed("finances", 40, "v1.0.0"), DeliveryTests.Deployed("finances", 2, "v1.1.0")]);
        var weeks = Weekly(html, "features");
        Assert.Equal(12, weeks.Count);
        Assert.Equal(1, weeks[^1]);
        Assert.Equal(1, weeks.Sum());
    }

    [Fact]
    public async Task Acceptance_a_repo_that_isnt_an_app_ships_on_its_release_tag()
    {
        var html = await DeliveryPage(
            "/delivery/shipped",
            [
                DeliveryTests.Row("workflows", "feat", 9, "v1.1.0", 9),
                DeliveryTests.Row("workflows", "fix", 1, summary: "fix: untagged (#3)"),
            ],
            [DeliveryTests.Deployed("finances", 2, "v1.0.0")]);
        Assert.Equal("1", Figures(html)["Features"]);
        Assert.Equal("0", Figures(html)["Fixes"]);
        Assert.Equal("1", Figures(html)["Still to go out"]);
    }

    [Fact]
    public async Task Acceptance_renovate_is_counted_apart_and_never_listed()
    {
        var html = await DeliveryPage(
            "/delivery/shipped",
            [
                DeliveryTests.Row("workflows", "feat", 9, "v1.1.0", 9, "feat: mine (#1)"),
                DeliveryTests.Row("workflows", "renovate", 8, "v1.1.1", 8, "fix(deps): bump thing (#2)"),
                DeliveryTests.Row("renovate", "renovate", 8, "v1.1.1", 8, "fix(deps): bump other (#3)"),
            ]);
        var figures = Figures(html);
        Assert.Equal(("1", "0", "2"), (figures["Features"], figures["Fixes"], figures["Renovate updates"]));
        Assert.DoesNotContain("bump", html, StringComparison.Ordinal);
        Assert.Equal(0, Weekly(html, "fixes").Sum());
    }

    [Fact]
    public async Task Acceptance_anything_shipped_before_the_twelve_weeks_is_left_out()
    {
        var html = await DeliveryPage(
            "/delivery/shipped",
            [DeliveryTests.Row("workflows", "feat", 89, "v1.0.0", 89, "feat: old (#1)"), DeliveryTests.Row("workflows", "feat", 70, "v1.1.0", 70, "feat: recent (#2)")]);
        Assert.Equal("1", Figures(html)["Features"]);
        Assert.Equal(1, Weekly(html, "features").Sum());
        Assert.DoesNotContain("feat: old", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Acceptance_every_listed_change_links_its_pr_and_titles_are_escaped()
    {
        var html = await DeliveryPage(
            "/delivery/shipped",
            [DeliveryTests.Row("workflows", "feat", 2, "v1.0.0", 2, "feat: <b>naïve</b> & \"quotes\" 日本 (#7)", url: "https://github.com/jay-withers/workflows/pull/7")]);
        Assert.Contains("<a href=\"https://github.com/jay-withers/workflows/pull/7\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>na", html, StringComparison.Ordinal);
        Assert.Contains("日本", WebUtility.HtmlDecode(html), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Acceptance_the_chart_the_figures_and_the_lists_agree_on_demo_data()
    {
        using var app = new TestApp();
        using var client = await app.SignedIn();
        var html = await Text(client, "/delivery/shipped");
        var figures = Figures(html);
        Assert.Equal(figures["Features"], Weekly(html, "features").Sum().ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(figures["Fixes"], Weekly(html, "fixes").Sum().ToString(System.Globalization.CultureInfo.InvariantCulture));
        var total = int.Parse(figures["Features"], System.Globalization.CultureInfo.InvariantCulture)
            + int.Parse(figures["Fixes"], System.Globalization.CultureInfo.InvariantCulture)
            + int.Parse(figures["Still to go out"], System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(total, ListedChange().Count(html));
    }

    // --- time to fix -----------------------------------------------------------

    [Fact]
    public async Task Acceptance_repeated_failures_are_one_repair_from_the_first_to_the_next_good_deploy()
    {
        List<Row> deploys =
        [
            DeliveryTests.Deployed("finances", 10, "v1.0.0"),
            DeliveryTests.Deployed("finances", 9, "v1.1.0", "failed"),
            DeliveryTests.Deployed("finances", 8, "v1.1.0", "rolled_back"),
            DeliveryTests.Deployed("finances", 6, "v1.1.1"),
            DeliveryTests.Deployed("career", 9, "v1.1.0", "rolled_back"),
            DeliveryTests.Deployed("career", 8, "v1.1.1"),
        ];
        var html = Section(await DeliveryPage("/delivery/fixes", [DeliveryTests.Row("finances", "feat", 1)], deploys), "deploys", "vulnerabilities");
        var figures = Figures(html);
        Assert.Equal("2", figures["Fixed"]);
        Assert.Equal("3 days", figures["Longest"]);
        Assert.Equal("0", figures["Still open"]);
    }

    [Fact]
    public async Task Acceptance_another_apps_good_deploy_does_not_close_a_failure()
    {
        List<Row> deploys = [DeliveryTests.Deployed("finances", 4, "v1.1.0", "failed"), DeliveryTests.Deployed("career", 3, "v1.1.1")];
        var html = Section(await DeliveryPage("/delivery/fixes", [DeliveryTests.Row("finances", "feat", 1)], deploys), "deploys", "vulnerabilities");
        var figures = Figures(html);
        Assert.Equal("1", figures["Still open"]);
        Assert.Contains("4 days", html, StringComparison.Ordinal);
        Assert.Equal("–", figures["Typical"]);
    }

    [Fact]
    public async Task Acceptance_the_figures_do_not_move_with_the_range()
    {
        List<Row> deploys =
        [
            DeliveryTests.Deployed("finances", 120, "v1.0.0", "failed"),
            DeliveryTests.Deployed("finances", 110, "v1.0.1"),
            DeliveryTests.Deployed("finances", 9, "v1.1.0", "failed"),
            DeliveryTests.Deployed("finances", 8, "v1.1.1"),
        ];
        List<Row> feed = [DeliveryTests.Row("finances", "feat", 1)];
        var week = Figures(Section(await DeliveryPage("/delivery/fixes?days=7", feed, deploys), "deploys", "vulnerabilities"));
        var quarter = Figures(Section(await DeliveryPage("/delivery/fixes?days=90", feed, deploys), "deploys", "vulnerabilities"));
        Assert.Equal(week, quarter);
        Assert.Equal("1", week["Fixed"]);
    }

    [Fact]
    public async Task Acceptance_only_critical_and_high_vulnerabilities_are_open_to_fix()
    {
        var vulns = VulnerabilitiesTests.Complete([
            VulnerabilitiesTests.Row("health", "trivy", "critical", cve: "CVE-9001", fixable: true),
            VulnerabilitiesTests.Row("health", "codeql", "high", rule: "cs/high"),
            VulnerabilitiesTests.Row("health", "trivy", "medium", cve: "CVE-9002", fixable: true),
            VulnerabilitiesTests.Row("health", "trivy", "high", state: "accepted", cve: "CVE-9003", fixable: true),
        ]);
        var html = Section(await DeliveryPage("/delivery/fixes", [DeliveryTests.Row("health", "feat", 1)], vulns: vulns), "vulnerabilities");
        Assert.Equal("2", Figures(html)["Still open"]);
        Assert.DoesNotContain("CVE-9002", html, StringComparison.Ordinal);
        Assert.DoesNotContain("CVE-9003", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Acceptance_open_vulnerabilities_show_even_when_the_delivery_feed_is_missing()
    {
        var vulns = VulnerabilitiesTests.Complete([VulnerabilitiesTests.Row("health", "trivy", "critical", cve: "CVE-9001", fixable: true)]);
        var html = Section(await DeliveryPage("/delivery/fixes", [], vulns: vulns), "vulnerabilities");
        Assert.Contains("CVE-9001", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Acceptance_failed_deploys_show_even_when_the_delivery_feed_is_missing()
    {
        var html = Section(await DeliveryPage("/delivery/fixes", [], [DeliveryTests.Deployed("finances", 4, "v1.1.0", "failed")]), "deploys", "vulnerabilities");
        Assert.Equal("1", Figures(html)["Still open"]);
    }

    // --- missing data ----------------------------------------------------------

    [Fact]
    public async Task Acceptance_one_missing_source_reads_no_data_not_zero()
    {
        // The feed is there; the vulnerability feed and the deploys aren't.
        List<Row> feed = [DeliveryTests.Row("workflows", "feat", 2, "v1.0.0", 2)];
        var fixes = await DeliveryPage("/delivery/fixes", feed);
        Assert.Contains("No data", Section(fixes, "deploys", "vulnerabilities"), StringComparison.Ordinal);
        Assert.Equal("–", Figures(Section(fixes, "vulnerabilities"))["Still open"]);
        var index = await DeliveryPage("/delivery", feed);
        Assert.Contains("Open vulnerabilities: no data", index, StringComparison.Ordinal);
        Assert.Contains("<span class=\"fig\">no data</span>", index, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Acceptance_the_home_tile_says_no_data_when_the_feed_is_missing()
    {
        var tile = Tiles(await DeliveryPage("/", [], [DeliveryTests.Deployed("finances", 4, "v1.1.0")])).Single(t => t.Contains("href=\"/delivery?", StringComparison.Ordinal));
        Assert.DoesNotContain(">0<", tile, StringComparison.Ordinal);
        Assert.Contains("No feed data", tile, StringComparison.Ordinal);
    }

    // --- one source failing at a time -------------------------------------------

    private static async Task<string> DeliveryWithout(string table, string path)
    {
        var source = new FakeSource
        {
            Rows = (kql, _) => kql.Split('\n')[0] switch
            {
                var t when t.Contains("Delivery_CL", StringComparison.Ordinal) =>
                    [DeliveryTests.Row("finances", "feat", 3, "v1.1.0", 3), DeliveryTests.Done()],
                var t when t.Contains("Deployments_CL", StringComparison.Ordinal) =>
                    [DeliveryTests.Deployed("finances", 30, "v1.0.0"), DeliveryTests.Deployed("finances", 2, "v1.1.0", "failed")],
                var t when t.Contains("Vulnerabilities_CL", StringComparison.Ordinal) =>
                    VulnerabilitiesTests.Complete([VulnerabilitiesTests.Row("health", "trivy", "critical", cve: "CVE-9001", fixable: true)]),
                _ => [],
            },
        };
        source.Failing.Add(table);
        using var app = new TestApp { Source = source, Clock = Clocks.At(DeliveryNow) };
        using var client = await app.SignedIn();
        return await Text(client, path);
    }

    [Fact]
    public async Task Acceptance_a_failed_delivery_query_still_shows_everything_open()
    {
        var html = await DeliveryWithout("Delivery_CL", "/delivery/fixes");
        Assert.Equal("1", Figures(Section(html, "deploys", "vulnerabilities"))["Still open"]);
        var vulns = Section(html, "vulnerabilities");
        Assert.Contains("CVE-9001", vulns, StringComparison.Ordinal);
        Assert.Equal(("–", "–"), (Figures(vulns)["Fixed"], Figures(vulns)["Typical"]));
    }

    [Fact]
    public async Task Acceptance_a_failed_vulnerability_query_reads_no_data_not_zero()
    {
        Assert.Equal("–", Figures(Section(await DeliveryWithout("Vulnerabilities_CL", "/delivery/fixes"), "vulnerabilities"))["Still open"]);
        Assert.Contains("Open vulnerabilities: no data", await DeliveryWithout("Vulnerabilities_CL", "/delivery"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Acceptance_the_index_does_not_say_nothing_is_waiting_when_deploys_cant_be_read()
    {
        // With the deploys, this change is waiting; without them, nobody knows.
        Assert.Contains("1 still to go out", await DeliveryWithout("nothing", "/delivery"), StringComparison.Ordinal);
        var html = await DeliveryWithout("Deployments_CL", "/delivery");
        Assert.True(
            html.Contains("Deploys unavailable", StringComparison.Ordinal) || !html.Contains("0 still to go out", StringComparison.Ordinal),
            "the Shipped tile says 0 still to go out, with nothing to say the deploys are missing");
    }
}
