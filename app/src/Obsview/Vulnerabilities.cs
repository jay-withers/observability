using System.Text.Json;

namespace Obsview;

/// <summary>
/// One row of <c>Vulnerabilities_CL</c>: a finding, an accepted waiver, a
/// repo's <c>none</c> or <c>unscanned</c> row, or a run's closing
/// <c>run-complete</c> row.
/// </summary>
public sealed record Finding(
    DateTimeOffset When,
    string Repo,
    string Tool,
    string Severity,
    string State,
    string RuleId,
    string CveId,
    string Package,
    bool Fixable,
    string Location,
    string Summary,
    string AlertUrl,
    DateTimeOffset? CreatedAt,
    string RunUrl)
{
    /// <summary>A waiver (a checkov skip): listed apart, never counted as open.</summary>
    public bool Accepted => State == "accepted";

    /// <summary>The repo's "read, nothing found" marker, not a finding.</summary>
    public bool None => Tool == "none";

    /// <summary>The repo's "code scanning and Dependabot both off" marker: never clean.</summary>
    public bool Unscanned => Tool == Vulnerabilities.Unscanned;

    /// <summary>The run's last row, which lands only if every row before it did.</summary>
    public bool Sentinel => Tool == Vulnerabilities.RunComplete;

    /// <summary>What to call it: the CVE or advisory when there is one, else the rule.</summary>
    public string Id => CveId.Length > 0 ? CveId : RuleId;

    public int Rank => Vulnerabilities.Rank(Severity);

    /// <summary>The alert's URL, only when it is GitHub's: anything else is shown as text, not linked.</summary>
    public string? Link => Vulnerabilities.SafeLink(AlertUrl);

    public bool NoReason => Accepted && Summary is "" or Vulnerabilities.NoReason;

    /// <summary>
    /// A Trivy CVE with no fixed version published upstream: nothing to do
    /// but wait for one, so it is shown as background, never as the
    /// headline. It must name a CVE or advisory: Trivy's secret and
    /// misconfiguration findings have no fixed version either, and a key
    /// baked into an image is to act on. Every other open finding (a Trivy
    /// CVE with a fix, any CodeQL, Dependabot or other tool's alert) is
    /// actionable.
    /// </summary>
    public bool WaitingUpstream => Tool == "trivy" && CveId.Length > 0 && !Fixable && !Accepted;
}

/// <summary>
/// One repo's findings from the latest run: open ones worst first, and its
/// waivers apart. The open ones split into <see cref="Actionable"/> and
/// <see cref="Waiting"/> (upstream, <see cref="Finding.WaitingUpstream"/>);
/// the tile, badge and order go by the actionable ones. <paramref name="Unscanned"/>:
/// code scanning and Dependabot are both off, so no findings means nothing
/// was looked at, not clean.
/// </summary>
public sealed record RepoSecurity(
    string Repo,
    string Title,
    IReadOnlyList<Finding> Open,
    IReadOnlyList<Finding> Waivers,
    IReadOnlyDictionary<string, int> ByTool,
    bool Unscanned = false)
{
    /// <summary>
    /// The open findings someone can act on now, worst first. Computed from
    /// <see cref="Open"/> on each read, so a <c>with</c> copy and record
    /// equality follow it: a repo's findings are a few thousand at most.
    /// </summary>
    public IReadOnlyList<Finding> Actionable => [.. Open.Where(f => !f.WaitingUpstream)];

    /// <summary>The open findings waiting on an upstream fix, worst first, computed as <see cref="Actionable"/> is.</summary>
    public IReadOnlyList<Finding> Waiting => [.. Open.Where(f => f.WaitingUpstream)];

    public int ActionableCount(string severity) => Actionable.Count(f => f.Severity == severity);

    public int WaitingCount(string severity) => Waiting.Count(f => f.Severity == severity);

    public int Fixable => Open.Count(f => f.Fixable);

    public int Unreasoned => Waivers.Count(w => w.NoReason);

    /// <summary>
    /// The worst actionable severity, else <c>unscanned</c>, <c>waiting</c>
    /// (only upstream findings) or <c>clean</c>, in <see cref="Order"/>'s
    /// precedence. Waivers never raise it.
    /// </summary>
    public string Worst => Actionable.Count > 0
        ? Actionable[0].Severity is { Length: > 0 } s ? s : "unknown"
        : Unscanned ? Vulnerabilities.Unscanned
        : Waiting.Count > 0 ? Vulnerabilities.Waiting : Vulnerabilities.Clean;

    /// <summary>What the badge says: the worst actionable severity, "waiting upstream", "not scanned" or "clean".</summary>
    public string Label => Worst switch
    {
        Vulnerabilities.Clean => "clean",
        Vulnerabilities.Unscanned => "not scanned",
        Vulnerabilities.Waiting => "waiting upstream",
        var w => $"worst {w}",
    };

    /// <summary>
    /// Sorts repos: any actionable finding above not scanned (something to
    /// switch on), which is above only waiting upstream, which is above clean.
    /// </summary>
    internal int Order => Actionable.Count > 0 ? Actionable[0].Rank + 3 : Unscanned ? 2 : Waiting.Count > 0 ? 1 : 0;
}

/// <summary>
/// The latest complete feed run's findings, every repo worst first, and
/// whether that run is stale. <paramref name="Unfinished"/> is the time of a
/// newer run that never posted its closing row, if there is one.
/// </summary>
public sealed record SecurityView(IReadOnlyList<RepoSecurity> Repos, DateTimeOffset? Read, string RunUrl, bool Stale, DateTimeOffset? Unfinished = null)
{
    /// <summary>Actionable critical findings: those waiting upstream are <see cref="WaitingCritical"/>.</summary>
    public int Critical => Repos.Sum(r => r.ActionableCount("critical"));

    /// <summary>Actionable high findings: those waiting upstream are <see cref="WaitingHigh"/>.</summary>
    public int High => Repos.Sum(r => r.ActionableCount("high"));

    public int WaitingCritical => Repos.Sum(r => r.WaitingCount("critical"));

    public int WaitingHigh => Repos.Sum(r => r.WaitingCount("high"));

    public int Waiting => Repos.Sum(r => r.Waiting.Count);

    public int Fixable => Repos.Sum(r => r.Fixable);

    public int Waivers => Repos.Sum(r => r.Waivers.Count);

    public int Unscanned => Repos.Count(r => r.Unscanned);

    /// <summary>GitHub's repo names are case-insensitive, so the lookup is too.</summary>
    public RepoSecurity? Find(string repo) => Repos.FirstOrDefault(r => string.Equals(r.Repo, repo, StringComparison.OrdinalIgnoreCase));
}

/// <summary>A ZAP scan's result for one app: its alerts per risk level.</summary>
public sealed record DastScan(
    DateTimeOffset When,
    string Target,
    string Title,
    string Url,
    string Profile,
    string Mode,
    string Status,
    IReadOnlyDictionary<string, int> Risks,
    bool OverThreshold)
{
    public int Count(string risk) => Risks.GetValueOrDefault(risk);

    /// <summary>The scan didn't complete (an error, a timeout): its counts say nothing.</summary>
    public bool Failed => Status != "completed";

    /// <summary>The highest risk level with an alert, or <c>clean</c>.</summary>
    public string Worst => Vulnerabilities.RiskLevels.FirstOrDefault(r => Count(r) > 0) ?? Vulnerabilities.Clean;
}

/// <summary>
/// The Security view, from <c>Vulnerabilities_CL</c> and security-testing's
/// scan log lines. <c>schedule-vulnerabilities</c> posts the whole estate's
/// findings once a day under one <c>RunUrl</c>: open code scanning (Trivy,
/// CodeQL) and Dependabot alerts, each repo's accepted checkov skips, and a
/// <c>none</c> row for a repo with nothing, so clean reads apart from unread
/// (<c>unscanned</c> where both sources are off), and a closing
/// <c>run-complete</c> row. <b>The latest complete run's rows, estate-wide,
/// are "now"</b>: the newest run with a closing row, and every other row
/// ignored, so a fixed alert or an archived repo drops out on the next run,
/// and a run that died part-way through posting never passes for current
/// (the page says it didn't finish). Only runs of this repo's workflow
/// (<see cref="RunPrefix"/>) are read. That run is stale after
/// <see cref="StaleAfter"/>; the feed's own <c>vuln-feed</c> row on Platform
/// says why.
///
/// No GitHub token reaches this app: GitHub's data arrives only as these rows.
/// </summary>
public static class Vulnerabilities
{
    /// <summary>Worst first. A severity not listed ranks with <c>note</c>.</summary>
    public static readonly IReadOnlyList<string> Severities = ["critical", "high", "medium", "low", "note"];

    /// <summary>ZAP's risk levels, worst first, as security-testing's scan.ts names them.</summary>
    public static readonly IReadOnlyList<string> RiskLevels = ["High", "Medium", "Low", "Informational"];

    public const string Clean = "clean";

    public const string Unscanned = "unscanned";

    /// <summary>A repo whose open findings are all waiting on an upstream fix.</summary>
    public const string Waiting = "waiting";

    public const string RunComplete = "run-complete";

    /// <summary>
    /// The feed's own runs. A row from anywhere else (an identity with
    /// <c>send_events</c> posting by hand, a local run) is ignored.
    /// </summary>
    public const string RunPrefix = "https://github.com/jay-withers/observability/actions/runs/";

    /// <summary>What the feed writes as a skip's summary when its comment gives none.</summary>
    public const string NoReason = "no reason given";

    /// <summary>A daily feed's run, stale once a run is missed, as check-heartbeats reads a daily check.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(36);

    /// <summary>A week: room for a few missed runs, after which the view is empty rather than old.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);

    /// <summary>The passive scan is weekly; two weeks shows the last one even when one run is late.</summary>
    public static readonly TimeSpan ZapWindow = TimeSpan.FromDays(14);

    /// <summary>The profile the tiles show: weekly and every app. Active scans are on demand and emailed.</summary>
    public const string Profile = "passive";

    /// <summary>
    /// Read through a fuzzy union with an empty datatable, as the console
    /// logs are, so a workspace without the table yet answers with no rows
    /// rather than "Failed to resolve table".
    /// </summary>
    public const string Kql = """
        union isfuzzy=true Vulnerabilities_CL,
            (datatable(TimeGenerated: datetime, Repo: string, Tool: string, Severity: string, State: string,
                       RuleId: string, CveId: string, Package: string, Fixable: bool, Location: string,
                       Summary: string, AlertUrl: string, CreatedAt: datetime, RunUrl: string)[])
        | project TimeGenerated, Repo, Tool, Severity, State, RuleId, CveId, Package, Fixable,
            Location, Summary, AlertUrl, CreatedAt, RunUrl
        """;

    /// <summary>
    /// security-testing's ZAP jobs in <paramref name="environment"/>, the
    /// weekly passive one and the on-demand active one: Container Apps names
    /// a job <c>caj-&lt;project&gt;-&lt;env&gt;-&lt;suffix&gt;</c>.
    /// </summary>
    public static IReadOnlyList<string> ScanJobs(string environment)
    {
        var prefix = Apps.Find("security-testing")!.Prefix;
        return [$"caj-{prefix}-{environment}-zap", $"caj-{prefix}-{environment}-zapfull"];
    }

    /// <summary>
    /// security-testing's <c>scan_finished</c> lines, one JSON object per
    /// line on stdout, from its own ZAP jobs only: any other app could print
    /// a line that looks like one. Read through a fuzzy union with an empty
    /// datatable, as the errors query is, so a workspace with no console logs
    /// yet answers with no rows. The job is in <c>ContainerJobName_s</c>,
    /// read with <c>column_ifexists</c> as the errors query does. The JSON is
    /// parsed in C#, which checks the job again.
    /// </summary>
    public static string ZapKql(string environment) =>
        "union isfuzzy=true ContainerAppConsoleLogs_CL,\n"
        + "    (datatable(TimeGenerated: datetime, Log_s: string)[])\n"
        + "| extend Job = column_ifexists(\"ContainerJobName_s\", \"\")\n"
        + $"| where Job in ({string.Join(", ", ScanJobs(environment).Select(j => $"\"{j}\""))})\n"
        + "| where Log_s has \"scan_finished\"\n"
        + "| project TimeGenerated, Job, Log_s";

    public static int Rank(string severity)
    {
        var i = IndexIn(Severities, severity);
        return i < 0 ? 0 : Severities.Count - 1 - i;
    }

    /// <summary>
    /// The non-zero parts of a critical and high split ("1 critical", "4
    /// high"), so a count waiting upstream never reads "0 critical and 0 high".
    /// </summary>
    public static IReadOnlyList<string> CriticalHigh(int critical, int high) =>
        [.. new[] { (critical, "critical"), (high, "high") }.Where(p => p.Item1 > 0).Select(p => $"{p.Item1} {p.Item2}")];

    /// <summary>A run's time as the pages write it: "2026-12-02 04:41 UTC".</summary>
    public static string Stamp(DateTimeOffset when) =>
        when.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture);

    private static int IndexIn(IReadOnlyList<string> list, string value)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] == value)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>The URL when it is GitHub's, else null: a row's text must never become a link elsewhere.</summary>
    public static string? SafeLink(string url) =>
        url.StartsWith("https://github.com/", StringComparison.Ordinal) ? url : null;

    /// <summary>The CSS class for a severity's or risk's dot.</summary>
    public static string Tone(string level) => level.ToLowerInvariant() switch
    {
        "critical" => "sev-critical",
        "high" => "sev-high",
        "medium" => "sev-medium",
        "low" => "sev-low",
        Clean => "sev-clean",
        Unscanned => "sev-unscanned",
        Waiting => "sev-waiting",
        "waived" => "sev-waived",
        _ => "sev-note",
    };

    public static List<Finding> Parse(IEnumerable<Row> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var findings = new List<Finding>();
        foreach (var row in rows)
        {
            if (Times.Parse(row.Get("TimeGenerated")) is not { } when
                || (row.Text("Repo").Length == 0 && row.Text("Tool") != RunComplete))
            {
                continue;
            }

            findings.Add(new Finding(
                when,
                row.Text("Repo"),
                row.Text("Tool").ToLowerInvariant(),
                row.Text("Severity").ToLowerInvariant(),
                row.Text("State", "open").ToLowerInvariant(),
                row.Text("RuleId"),
                row.Text("CveId"),
                row.Text("Package"),
                Flag(row.Get("Fixable")),
                row.Text("Location"),
                row.Text("Summary"),
                row.Text("AlertUrl"),
                Times.Parse(row.Get("CreatedAt")),
                row.Text("RunUrl")));
        }

        return findings;
    }

    private static bool Flag(object? value) => value switch
    {
        bool b => b,
        string s => bool.TryParse(s, out var b) && b,
        _ => RowValues.Number(value) is { } n && n != 0,
    };

    /// <summary>The feed's rows: those of a run of <see cref="RunPrefix"/>'s workflow.</summary>
    private static List<Finding> Ours(IReadOnlyList<Finding> findings) =>
        [.. findings.Where(f => f.RunUrl.StartsWith(RunPrefix, StringComparison.Ordinal))];

    /// <summary>
    /// The newest run's closing row, or null. A run is its <c>RunUrl</c> and
    /// <c>TimeGenerated</c> together: a re-run attempt has its own URL, and
    /// its own time.
    /// </summary>
    private static Finding? LastComplete(IReadOnlyList<Finding> ours) =>
        ours.Where(f => f.Sentinel).MaxBy(f => f.When);

    /// <summary>The latest complete run's rows, its closing row left out.</summary>
    public static List<Finding> LatestRun(IReadOnlyList<Finding> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        var ours = Ours(findings);
        return LastComplete(ours) is { } done
            ? [.. ours.Where(f => !f.Sentinel && f.RunUrl == done.RunUrl && f.When == done.When)]
            : [];
    }

    public static SecurityView Build(IReadOnlyList<Finding> findings, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(findings);
        var ours = Ours(findings);
        var done = LastComplete(ours);
        var latest = LatestRun(findings);
        // A newer row than the complete run's is a run that never closed.
        var newest = ours.Where(f => !f.Sentinel).MaxBy(f => f.When);
        DateTimeOffset? unfinished = newest is not null && (done is null || newest.When > done.When) ? newest.When : null;
        var repos = latest
            .GroupBy(f => f.Repo, StringComparer.Ordinal)
            .Select(g => BuildRepo(g.Key, g))
            .OrderByDescending(r => r.Order)
            .ThenByDescending(r => r.ActionableCount("critical"))
            .ThenByDescending(r => r.ActionableCount("high"))
            .ThenByDescending(r => r.Actionable.Count)
            .ThenByDescending(r => r.WaitingCount("critical"))
            .ThenByDescending(r => r.WaitingCount("high"))
            .ThenByDescending(r => r.Waiting.Count)
            .ThenBy(r => r.Repo, StringComparer.Ordinal)
            .ToList();
        return new SecurityView(
            repos,
            done?.When,
            done?.RunUrl ?? "",
            done is not null && now - done.When > StaleAfter,
            unfinished);
    }

    private static RepoSecurity BuildRepo(string repo, IEnumerable<Finding> rows)
    {
        var all = rows.ToList();
        var mine = all.Where(f => !f.None && !f.Unscanned).ToList();
        var open = mine
            .Where(f => !f.Accepted)
            .OrderByDescending(f => f.Rank)
            .ThenByDescending(f => f.Fixable)
            .ThenBy(f => f.Tool, StringComparer.Ordinal)
            .ThenBy(f => f.Id, StringComparer.Ordinal)
            .ToList();
        var waivers = mine
            .Where(f => f.Accepted)
            .OrderBy(f => f.Location, StringComparer.Ordinal)
            .ThenBy(f => f.RuleId, StringComparer.Ordinal)
            .ToList();
        var byTool = open.GroupBy(f => f.Tool, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        return new RepoSecurity(repo, Apps.Find(repo) is { } app && app.Slug == repo ? app.Title : repo, open, waivers, byTool, all.Any(f => f.Unscanned));
    }

    /// <summary>
    /// Each target's latest <see cref="Profile"/> scan, failed ones first, then worst first. A line
    /// not from one of <see cref="ScanJobs"/>, that isn't JSON, isn't a
    /// <c>sectest</c> <c>scan_finished</c> event or names no target is skipped.
    /// </summary>
    public static List<DastScan> ParseScans(IEnumerable<Row> rows, string environment)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var jobs = ScanJobs(environment);
        var latest = new Dictionary<string, DastScan>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!jobs.Contains(row.Text("Job"))
                || Times.Parse(row.Get("TimeGenerated")) is not { } when
                || Scan(when, row.Text("Log_s")) is not { } scan)
            {
                continue;
            }

            if (scan.Profile == Profile && (!latest.TryGetValue(scan.Target, out var seen) || scan.When > seen.When))
            {
                latest[scan.Target] = scan;
            }
        }

        // A scan that didn't complete first: it needs action before any finding.
        return [.. latest.Values
            .OrderBy(s => s.Failed ? 0 : 1)
            .ThenBy(s => s.Worst == Clean ? RiskLevels.Count : IndexIn(RiskLevels, s.Worst))
            .ThenByDescending(s => s.Worst == Clean ? 0 : s.Count(s.Worst))
            .ThenBy(s => s.Title, StringComparer.Ordinal)];
    }

    private static DastScan? Scan(DateTimeOffset when, string line)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line.Trim());
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || Str(root, "source") != "sectest"
                || Str(root, "event") != "scan_finished"
                || Str(root, "target") is not { Length: > 0 } target)
            {
                return null;
            }

            var risks = new Dictionary<string, int>(StringComparer.Ordinal);
            if (root.TryGetProperty("risks", out var counts) && counts.ValueKind == JsonValueKind.Object)
            {
                foreach (var risk in counts.EnumerateObject())
                {
                    if (risk.Value.ValueKind == JsonValueKind.Number && risk.Value.TryGetInt32(out var n))
                    {
                        risks[risk.Name] = n;
                    }
                }
            }

            var app = Apps.All.FirstOrDefault(a => a.OwnsWorkload(target));
            return new DastScan(
                when,
                target,
                app?.Title ?? target,
                Str(root, "url") ?? "",
                Str(root, "profile") ?? "",
                Str(root, "mode") ?? "",
                Str(root, "status") is { Length: > 0 } status ? status : "unknown",
                risks,
                root.TryGetProperty("over_threshold", out var over) && over.ValueKind == JsonValueKind.True);
        }
    }

    private static string? Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
