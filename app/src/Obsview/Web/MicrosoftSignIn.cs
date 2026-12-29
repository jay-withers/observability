using System.Buffers.Text;
using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Core;
using Microsoft.AspNetCore.WebUtilities;

namespace Obsview.Web;

/// <summary>Why nobody was signed in, for the login page to put into words.</summary>
public enum Refusal
{
    Cancelled,
    Expired,
    NotAllowed,
    Failed,
}

/// <summary>Microsoft sign-in's settings, checked. A bad one turns it off rather than stopping the app, so the passcode still works.</summary>
public sealed partial class MicrosoftConfig
{
    private const int MinKeyLength = 32;

    [GeneratedRegex("^https://[A-Za-z0-9.-]+(?::[0-9]+)?/?$")]
    private static partial Regex Origin();

    public required string ClientId { get; init; }

    public required string TenantId { get; init; }

    public required IReadOnlySet<string> Allowed { get; init; }

    public required string PublicUrl { get; init; }

    public required byte[] SessionKey { get; init; }

    public string Authority => $"https://login.microsoftonline.com/{TenantId}";

    public string RedirectUri => PublicUrl + MicrosoftSignIn.CallbackPath;

    /// <summary>Null when it is off. <paramref name="problem"/> names the setting at fault, if there is one.</summary>
    public static MicrosoftConfig? From(Settings settings, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(settings);
        problem = null;
        if (settings.MicrosoftClientId.Length == 0)
        {
            return null;
        }

        var clientId = ObjectId(settings.MicrosoftClientId);
        var tenantId = ObjectId(settings.MicrosoftTenantId);
        var allowed = settings.MicrosoftAllowedObjectIds
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(ObjectId)
            .ToHashSet(StringComparer.Ordinal);
        problem = clientId is null ? "MICROSOFT_CLIENT_ID"
            : tenantId is null ? "MICROSOFT_TENANT_ID"
            : allowed.Count == 0 || allowed.Contains(null) ? "MICROSOFT_ALLOWED_OBJECT_IDS"
            : !Origin().IsMatch(settings.PublicUrl) ? "PUBLIC_URL"
            : settings.SessionKey.Length < MinKeyLength ? "SESSION_KEY"
            : settings.AzureClientId.Length == 0 ? "AZURE_CLIENT_ID"
            : settings.Passcode.Length == 0 ? "APP_PASSCODE"
            : null;
        return problem is not null ? null : new MicrosoftConfig
        {
            ClientId = clientId!,
            TenantId = tenantId!,
            Allowed = allowed!,
            PublicUrl = settings.PublicUrl.TrimEnd('/'),
            SessionKey = Encoding.UTF8.GetBytes(settings.SessionKey),
        };
    }

    /// <summary>A GUID as Entra writes it, or null.</summary>
    internal static string? ObjectId(string? text) => Guid.TryParseExact(text, "D", out var id) ? id.ToString("D") : null;
}

/// <summary>Entra's token endpoint, where the app proves itself with its managed identity's token, so there is no client secret.</summary>
public sealed partial class EntraClient(Func<TokenCredential> credential, HttpMessageHandler handler, ILogger<EntraClient> logger) : IDisposable
{
    private readonly Lazy<TokenCredential> _credential = new(credential);

    private readonly HttpClient _http = new(handler) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 256 * 1024 };

    [GeneratedRegex("AADSTS[0-9]+")]
    private static partial Regex ErrorCode();

    /// <summary>The ID token's claims for the code Microsoft gave this browser, or null if it refused. Throws on an answer that makes no sense.</summary>
    public async Task<JsonElement?> RedeemAsync(MicrosoftConfig config, string code, string verifier, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);
        var identity = await _credential.Value.GetTokenAsync(new TokenRequestContext(["api://AzureADTokenExchange/.default"]), cancellationToken).ConfigureAwait(false);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = config.ClientId,
            ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
            ["client_assertion"] = identity.Token,
            ["redirect_uri"] = config.RedirectUri,
            ["code_verifier"] = verifier,
        });
        using var response = await _http.PostAsync(new Uri($"{config.Authority}/oauth2/v2.0/token"), form, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // The code alone: the description beside it can name the person.
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            LogRefused((int)response.StatusCode, ErrorCode().Match(body).Value);
            return null;
        }

        var answer = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken).ConfigureAwait(false);
        // Its signature needn't be checked: it came from Microsoft over TLS, not the browser (OIDC Core 3.1.3.7).
        var payload = answer.GetProperty("id_token").GetString()!.Split('.')[1];
        return JsonElement.Parse(Base64Url.DecodeFromChars(payload));
    }

    public void Dispose() => _http.Dispose();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Microsoft sign-in failed: the token endpoint answered {Status} {Code}")]
    private partial void LogRefused(int status, string code);
}

/// <summary>
/// Sign in with Microsoft beside the passcode: a port of appkit's Google sign-in, giving out
/// <see cref="Session"/>'s cookies.
/// </summary>
public sealed partial class MicrosoftSignIn(Settings settings, Session session, EntraClient entra, TimeProvider clock, ILogger<MicrosoftSignIn> logger) : IDisposable
{
    public const string StartPath = "/login/microsoft";

    /// <summary>Registered with Microsoft as part of the redirect URI, so changing it breaks sign-in.</summary>
    public const string CallbackPath = "/login/microsoft/callback";

    private const string FlowCookie = "__Host-microsoft-flow";
    private const int FlowSeconds = 600;
    private const int MaxExchanges = 4;
    private static readonly TimeSpan ExchangeTimeout = TimeSpan.FromSeconds(10);

    private readonly MicrosoftConfig? _config = MicrosoftConfig.From(settings, out _);
    private readonly SemaphoreSlim _exchanges = new(MaxExchanges);

    /// <summary>
    /// Null when it is off. Absolute, as the app also answers on its azurecontainerapps.io address,
    /// where the flow's cookie would never reach the callback.
    /// </summary>
    public string? StartUrl => _config is null ? null : _config.PublicUrl + StartPath;

    /// <summary>Where to send the browser, having set the flow's cookie, or null when it is off.</summary>
    public string? Start(HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (_config is null)
        {
            return null;
        }

        var (state, nonce, verifier) = (Random(), Random(), Random());
        var flow = string.Create(CultureInfo.InvariantCulture, $"{clock.GetUtcNow().ToUnixTimeSeconds()}.{state}.{nonce}.{verifier}");
        response.Cookies.Append(FlowCookie, $"{flow}.{Sign(flow, _config)}", FlowOptions(TimeSpan.FromSeconds(FlowSeconds)));
        return QueryHelpers.AddQueryString($"{_config.Authority}/oauth2/v2.0/authorize", new Dictionary<string, string?>
        {
            ["client_id"] = _config.ClientId,
            ["redirect_uri"] = _config.RedirectUri,
            ["response_type"] = "code",
            ["response_mode"] = "query",
            // `profile` brings the object ID.
            ["scope"] = "openid profile",
            ["state"] = state,
            ["nonce"] = nonce,
            ["code_challenge"] = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
            ["code_challenge_method"] = "S256",
            // Else a refused person is sent straight back with the same account.
            ["prompt"] = "select_account",
        });
    }

    /// <summary>Microsoft's callback: sets the session cookie and returns null, or says why not.</summary>
    public async Task<Refusal?> FinishAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.Cookies.Delete(FlowCookie, FlowOptions(null));
        if (_config is null)
        {
            return Refusal.Failed;
        }

        var query = context.Request.Query;
        if (OpenFlow(context.Request.Cookies[FlowCookie] ?? "", query["state"].ToString(), _config) is not var (nonce, verifier))
        {
            return Refusal.Expired;
        }

        if (query["error"] == "access_denied")
        {
            return Refusal.Cancelled;
        }

        if (query["code"].ToString() is not { Length: > 0 } code || query.ContainsKey("error"))
        {
            LogNoCode();
            return Refusal.Failed;
        }

        // One flow cookie can be replayed with any number of made-up codes.
        if (!await _exchanges.WaitAsync(0).ConfigureAwait(false))
        {
            LogBusy();
            return Refusal.Failed;
        }

        try
        {
            using var timeout = new CancellationTokenSource(ExchangeTimeout, clock);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, context.RequestAborted);
            if (await entra.RedeemAsync(_config, code, verifier, either.Token).ConfigureAwait(false) is not { } claims || !MeantForUs(claims, nonce, _config))
            {
                return Refusal.Failed;
            }

            // The object ID only: Microsoft documents emails and user names as unsafe to authorise by.
            if (MicrosoftConfig.ObjectId(Text(claims, "oid")) is not { } person || !_config.Allowed.Contains(person))
            {
                LogNotAllowed();
                return Refusal.NotAllowed;
            }

            session.SetCookie(context.Response, session.IssueFor(person));
            return null;
        }
        catch (Exception exc)
        {
            // The type alone: the message may carry what Microsoft or the identity endpoint sent.
            LogNoAnswer(exc.GetType().Name);
            return Refusal.Failed;
        }
        finally
        {
            _exchanges.Release();
        }
    }

    public void Dispose() => _exchanges.Dispose();

    private static string Random() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>Not strict: the callback is a navigation from Microsoft's site.</summary>
    private static CookieOptions FlowOptions(TimeSpan? maxAge) => new() { MaxAge = maxAge, HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/" };

    /// <summary>Not the passcode's key: anyone can fetch this cookie and guess offline at a key made from a passcode.</summary>
    private static string Sign(string flow, MicrosoftConfig config) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(config.SessionKey, Encoding.UTF8.GetBytes($"flow.{flow}")));

    /// <summary>The nonce and PKCE verifier this browser started with, if <paramref name="state"/> is its own.</summary>
    private (string Nonce, string Verifier)? OpenFlow(string cookie, string state, MicrosoftConfig config)
    {
        var dot = cookie.LastIndexOf('.');
        if (dot < 0 || !Session.Same(cookie[(dot + 1)..], Sign(cookie[..dot], config)))
        {
            return null;
        }

        // Signed, so the shape is ours.
        var parts = cookie[..dot].Split('.');
        var age = clock.GetUtcNow().ToUnixTimeSeconds() - long.Parse(parts[0], CultureInfo.InvariantCulture);
        return Session.Same(state, parts[1]) && age is >= -Session.ClockSkewSeconds and < FlowSeconds ? (parts[2], parts[3]) : null;
    }

    private bool MeantForUs(JsonElement claims, string nonce, MicrosoftConfig config)
    {
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var current = claims.TryGetProperty("exp", out var exp) && exp.ValueKind == JsonValueKind.Number
            && exp.TryGetInt64(out var expires) && now - Session.ClockSkewSeconds < expires;
        var wrong = new (string Name, bool Passed)[]
        {
            ("iss", Text(claims, "iss") == $"{config.Authority}/v2.0"),
            ("tid", Text(claims, "tid") == config.TenantId),
            ("aud", Text(claims, "aud") == config.ClientId),
            ("exp", current),
            ("nonce", Text(claims, "nonce") == nonce),
        }.Where(check => !check.Passed).Select(check => check.Name).ToList();
        if (wrong.Count > 0)
        {
            LogWrongClaims(string.Join(", ", wrong));
        }

        return wrong.Count == 0;
    }

    private static string? Text(JsonElement claims, string name) =>
        claims.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Microsoft sign-in failed: Microsoft sent back no code")]
    private partial void LogNoCode();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Microsoft sign-in refused: too many at once")]
    private partial void LogBusy();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Microsoft sign-in refused: not on the list")]
    private partial void LogNotAllowed();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Microsoft sign-in failed: wrong {Claims} in the ID token")]
    private partial void LogWrongClaims(string claims);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Microsoft sign-in failed: no usable answer: {Kind}")]
    private partial void LogNoAnswer(string kind);
}
