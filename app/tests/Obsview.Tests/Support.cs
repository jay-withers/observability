using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Obsview.Web;

namespace Obsview.Tests;

/// <summary>Rows as the SDK gives them, written compactly.</summary>
internal static class R
{
    public static Row Of(params (string Key, object? Value)[] values)
    {
        var row = new Row();
        foreach (var (key, value) in values)
        {
            row[key] = value;
        }

        return row;
    }

    public static DateTimeOffset At(string iso) => Times.Parse(iso) ?? throw new ArgumentException(iso);

    public static DateOnly Day(string iso) => DateOnly.Parse(iso, System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>A source the tests control: fixed rows per table, a failing table, and a record of what ran.</summary>
internal sealed class FakeSource : ILogsSource
{
    private readonly object _gate = new();

    public Func<string, TimeSpan, IReadOnlyList<Row>> Rows { get; set; } = (_, _) => [];

    /// <summary>Queries whose KQL contains any of these fail.</summary>
    public HashSet<string> Failing { get; } = [];

    public bool FailAll { get; set; }

    public List<(string Kql, TimeSpan Window)> Calls { get; } = [];

    public Task<IReadOnlyList<Row>> QueryAsync(string kql, TimeSpan timespan, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Calls.Add((kql, timespan));
        }

        if (FailAll || Failing.Any(kql.Contains))
        {
            throw new QueryFailedException("Log Analytics query failed: boom");
        }

        return Task.FromResult(Rows(kql, timespan));
    }
}

/// <summary>
/// The app, hosted in memory: demo data unless a source is given, a known
/// passcode, and a fixed clock when one is given. Clients speak https, as the
/// cookies are Secure.
/// </summary>
internal sealed class TestApp : WebApplicationFactory<Program>
{
    public const string Passcode = "sesame";

    public Settings Settings { get; init; } = new() { Passcode = Passcode };

    /// <summary>Keep the app's own settings, read from the environment as in production, rather than <see cref="Settings"/>.</summary>
    public bool RealSettings { get; init; }

    public ILogsSource? Source { get; init; }

    public TimeProvider? Clock { get; init; }

    public FakeEntra? Entra { get; init; }

    /// <summary>Run the start-up cache warm-up, which otherwise adds its queries to a test's record.</summary>
    public bool Warm { get; init; }

    /// <summary>Keeps every log line at every level; without it only errors are logged.</summary>
    public CapturedLogs? Logs { get; init; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureLogging(logging =>
        {
            logging.SetMinimumLevel(Logs is null ? LogLevel.Error : LogLevel.Trace);
            if (Logs is not null)
            {
                logging.AddProvider(Logs);
            }
        });
        builder.ConfigureTestServices(services =>
        {
            if (!RealSettings)
            {
                services.RemoveAll<Settings>();
                services.AddSingleton(Settings);
            }
            if (Source is not null)
            {
                services.RemoveAll<ILogsSource>();
                services.AddSingleton(Source);
            }

            if (!Warm)
            {
                foreach (var warmer in services.Where(d => d.ImplementationType == typeof(Warmer)).ToList())
                {
                    services.Remove(warmer);
                }
            }

            if (Entra is not null)
            {
                services.RemoveAll<EntraClient>();
                services.AddSingleton(provider => Entra.Client(provider.GetRequiredService<ILogger<EntraClient>>()));
            }

            if (Clock is not null)
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(Clock);
            }
        });
    }

    public HttpClient Browser() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://testserver"),
        AllowAutoRedirect = false,
        HandleCookies = true,
    });

    /// <summary>A client signed in through the form, as a browser would be.</summary>
    public async Task<HttpClient> SignedIn()
    {
        var client = Browser();
        using var response = await LogIn(client, Passcode);
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        return client;
    }

    public static async Task<HttpResponseMessage> LogIn(HttpClient client, string passcode, IDictionary<string, string>? headers = null)
    {
        var token = Csrf.TokenIn(await client.GetStringAsync(new Uri("/login", UriKind.Relative)));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/login")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["passcode"] = passcode, ["csrf_token"] = token }),
        };
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return await client.SendAsync(request);
    }
}

internal static class Clocks
{
    public static FakeTimeProvider At(string iso) => new(R.At(iso));
}

/// <summary>Every log line, its values, exception and scopes, as text a test can search.</summary>
internal sealed class CapturedLogs : ILoggerProvider
{
    private readonly List<string> _lines = [];

    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (_lines)
            {
                return [.. _lines];
            }
        }
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private void Add(string line)
    {
        lock (_lines)
        {
            _lines.Add(line);
        }
    }

    private static string Values(object? state) => state is IEnumerable<KeyValuePair<string, object?>> pairs
        ? string.Join(' ', pairs.Select(p => $"{p.Key}={p.Value}"))
        : state?.ToString() ?? "";

    private sealed class Logger(CapturedLogs logs, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            logs.Add($"{category} scope: {Values(state)}");
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            logs.Add($"{category} {logLevel}: {formatter(state, exception)} {Values(state)} {exception}");
    }
}
