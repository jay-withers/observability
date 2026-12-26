namespace Obsview.Web;

/// <summary>The home page's figures. Null means that query failed.</summary>
public sealed record Headlines(
    IReadOnlyList<Deploy>? Deploys,
    double? SuccessPct,
    Headline AppsNow,
    Headline PlatformNow,
    CostsView? Costs,
    IReadOnlyDictionary<string, int> SloTally,
    SecurityView? Security,
    DeliveryView Delivery);

/// <summary>What the pages build from their queries' results, shared with /mcp so the two never disagree.</summary>
public sealed class Estate(Queries queries, Settings settings)
{
    /// <summary>Every query is optional here: a failed one leaves its figures null.</summary>
    public Headlines Home(Dictionary<string, Result> got, int span, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(got);
        var deployRows = queries.Ok(got["deploys"], "deploys");
        var opsRows = queries.Ok(got["ops"], "ops");
        var errorRows = queries.Ok(got["errors"], "errors");
        var costRows = queries.Ok(got["costs"], "costs");
        var vulnRows = queries.Ok(got["vulns"], "vulnerabilities");
        var security = vulnRows is null ? null : Vulnerabilities.Build(Vulnerabilities.Parse(vulnRows), now);
        var allDeploys = deployRows is null ? null : Apps.ParseDeploys(deployRows);

        List<Deploy>? deploys = null;
        if (allDeploys is not null)
        {
            var since = Deployments.RangeStart(span, now);
            var slugs = Apps.All.Select(a => a.Slug).ToHashSet(StringComparer.Ordinal);
            // The apps' tiles' sum: a deploy of a repo no longer listed is on no tile.
            deploys = [.. allDeploys.Where(d => d.When >= since && slugs.Contains(d.Repo))];
        }

        int? appProblems = null;
        int? platformProblems = null;
        if (opsRows is not null)
        {
            var current = Ops.Latest(Ops.Parse(opsRows), now).Values.ToList();
            var platform = Apps.PlatformEvents(current);
            // The apps' tiles' sum, as Apps.Summarise counts each.
            appProblems = Apps.All.Sum(a => Apps.EventsFor(a, current).Count(e => e.Problem));
            platformProblems = platform.Count(e => e.Problem) + PagesController.Silent(platform.Select(e => e.Kind)).Count;
        }

        int? appErrors = null;
        int? platformErrors = null;
        if (errorRows is not null)
        {
            var totals = Errors.Totals(errorRows);
            appErrors = totals.Where(kv => Apps.AppWorkload(kv.Key)).Sum(kv => kv.Value);
            platformErrors = totals.Values.Sum() - appErrors;
        }

        CostsView? costs = null;
        if (costRows is not null)
        {
            var all = Costs.Parse(costRows);
            costs = Costs.Build(all, span, now, settings.Budget, CostEnd(all, now));
        }

        return new Headlines(
            deploys,
            deploys is null ? null : Deployments.Rate(deploys.Count(d => d.Succeeded), deploys.Count),
            new Headline(appProblems, appErrors),
            new Headline(platformProblems, platformErrors),
            costs,
            Slo.Tally(SloReports(got, now, Apps.All)),
            security,
            Delivery(got, allDeploys, security, now));
    }

    /// <summary>
    /// A tile per app, from the apps index's queries. Every figure but the deploys may be null; the
    /// currency is the one the costs are billed in, empty without them.
    /// </summary>
    public (List<Summary> Summaries, string Currency) Summaries(Dictionary<string, Result> got, IReadOnlyList<Deploy> deploys, int span, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(got);
        var opsRows = queries.Ok(got["ops"], "ops");
        var costRows = queries.Ok(got["costs"], "costs");
        var errorRows = queries.Ok(got["errors"], "errors");
        var current = opsRows is null ? null : Ops.Latest(Ops.Parse(opsRows), now).Values.ToList();
        var totals = errorRows is null ? null : Errors.Totals(errorRows);
        var allCosts = costRows is null ? null : Costs.Parse(costRows);
        DateOnly? end = allCosts is null ? null : CostEnd(allCosts, now);
        var since = Deployments.RangeStart(span, now);
        var summaries = Apps.All
            .Select(app => Apps.Summarise(
                app,
                deploys,
                since,
                current,
                allCosts is not null && end is { } last ? Costs.Spend(Apps.CostsFor(app, allCosts), last, span) : null,
                totals))
            .ToList();
        return (summaries, allCosts is { Count: > 0 } ? Costs.BillingCurrency(allCosts) : "");
    }

    /// <summary>A failed query makes the SLIs it feeds read "unavailable" rather than failing the page.</summary>
    public List<SloReport> SloReports(Dictionary<string, Result> got, DateTimeOffset now, IReadOnlyList<App> which)
    {
        ArgumentNullException.ThrowIfNull(got);
        var deployRows = queries.Ok(got["deploys"], "deploys");
        var httpRows = queries.Ok(got["http"], "http-logs");
        var jobRows = queries.Ok(got["jobs"], "job-runs");
        var deploys = deployRows is null ? null : Apps.ParseDeploys(deployRows);
        var hours = httpRows is null ? null : Slo.ParseHttp(httpRows);
        var runs = jobRows is null ? null : Slo.ParseJobs(jobRows);
        return [.. which.Select(a => Apps.SloReportFor(a, hours, runs, deploys, now))];
    }

    public DeliveryView Delivery(Dictionary<string, Result> got, List<Deploy>? deploys, SecurityView? security, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(got);
        var rows = queries.Ok(got["delivery"], "delivery");
        return Obsview.Delivery.Build(rows is null ? null : Obsview.Delivery.Parse(rows), deploys, security, now);
    }

    /// <summary>One app's or the platform's checks, costs and errors, each null when its query failed.</summary>
    public Panels Panels(
        Dictionary<string, Result> got,
        Func<List<OpsEvent>, List<OpsEvent>> events,
        Func<List<FailedRun>?, List<FailedRun>?> runs,
        Func<List<Cost>, List<Cost>> costs,
        Func<string, bool> workload,
        int span,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(got);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(costs);
        ArgumentNullException.ThrowIfNull(workload);
        var opsRows = queries.Ok(got["ops"], "ops");
        var failedRows = queries.Ok(got["failed"], "failed-runs");
        OpsView? ops = null;
        if (opsRows is not null)
        {
            var failed = failedRows is null ? null : Ops.ParseFailedRuns(failedRows);
            ops = Ops.Build(events(Ops.Parse(opsRows)), runs(failed), span, now);
        }

        var costRows = queries.Ok(got["costs"], "costs");
        CostsView? costView = null;
        if (costRows is not null)
        {
            var all = Costs.Parse(costRows);
            // The budget and the estate's areas belong to the Overall page.
            costView = Costs.Build(costs(all), span, now, settings.Budget, CostEnd(all, now), byArea: false);
        }

        var errorRows = queries.Ok(got["errors"], "errors");
        List<ErrorGroup>? errorGroups = null;
        var errorTotal = 0;
        if (errorRows is not null)
        {
            var since = Deployments.RangeStart(span, now);
            errorGroups = Errors.Group(Errors.Parse(errorRows).Where(e => workload(e.Workload) && e.When >= since));
            errorTotal = Errors.Totals(errorRows).Where(kv => workload(kv.Key)).Sum(kv => kv.Value);
        }

        var groups = new Dictionary<string, object>(StringComparer.Ordinal);
        if (ops is not null)
        {
            groups["ops"] = ops.Charts;
        }

        if (costView is not null)
        {
            groups["costs"] = costView.Charts;
        }

        return new Panels
        {
            Ops = ops,
            Costs = costView,
            Errors = errorGroups,
            ErrorTotal = errorTotal,
            Now = now,
            Groups = groups,
        };
    }

    /// <summary>The estate's last day with data, not the app's, so a quiet app isn't shown an older range.</summary>
    public static DateOnly CostEnd(IReadOnlyList<Cost> all, DateTimeOffset now) => Costs.LastDay(all, Times.Day(now));
}
