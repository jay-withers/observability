namespace Obsview;

/// <summary>A row of a daily feed that posts a full snapshot each run, closed by a <c>run-complete</c> row.</summary>
public interface IFeedRow
{
    /// <summary>The run's time, the same on each of its rows.</summary>
    DateTimeOffset RunAt { get; }

    string RunUrl { get; }

    /// <summary>The run's last row, which lands only if every row before it did.</summary>
    bool Sentinel { get; }
}

/// <summary>
/// A feed's latest complete run: its rows, when it ran (null when there is
/// none, which is no data, not nothing found) and whether it is stale.
/// <paramref name="Unfinished"/> is the time of a newer run that never posted
/// its closing row, if there is one.
/// </summary>
public sealed record FeedRun<T>(IReadOnlyList<T> Rows, DateTimeOffset? Read, string RunUrl, bool Stale, DateTimeOffset? Unfinished)
    where T : IFeedRow;

public static class FeedRun
{
    /// <summary>
    /// The newest run with a closing row, among this repo's own
    /// (<see cref="Vulnerabilities.RunPrefix"/>). A run is its <c>RunUrl</c>
    /// and time together: a re-run attempt has its own URL, and its own time.
    /// </summary>
    public static FeedRun<T> Latest<T>(IReadOnlyList<T> rows, DateTimeOffset now)
        where T : IFeedRow
    {
        ArgumentNullException.ThrowIfNull(rows);
        var ours = rows.Where(r => r.RunUrl.StartsWith(Vulnerabilities.RunPrefix, StringComparison.Ordinal)).ToList();
        var done = ours.Where(r => r.Sentinel).MaxBy(r => r.RunAt);
        // A newer row than the complete run's is a run that never closed.
        var newest = ours.Where(r => !r.Sentinel).MaxBy(r => r.RunAt);
        DateTimeOffset? unfinished = newest is not null && (done is null || newest.RunAt > done.RunAt) ? newest.RunAt : null;
        return new FeedRun<T>(
            done is null ? [] : [.. ours.Where(r => !r.Sentinel && r.RunUrl == done.RunUrl && r.RunAt == done.RunAt)],
            done?.RunAt,
            done?.RunUrl ?? "",
            done is not null && now - done.RunAt > Vulnerabilities.StaleAfter,
            unfinished);
    }
}
