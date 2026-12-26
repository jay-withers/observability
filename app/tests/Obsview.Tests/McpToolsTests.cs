using System.Text.Json;

namespace Obsview.Tests;

/// <summary>What each /mcp tool answers, over demo data and over rows the tests control.</summary>
public sealed class McpToolsTests
{
    private static readonly DateTimeOffset Now = R.At("2026-11-17T12:00:00Z");

    private const string FeedRun = "https://github.com/jay-withers/observability/actions/runs/7/attempts/1";

    private static Dictionary<string, object> Args(params (string Key, object Value)[] values) =>
        values.ToDictionary(v => v.Key, v => v.Value);

    /// <summary>Rows by table, as the queries name them; anything else is empty.</summary>
    private static FakeSource Source(
        IReadOnlyList<Row>? deploys = null,
        IReadOnlyList<Row>? ops = null,
        IReadOnlyList<Row>? costs = null,
        IReadOnlyList<Row>? errors = null,
        IReadOnlyList<Row>? vulns = null) => new()
        {
            Rows = (kql, _) =>
                kql.StartsWith("Deployments_CL", StringComparison.Ordinal) ? deploys ?? []
                : kql.StartsWith("OpsEvents_CL", StringComparison.Ordinal) ? ops ?? []
                : kql.Contains("Costs_CL", StringComparison.Ordinal) ? costs ?? []
                : kql.Contains("scan_finished", StringComparison.Ordinal) ? []
                : kql.Contains("ContainerAppConsoleLogs_CL", StringComparison.Ordinal) ? errors ?? []
                : kql.Contains("Vulnerabilities_CL", StringComparison.Ordinal) ? vulns ?? []
                : [],
        };

    private static TestApp App(FakeSource source) => Mcp.App(source: source, clock: Clocks.At("2026-11-17T12:00:00Z"));

    private static Row Deploy(double hoursAgo, string repo = "career", string outcome = "success") =>
        DeploymentsTests.Row(hoursAgo, ("Repo", repo), ("App", repo), ("Outcome", outcome));

    private static Row ErrorLine(string workload, string message, long total, double hoursAgo = 1) =>
        R.Of(("TimeGenerated", Now.AddHours(-hoursAgo)), ("Workload", workload), ("Log_s", message), ("Total", total));

    private static Row Vuln(string repo, string severity, string url = "", string tool = "codeql", string run = FeedRun) => R.Of(
        ("TimeGenerated", Now.AddHours(-2)),
        ("Repo", repo),
        ("Tool", tool),
        ("Severity", severity),
        ("State", "open"),
        ("RuleId", "rule-" + severity),
        ("CveId", ""),
        ("Package", ""),
        ("Fixable", true),
        ("Location", "src/a.cs:1"),
        ("Summary", "a finding"),
        ("AlertUrl", url),
        ("CreatedAt", null),
        ("RunUrl", run));

    private static Row RunComplete(string run = FeedRun) => Vuln("", "", tool: "run-complete", run: run);

    private static List<string> Strings(JsonElement list, string field) =>
        [.. list.EnumerateArray().Select(e => e.GetProperty(field).GetString()!)];

    public static TheoryData<string, string> EveryTool() => new()
    {
        { "estate_summary", "{}" },
        { "list_apps", "{}" },
        { "app_summary", """{"app":"health"}""" },
        { "deployments", "{}" },
        { "checks", "{}" },
        { "check_history", "{}" },
        { "errors", "{}" },
        { "costs", "{}" },
        { "slos", "{}" },
        { "security_findings", "{}" },
        { "shipped", "{}" },
        { "time_to_fix", "{}" },
    };

    [Theory]
    [MemberData(nameof(EveryTool))]
    public async Task Every_tool_answers_from_the_demo_data_and_says_it_is_the_demo(string tool, string arguments)
    {
        using var app = Mcp.App();
        using var client = Mcp.Client(app);
        var (failed, text) = await Mcp.Call(client, tool, JsonSerializer.Deserialize<Dictionary<string, object>>(arguments));
        Assert.False(failed, text);
        Assert.True(JsonElement.Parse(text).GetProperty("demo").GetBoolean());
        Assert.DoesNotContain(Mcp.Token, text, StringComparison.Ordinal);
        Assert.DoesNotContain(TestApp.Passcode, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_long_list_comes_a_page_at_a_time_and_says_how_to_get_the_rest()
    {
        var deploys = Enumerable.Range(0, 12).Select(i => Deploy(i + 1)).ToArray();
        using var app = App(Source(deploys));
        using var client = Mcp.Client(app);
        var seen = new List<string>();
        int? offset = 0;
        while (offset is { } at)
        {
            var page = await Mcp.Tool(client, "deployments", Args(("limit", 5), ("offset", at)));
            Assert.Equal(12, page.GetProperty("total").GetProperty("deploys").GetInt32());
            seen.AddRange(Strings(page.GetProperty("deploys"), "when"));
            offset = Mcp.NextOffset(page);
            Assert.True(offset is null || offset == at + 5);
        }

        Assert.Equal(12, seen.Distinct().Count());
        Assert.Equal(seen.OrderDescending(StringComparer.Ordinal), seen);
    }

    [Theory]
    [InlineData("deployments", "days", 2)]
    [InlineData("deployments", "days", 0)]
    [InlineData("errors", "days", 14)]
    [InlineData("deployments", "limit", 0)]
    [InlineData("deployments", "limit", 201)]
    [InlineData("checks", "offset", -1)]
    public async Task An_argument_out_of_range_is_refused_with_what_would_do(string tool, string name, int value)
    {
        using var app = Mcp.App();
        using var client = Mcp.Client(app);
        var refusal = await Mcp.Refusal(client, tool, Args((name, value)));
        Assert.Contains(name, refusal, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("app_summary", "app")]
    [InlineData("deployments", "app")]
    [InlineData("checks", "scope")]
    [InlineData("slos", "app")]
    public async Task An_unknown_app_is_refused_with_the_apps_there_are(string tool, string name)
    {
        using var app = Mcp.App();
        using var client = Mcp.Client(app);
        var refusal = await Mcp.Refusal(client, tool, Args((name, "nope")));
        Assert.Contains("'nope'", refusal, StringComparison.Ordinal);
        Assert.All(Apps.All, a => Assert.Contains(a.Slug, refusal, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_former_name_or_another_case_finds_the_app()
    {
        using var app = Mcp.App();
        using var client = Mcp.Client(app);
        Assert.Equal("health", (await Mcp.Tool(client, "app_summary", Args(("app", "gym-log")))).GetProperty("app").GetProperty("slug").GetString());
        Assert.Equal("career", (await Mcp.Tool(client, "app_summary", Args(("app", " Career ")))).GetProperty("app").GetProperty("slug").GetString());
    }

    [Fact]
    public async Task Deployments_filter_by_app_and_outcome_and_the_figures_cover_every_outcome()
    {
        using var app = App(Source([Deploy(1, outcome: "failed"), Deploy(2), Deploy(3, repo: "health", outcome: "failed")]));
        using var client = Mcp.Client(app);
        var page = await Mcp.Tool(client, "deployments", Args(("app", "career"), ("outcome", "failed")));
        var listed = page.GetProperty("deploys");
        Assert.Equal(["career"], Strings(listed, "repo"));
        Assert.Equal(["failed"], Strings(listed, "outcome"));
        var count = page.GetProperty("figures").EnumerateArray().Single(f => f.GetProperty("figure").GetString() == "Deploys");
        Assert.Equal("2", count.GetProperty("value").GetString());
        Assert.Contains("outcome", await Mcp.Refusal(client, "deployments", Args(("outcome", "broken"))), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_query_the_answer_needs_fails_as_the_tools_error_never_a_server_error()
    {
        using var app = App(new FakeSource { FailAll = true });
        using var client = Mcp.Client(app);
        foreach (var tool in new[] { "list_apps", "deployments", "checks", "errors", "costs", "security_findings" })
        {
            var refusal = await Mcp.Refusal(client, tool);
            Assert.Contains("Couldn't read", refusal, StringComparison.Ordinal);
            Assert.Contains("boom", refusal, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_query_that_only_adds_to_the_answer_fails_as_null_and_is_named()
    {
        var source = Source([Deploy(1)]);
        source.Failing.Add("Costs_CL");
        using var app = App(source);
        using var client = Mcp.Client(app);
        var summary = await Mcp.Tool(client, "estate_summary");
        Assert.Equal(["costs"], summary.GetProperty("unavailable").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(JsonValueKind.Null, summary.GetProperty("month").ValueKind);
        Assert.Equal(1, summary.GetProperty("deploys").GetProperty("count").GetInt32());

        var apps = await Mcp.Tool(client, "list_apps");
        Assert.All(apps.GetProperty("apps").EnumerateArray(), a => Assert.Equal(JsonValueKind.Null, a.GetProperty("spend").ValueKind));
    }

    [Fact]
    public async Task Checks_put_problems_first_and_the_platform_names_checks_gone_quiet()
    {
        var ops = new[]
        {
            OpsTests.Row(1, "heartbeat", "caj-career-dev-backup"),
            OpsTests.Row(1, "drift", "cloudflare/terraform", "drifted"),
            OpsTests.Row(1, "heartbeat", "caj-career-dev-digest", "overdue"),
            OpsTests.Row(1, "session", "firewall"),
        };
        using var app = App(Source(ops: ops));
        using var client = Mcp.Client(app);

        var all = await Mcp.Tool(client, "checks");
        Assert.Equal(2, all.GetProperty("problems_now").GetInt32());
        var statuses = Strings(all.GetProperty("checks"), "status");
        Assert.Equal(["drifted", "overdue"], statuses.Take(2).Order(StringComparer.Ordinal));
        Assert.Equal(["ok", "ok"], statuses.Skip(2));

        var platform = await Mcp.Tool(client, "checks", Args(("scope", "platform")));
        Assert.Equal(["cloudflare/terraform", "firewall"], Strings(platform.GetProperty("checks"), "name"));
        Assert.Equal(["Cost feed", "Vulnerability feed", "Delivery feed"], platform.GetProperty("gone_quiet").EnumerateArray().Select(e => e.GetString()));

        var career = await Mcp.Tool(client, "checks", Args(("scope", "career")));
        Assert.Equal(["caj-career-dev-digest", "caj-career-dev-backup"], Strings(career.GetProperty("checks"), "name"));
        Assert.False(career.TryGetProperty("gone_quiet", out _));
    }

    [Fact]
    public async Task Check_history_lists_rows_newest_first_filtered()
    {
        var ops = new[]
        {
            OpsTests.Row(30, "drift", "cloudflare/terraform", "drifted"),
            OpsTests.Row(5, "drift", "cloudflare/terraform"),
            OpsTests.Row(2, "drift", "Career/terraform", "failed"),
            OpsTests.Row(1, "session", "firewall", "running"),
        };
        using var app = App(Source(ops: ops));
        using var client = Mcp.Client(app);
        var page = await Mcp.Tool(client, "check_history", Args(("kind", "drift"), ("name", "TERRAFORM"), ("problems", true)));
        Assert.Equal(["Career/terraform", "cloudflare/terraform"], Strings(page.GetProperty("rows"), "name"));
    }

    [Fact]
    public async Task Errors_keep_each_workloads_true_count_and_follow_the_scope()
    {
        var errors = new[]
        {
            ErrorLine("ca-career-dev", "ERROR sources: job board 12 timed out", 950),
            ErrorLine("ca-career-dev", "ERROR sources: job board 13 timed out", 950, hoursAgo: 2),
            ErrorLine("ca-platform-dev-proxy", "ERROR upstream reset", 4),
        };
        using var app = App(Source(errors: errors));
        using var client = Mcp.Client(app);
        var career = await Mcp.Tool(client, "errors", Args(("scope", "career")));
        Assert.Equal(950, career.GetProperty("error_lines").GetProperty("ca-career-dev").GetInt32());
        Assert.False(career.GetProperty("error_lines").TryGetProperty("ca-platform-dev-proxy", out _));
        var group = Assert.Single(career.GetProperty("groups").EnumerateArray());
        Assert.Equal(2, group.GetProperty("count").GetInt32());

        var platform = await Mcp.Tool(client, "errors", Args(("scope", "platform")));
        Assert.Equal(["ca-platform-dev-proxy"], Strings(platform.GetProperty("groups"), "workload"));
    }

    [Fact]
    public async Task The_estates_costs_carry_the_budget_and_an_apps_only_its_own()
    {
        var costs = new[]
        {
            CostsTests.Row("2026-11-15", "rg-career-dev", "Azure Container Apps", 2.0),
            CostsTests.Row("2026-11-15", "rg-platform-dev", "Log Analytics", 5.0),
        };
        using var app = App(Source(costs: costs));
        using var client = Mcp.Client(app);
        var all = await Mcp.Tool(client, "costs");
        Assert.Equal(7.0, all.GetProperty("total").GetDouble());
        Assert.Equal(150.0, all.GetProperty("budget").GetDouble());
        Assert.Equal("USD", all.GetProperty("currency").GetString());

        var career = await Mcp.Tool(client, "costs", Args(("scope", "career")));
        Assert.Equal(2.0, career.GetProperty("total").GetDouble());
        Assert.False(career.TryGetProperty("budget", out _));
        Assert.Equal(["Azure Container Apps"], Strings(career.GetProperty("services"), "name"));
    }

    [Fact]
    public async Task With_no_complete_feed_run_security_says_there_is_no_data_never_clean()
    {
        using var app = App(Source(vulns: [Vuln("career", "high")]));
        using var client = Mcp.Client(app);
        var page = await Mcp.Tool(client, "security_findings");
        Assert.Contains("no telling", page.GetProperty("no_data").GetString(), StringComparison.Ordinal);
        Assert.False(page.TryGetProperty("summary", out _));
        Assert.False(page.TryGetProperty("to_act_on", out _));
        Assert.NotNull(page.GetProperty("feed").GetProperty("newer_run_unfinished").GetString());
    }

    [Fact]
    public async Task Security_links_only_to_github_and_finds_a_repo_in_any_case()
    {
        var vulns = new[]
        {
            Vuln("career", "critical", url: "https://github.com/jay-withers/career/security/code-scanning/1"),
            Vuln("career", "high", url: "https://evil.example/phish"),
            Vuln("health", "low"),
            RunComplete(),
        };
        using var app = App(Source(vulns: vulns));
        using var client = Mcp.Client(app);
        var all = await Mcp.Tool(client, "security_findings");
        Assert.Equal(1, all.GetProperty("summary").GetProperty("to_act_on").GetProperty("critical").GetInt32());
        Assert.Equal(["critical", "high", "low"], Strings(all.GetProperty("to_act_on"), "severity"));
        Assert.DoesNotContain("evil.example", all.ToString(), StringComparison.Ordinal);

        var career = await Mcp.Tool(client, "security_findings", Args(("repo", "CAREER"), ("severity", "critical")));
        var finding = Assert.Single(career.GetProperty("to_act_on").EnumerateArray());
        Assert.Equal("https://github.com/jay-withers/career/security/code-scanning/1", finding.GetProperty("link").GetString());
        Assert.Contains("career, health", await Mcp.Refusal(client, "security_findings", Args(("repo", "nope"))), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Error_and_failed_run_samples_are_sent_masked_and_one_line_long()
    {
        var source = Source(errors: [ErrorLine("ca-career-dev", "ERROR from 203.0.113.9 UA: EvilBot/1.0\n  at Secret.Frame()", 1)]);
        var rows = source.Rows;
        source.Rows = (kql, window) => kql.Contains("BackoffLimitExceeded", StringComparison.Ordinal)
            ? [R.Of(("Job", "caj-career-dev-backup"), ("Reason", "BackoffLimitExceeded"), ("Failures", 2L), ("LastFailure", Now.AddHours(-1)), ("Sample", "Cookie: session=sekrit\nnext"))]
            : rows(kql, window);
        using var app = App(source);
        using var client = Mcp.Client(app);
        var said = (await Mcp.Call(client, "errors")).Text + (await Mcp.Call(client, "checks")).Text + (await Mcp.Call(client, "app_summary", Args(("app", "career")))).Text;
        foreach (var leaked in new[] { "203.0.113.9", "EvilBot", "Secret.Frame", "sekrit", "next" })
        {
            Assert.DoesNotContain(leaked, said, StringComparison.Ordinal);
        }

        Assert.Contains("caj-career-dev-backup", said, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_deploys_run_link_is_sent_only_when_it_is_githubs()
    {
        using var app = App(Source([Deploy(1), DeploymentsTests.Row(2, ("Repo", "career"), ("RunUrl", "https://github.com/jay-withers/career/actions/runs/5"))]));
        using var client = Mcp.Client(app);
        var page = await Mcp.Tool(client, "deployments");
        Assert.Equal(
            [JsonValueKind.Null, JsonValueKind.String],
            page.GetProperty("deploys").EnumerateArray().Select(d => d.GetProperty("link").ValueKind));
    }
}
