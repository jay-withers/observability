using System.Text.Json;
using System.Text.Json.Serialization;

namespace Obsview.Web;

public sealed record Result(IReadOnlyList<Row>? Rows, QueryFailedException? Failure)
{
    public bool Failed => Failure is not null;
}

/// <summary>One set of queries and windows for every page, so they all read the same cache entries.</summary>
public sealed partial class Queries(ILogsSource source, Settings settings, ILogger<Queries> logger)
{
    public static readonly IReadOnlyList<int> Ranges = [1, 3, 5, 7, 30, 60, 90];

    public const int DefaultRange = 7;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Read as text, so <c>?days=30d</c> falls back to the default: it is a bookmark, not an API.</summary>
    public static int Range(string? raw) =>
        int.TryParse(raw, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var days) && Ranges.Contains(days)
            ? days
            : DefaultRange;

    /// <summary>The smoke test calls /readyz once with no retry, so it reuses the warm-up's cached deploy query.</summary>
    public (string Kql, TimeSpan Window) ReadyQuery() =>
        (Deployments.Kql(settings.Environment), Deployments.Window(DefaultRange));

    public Dictionary<string, (string Kql, TimeSpan Window)> AppQueries(int span, DateTimeOffset now)
    {
        var env = settings.Environment;
        return new Dictionary<string, (string, TimeSpan)>(StringComparer.Ordinal)
        {
            ["deploys"] = (Deployments.Kql(env), Deployments.Window(span)),
            ["ops"] = (Ops.Kql(env), Ops.Window(span)),
            ["failed"] = (Ops.FailedRunsKql, TimeSpan.FromDays(span)),
            ["costs"] = (Costs.Kql, Costs.Window(span)),
            ["errors"] = (Errors.Kql, Errors.Window(Deployments.RangeStart(span, now), now)),
        };
    }

    public Dictionary<string, (string Kql, TimeSpan Window)> IndexQueries(int span, DateTimeOffset now)
    {
        var specs = AppQueries(span, now);
        specs.Remove("failed");
        return specs;
    }

    /// <summary>The fixed SLO window whatever the range.</summary>
    public static Dictionary<string, (string Kql, TimeSpan Window)> SloQueries() => new(StringComparer.Ordinal)
    {
        ["http"] = (Slo.HttpKql, Slo.Window),
        ["jobs"] = (Slo.JobsKql, Slo.Window),
    };

    public Dictionary<string, (string Kql, TimeSpan Window)> SecurityQueries() => new(StringComparer.Ordinal)
    {
        ["vulns"] = (Vulnerabilities.Kql, Vulnerabilities.Window),
        ["dast"] = (Vulnerabilities.ZapKql(settings.Environment), Vulnerabilities.ZapWindow),
    };

    public Dictionary<string, (string Kql, TimeSpan Window)> DeliveryQueries(int span) => new(StringComparer.Ordinal)
    {
        ["delivery"] = (Delivery.Kql, Delivery.Window),
        ["deploys"] = (Deployments.Kql(settings.Environment), Deployments.Window(span)),
        ["vulns"] = SecurityQueries()["vulns"],
    };

    public Dictionary<string, (string Kql, TimeSpan Window)> HomeQueries(int span, DateTimeOffset now)
    {
        var specs = IndexQueries(span, now);
        foreach (var (key, spec) in SloQueries())
        {
            specs[key] = spec;
        }

        foreach (var (key, spec) in DeliveryQueries(span))
        {
            specs[key] = spec;
        }

        return specs;
    }

    public Dictionary<string, (string Kql, TimeSpan Window)> SloPageQueries(int span)
    {
        var specs = SloQueries();
        specs["deploys"] = (Deployments.Kql(settings.Environment), Deployments.Window(span));
        return specs;
    }

    /// <summary>All at once, so a cold page waits for the slowest rather than the sum.</summary>
    public async Task<Dictionary<string, Result>> GatherAsync(IReadOnlyDictionary<string, (string Kql, TimeSpan Window)> specs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(specs);
        var jobs = specs.ToDictionary(kv => kv.Key, kv => RunAsync(kv.Value.Kql, kv.Value.Window, cancellationToken));
        await Task.WhenAll(jobs.Values).ConfigureAwait(false);
        return jobs.ToDictionary(kv => kv.Key, kv => kv.Value.Result);
    }

    private async Task<Result> RunAsync(string kql, TimeSpan window, CancellationToken cancellationToken)
    {
        try
        {
            return new Result(await source.QueryAsync(kql, window, cancellationToken).ConfigureAwait(false), null);
        }
        catch (QueryFailedException exc)
        {
            return new Result(null, exc);
        }
    }

    /// <summary>Null (logged) if it failed: its card says so and the rest of the page renders.</summary>
    public IReadOnlyList<Row>? Ok(Result result, string what)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Failure is { } failure)
        {
            LogSecondaryFailed(what, failure.Message);
            return null;
        }

        return result.Rows;
    }

    public Dictionary<string, (string Kql, TimeSpan Window)> WarmQueries(int span, DateTimeOffset now)
    {
        var specs = HomeQueries(span, now);
        foreach (var (key, spec) in SecurityQueries())
        {
            specs[key] = spec;
        }

        return specs;
    }

    public async Task WarmAsync(CancellationToken cancellationToken = default)
    {
        var got = await GatherAsync(WarmQueries(DefaultRange, DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);
        foreach (var (key, result) in got)
        {
            if (result.Failed)
            {
                LogWarmFailed(key);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{What} query failed; rendering without it: {Reason}")]
    private partial void LogSecondaryFailed(string what, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "cache warm-up of {Key} failed; the first page load will retry")]
    private partial void LogWarmFailed(string key);
}

/// <summary>In the background: a slow workspace must not hold up the first probe.</summary>
public sealed class Warmer(Queries queries, Settings settings) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        settings.UseDemo ? Task.CompletedTask : queries.WarmAsync(stoppingToken);
}
