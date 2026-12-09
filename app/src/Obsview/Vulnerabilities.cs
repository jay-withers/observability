using System.Text.Json;

namespace Obsview;

/// <summary>One row of <c>Vulnerabilities_CL</c>: a finding, a waiver, or a none/unscanned/run-complete marker.</summary>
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
    string RunUrl) : IFeedRow
{
    public DateTimeOffset RunAt => When;

    /// <summary>A waiver (a checkov skip): listed apart, never counted as open.</summary>
    public bool Accepted => State == "accepted";

    public bool None => Tool == "none";

    /// <summary>The repo's "code scanning and Dependabot both off" marker: never clean.</summary>
    public bool Unscanned => Tool == Vulnerabilities.Unscanned;

    /// <summary>The run's last row, which lands only if every row before it did.</summary>
    public bool Sentinel => Tool == Vulnerabilities.RunComplete;

    public string Id => CveId.Length > 0 ? CveId : RuleId;

    public int Rank => Vulnerabilities.Rank(Severity);

    /// <summary>The alert's URL, only when it is GitHub's: anything else is shown as text, not linked.</summary>
    public string? Link => Vulnerabilities.SafeLink(AlertUrl);

    public bool NoReason => Accepted && Summary is "" or Vulnerabilities.NoReason;

    /// <summary>A Trivy CVE with no upstream fix. It must name a CVE: secret and misconfiguration findings have no fix either but are to act on.</summary>
    public bool WaitingUpstream => Tool == "trivy" && CveId.Length > 0 && !Fixable && !Accepted;
}

/// <summary><paramref name="Unscanned"/>: both sources are off, so no findings means nothing was looked at, not clean.</summary>
public sealed record RepoSecurity(
    string Repo,
    string Title,
    IReadOnlyList<Finding> Open,
    IReadOnlyList<Finding> Waivers,
    IReadOnlyDictionary<string, int> ByTool,
    bool Unscanned = false)
{
    /// <summary>Computed on each read so a <c>with</c> copy follows <see cref="Open"/>; a repo has a few thousand findings at most.</summary>
    public IReadOnlyList<Finding> Actionable => [.. Open.Where(f => !f.WaitingUpstream)];

    public IReadOnlyList<Finding> Waiting => [.. Open.Where(f => f.WaitingUpstream)];

    public int ActionableCount(string severity) => Actionable.Count(f => f.Severity == severity);

    public int WaitingCount(string severity) => Waiting.Count(f => f.Severity == severity);

    public int Fixable => Open.Count(f => f.Fixable);

    public int Unreasoned => Waivers.Count(w => w.NoReason);

    /// <summary>Waivers never raise it.</summary>
    public string Worst => Actionable.Count > 0
        ? Actionable[0].Severity is { Length: > 0 } s ? s : "unknown"
        : Unscanned ? Vulnerabilities.Unscanned
        : Waiting.Count > 0 ? Vulnerabilities.Waiting : Vulnerabilities.Clean;

    public string Label => Worst switch
    {
        Vulnerabilities.Clean => "clean",
        Vulnerabilities.Unscanned => "not scanned",
        Vulnerabilities.Waiting => "waiting upstream",
        var w => $"worst {w}",
    };

    /// <summary>Actionable above unscanned (something to switch on) above only-waiting above clean.</summary>
    internal int Order => Actionable.Count > 0 ? Actionable[0].Rank + 3 : Unscanned ? 2 : Waiting.Count > 0 ? 1 : 0;
}

/// <summary><paramref name="Unfinished"/> is a newer run that never posted its closing row.</summary>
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

    public string Worst => Vulnerabilities.RiskLevels.FirstOrDefault(r => Count(r) > 0) ?? Vulnerabilities.Clean;
}

/// <summary>Only the newest run with a closing <c>run-complete</c> row counts, so a run that died part-way never passes for current. No GitHub token reaches this app.</summary>
public static class Vulnerabilities
{
    /// <summary>Worst first. A severity not listed ranks with <c>note</c>.</summary>
    public static readonly IReadOnlyList<string> Severities = ["critical", "high", "medium", "low", "note"];

    public static readonly IReadOnlyList<string> RiskLevels = ["High", "Medium", "Low", "Informational"];

    public const string Clean = "clean";

    public const string Unscanned = "unscanned";

    public const string Waiting = "waiting";

    public const string RunComplete = "run-complete";

    /// <summary>Rows from anywhere else (a hand post, a local run) are ignored.</summary>
    public const string RunPrefix = "https://github.com/jay-withers/observability/actions/runs/";

    public const string NoReason = "no reason given";

    /// <summary>A daily feed's run, stale once a run is missed, as check-heartbeats reads a daily check.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(36);

    /// <summary>A week: room for a few missed runs, after which the view is empty rather than old.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);

    /// <summary>The passive scan is weekly; two weeks shows the last one even when one run is late.</summary>
    public static readonly TimeSpan ZapWindow = TimeSpan.FromDays(14);

    /// <summary>The profile the tiles show: weekly and every app. Active scans are on demand and emailed.</summary>
    public const string Profile = "passive";

    /// <summary>Unioned with an empty datatable so a workspace without the table yet returns no rows, not an error.</summary>
    public const string Kql = """
        union isfuzzy=true Vulnerabilities_CL,
            (datatable(TimeGenerated: datetime, Repo: string, Tool: string, Severity: string, State: string,
                       RuleId: string, CveId: string, Package: string, Fixable: bool, Location: string,
                       Summary: string, AlertUrl: string, CreatedAt: datetime, RunUrl: string)[])
        | project TimeGenerated, Repo, Tool, Severity, State, RuleId, CveId, Package, Fixable,
            Location, Summary, AlertUrl, CreatedAt, RunUrl
        """;

    /// <summary>Container Apps names a job <c>caj-&lt;project&gt;-&lt;env&gt;-&lt;suffix&gt;</c>.</summary>
    public static IReadOnlyList<string> ScanJobs(string environment)
    {
        var prefix = Apps.Find("security-testing")!.Prefix;
        return [$"caj-{prefix}-{environment}-zap", $"caj-{prefix}-{environment}-zapfull"];
    }

    /// <summary>Only security-testing's own ZAP jobs: any other app could print a line that looks like one.</summary>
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

    /// <summary>Non-zero parts only, so it never reads "0 critical and 0 high".</summary>
    public static IReadOnlyList<string> CriticalHigh(int critical, int high) =>
        [.. new[] { (critical, "critical"), (high, "high") }.Where(p => p.Item1 > 0).Select(p => $"{p.Item1} {p.Item2}")];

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

    public static SecurityView Build(IReadOnlyList<Finding> findings, DateTimeOffset now)
    {
        var run = FeedRun.Latest(findings, now);
        var repos = run.Rows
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
        return new SecurityView(repos, run.Read, run.RunUrl, run.Stale, run.Unfinished);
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

    /// <summary>Failed scans first, then worst first.</summary>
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
