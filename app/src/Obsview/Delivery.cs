using System.Text.RegularExpressions;

namespace Obsview;

/// <summary>One row of <c>Delivery_CL</c>: a merged change, a fixed vulnerability or a run's closing row.</summary>
public sealed record DeliveryRow(
    DateTimeOffset RunAt,
    string Repo,
    string Kind,
    string Summary,
    string Severity,
    string Version,
    DateTimeOffset? StartedAt,
    DateTimeOffset HappenedAt,
    DateTimeOffset? ReleasedAt,
    string Url,
    string RunUrl) : IFeedRow
{
    public bool Sentinel => Kind == Vulnerabilities.RunComplete;
}

/// <summary>A merged change and when it shipped; null while it is <paramref name="Waiting"/>.</summary>
public sealed record Change(DeliveryRow Row, DateTimeOffset? Shipped, string Waiting = "");

/// <summary>One repo's features and fixes, waiting ones first, then newest; Renovate's updates only counted.</summary>
public sealed record RepoShipped(string Repo, string Title, IReadOnlyList<Change> Changes, int Renovate)
{
    public int Count(string kind) => Changes.Count(c => c.Row.Kind == kind && c.Shipped is not null);

    public int Waiting => Changes.Count(c => c.Shipped is null);
}

/// <summary>
/// What shipped over <see cref="Delivery.Weeks"/> weeks.
/// <paramref name="Waiting"/>, the changes still to go out, is null when there
/// are no deploys to tell by.
/// </summary>
public sealed record ShippedView(IReadOnlyList<RepoShipped> Repos, int Renovate, int? Waiting, ShippedCharts Charts)
{
    public int Features => Charts.Shipped.Features.Sum();

    public int Fixes => Charts.Shipped.Fixes.Sum();
}

public sealed record ShippedCharts(ShippedWeeks Shipped);

/// <summary>Counts per week; each label is the week's Monday.</summary>
public sealed record ShippedWeeks(IReadOnlyList<string> Weeks, IReadOnlyList<int> Features, IReadOnlyList<int> Fixes);

/// <summary>Something that broke and what it took to fix. <paramref name="End"/> is null while it is still open.</summary>
public sealed record Repair(string Label, string Detail, DateTimeOffset Start, DateTimeOffset? End, string Url)
{
    public TimeSpan Length(DateTimeOffset now) => (End ?? now) - Start;
}

/// <summary>A set of repairs: the fixed ones' typical (median) and longest times, and the open ones, oldest first.</summary>
public sealed record RepairView(IReadOnlyList<Repair> Fixed, IReadOnlyList<Repair> Open, TimeSpan? Typical, Repair? Longest, RepairCharts Charts);

public sealed record RepairCharts(LeadHistogram Lead);

/// <summary>The critical and high vulnerabilities open now; those waiting on an upstream fix are only counted.</summary>
public sealed record OpenVulnerabilities(IReadOnlyList<Repair> Actionable, int Waiting);

/// <summary>
/// Everything the Delivery pages show. Each part is null when its data isn't
/// there: <paramref name="Feed"/> when the query failed (its <c>Read</c> is
/// null when there is no complete run), <paramref name="Shipped"/> and
/// <paramref name="Fixed"/> without a complete run, <paramref name="Deploys"/>
/// without a deploy row, when every change is dated by its release
/// (<paramref name="DeploysRead"/> tells a failed query from an empty one),
/// <paramref name="Open"/> without a complete run of the vulnerability feed,
/// <paramref name="Security"/>.
/// </summary>
public sealed record DeliveryView(
    FeedRun<DeliveryRow>? Feed,
    ShippedView? Shipped,
    bool DeploysRead,
    RepairView? Deploys,
    RepairView? Fixed,
    OpenVulnerabilities? Open,
    SecurityView? Security)
{
    /// <summary>Why there are no deploys to go by, which every page showing what shipped says; null when there are.</summary>
    public string? NoDeploys => Deploys is not null ? null : DeploysRead ? "No deploys recorded" : "Deploys unavailable";
}

/// <summary>
/// The Delivery view: what shipped, and how long problems took to fix. The
/// changes and fixed vulnerabilities come from <c>Delivery_CL</c>
/// (<c>schedule-delivery</c>'s daily snapshot of the last 90 days, read from
/// its latest complete run), the deploys from <c>Deployments_CL</c>, and the
/// vulnerabilities still open from <c>Vulnerabilities_CL</c>. The windows are
/// fixed, whatever the range.
/// </summary>
public static partial class Delivery
{
    /// <summary>The weeks on the Shipped page, this one included.</summary>
    public const int Weeks = 12;

    /// <summary>How far back a repair counts: what the feed reads and the event tables keep.</summary>
    public const int FixDays = 90;

    /// <summary>
    /// Apps deploy most weeks, so a target untried this long is gone, and a
    /// failure newer than this is always shown.
    /// </summary>
    public static readonly TimeSpan RetiredAfter = TimeSpan.FromDays(14);

    /// <summary>
    /// Room for two missed runs, after which the view is empty rather than
    /// old. Each run is a full snapshot (about 2,800 rows), so a longer window
    /// only holds more copies in a 0.5 GiB container.
    /// </summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(3);

    /// <summary>Read through a fuzzy union, as <see cref="Vulnerabilities.Kql"/> is: no table yet is no rows.</summary>
    public const string Kql = """
        union isfuzzy=true Delivery_CL,
            (datatable(TimeGenerated: datetime, Repo: string, Kind: string, Summary: string, Severity: string,
                       Version: string, StartedAt: datetime, HappenedAt: datetime, ReleasedAt: datetime,
                       Url: string, RunUrl: string)[])
        | project TimeGenerated, Repo, Kind, Summary, Severity, Version, StartedAt, HappenedAt, ReleasedAt, Url, RunUrl
        """;

    private const string NotLive = "not live yet";
    private const string NotReleased = "not released yet";

    private static readonly IReadOnlyList<(string Label, TimeSpan Under)> DeployBuckets =
    [
        ("<1h", TimeSpan.FromHours(1)), ("1–4h", TimeSpan.FromHours(4)), ("4–24h", TimeSpan.FromDays(1)),
        ("1–3d", TimeSpan.FromDays(3)), ("3d+", TimeSpan.MaxValue),
    ];

    private static readonly IReadOnlyList<(string Label, TimeSpan Under)> VulnerabilityBuckets =
    [
        ("<1d", TimeSpan.FromDays(1)), ("1–7d", TimeSpan.FromDays(7)), ("7–14d", TimeSpan.FromDays(14)),
        ("14–30d", TimeSpan.FromDays(30)), ("30d+", TimeSpan.MaxValue),
    ];

    [GeneratedRegex(@"^(?:refs/tags/)?v?(\d{1,9})\.(\d{1,9})\.(\d{1,9})$")]
    private static partial Regex ReleaseTag();

    /// <summary>A release tag as a version, to compare; null for anything else (a commit's SHA, an empty one).</summary>
    public static Version? ParseVersion(string tag) =>
        ReleaseTag().Match(tag) is { Success: true } m ? Version.Parse($"{m.Groups[1]}.{m.Groups[2]}.{m.Groups[3]}") : null;

    public static List<DeliveryRow> Parse(IEnumerable<Row> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var parsed = new List<DeliveryRow>();
        foreach (var row in rows)
        {
            var sentinel = row.Text("Kind") == Vulnerabilities.RunComplete;
            if (Times.Parse(row.Get("TimeGenerated")) is not { } when
                || (Times.Parse(row.Get("HappenedAt")) ?? (sentinel ? when : null)) is not { } happened)
            {
                continue;
            }

            parsed.Add(new DeliveryRow(
                when,
                row.Text("Repo"),
                row.Text("Kind"),
                row.Text("Summary"),
                row.Text("Severity"),
                row.Text("Version"),
                Times.Parse(row.Get("StartedAt")),
                happened,
                Times.Parse(row.Get("ReleasedAt")),
                row.Text("Url"),
                row.Text("RunUrl")));
        }

        return parsed;
    }

    /// <summary>Null rows or deploys mean that query failed; a null <paramref name="security"/> that the vulnerability feed's did.</summary>
    public static DeliveryView Build(IReadOnlyList<DeliveryRow>? rows, IReadOnlyList<Deploy>? deploys, SecurityView? security, DateTimeOffset now)
    {
        var feed = rows is null ? null : FeedRun.Latest(rows, now);
        var run = feed?.Read is null ? null : feed.Rows;
        return new DeliveryView(
            feed,
            run is null ? null : BuildShipped(run, deploys is { Count: > 0 } ? deploys : null, now),
            deploys is not null,
            deploys is { Count: > 0 } ? BuildRepairs(Incidents(deploys, now), DeployBuckets, "Failed deploys") : null,
            run is null ? null : BuildRepairs(FixedVulnerabilities(run), VulnerabilityBuckets, "Vulnerabilities"),
            security?.Read is null ? null : StillOpen(security),
            security);
    }

    // --- shipped -------------------------------------------------------------

    /// <summary>
    /// When a change shipped. <paramref name="deploys"/> are its app's, oldest
    /// first; null means its release is when it shipped, as the repo isn't an
    /// app (or there are no deploys to go by). An app's change ships with the
    /// first successful deploy at or above its version, with two exceptions
    /// that ship on release: one released before the app's first recorded
    /// deploy, and one with no version, which changes nothing in the app's
    /// image (check-delivery.sh), so no deploy may ever follow it.
    /// </summary>
    public static Change Ship(DeliveryRow row, IReadOnlyList<Deploy>? deploys)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.ReleasedAt is not { } released)
        {
            return new Change(row, null, deploys is null ? NotReleased : NotLive);
        }

        if (deploys is null || ParseVersion(row.Version) is not { } version)
        {
            return new Change(row, released);
        }

        if (deploys.Count > 0 && released < deploys[0].When && (ParseVersion(deploys[0].Version) is not { } first || version < first))
        {
            return new Change(row, released);
        }

        var live = deploys.FirstOrDefault(d => d.Succeeded && ParseVersion(d.Version) >= version);
        return new Change(row, live?.When, live is null ? NotLive : "");
    }

    private static bool IsApp(string repo) => Apps.All.Any(a => a.Slug == repo);

    private static ShippedView BuildShipped(IReadOnlyList<DeliveryRow> run, IReadOnlyList<Deploy>? deploys, DateTimeOffset now)
    {
        var today = Times.Day(now);
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var first = monday.AddDays(-7 * (Weeks - 1));
        var byRepo = (deploys ?? []).OrderBy(d => d.When).ToLookup(d => d.Repo, StringComparer.Ordinal);
        var changes = run
            .Where(r => r.Kind is "feat" or "fix" or "renovate")
            .GroupBy(r => r.Repo, StringComparer.Ordinal)
            .SelectMany(g =>
            {
                var mine = deploys is not null && IsApp(g.Key) ? byRepo[g.Key].ToList() : null;
                return g.Select(r => Ship(r, mine));
            })
            .Where(c => c.Shipped is not { } at || Times.Day(at) >= first)
            .ToList();
        var repos = changes
            .GroupBy(c => c.Row.Repo, StringComparer.Ordinal)
            .Select(g => new RepoShipped(
                g.Key,
                Apps.Find(g.Key)?.Title ?? g.Key,
                [.. g.Where(c => c.Row.Kind != "renovate")
                    .OrderByDescending(c => c.Shipped is null)
                    .ThenByDescending(c => c.Shipped ?? c.Row.HappenedAt)],
                g.Count(c => c.Row.Kind == "renovate" && c.Shipped is not null)))
            .Where(r => r.Changes.Count > 0)
            .OrderByDescending(r => r.Changes.Count)
            .ThenBy(r => r.Repo, StringComparer.Ordinal)
            .ToList();

        List<int> PerWeek(string kind)
        {
            var counts = new int[Weeks];
            foreach (var c in changes.Where(c => c.Row.Kind == kind && c.Shipped is not null))
            {
                counts[Math.Min((Times.Day(c.Shipped!.Value).DayNumber - first.DayNumber) / 7, Weeks - 1)]++;
            }

            return [.. counts];
        }

        return new ShippedView(
            repos,
            changes.Count(c => c.Row.Kind == "renovate" && c.Shipped is not null),
            deploys is null ? null : repos.Sum(r => r.Waiting),
            new ShippedCharts(new ShippedWeeks(
                [.. Enumerable.Range(0, Weeks).Select(i => Times.Iso(first.AddDays(7 * i)))],
                PerWeek("feat"),
                PerWeek("fix"))));
    }

    // --- time to fix -----------------------------------------------------------

    /// <summary>
    /// Failed deploys: consecutive failed or rolled-back deploys of one app are
    /// one incident, from the first to the next success. One left open is
    /// dropped when nothing will ever close it: its repo is no longer an app,
    /// or it is a target (<c>App</c>) its repo no longer deploys, which is
    /// taken to be so once it has gone untried for <see cref="RetiredAfter"/>
    /// while the repo has since deployed another.
    /// </summary>
    public static List<Repair> Incidents(IEnumerable<Deploy> deploys, DateTimeOffset now)
    {
        var incidents = new List<Repair>();
        var all = deploys.OrderBy(d => d.When).ToList();
        foreach (var app in all.GroupBy(d => d.Label, StringComparer.Ordinal))
        {
            Repair? open = null;
            foreach (var d in app)
            {
                if (d.Outcome is "failed" or "rolled_back")
                {
                    open ??= new Repair(d.Label, $"{d.Version} {d.Outcome.Replace('_', ' ')}", d.When, null, d.RunUrl);
                }
                else if (d.Succeeded && open is not null)
                {
                    incidents.Add(open with { End = d.When });
                    open = null;
                }
            }

            var last = app.Last();
            var retired = !IsApp(last.Repo)
                || (now - last.When > RetiredAfter && all.Any(d => d.Repo == last.Repo && d.Label != last.Label && d.Succeeded && d.When > last.When));
            if (open is not null && !retired)
            {
                incidents.Add(open);
            }
        }

        return [.. incidents.Where(i => i.End is not { } end || end >= now.AddDays(-FixDays))];
    }

    private static IEnumerable<Repair> FixedVulnerabilities(IEnumerable<DeliveryRow> run) => run
        .Where(r => r.Kind == "vuln-fixed" && r.StartedAt is not null)
        .Select(r => new Repair(r.Repo, $"{r.Summary} {r.Severity}", r.StartedAt!.Value, r.HappenedAt, r.Url));

    private static RepairView BuildRepairs(IEnumerable<Repair> repairs, IReadOnlyList<(string Label, TimeSpan Under)> buckets, string name)
    {
        var all = repairs.ToList();
        var done = all.Where(r => r.End is not null).OrderByDescending(r => r.End!.Value - r.Start).ToList();
        var lengths = done.Select(r => r.End!.Value - r.Start).ToList();
        var counts = new int[buckets.Count];
        foreach (var length in lengths)
        {
            counts[buckets.TakeWhile(b => length >= b.Under).Count()]++;
        }

        return new RepairView(
            done,
            [.. all.Where(r => r.End is null).OrderBy(r => r.Start)],
            Deployments.Median(lengths.Select(l => l.TotalSeconds)) is { } typical ? TimeSpan.FromSeconds(typical) : null,
            done.Count > 0 ? done[0] : null,
            new RepairCharts(new LeadHistogram([.. buckets.Select(b => b.Label)], counts, name)));
    }

    /// <summary>The open critical and high findings, one per repo, tool and CVE or rule as the fixed ones are.</summary>
    private static OpenVulnerabilities StillOpen(SecurityView security)
    {
        static List<Repair> Group(IEnumerable<Finding> findings) =>
            [.. findings
                .Where(f => f.Severity is "critical" or "high")
                .GroupBy(f => (f.Repo, f.Tool, f.Id))
                .Select(g => (Worst: g.MaxBy(f => f.Rank)!, Start: g.Min(f => f.CreatedAt) ?? g.First().When))
                .OrderBy(x => x.Start)
                .Select(x => new Repair(x.Worst.Repo, $"{x.Worst.Id} {x.Worst.Severity}", x.Start, null, x.Worst.AlertUrl))];

        return new OpenVulnerabilities(
            Group(security.Repos.SelectMany(r => r.Actionable)),
            Group(security.Repos.SelectMany(r => r.Waiting)).Count);
    }

    /// <summary>A time to fix: "42m", "5h 10m", then whole days from two of them.</summary>
    public static string FormatLength(TimeSpan length) => length.TotalDays < 2
        ? Deployments.FormatDuration(length.TotalSeconds)
        : $"{(int)length.TotalDays} days";
}
