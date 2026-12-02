using System.Text.RegularExpressions;

namespace Obsview.Tests;

/// <summary>
/// The tester's pass over "lead each Security tile with what can be acted on,
/// and show what waits on an upstream fix as background", written from the
/// request and its acceptance criteria, through the routes only.
/// </summary>
public partial class RoutesTests
{
    private static async Task<string> SecurityHtmlFor(List<Row> rows, string path = "/security")
    {
        using var app = new TestApp { Source = SecuritySource(rows), Clock = Clocks.At(SecNow) };
        using var client = await app.SignedIn();
        return await Text(client, path);
    }

    /// <summary>The badge's class and text on a tile (its first badge).</summary>
    private static (string Tone, string Text) TileBadge(string tile)
    {
        var m = Regex.Match(tile, "<span class=\"badge (sev-[a-z]+)\">([^<]*)</span>");
        Assert.True(m.Success, "no severity badge on the tile");
        return (m.Groups[1].Value, m.Groups[2].Value);
    }

    private static List<string> TileOrder(string html) => [.. RepoTileHrefs(html).Select(h => h.Split('?')[0]["/security/".Length..])];

    // --- what counts as waiting upstream ----------------------------------

    [Fact]
    public async Task Tester_only_unfixed_trivy_is_waiting_every_other_open_tool_is_actionable()
    {
        var html = await SecurityHtmlFor(
        [
            Vuln("mixed", "trivy", "low", cve: "CVE-T-WAIT"),
            Vuln("mixed", "trivy", "low", cve: "CVE-T-FIX", fixable: true),
            Vuln("mixed", "dependabot", "low", cve: "CVE-D-NOFIX"),
            Vuln("mixed", "codeql", "low", rule: "js/xss"),
            Vuln("mixed", "gitleaks", "low", rule: "aws-key"),
            Waiver("mixed", "CKV_AZURE_1", "accepted risk"),
        ]);
        var tile = RepoTile(html, "mixed");
        Assert.Contains("<div class=\"value\">4</div>", tile, StringComparison.Ordinal);
        Assert.Contains("1 waiting upstream", tile, StringComparison.Ordinal);
        Assert.Contains("1 waiver", tile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tester_trivy_tool_name_and_fixable_flag_are_read_however_they_arrive()
    {
        // Upper-case tool name, Fixable as a string, as a number, or missing.
        var rows = new List<Row>
        {
            Vuln("odd", "Trivy", "critical", cve: "CVE-UPPER"),
            Vuln("odd", "trivy", "critical", cve: "CVE-STRFALSE"),
            Vuln("odd", "trivy", "high", cve: "CVE-STRTRUE"),
            Vuln("odd", "trivy", "high", cve: "CVE-ONE"),
            Vuln("odd", "trivy", "high", cve: "CVE-NULL"),
        };
        rows[1]["Fixable"] = "false";
        rows[2]["Fixable"] = "true";
        rows[3]["Fixable"] = 1L;
        rows[4]["Fixable"] = null;
        var tile = RepoTile(await SecurityHtmlFor(rows), "odd");
        Assert.Contains("<div class=\"value\">2</div>", tile, StringComparison.Ordinal);
        Assert.Contains("to act on · 0 critical · 2 high", tile, StringComparison.Ordinal);
        Assert.Contains("3 waiting upstream · 2 critical · 1 high", tile, StringComparison.Ordinal);
        Assert.Equal(("sev-high", "worst high"), TileBadge(tile));
    }

    [Fact]
    public async Task Tester_checkov_waivers_are_neither_actionable_nor_waiting()
    {
        var html = await SecurityHtmlFor(
        [
            Waiver("tf", "CKV_AZURE_1", "accepted risk"),
            Waiver("tf", "CKV_AZURE_2", Vulnerabilities.NoReason),
        ]);
        var tile = RepoTile(html, "tf");
        Assert.Contains("No open findings", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("waiting upstream", tile, StringComparison.Ordinal);
        Assert.Equal(("sev-clean", "clean"), TileBadge(tile));
        Assert.Contains("0 critical and 0 high to act on", html, StringComparison.Ordinal);
    }

    // --- the tile ---------------------------------------------------------

    [Fact]
    public async Task Tester_a_repo_with_only_waiting_criticals_is_calm()
    {
        var html = await SecurityHtmlFor(
        [
            Vuln("calm", "trivy", "critical", cve: "CVE-W1"),
            Vuln("calm", "trivy", "critical", cve: "CVE-W2"),
            Vuln("calm", "trivy", "high", cve: "CVE-W3"),
        ]);
        var tile = RepoTile(html, "calm");
        Assert.Contains("Nothing to act on", tile, StringComparison.Ordinal);
        // No big actionable number, and no red or orange anywhere on the tile.
        Assert.DoesNotContain("<div class=\"value\">", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("sev-critical", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("sev-high", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("sev-medium", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("worst critical", tile, StringComparison.Ordinal);
        Assert.Contains("3 waiting upstream · 2 critical · 1 high", tile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tester_the_badge_is_the_worst_actionable_not_the_worst_waiting()
    {
        var html = await SecurityHtmlFor(
        [
            Vuln("lowish", "trivy", "critical", cve: "CVE-W1"),
            Vuln("lowish", "dependabot", "medium", cve: "CVE-D1"),
            Vuln("lowish", "codeql", "low", rule: "py/x"),
        ]);
        var tile = RepoTile(html, "lowish");
        Assert.Equal(("sev-medium", "worst medium"), TileBadge(tile));
        Assert.Contains("<div class=\"value\">2</div>", tile, StringComparison.Ordinal);
        Assert.Contains("to act on · 0 critical · 0 high", tile, StringComparison.Ordinal);
        Assert.Contains("1 waiting upstream · 1 critical · 0 high", tile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tester_clean_and_unscanned_tiles_read_as_before()
    {
        var html = await SecurityHtmlFor(
        [
            Vuln("spotless", "none", ""),
            Vuln("dark", "unscanned", ""),
        ]);
        var clean = RepoTile(html, "spotless");
        Assert.Equal(("sev-clean", "clean"), TileBadge(clean));
        Assert.Contains("No open findings", clean, StringComparison.Ordinal);
        Assert.DoesNotContain("waiting upstream", clean, StringComparison.Ordinal);
        var dark = RepoTile(html, "dark");
        Assert.Equal(("sev-unscanned", "not scanned"), TileBadge(dark));
        Assert.Contains("Code scanning and Dependabot are off", dark, StringComparison.Ordinal);
        Assert.DoesNotContain("waiting upstream", dark, StringComparison.Ordinal);
        Assert.Equal(["dark", "spotless"], TileOrder(html));
    }

    // --- order ------------------------------------------------------------

    [Fact]
    public async Task Tester_tiles_order_by_actionable_severity_whatever_is_waiting()
    {
        var waitingFlood = Enumerable.Range(1, 20).Select(i => Vuln("flood", "trivy", "critical", cve: $"CVE-F{i}"));
        var html = await SecurityHtmlFor(
        [
            .. waitingFlood,
            Vuln("alow", "codeql", "note", rule: "py/unused"),
            Vuln("bhigh", "dependabot", "high", cve: "CVE-H"),
            Vuln("bhigh", "trivy", "critical", cve: "CVE-HW"),
            Vuln("crit", "trivy", "critical", cve: "CVE-C", fixable: true),
            Vuln("med", "dependabot", "medium", cve: "CVE-M"),
            Vuln("med", "trivy", "critical", cve: "CVE-MW1"),
            Vuln("med", "trivy", "critical", cve: "CVE-MW2"),
            Vuln("off", "unscanned", ""),
            Vuln("zero", "none", ""),
        ]);
        Assert.Equal(["crit", "bhigh", "med", "alow", "off", "flood", "zero"], TileOrder(html));
    }

    [Fact]
    public async Task Tester_waiting_only_repos_tiebreak_by_their_waiting_severity()
    {
        var html = await SecurityHtmlFor(
        [
            Vuln("a-medium", "trivy", "medium", cve: "CVE-1"),
            Vuln("b-critical", "trivy", "critical", cve: "CVE-2"),
            Vuln("c-high", "trivy", "high", cve: "CVE-3"),
            Vuln("c-high", "trivy", "high", cve: "CVE-4"),
        ]);
        Assert.Equal(["b-critical", "c-high", "a-medium"], TileOrder(html));
    }

    // --- the summary line ---------------------------------------------------

    [Fact]
    public async Task Tester_summary_gives_actionable_critical_high_and_waiting_apart()
    {
        var html = await SecurityHtmlFor(
        [
            Vuln("one", "trivy", "critical", cve: "CVE-A", fixable: true),
            Vuln("one", "trivy", "critical", cve: "CVE-B"),
            Vuln("one", "trivy", "critical", cve: "CVE-C"),
            Vuln("two", "dependabot", "high", cve: "CVE-D"),
            Vuln("two", "codeql", "high", rule: "js/e"),
            Vuln("two", "trivy", "high", cve: "CVE-E"),
            Vuln("three", "trivy", "medium", cve: "CVE-F"),
        ]);
        Assert.Contains("1 critical and 2 high to act on", html, StringComparison.Ordinal);
        Assert.Contains("2 critical and 1 high more waiting upstream", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tester_home_tile_is_calm_when_only_upstream_waits()
    {
        var html = await SecurityHtmlFor(
        [
            Vuln("calm", "trivy", "critical", cve: "CVE-W1"),
            Vuln("calm", "trivy", "high", cve: "CVE-W2"),
            Vuln("tidy", "none", ""),
        ], "/");
        var tile = HomeSecurityTile(html);
        Assert.Contains("<div class=\"value\">0</div>", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("sev-critical", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("sev-high", tile, StringComparison.Ordinal);
        Assert.Contains("2 waiting upstream", tile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tester_home_tile_counts_only_actionable_critical_and_high()
    {
        var html = await SecurityHtmlFor(
        [
            Vuln("x", "trivy", "critical", cve: "CVE-W1"),
            Vuln("x", "trivy", "critical", cve: "CVE-W2"),
            Vuln("x", "dependabot", "high", cve: "CVE-D"),
        ], "/");
        var tile = HomeSecurityTile(html);
        Assert.Contains("<div class=\"value\">1</div>", tile, StringComparison.Ordinal);
        Assert.Contains("badge sev-high\">1 high", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("sev-critical", tile, StringComparison.Ordinal);
    }

    // --- the repo page --------------------------------------------------------

    [Fact]
    public async Task Tester_repo_page_splits_actionable_from_waiting()
    {
        var html = await SecurityHtmlFor(
        [
            Vuln("split", "trivy", "critical", cve: "CVE-WAITING"),
            Vuln("split", "trivy", "high", cve: "CVE-FIXED", fixable: true),
            Waiver("split", "CKV_AZURE_9", "accepted risk"),
        ], "/security/split");
        var act = html.IndexOf("id=\"findings\"", StringComparison.Ordinal);
        var wait = html.IndexOf("id=\"waiting\"", StringComparison.Ordinal);
        var waive = html.IndexOf("id=\"waivers\"", StringComparison.Ordinal);
        Assert.True(act >= 0 && wait > act && waive > wait, "sections out of order");
        Assert.Contains("CVE-FIXED", html[act..wait], StringComparison.Ordinal);
        Assert.DoesNotContain("CVE-WAITING", html[act..wait], StringComparison.Ordinal);
        Assert.Contains("CVE-WAITING", html[wait..waive], StringComparison.Ordinal);
        Assert.DoesNotContain("CKV_AZURE_9", html[act..waive], StringComparison.Ordinal);
        Assert.Contains("worst high", html[..act], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tester_repo_page_with_only_waiting_says_nothing_to_act_on()
    {
        var html = await SecurityHtmlFor([Vuln("calm", "trivy", "critical", cve: "CVE-W1")], "/security/CALM");
        var act = html.IndexOf("id=\"findings\"", StringComparison.Ordinal);
        var wait = html.IndexOf("id=\"waiting\"", StringComparison.Ordinal);
        Assert.Contains("Nothing to act on", html[act..wait], StringComparison.Ordinal);
        Assert.Contains("CVE-W1", html[wait..], StringComparison.Ordinal);
        Assert.DoesNotContain("worst critical", html[..act], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tester_waiting_findings_on_the_repo_page_are_not_coloured_as_alarms()
    {
        // "Show findings waiting on an upstream fix as background": a waiting
        // critical's row should not carry the same red dot as an actionable one.
        var html = await SecurityHtmlFor([Vuln("calm", "trivy", "critical", cve: "CVE-W1")], "/security/calm");
        var wait = html.IndexOf("id=\"waiting\"", StringComparison.Ordinal);
        var waive = html.IndexOf("id=\"waivers\"", StringComparison.Ordinal);
        Assert.DoesNotContain("sev-critical", html[wait..waive], StringComparison.Ordinal);
    }
}
