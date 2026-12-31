namespace Obsview.Tests;

public class DeliveryTests
{
    /// <summary>A Thursday: its week started on Monday 30 November.</summary>
    private static readonly DateTimeOffset Now = R.At("2026-12-03T12:00:00Z");

    private const string Run = "https://github.com/jay-withers/observability/actions/runs/9/attempts/1";

    internal static Row Row(
        string repo,
        string kind,
        double daysAgo,
        string version = "",
        double? releasedDaysAgo = null,
        string summary = "feat: x (#1)",
        double? startedDaysAgo = null,
        string severity = "",
        string url = "https://github.com/jay-withers/x/pull/1",
        DateTimeOffset? runAt = null) => R.Of(
            ("TimeGenerated", runAt ?? Now.AddHours(-2)),
            ("Repo", repo),
            ("Kind", kind),
            ("Summary", summary),
            ("Severity", severity),
            ("Version", version),
            ("StartedAt", startedDaysAgo is { } s ? Now.AddDays(-s) : null),
            ("HappenedAt", Now.AddDays(-daysAgo)),
            ("ReleasedAt", releasedDaysAgo is { } r ? Now.AddDays(-r) : null),
            ("Url", url),
            ("RunUrl", Run));

    /// <summary>The run's closing row, with no event time, as check-delivery.sh writes it.</summary>
    internal static Row Done(DateTimeOffset? runAt = null) =>
        R.Of(("TimeGenerated", runAt ?? Now.AddHours(-2)), ("Repo", ""), ("Kind", "run-complete"), ("HappenedAt", null), ("RunUrl", Run));

    internal static Row Deployed(string repo, double daysAgo, string version, string outcome = "success", string app = "") =>
        R.Of(("TimeGenerated", Now.AddDays(-daysAgo)), ("Repo", repo), ("App", app), ("Version", version), ("Outcome", outcome), ("RunUrl", "https://github.com/jay-withers/x/actions/runs/1"));

    private static DeliveryView Build(IEnumerable<Row> rows, params Row[] deploys) =>
        Delivery.Build(Delivery.Parse([.. rows, Done()]), Apps.ParseDeploys(deploys), null, Now);

    /// <summary>One change against its app's deploys.</summary>
    private static Change Ship(Row change, params Row[] deploys) =>
        Delivery.Ship(Delivery.Parse([change])[0], [.. Apps.ParseDeploys(deploys).OrderBy(d => d.When)]);

    [Theory]
    [InlineData("v1.10.0", "1.10.0")]
    [InlineData("1.2.3", "1.2.3")]
    [InlineData("refs/tags/v1.2.3", "1.2.3")]
    [InlineData("v1", null)]
    [InlineData("8c0b612", null)]
    [InlineData("v1.2.3-rc1", null)]
    [InlineData("v1.2.99999999999", null)]
    [InlineData("", null)]
    public void Only_release_tags_are_versions(string tag, string? version) =>
        Assert.Equal(version, Delivery.ParseVersion(tag)?.ToString());

    [Fact]
    public void An_apps_change_ships_with_the_first_good_deploy_at_or_above_its_version()
    {
        var change = Ship(
            Row("health", "feat", 10, "v0.10.0", 10),
            Deployed("health", 20, "v0.8.0"),
            Deployed("health", 9, "v0.9.9"), // below, though later, and higher as text
            Deployed("health", 8, "v0.10.0", "rolled_back"),
            Deployed("health", 7, "v0.10.1", "untested"),
            Deployed("health", 6, "v0.11.0"));
        Assert.Equal(Now.AddDays(-7), change.Shipped);
        Assert.Equal("", change.Waiting);
    }

    [Fact]
    public void An_apps_change_no_deploy_includes_is_not_live_yet()
    {
        var change = Ship(Row("health", "feat", 2, "v0.11.0", 2), Deployed("health", 20, "v0.8.0"), Deployed("health", 1, "v0.11.0", "failed"));
        Assert.Null(change.Shipped);
        Assert.Equal("not live yet", change.Waiting);
        Assert.Equal("not live yet", Ship(Row("health", "feat", 2), Deployed("health", 20, "v0.8.0")).Waiting);
    }

    [Fact]
    public void A_change_outside_the_image_ships_on_release_and_never_waits_for_a_deploy()
    {
        var change = Ship(Row("health", "fix", 2, "", 2), Deployed("health", 20, "v0.8.0"));
        Assert.Equal(Now.AddDays(-2), change.Shipped);
    }

    [Fact]
    public void A_change_from_before_the_first_recorded_deploy_ships_on_release()
    {
        Assert.Equal(Now.AddDays(-30), Ship(Row("health", "feat", 30, "v0.7.0", 30), Deployed("health", 20, "v0.8.0")).Shipped);
        // The first recorded deploy's own release went live with it.
        Assert.Equal(Now.AddDays(-20), Ship(Row("health", "feat", 22, "v0.8.0", 22), Deployed("health", 20, "v0.8.0")).Shipped);
    }

    [Fact]
    public void A_repo_that_deploys_nothing_ships_on_release()
    {
        var view = Build([Row("workflows", "feat", 5, "v1.2.0", 4), Row("workflows", "feat", 5)], Deployed("health", 1, "v1.0.0")).Shipped!;
        Assert.Equal(["not released yet", ""], view.Repos[0].Changes.Select(c => c.Waiting));
        Assert.Equal(Now.AddDays(-4), view.Repos[0].Changes[1].Shipped);
    }

    [Fact]
    public void Health_ships_on_release_whatever_its_standby_runs()
    {
        var view = Build([Row("health", "feat", 5, "v0.9.0", 4)], Deployed("health", 9, "v0.8.0", app: "health-standby")).Shipped!;
        Assert.Equal(Now.AddDays(-4), view.Repos.Single().Changes.Single().Shipped);
    }

    [Fact]
    public void Shipped_counts_per_week_from_monday_and_keeps_renovate_apart()
    {
        var view = Build([
            Row("workflows", "feat", 0.1, "v1.4.0", 0.1),
            Row("workflows", "fix", 3.4, "v1.3.0", 3.4), // Monday, 02:24
            Row("workflows", "fix", 3.6, "v1.2.0", 3.6), // Sunday
            Row("workflows", "renovate", 1, "v1.3.1", 1),
            Row("workflows", "feat", 89, "v1.0.0", 89), // before the first week
            Row("appkit", "renovate", 1, "v1.3.1", 1),
            Row("workflows", "fix", 0.1),
        ], Deployed("health", 1, "v1.0.0")).Shipped!;
        var weeks = view.Charts.Shipped;
        Assert.Equal(12, weeks.Weeks.Count);
        Assert.Equal(["2026-09-14", "2026-11-30"], [weeks.Weeks[0], weeks.Weeks[^1]]);
        Assert.Equal([0, 1], weeks.Features.TakeLast(2));
        Assert.Equal([1, 1], weeks.Fixes.TakeLast(2));
        Assert.Equal((1, 2, 2, 1), (view.Features, view.Fixes, view.Renovate, view.Waiting));
        // Only repos with a feature or fix are listed; the waiting change leads.
        var repo = Assert.Single(view.Repos);
        Assert.Equal((4, 1), (repo.Changes.Count, repo.Renovate));
        Assert.Null(repo.Changes[0].Shipped);
    }

    [Fact]
    public void Failed_deploy_query_dates_changes_by_release_and_says_so()
    {
        var view = Delivery.Build(Delivery.Parse([Row("health", "feat", 2, "v9.0.0", 2), Done()]), null, null, Now);
        Assert.False(view.DeploysRead);
        Assert.Null(view.Deploys);
        Assert.Null(view.Shipped!.Waiting); // not known, so not none
        Assert.Equal(1, view.Shipped.Features);
    }

    [Fact]
    public void Failures_in_a_row_are_one_incident_until_the_next_success()
    {
        var view = Build(
            [],
            Deployed("health", 10, "v0.1.0"),
            Deployed("health", 9, "v0.2.0", "failed"),
            Deployed("health", 8.5, "v0.2.1", "rolled_back"),
            Deployed("finances", 8.2, "v5.0.0"), // another app's success
            Deployed("health", 8, "v0.2.2"),
            Deployed("health", 5, "v0.3.0", "failed"),
            Deployed("health", 4, "v0.3.1"),
            Deployed("career", 2, "v0.1.0", "rolled_back"),
            Deployed("career", 1, "v0.1.1", "failed")).Deploys!;
        Assert.Equal(2, view.Fixed.Count);
        Assert.Equal(TimeSpan.FromDays(1), view.Typical);
        Assert.Equal("v0.3.0 failed", view.Fixed.Single(r => r.Start == Now.AddDays(-5)).Detail);
        var open = Assert.Single(view.Open);
        Assert.Equal(("career", Now.AddDays(-2)), (open.Label, open.Start));
        Assert.Equal([0, 0, 0, 2, 0], view.Charts.Lead.Counts);
    }

    [Fact]
    public void An_open_failure_of_a_repo_that_is_no_longer_an_app_is_dropped()
    {
        var view = Build(
            [],
            Deployed("retired", 9, "v1.0.0", "failed"),
            Deployed("retired", 8, "v1.0.1"),
            Deployed("retired", 5, "v1.1.0", "failed")).Deploys!;
        Assert.Empty(view.Open);
        Assert.Single(view.Fixed); // what it did fix still counts
    }

    [Theory]
    [InlineData(20, 2, 0)] // a fortnight untried while the repo deploys something else: retired or renamed
    [InlineData(10, 2, 1)] // recent enough to be a real failure
    [InlineData(20, 25, 1)] // nothing else has deployed since, so the repo is only quiet
    public void An_open_failure_of_a_target_its_repo_no_longer_deploys_is_dropped(double failed, double otherDeployed, int open)
    {
        var view = Build(
            [],
            Deployed("observability", failed, "v0.1.0", "failed", app: "grafana"),
            Deployed("observability", otherDeployed, "v0.2.0", app: "observability")).Deploys!;
        Assert.Equal(open, view.Open.Count);
    }

    [Fact]
    public void A_failure_still_being_retried_stays_open_however_old()
    {
        var view = Build(
            [],
            Deployed("market-agent", 40, "v1.0.0", "failed", app: "api"),
            Deployed("market-agent", 3, "v1.4.0", "failed", app: "api"),
            Deployed("market-agent", 2, "v1.4.0", app: "dashboard")).Deploys!;
        Assert.Equal(Now.AddDays(-40), Assert.Single(view.Open).Start);
    }

    [Fact]
    public void An_apps_deploys_either_side_of_a_rename_are_one_incident()
    {
        var view = Build([], Deployed("gym-log", 3, "v0.1.0", "failed", app: "gym-log"), Deployed("health", 2, "v0.1.1", app: "health")).Deploys!;
        Assert.Empty(view.Open);
        Assert.Equal(TimeSpan.FromDays(1), view.Longest!.Length(Now));
    }

    [Fact]
    public void Two_apps_in_one_repo_fail_apart()
    {
        var view = Build([], Deployed("market-agent", 3, "v1.0.0", "failed", app: "api"), Deployed("market-agent", 2, "v1.0.0", app: "dashboard")).Deploys!;
        Assert.Single(view.Open);
    }

    [Fact]
    public void Fixed_vulnerabilities_are_timed_from_opening_to_fix()
    {
        var view = Build([
            Row("health", "vuln-fixed", 1, startedDaysAgo: 3, summary: "CVE-1", severity: "high"),
            Row("health", "vuln-fixed", 1, startedDaysAgo: 5, summary: "CVE-2", severity: "critical"),
            Row("health", "vuln-fixed", 1, startedDaysAgo: 41, summary: "CVE-3", severity: "high"),
        ]).Fixed!;
        Assert.Equal(TimeSpan.FromDays(4), view.Typical);
        Assert.Equal("CVE-3 high", view.Longest!.Detail);
        Assert.Equal([0, 2, 0, 0, 1], view.Charts.Lead.Counts);
    }

    [Fact]
    public void Open_vulnerabilities_count_once_each_and_keep_waiting_ones_apart()
    {
        var rows = VulnerabilitiesTests.Complete([
            VulnerabilitiesTests.Row("health", "trivy", "high", cve: "CVE-1", fixable: true),
            VulnerabilitiesTests.Row("health", "trivy", "high", cve: "CVE-1", fixable: true),
            VulnerabilitiesTests.Row("health", "trivy", "critical", cve: "CVE-2"),
            VulnerabilitiesTests.Row("health", "dependabot", "medium", cve: "CVE-3", fixable: true),
        ]);
        var open = Delivery.Build(null, null, Vulnerabilities.Build(Vulnerabilities.Parse(rows), Now), Now).Open!;
        Assert.Equal("CVE-1 high", Assert.Single(open.Actionable).Detail);
        Assert.Equal(1, open.Waiting);
    }

    [Fact]
    public void Missing_data_is_null_never_zero()
    {
        var none = Delivery.Build([], [], Vulnerabilities.Build([], Now), Now);
        Assert.NotNull(none.Feed);
        Assert.Null(none.Feed.Read);
        Assert.Equal((null, null, null, null), (none.Shipped, none.Deploys, none.Fixed, none.Open));
        // A run that never closed is no data either.
        var partial = Delivery.Build(Delivery.Parse([Row("health", "feat", 1)]), [], null, Now);
        Assert.Null(partial.Shipped);
        Assert.NotNull(partial.Feed!.Unfinished);
        Assert.Null(Delivery.Build(null, null, null, Now).Feed);
    }

    [Fact]
    public void Only_the_latest_complete_run_is_read()
    {
        var yesterday = Now.AddHours(-26);
        var view = Build([Row("health", "feat", 1, "v1.0.0", 1), Row("health", "feat", 1, "v1.0.0", 1, runAt: yesterday), Done(yesterday)]);
        Assert.Equal(1, view.Shipped!.Features);
    }

    [Theory]
    [InlineData(0.5, "30m")]
    [InlineData(47, "47h 00m")]
    [InlineData(60, "2 days")]
    public void Lengths_read_in_days_from_two(double hours, string text) =>
        Assert.Equal(text, Delivery.FormatLength(TimeSpan.FromHours(hours)));
}
