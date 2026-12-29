using System.Text.RegularExpressions;

namespace Obsview;

public sealed record ErrorLine(DateTimeOffset When, string Workload, string Message);

public sealed class ErrorGroup(string workload, string signature, string sample, int count, DateTimeOffset first, DateTimeOffset last)
{
    public string Workload { get; } = workload;

    public string Signature { get; } = signature;

    public string Sample { get; set; } = sample;

    public int Count { get; set; } = count;

    public DateTimeOffset First { get; set; } = first;

    public DateTimeOffset Last { get; set; } = last;
}

/// <summary>
/// Grouping is done here, not in KQL, so the rule for "the same error" is tested. Lines are
/// capped per workload so one crash loop can't crowd every other app out.
/// </summary>
public static partial class Errors
{
    /// <summary>Written into the KQL as a literal; a test keeps the two in step.</summary>
    public const int PerWorkload = 300;

    public const string Kql = """
        let lines = union isfuzzy=true ContainerAppConsoleLogs_CL,
            (datatable(TimeGenerated: datetime, ContainerAppName_s: string, Log_s: string)[])
        | extend Workload = coalesce(column_ifexists("ContainerJobName_s", ""), ContainerAppName_s)
        | where isnotempty(Workload)
        | where Log_s has_cs "ERROR" or Log_s has_cs "CRITICAL"
            or Log_s matches regex @'HTTP/[0-9.]+" 5[0-9][0-9]';
        lines
        | summarize Total = count() by Workload
        | join kind=inner (
            lines
            | sort by Workload asc, TimeGenerated desc
            | extend Rank = row_number(1, prev(Workload) != Workload)
            | where Rank <= 300
          ) on Workload
        | project TimeGenerated, Workload, Log_s, Total
        """;

    [GeneratedRegex(@"\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b", RegexOptions.IgnoreCase)]
    private static partial Regex Uuid();

    [GeneratedRegex(@"\b(?=[0-9a-f]*\d)[0-9a-f]{8,}\b", RegexOptions.IgnoreCase)]
    private static partial Regex Hex();

    // ASCII digits only, as Python's \d over the masked lines in practice reads.
    [GeneratedRegex(@"[0-9]+")]
    private static partial Regex Digits();

    [GeneratedRegex("'[^']*'|\"[^\"]*\"")]
    private static partial Regex Quoted();

    [GeneratedRegex(@"^\s*\[?\d{4}-\d\d-\d\d[T ][\d:.,]+Z?\]?\s*")]
    private static partial Regex Stamp();

    /// <summary>Access-log lines are grouped by method, path and status only.</summary>
    [GeneratedRegex("\"(?<method>[A-Z]+) (?<path>[^ ?\"]*)[^\"]*\" (?<status>5\\d\\d)")]
    private static partial Regex Access();

    /// <summary>
    /// A query string, up to the space or quote that ends it, but not the punctuation or closing
    /// bracket of the text around it, or a dumped entry's escaped quote.
    /// </summary>
    [GeneratedRegex("""\?[\w.~%+&;\[\]-]+=(?:(?:[^\s"'<>\\]|\\(?!["']))*[^\s"'<>\\)\].,:;])?""")]
    private static partial Regex Query();

    /// <summary>A sign-in's field and value: <c>code=…</c>, <c>'code': '…'</c> or <c>('code', '…')</c>.</summary>
    [GeneratedRegex("""
        (?<name>(?:(?<=\\u0026)|(?<![\w-]))
          (?:(?<maybe>code|state)|client_secret|client_assertion|code_verifier|id_token|access_token|refresh_token)
          (?:(?<quoted>\\*["'])\s*[:,=]|\s*(?<colon>:)|\s*=)\s*b?(?:\\*["'])?)
        (?<value>[\w.~%+/=*!$-]+)
        """, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex SignInField();

    /// <summary>Rounded up to five minutes so the cache key holds still between loads.</summary>
    public static TimeSpan Window(DateTimeOffset since, DateTimeOffset now)
    {
        const double step = 300;
        var seconds = (now - since).TotalSeconds;
        return TimeSpan.FromSeconds(Math.Ceiling(seconds / step) * step);
    }

    /// <summary>UUIDs first, so their hex segments aren't masked piecemeal.</summary>
    private static string MaskIds(string text) =>
        Digits().Replace(Hex().Replace(Uuid().Replace(text, "…"), "…"), "N");

    private static string MaskSignIn(string text)
    {
        var quoted = SignInField().Matches(text).Where(f => f.Groups["quoted"].Success)
            .Select(f => f.Groups["maybe"].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var both = quoted.Contains("code") && quoted.Contains("state");
        return SignInField().Replace(text, f => IsSecret(f, text, both) ? f.Groups["name"].Value + "…" : f.Value);
    }

    /// <summary>"code" and "state" are ordinary words too, so theirs must look like a sign-in's.</summary>
    private static bool IsSecret(Match field, string text, bool both)
    {
        const int Long = 20;
        var value = field.Groups["value"].Value;
        var before = text.AsSpan(0, field.Index);
        var after = text.AsSpan(field.Index + field.Length);
        var inForm = before.EndsWith("&") || before.EndsWith("&amp;") || before.EndsWith("\\u0026")
            || after.StartsWith("&") || after.StartsWith("\\u0026");
        var random = value.Any(char.IsAsciiDigit) && value.Any(char.IsAsciiLetter);
        if (random && value.Length >= Long)
        {
            return true;
        }

        return field.Groups["maybe"].Success
            ? (inForm && !value.All(char.IsAsciiDigit)) || (random && both && field.Groups["quoted"].Success)
            : !field.Groups["colon"].Success;
    }

    public static Dictionary<string, int> Totals(IEnumerable<Row> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var totals = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var workload = row.Text("Workload");
            totals[workload] = RowValues.Number(row.Get("Total")) is { } total
                ? (int)total
                : totals.GetValueOrDefault(workload) + 1;
        }

        return totals;
    }

    public static List<ErrorLine> Parse(IEnumerable<Row> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var lines = new List<ErrorLine>();
        foreach (var row in rows)
        {
            if (Times.Parse(row.Get("TimeGenerated")) is not { } when)
            {
                continue;
            }

            // A sign-in callback's query string carries the code and state, whichever app logged it.
            var message = MaskSignIn(Query().Replace(row.Text("Log_s"), ""));
            lines.Add(new ErrorLine(when, row.Text("Workload"), message.Trim()));
        }

        return lines;
    }

    /// <summary>What makes two lines the same error: the first line, masked.</summary>
    public static string Signature(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var first = message.Length > 0 ? message.Split('\n')[0].TrimEnd('\r') : "";
        first = Stamp().Replace(first, "", 1);
        var access = Access().Match(first);
        if (access.Success)
        {
            return $"{access.Groups["method"].Value} {MaskIds(access.Groups["path"].Value)} → {access.Groups["status"].Value}";
        }

        var masked = MaskIds(Quoted().Replace(first, "…"));
        return masked.Length > 200 ? masked[..200] : masked;
    }

    public static List<ErrorGroup> Group(IEnumerable<ErrorLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var groups = new Dictionary<(string, string), ErrorGroup>();
        foreach (var line in lines)
        {
            var signature = Signature(line.Message);
            var sample = line.Message.Length > 300 ? line.Message[..300] : line.Message;
            if (!groups.TryGetValue((line.Workload, signature), out var group))
            {
                groups[(line.Workload, signature)] = new ErrorGroup(line.Workload, signature, sample, 1, line.When, line.When);
                continue;
            }

            group.Count++;
            if (line.When > group.Last)
            {
                group.Last = line.When;
                group.Sample = sample;
            }

            if (line.When < group.First)
            {
                group.First = line.When;
            }
        }

        return [.. groups.Values.OrderByDescending(g => g.Last)];
    }
}
