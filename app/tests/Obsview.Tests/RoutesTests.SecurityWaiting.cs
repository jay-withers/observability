namespace Obsview.Tests;

/// <summary>
/// The Security pages lead with what can be acted on: Trivy CVEs with no
/// fixed version published are shown as waiting upstream, in the background.
/// </summary>
public partial class RoutesTests
{
    private static List<Row> WaitingRows() =>
    [
        Vuln("bravo", "trivy", "critical", cve: "CVE-2026-1", fixable: true),
        Vuln("bravo", "trivy", "critical", cve: "CVE-WAIT-1"),
        Vuln("bravo", "trivy", "high", cve: "CVE-WAIT-2"),
        Vuln("bravo", "trivy", "medium", cve: "CVE-WAIT-3"),
        Vuln("bravo", "dependabot", "high", cve: "CVE-2026-2"),
        Vuln("waiting", "trivy", "critical", cve: "CVE-WAIT-4"),
        Vuln("waiting", "trivy", "high", cve: "CVE-WAIT-5"),
        Vuln("clean", "none", ""),
    ];

    [Fact]
    public async Task Security_summary_counts_actionable_and_waiting_apart()
    {
        using var app = new TestApp { Source = SecuritySource(WaitingRows()), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var html = await Text(client, "/security");
        Assert.Contains("1 critical and 1 high to act on; 5 more waiting upstream (2 critical, 2 high);", html, StringComparison.Ordinal);
        Assert.Equal(["/security/bravo", "/security/waiting", "/security/clean"], RepoTileHrefs(html).Select(h => h.Split('?')[0]));
    }

    [Fact]
    public async Task Security_a_tile_leads_with_actionable_and_shows_waiting_beneath()
    {
        using var app = new TestApp { Source = SecuritySource(WaitingRows()), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var tile = RepoTile(await Text(client, "/security"), "bravo");
        Assert.Contains("<div class=\"value\">2</div>", tile, StringComparison.Ordinal);
        Assert.Contains("to act on · 1 critical · 1 high", tile, StringComparison.Ordinal);
        Assert.Contains("3 waiting upstream · 1 critical · 1 high", tile, StringComparison.Ordinal);
        Assert.Contains("badge sev-critical\">worst critical", tile, StringComparison.Ordinal);
        Assert.Contains("trivy 4", tile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Security_a_tile_with_only_waiting_findings_says_nothing_to_act_on_calmly()
    {
        using var app = new TestApp { Source = SecuritySource(WaitingRows()), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var tile = RepoTile(await Text(client, "/security"), "waiting");
        Assert.Contains("Nothing to act on", tile, StringComparison.Ordinal);
        Assert.Contains("badge sev-waiting\">waiting upstream", tile, StringComparison.Ordinal);
        Assert.Contains("2 waiting upstream · 1 critical · 1 high", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("sev-critical", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("<div class=\"value\">", tile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Security_a_clean_tile_shows_no_waiting_line()
    {
        using var app = new TestApp { Source = SecuritySource(WaitingRows()), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var tile = RepoTile(await Text(client, "/security"), "clean");
        Assert.Contains("No open findings", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("waiting upstream", tile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Security_the_repo_page_lists_waiting_findings_apart()
    {
        using var app = new TestApp { Source = SecuritySource(WaitingRows()), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var page = await Text(client, "/security/bravo");
        Assert.Contains("2 to act on, 3 waiting upstream", page, StringComparison.Ordinal);
        var start = page.IndexOf("id=\"findings\"", StringComparison.Ordinal);
        var waiting = page.IndexOf("id=\"waiting\"", StringComparison.Ordinal);
        var waivers = page.IndexOf("id=\"waivers\"", StringComparison.Ordinal);
        Assert.True(start >= 0 && waiting > start && waivers > waiting);
        var act = page[start..waiting];
        var wait = page[waiting..waivers];
        Assert.Contains("CVE-2026-1", act, StringComparison.Ordinal);
        Assert.Contains("CVE-2026-2", act, StringComparison.Ordinal);
        Assert.DoesNotContain("CVE-WAIT", act, StringComparison.Ordinal);
        foreach (var cve in new[] { "CVE-WAIT-1", "CVE-WAIT-2", "CVE-WAIT-3" })
        {
            Assert.Contains(cve, wait, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("CVE-2026-", wait, StringComparison.Ordinal);
        Assert.Contains("no fixed version published upstream", wait, StringComparison.Ordinal);
        Assert.DoesNotContain("distro", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Security_a_repo_page_with_only_waiting_findings_says_nothing_to_act_on()
    {
        using var app = new TestApp { Source = SecuritySource(WaitingRows()), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var page = await Text(client, "/security/waiting");
        Assert.Contains("badge sev-waiting\">waiting upstream", page, StringComparison.Ordinal);
        Assert.Contains("Nothing to act on: every open finding is waiting on an upstream fix.", OpenSection(page), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Security_the_home_tile_counts_only_what_can_be_acted_on()
    {
        using var app = new TestApp { Source = SecuritySource(WaitingRows()), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var home = HomeSecurityTile(await Text(client, "/"));
        Assert.Contains("<span class=\"badge sev-critical\">1 critical</span>", home, StringComparison.Ordinal);
        Assert.Contains("<div class=\"value\">2</div>", home, StringComparison.Ordinal);
        Assert.Contains("critical or high to act on", home, StringComparison.Ordinal);
        Assert.Contains("5 waiting upstream", home, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Security_the_home_tile_is_calm_when_only_waiting_findings_are_critical_or_high()
    {
        List<Row> rows = [Vuln("waiting", "trivy", "critical", cve: "CVE-WAIT-4"), Vuln("low", "codeql", "low", rule: "js/x")];
        using var app = new TestApp { Source = SecuritySource(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var home = HomeSecurityTile(await Text(client, "/"));
        Assert.Contains("<span class=\"badge sev-waiting\">1 waiting upstream</span>", home, StringComparison.Ordinal);
        Assert.Contains("<div class=\"value\">0</div>", home, StringComparison.Ordinal);
        Assert.DoesNotContain("sev-critical", home, StringComparison.Ordinal);
    }

    /// <summary>An unscanned repo's empty waiting card must not read as clean either.</summary>
    [Fact]
    public async Task Security_an_unscanned_repo_page_never_says_nothing_is_waiting()
    {
        using var app = new TestApp { Source = SecuritySource([Vuln("dark", Vulnerabilities.Unscanned, "")]), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var page = await Text(client, "/security/dark");
        var waiting = page[page.IndexOf("id=\"waiting\"", StringComparison.Ordinal)..page.IndexOf("id=\"waivers\"", StringComparison.Ordinal)];
        Assert.DoesNotContain("No Trivy CVEs waiting", waiting, StringComparison.Ordinal);
        Assert.Contains("Not scanned", waiting, StringComparison.Ordinal);
    }

    /// <summary>Nothing waiting: no waiting clause, and no "0 critical and 0 high" anywhere.</summary>
    [Fact]
    public async Task Security_nothing_waiting_leaves_the_waiting_clause_out()
    {
        using var app = new TestApp { Source = SecuritySource([Vuln("bravo", "dependabot", "high", cve: "CVE-1")]), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var html = await Text(client, "/security");
        Assert.Contains("0 critical and 1 high to act on; 0 checkov waivers.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("waiting upstream", html[..html.IndexOf("id=\"dast\"", StringComparison.Ordinal)], StringComparison.Ordinal);
    }

    /// <summary>Only the non-zero parts of the waiting split are written.</summary>
    [Fact]
    public async Task Security_the_waiting_split_names_only_what_is_there()
    {
        List<Row> rows = [Vuln("bravo", "trivy", "high", cve: "CVE-1"), Vuln("bravo", "trivy", "medium", cve: "CVE-2"), Vuln("charlie", "trivy", "low", cve: "CVE-3")];
        using var app = new TestApp { Source = SecuritySource(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        var html = await Text(client, "/security");
        Assert.Contains("; 3 more waiting upstream (1 high);", html, StringComparison.Ordinal);
        Assert.Contains("<div class=\"meta\">2 waiting upstream · 1 high</div>", RepoTile(html, "bravo"), StringComparison.Ordinal);
        Assert.Contains("<div class=\"meta\">1 waiting upstream</div>", RepoTile(html, "charlie"), StringComparison.Ordinal);
    }
}
