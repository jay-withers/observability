namespace Obsview;

/// <summary><c>Prefix</c> is the Terraform <c>project_name</c>, which a rename leaves alone. <c>Standby</c> is the app its repo deploys here for when the real one, on another cloud, fails.</summary>
public sealed record App(string Slug, string Title, string Prefix, IReadOnlyList<string>? Hosts = null, bool Serves = true, IReadOnlyList<string>? Former = null, string? Standby = null)
{
    public IReadOnlyList<string> HostNames => Hosts ?? [];

    public IReadOnlyList<string> FormerNames => Former ?? [];

    /// <summary>Every repo name this app's rows can carry: the slug, then <see cref="Former"/>.</summary>
    public IReadOnlyList<string> Repos => [Slug, .. FormerNames];

    public string ResourceGroup => $"rg-{Prefix}-dev";

    public bool OwnsWorkload(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var lower = name.ToLowerInvariant();
        return lower.StartsWith($"ca-{Prefix}-", StringComparison.Ordinal) || lower.StartsWith($"caj-{Prefix}-", StringComparison.Ordinal);
    }

    /// <summary>A certificate asked of another server is recorded as "host at server".</summary>
    public bool OwnsCertificate(string name) =>
        HostNames.Any(h => name == h || name.StartsWith(h + " at ", StringComparison.Ordinal));

    public bool OwnsRoot(string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        return Repos.Any(r => root == r || root.StartsWith(r + "/", StringComparison.Ordinal));
    }
}

/// <summary>One app's card on the index. Null figures mean that query failed.</summary>
public sealed record Summary(App App, int Deploys, double? SuccessPct, Deploy? Last, int? Problems, double? Spend, int? Errors);

/// <summary>Each table names an app its own way, so the tie is explicit here. Rows no app owns are the platform's.</summary>
public static class Apps
{
    public static readonly IReadOnlyList<App> All =
    [
        new("health", "Health standby", "health", ["health.jaywithers.uk"], Former: ["gym-log"], Standby: "health-standby"),
        new("career", "Career", "career", ["career.jaywithers.uk"]),
        new("market-agent", "Market agent", "marketagent", ["marketagent.jaywithers.uk"]),
        new("security-testing", "Security testing", "sectest", Serves: false),
        new("observability", "Observability", "observability", ["observability.jaywithers.uk"]),
    ];

    private static readonly Dictionary<string, App> BySlug = All.SelectMany(a => a.Repos.Select(r => (r, a))).ToDictionary(x => x.r, x => x.a, StringComparer.Ordinal);

    private static readonly Dictionary<string, App> ByFormer = All.SelectMany(a => a.FormerNames.Select(r => (r, a))).ToDictionary(x => x.r, x => x.a, StringComparer.Ordinal);

    public static App? Find(string slug) => BySlug.GetValueOrDefault(slug);

    /// <summary>The name for all of a repo's work, so never a standby's.</summary>
    public static string RepoTitle(string repo) => Find(repo) is { Standby: null } app ? app.Title : repo;

    /// <summary>A former repo name reads as the slug, else one app's deploys would be two lanes either side of a rename.</summary>
    public static List<Deploy> ParseDeploys(IEnumerable<Row> rows) =>
        [.. Deployments.Parse(rows).Select(d => ByFormer.TryGetValue(d.Repo, out var app)
            ? d with { Repo = app.Slug, App = d.App.Length == 0 || d.App == d.Repo ? app.Slug : d.App }
            : d)];

    /// <summary>From <see cref="ParseDeploys"/>, so a former name already reads as the slug.</summary>
    public static List<Deploy> DeploysFor(App app, IEnumerable<Deploy> deploys) => [.. deploys.Where(d => OwnsDeploy(app, d))];

    public static bool OwnsDeploy(App app, Deploy d)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(d);
        return d.Repo == app.Slug && (app.Standby is null || d.App == app.Standby);
    }

    public static bool OwnsEvent(App app, OpsEvent e)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(e);
        const string driftCheck = "check: drift ";
        return e.Kind switch
        {
            "drift" => app.OwnsRoot(e.Name),
            "heartbeat" when e.Name.StartsWith(driftCheck, StringComparison.Ordinal) => app.OwnsRoot(e.Name[driftCheck.Length..]),
            "heartbeat" => app.OwnsWorkload(e.Name),
            "expiry" => app.OwnsCertificate(e.Name),
            _ => false,
        };
    }

    public static List<OpsEvent> EventsFor(App app, IEnumerable<OpsEvent> events) => [.. events.Where(e => OwnsEvent(app, e))];

    public static List<FailedRun>? FailedRunsFor(App app, IEnumerable<FailedRun>? runs) =>
        runs is null ? null : [.. runs.Where(r => app.OwnsWorkload(r.Job))];

    public static List<Cost> CostsFor(App app, IEnumerable<Cost> costs) => [.. costs.Where(c => c.ResourceGroup == app.ResourceGroup)];

    public static bool AppWorkload(string name) => All.Any(a => a.OwnsWorkload(name));

    public static List<OpsEvent> PlatformEvents(IEnumerable<OpsEvent> events) => [.. events.Where(e => !All.Any(a => OwnsEvent(a, e)))];

    public static List<FailedRun>? PlatformFailedRuns(IEnumerable<FailedRun>? runs) =>
        runs is null ? null : [.. runs.Where(r => !AppWorkload(r.Job))];

    /// <summary><see cref="Costs.Parse"/> lower-cases the group, as the names here are.</summary>
    public static List<Cost> PlatformCosts(IEnumerable<Cost> costs)
    {
        var groups = All.Select(a => a.ResourceGroup).ToHashSet(StringComparer.Ordinal);
        return [.. costs.Where(c => !groups.Contains(c.ResourceGroup))];
    }

    /// <summary>Null means that query failed.</summary>
    public static Summary Summarise(
        App app,
        IReadOnlyList<Deploy> deploys,
        DateTimeOffset since,
        IReadOnlyList<OpsEvent>? current,
        double? spend,
        IReadOnlyDictionary<string, int>? errorTotals)
    {
        ArgumentNullException.ThrowIfNull(app);
        var mine = DeploysFor(app, deploys);
        var inRange = mine.Where(d => d.When >= since).ToList();
        int? errors = errorTotals?.Where(kv => app.OwnsWorkload(kv.Key)).Sum(kv => kv.Value);
        return new Summary(
            app,
            inRange.Count,
            Deployments.Rate(inRange.Count(d => d.Succeeded), inRange.Count),
            mine.Count > 0 ? mine[0] : null,
            current is null ? null : EventsFor(app, current).Count(e => e.Problem),
            spend,
            errors);
    }

    /// <summary>Null for any input means its query failed, and the SLIs it feeds read "unavailable".</summary>
    public static SloReport SloReportFor(
        App app,
        IReadOnlyList<HttpHour>? hours,
        IReadOnlyList<JobRun>? runs,
        IReadOnlyList<Deploy>? deploys,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(app);
        var mineHours = hours?.Where(h => app.OwnsWorkload(h.Workload)).ToList();
        var points = new Dictionary<string, List<Point>?>(StringComparer.Ordinal)
        {
            ["availability"] = mineHours is null ? null : Slo.AvailabilityPoints(mineHours),
            ["latency"] = mineHours is null ? null : Slo.LatencyPoints(mineHours),
            ["jobs"] = runs is null ? null : Slo.JobPoints(runs.Where(r => app.OwnsWorkload(r.Job))),
            ["deploys"] = deploys is null ? null : Slo.DeployPoints(DeploysFor(app, deploys)),
        };
        var slis = Slo.Objectives
            .Where(o => app.Serves || !o.WebOnly)
            .Select(o => Slo.Measure(o, points[o.Key], now))
            .ToList();
        return new SloReport(app.Slug, app.Title, slis);
    }
}
