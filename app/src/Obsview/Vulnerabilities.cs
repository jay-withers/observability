using System.Text.Json;

namespace Obsview;

/// <summary>One row of <c>Vulnerabilities_CL</c>: a finding, an accepted waiver, or a repo's <c>none</c> row.</summary>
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

    /// <summary>What to call it: the CVE or advisory when there is one, else the rule.</summary>
    public string Id => CveId.Length > 0 ? CveId : RuleId;

    public int Rank => Vulnerabilities.Rank(Severity);

    /// <summary>The alert's URL, only when it is GitHub's: anything else is shown as text, not linked.</summary>
    public string? Link => Vulnerabilities.SafeLink(AlertUrl);

    public bool NoReason => Accepted && Summary is "" or Vulnerabilities.NoReason;
}

/// <summary>One repo's findings from the latest run: open ones worst first, and its waivers apart.</summary>
public sealed record RepoSecurity(
    string Repo,
    string Title,
    IReadOnlyList<Finding> Open,
    IReadOnlyList<Finding> Waivers,
    IReadOnlyDictionary<string, int> BySeverity,
    IReadOnlyDictionary<string, int> ByTool)
{
    public int Count(string severity) => BySeverity.GetValueOrDefault(severity);

    public int Fixable => Open.Count(f => f.Fixable);

    public int Unreasoned => Waivers.Count(w => w.NoReason);

    /// <summary>The worst open severity, or <c>clean</c>. Waivers never raise it.</summary>
    public string Worst => Open.Count == 0 ? Vulnerabilities.Clean : Open[0].Severity is { Length: > 0 } s ? s : "unknown";
}

/// <summary>The latest feed run's findings, every repo worst first, and whether that run is stale.</summary>
public sealed record SecurityView(IReadOnlyList<RepoSecurity> Repos, DateTimeOffset? Read, string RunUrl, bool Stale)
{
    public int Critical => Repos.Sum(r => r.Count("critical"));

    public int High => Repos.Sum(r => r.Count("high"));

    public int Fixable => Repos.Sum(r => r.Fixable);

    public int Waivers => Repos.Sum(r => r.Waivers.Count);

    public RepoSecurity? Find(string repo) => Repos.FirstOrDefault(r => r.Repo == repo);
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

    /// <summary>The highest risk level with an alert, or <c>clean</c>.</summary>
    public string Worst => Vulnerabilities.RiskLevels.FirstOrDefault(r => Count(r) > 0) ?? Vulnerabilities.Clean;
}

/// <summary>
/// The Security view, from <c>Vulnerabilities_CL</c> and security-testing's
/// scan log lines. <c>schedule-vulnerabilities</c> posts the whole estate's
/// findings once a day under one <c>RunUrl</c>: open code scanning (Trivy,
/// CodeQL) and Dependabot alerts, each repo's accepted checkov skips, and a
/// <c>none</c> row for a repo with nothing, so clean reads apart from unread.
/// <b>The latest run's rows, estate-wide, are "now"</b>: one run, picked as
/// the newest row's, and every older row ignored, so a fixed alert or an
/// archived repo drops out on the next run. That run is stale after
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

    public const string Kql = """
        Vulnerabilities_CL
        | project TimeGenerated, Repo, Tool, Severity, State, RuleId, CveId, Package, Fixable,
            Location, Summary, AlertUrl, CreatedAt, RunUrl
        """;

    /// <summary>
    /// security-testing's <c>scan_finished</c> lines, one JSON object per
    /// line on stdout. Read through a fuzzy union with an empty datatable, as
    /// the errors query is, so a workspace with no console logs yet answers
    /// with no rows. The JSON is parsed in C#.
    /// </summary>
    public const string ZapKql = """
        union isfuzzy=true ContainerAppConsoleLogs_CL,
            (datatable(TimeGenerated: datetime, Log_s: string)[])
        | where Log_s has "scan_finished"
        | project TimeGenerated, Log_s
        """;

    public static int Rank(string severity)
    {
        var i = IndexIn(Severities, severity);
        return i < 0 ? 0 : Severities.Count - 1 - i;
    }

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
        "waived" => "sev-waived",
        _ => "sev-note",
    };

    public static List<Finding> Parse(IEnumerable<Row> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var findings = new List<Finding>();
        foreach (var row in rows)
        {
            if (Times.Parse(row.Get("TimeGenerated")) is not { } when || row.Text("Repo").Length == 0)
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

    /// <summary>
    /// The latest run's rows: the newest row's <c>RunUrl</c>, or, with none
    /// (a run posted by hand), its <c>TimeGenerated</c>, which every row of a
    /// run shares.
    /// </summary>
    public static List<Finding> LatestRun(IReadOnlyList<Finding> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        if (findings.Count == 0)
        {
            return [];
        }

        var newest = findings.MaxBy(f => f.When)!;
        return newest.RunUrl.Length > 0
            ? [.. findings.Where(f => f.RunUrl == newest.RunUrl)]
            : [.. findings.Where(f => f.RunUrl.Length == 0 && f.When == newest.When)];
    }

    public static SecurityView Build(IReadOnlyList<Finding> findings, DateTimeOffset now)
    {
        var latest = LatestRun(findings);
        DateTimeOffset? read = latest.Count == 0 ? null : latest.Max(f => f.When);
        var repos = latest
            .GroupBy(f => f.Repo, StringComparer.Ordinal)
            .Select(g => BuildRepo(g.Key, g))
            .OrderByDescending(r => r.Open.Count == 0 ? -1 : r.Open[0].Rank)
            .ThenByDescending(r => r.Count("critical"))
            .ThenByDescending(r => r.Count("high"))
            .ThenByDescending(r => r.Open.Count)
            .ThenBy(r => r.Repo, StringComparer.Ordinal)
            .ToList();
        return new SecurityView(
            repos,
            read,
            latest.Count == 0 ? "" : latest[0].RunUrl,
            read is { } at && now - at > StaleAfter);
    }

    private static RepoSecurity BuildRepo(string repo, IEnumerable<Finding> rows)
    {
        var mine = rows.Where(f => !f.None).ToList();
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
        var bySeverity = open.GroupBy(f => f.Severity, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var byTool = open.GroupBy(f => f.Tool, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        return new RepoSecurity(repo, Apps.Find(repo) is { } app && app.Slug == repo ? app.Title : repo, open, waivers, bySeverity, byTool);
    }

    /// <summary>
    /// Each target's latest <see cref="Profile"/> scan, worst first. A line
    /// that isn't JSON, isn't a <c>sectest</c> <c>scan_finished</c> event or
    /// names no target is skipped.
    /// </summary>
    public static List<DastScan> ParseScans(IEnumerable<Row> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var latest = new Dictionary<string, DastScan>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (Times.Parse(row.Get("TimeGenerated")) is not { } when || Scan(when, row.Text("Log_s")) is not { } scan)
            {
                continue;
            }

            if (scan.Profile == Profile && (!latest.TryGetValue(scan.Target, out var seen) || scan.When > seen.When))
            {
                latest[scan.Target] = scan;
            }
        }

        return [.. latest.Values
            .OrderBy(s => s.Worst == Clean ? RiskLevels.Count : IndexIn(RiskLevels, s.Worst))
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
