using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Obsview.Web;

namespace Obsview.Tests;

public sealed class MicrosoftSignInTests
{
    private const string Start = "/login/microsoft";
    private const string Callback = "/login/microsoft/callback";
    private const string Button = "Sign in with Microsoft";

    private static TestApp App(FakeEntra entra, Settings? settings = null, TimeProvider? clock = null, CapturedLogs? logs = null) =>
        new() { Entra = entra, Settings = settings ?? FakeEntra.Settings, Clock = clock, Logs = logs };

    /// <summary>What the start sends to Microsoft, by parameter.</summary>
    private static async Task<Dictionary<string, string>> Begin(HttpClient browser, FakeEntra entra)
    {
        using var response = await RoutesTests.Get(browser, Start);
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        var query = QueryHelpers.ParseQuery(response.Headers.Location!.Query).ToDictionary(q => q.Key, q => q.Value.ToString());
        entra.Claims["nonce"] = query["nonce"];
        return query;
    }

    private static Task<HttpResponseMessage> Return(HttpClient browser, string state, string rest = "&code=" + FakeEntra.Code) =>
        RoutesTests.Get(browser, $"{Callback}?state={Uri.EscapeDataString(state)}{rest}");

    private static async Task<HttpResponseMessage> SignIn(HttpClient browser, FakeEntra entra) =>
        await Return(browser, (await Begin(browser, entra))["state"]);

    private static string? SetCookie(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies)
            ? cookies.SingleOrDefault(c => c.StartsWith(name + "=", StringComparison.Ordinal))
            : null;

    private static async Task Refused(HttpResponseMessage response, string message)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(SetCookie(response, Session.CookieName));
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains(message, html, StringComparison.Ordinal);
        Assert.Contains("name=\"passcode\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_login_page_offers_microsoft_first_and_the_passcode_below()
    {
        using var app = App(new FakeEntra(), FakeEntra.Settings with { PublicUrl = "https://obs.example/" });
        using var browser = app.Browser();
        var html = await RoutesTests.Text(browser, "/login");
        // Absolute, as the app also answers on another address, where the callback would find no cookie.
        Assert.Contains($"href=\"https://obs.example{Start}\"", html, StringComparison.Ordinal);
        Assert.InRange(html.IndexOf(Button, StringComparison.Ordinal), 0, html.IndexOf("name=\"passcode\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_start_asks_microsoft_for_a_code_with_pkce_state_and_nonce()
    {
        var entra = new FakeEntra();
        using var app = App(entra);
        using var browser = app.Browser();
        using var response = await RoutesTests.Get(browser, Start);
        var url = response.Headers.Location!;
        Assert.Equal($"https://login.microsoftonline.com/{FakeEntra.TenantId}/oauth2/v2.0/authorize", url.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(url.Query);
        Assert.Equal(FakeEntra.ClientId, query["client_id"]);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("query", query["response_mode"]);
        Assert.Equal("openid profile", query["scope"]);
        Assert.Equal("select_account", query["prompt"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal(FakeEntra.Origin + Callback, query["redirect_uri"]);
        Assert.Equal(3, new[] { query["state"], query["nonce"], query["code_challenge"] }.Distinct().Count(v => v.ToString().Length == 43));
        var cookie = SetCookie(response, "__Host-microsoft-flow")!;
        foreach (var attribute in new[] { "secure", "httponly", "samesite=lax", "path=/", "max-age=600" })
        {
            Assert.Contains(attribute, cookie, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData(FakeEntra.Owner)]
    [InlineData(FakeEntra.Guest)]
    public async Task Someone_allowed_lands_on_home_signed_in(string person)
    {
        var entra = new FakeEntra { Claims = { ["oid"] = person } };
        using var app = App(entra);
        using var browser = app.Browser();
        using var response = await SignIn(browser, entra);
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal("/", response.Headers.Location!.OriginalString);
        Assert.Contains("max-age=2592000", SetCookie(response, Session.CookieName), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(person, SetCookie(response, Session.CookieName), StringComparison.OrdinalIgnoreCase);
        using var home = await RoutesTests.Get(browser, "/");
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
    }

    [Fact]
    public async Task The_code_is_redeemed_with_the_managed_identitys_token_and_no_secret()
    {
        var entra = new FakeEntra();
        using var app = App(entra);
        using var browser = app.Browser();
        var asked = await Begin(browser, entra);
        (await Return(browser, asked["state"])).Dispose();
        var (url, form) = Assert.Single(entra.Calls);
        Assert.Equal($"https://login.microsoftonline.com/{FakeEntra.TenantId}/oauth2/v2.0/token", url);
        Assert.Equal(["api://AzureADTokenExchange/.default"], entra.Scopes);
        Assert.Equal("authorization_code", form["grant_type"]);
        Assert.Equal(FakeEntra.Code, form["code"]);
        Assert.Equal(FakeEntra.ClientId, form["client_id"]);
        Assert.Equal(FakeEntra.Origin + Callback, form["redirect_uri"]);
        Assert.Equal("urn:ietf:params:oauth:client-assertion-type:jwt-bearer", form["client_assertion_type"]);
        Assert.Equal(FakeEntra.Assertion, form["client_assertion"]);
        Assert.False(form.ContainsKey("client_secret"));
        Assert.Equal(asked["code_challenge"], Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"]))));
    }

    [Theory]
    [InlineData("MICROSOFT_CLIENT_ID", "")]
    [InlineData("MICROSOFT_CLIENT_ID", "not-an-id")]
    [InlineData("MICROSOFT_TENANT_ID", "")]
    [InlineData("MICROSOFT_TENANT_ID", "common")]
    [InlineData("MICROSOFT_ALLOWED_OBJECT_IDS", "")]
    [InlineData("MICROSOFT_ALLOWED_OBJECT_IDS", " , ")]
    [InlineData("MICROSOFT_ALLOWED_OBJECT_IDS", FakeEntra.Owner + ",somebody@private.example")]
    [InlineData("PUBLIC_URL", "")]
    [InlineData("PUBLIC_URL", "http://obs.example")]
    [InlineData("PUBLIC_URL", "https://obs.example/path")]
    [InlineData("SESSION_KEY", "")]
    [InlineData("SESSION_KEY", "short")]
    [InlineData("AZURE_CLIENT_ID", "")]
    public async Task Without_a_good_configuration_only_the_passcode_shows_and_works(string name, string value)
    {
        var good = FakeEntra.Settings;
        var values = new Dictionary<string, string?>
        {
            ["APP_PASSCODE"] = good.Passcode,
            ["AZURE_CLIENT_ID"] = good.AzureClientId,
            ["MICROSOFT_CLIENT_ID"] = good.MicrosoftClientId,
            ["MICROSOFT_TENANT_ID"] = good.MicrosoftTenantId,
            ["MICROSOFT_ALLOWED_OBJECT_IDS"] = good.MicrosoftAllowedObjectIds,
            ["PUBLIC_URL"] = good.PublicUrl,
            ["SESSION_KEY"] = good.SessionKey,
            [name] = value,
        };
        var logs = new CapturedLogs();
        var settings = Settings.From(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        using var app = App(new FakeEntra(), settings, logs: logs);
        using var browser = app.Browser();
        Assert.DoesNotContain(Button, await RoutesTests.Text(browser, "/login"), StringComparison.Ordinal);
        using var start = await RoutesTests.Get(browser, Start);
        Assert.Equal("/login", start.Headers.Location!.OriginalString);
        using var callback = await Return(browser, "s");
        await Refused(callback, "Signing in with Microsoft didn't work.");
        using var signedIn = await TestApp.LogIn(browser, TestApp.Passcode);
        Assert.Equal(HttpStatusCode.SeeOther, signedIn.StatusCode);

        // An unset client ID is how it is turned off, so only a mistake is worth a line, and never the value.
        Assert.Equal((name, value) == ("MICROSOFT_CLIENT_ID", "") ? 0 : 1, logs.Lines.Count(l => l.Contains($"Microsoft sign-in is off: {name}", StringComparison.Ordinal)));
        Assert.DoesNotContain(logs.Lines, l => l.Contains("somebody@", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Someone_not_on_the_list_is_refused_whatever_name_they_go_by()
    {
        var entra = new FakeEntra { Claims = { ["oid"] = "99999999-9999-4999-8999-999999999999", ["preferred_username"] = FakeEntra.Owner, ["email"] = FakeEntra.Owner } };
        using var app = App(entra);
        using var browser = app.Browser();
        using var response = await SignIn(browser, entra);
        await Refused(response, "That Microsoft account isn't allowed here.");
        using var home = await RoutesTests.Get(browser, "/");
        Assert.Equal(HttpStatusCode.SeeOther, home.StatusCode);
    }

    [Theory]
    [InlineData("iss", "https://login.microsoftonline.com/99999999-9999-4999-8999-999999999999/v2.0")]
    [InlineData("tid", "99999999-9999-4999-8999-999999999999")]
    [InlineData("aud", "99999999-9999-4999-8999-999999999999")]
    [InlineData("nonce", "somebody-elses")]
    [InlineData("exp", 1_000_000_000)]
    [InlineData("exp", "soon")]
    [InlineData("iss", null)]
    [InlineData("nonce", 7)]
    public async Task An_id_token_not_meant_for_this_sign_in_is_refused(string claim, object? value)
    {
        var entra = new FakeEntra();
        using var app = App(entra);
        using var browser = app.Browser();
        var asked = await Begin(browser, entra);
        entra.Claims[claim] = value;
        using var response = await Return(browser, asked["state"]);
        await Refused(response, "Signing in with Microsoft didn't work.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(7)]
    [InlineData("")]
    public async Task An_id_token_with_no_usable_object_id_is_refused(object? oid)
    {
        var entra = new FakeEntra { Claims = { ["oid"] = oid } };
        using var app = App(entra);
        using var browser = app.Browser();
        using var response = await SignIn(browser, entra);
        await Refused(response, "That Microsoft account isn't allowed here.");
    }

    [Theory]
    [InlineData("&error=access_denied&error_description=no", "Signing in with Microsoft was cancelled.")]
    [InlineData("&error=server_error", "Signing in with Microsoft didn't work.")]
    [InlineData("", "Signing in with Microsoft didn't work.")]
    public async Task A_sign_in_microsoft_ends_gets_a_plain_message(string rest, string message)
    {
        var entra = new FakeEntra();
        var logs = new CapturedLogs();
        using var app = App(entra, logs: logs);
        using var browser = app.Browser();
        using var response = await Return(browser, (await Begin(browser, entra))["state"], rest);
        await Refused(response, message);
        // Cancelling is a choice; the rest is for whoever reads the logs to put right.
        Assert.Equal(message.Contains("didn't work", StringComparison.Ordinal), logs.Lines.Any(l => l.Contains("Microsoft sent back no code", StringComparison.Ordinal)));
        Assert.Contains(Button, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(entra.Calls);
    }

    [Theory]
    [InlineData("not-the-state")]
    [InlineData("")]
    [InlineData("€")]
    public async Task A_callback_this_browser_didnt_start_is_expired(string state)
    {
        var entra = new FakeEntra();
        using var app = App(entra);
        using var browser = app.Browser();
        await Begin(browser, entra);
        using var response = await Return(browser, state);
        await Refused(response, "That sign-in expired. Try again.");
        Assert.Empty(entra.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("x")]
    [InlineData("1.s.n.v.forged")]
    [InlineData("....")]
    public async Task A_forged_flow_cookie_is_expired(string cookie)
    {
        var entra = new FakeEntra();
        using var app = App(entra);
        using var client = Mcp.Client(app);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Callback}?state=s&code=c");
        request.Headers.Add("Cookie", $"__Host-microsoft-flow={cookie}");
        using var response = await client.SendAsync(request);
        await Refused(response, "That sign-in expired. Try again.");
    }

    [Fact]
    public async Task A_sign_in_left_for_ten_minutes_is_expired()
    {
        var entra = new FakeEntra();
        var clock = Clocks.At("2026-12-28T12:00:00Z");
        using var app = App(entra, clock: clock);
        using var client = Mcp.Client(app);
        using var start = await RoutesTests.Get(client, Start);
        var state = QueryHelpers.ParseQuery(start.Headers.Location!.Query)["state"].ToString();
        clock.Advance(TimeSpan.FromMinutes(10));
        // By hand: a browser would have dropped the cookie by now, and the app must not rely on that.
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Callback}?state={state}&code=c");
        request.Headers.Add("Cookie", SetCookie(start, "__Host-microsoft-flow")!.Split(';')[0]);
        using var response = await client.SendAsync(request);
        await Refused(response, "That sign-in expired. Try again.");
    }

    [Fact]
    public async Task A_callback_works_once()
    {
        var entra = new FakeEntra();
        using var app = App(entra);
        using var browser = app.Browser();
        var state = (await Begin(browser, entra))["state"];
        (await Return(browser, state)).Dispose();
        using var again = await Return(browser, state);
        await Refused(again, "That sign-in expired. Try again.");
    }

    [Theory]
    [InlineData("{\"error\":\"invalid_client\",\"error_description\":\"AADSTS700213: no match for somebody@private.example\"}", HttpStatusCode.Unauthorized)]
    [InlineData("<html>", HttpStatusCode.BadGateway)]
    [InlineData("<html>", HttpStatusCode.OK)]
    [InlineData("[]", HttpStatusCode.OK)]
    [InlineData("{}", HttpStatusCode.OK)]
    [InlineData("{\"id_token\":7}", HttpStatusCode.OK)]
    [InlineData("{\"id_token\":\"nodots\"}", HttpStatusCode.OK)]
    [InlineData("{\"id_token\":\"a.!!!.c\"}", HttpStatusCode.OK)]
    [InlineData("{\"id_token\":\"a.W10.c\"}", HttpStatusCode.OK)]
    public async Task An_unusable_answer_from_microsoft_is_a_403_not_a_500(string body, HttpStatusCode status)
    {
        var logs = new CapturedLogs();
        var entra = new FakeEntra { Answer = _ => Task.FromResult(FakeEntra.Json(body, status)) };
        using var app = App(entra, logs: logs);
        using var browser = app.Browser();
        using var response = await SignIn(browser, entra);
        await Refused(response, "Signing in with Microsoft didn't work.");
        Assert.Contains(logs.Lines, l => l.Contains("Microsoft sign-in failed", StringComparison.Ordinal));
        Assert.Equal(body.Contains("AADSTS", StringComparison.Ordinal), logs.Lines.Any(l => l.Contains("401 AADSTS700213", StringComparison.Ordinal)));
        Assert.DoesNotContain(logs.Lines, l => l.Contains("somebody@", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_its_identity_or_the_network_the_app_refuses_politely()
    {
        var entra = new FakeEntra { NoIdentity = true };
        using var app = App(entra);
        using var browser = app.Browser();
        using var noIdentity = await SignIn(browser, entra);
        await Refused(noIdentity, "Signing in with Microsoft didn't work.");
        Assert.Empty(entra.Calls);
        entra.NoIdentity = false;
        entra.Answer = _ => throw new HttpRequestException("no route");
        using var noNetwork = await SignIn(browser, entra);
        await Refused(noNetwork, "Signing in with Microsoft didn't work.");
    }

    [Fact]
    public async Task A_slow_answer_is_given_up_on()
    {
        var clock = Clocks.At("2026-12-28T12:00:00Z");
        var asked = new TaskCompletionSource();
        var entra = new FakeEntra
        {
            Answer = async cancellationToken =>
            {
                asked.SetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("never answered");
            },
        };
        using var app = App(entra, clock: clock);
        using var browser = app.Browser();
        var pending = SignIn(browser, entra);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(10));
        using var response = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        await Refused(response, "Signing in with Microsoft didn't work.");
    }

    [Fact]
    public async Task Only_a_few_exchanges_run_at_once()
    {
        var release = new TaskCompletionSource();
        var waiting = new SemaphoreSlim(0);
        var entra = new FakeEntra
        {
            Answer = async _ =>
            {
                waiting.Release();
                await release.Task;
                return FakeEntra.Json("{}");
            },
        };
        using var app = App(entra);
        using var browser = app.Browser();
        var state = (await Begin(browser, entra))["state"];
        using var cookies = Mcp.Client(app);
        using var start = await RoutesTests.Get(cookies, Start);
        var flow = SetCookie(start, "__Host-microsoft-flow")!.Split(';')[0];
        state = QueryHelpers.ParseQuery(start.Headers.Location!.Query)["state"].ToString();
        async Task<HttpResponseMessage> Replay(string code)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{Callback}?state={state}&code={code}");
            request.Headers.Add("Cookie", flow);
            return await cookies.SendAsync(request);
        }

        var busy = Enumerable.Range(0, 4).Select(i => Replay($"made-up-{i}")).ToList();
        for (var i = 0; i < 4; i++)
        {
            Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        using var fifth = await Replay("made-up-5").WaitAsync(TimeSpan.FromSeconds(10));
        await Refused(fifth, "Signing in with Microsoft didn't work.");
        Assert.Equal(4, entra.Calls.Count);
        release.SetResult();
        foreach (var response in await Task.WhenAll(busy))
        {
            response.Dispose();
        }

        // The slots come back.
        entra.Answer = null;
        using var after = await SignIn(browser, entra);
        Assert.Equal(HttpStatusCode.SeeOther, after.StatusCode);
    }

    [Fact]
    public async Task A_microsoft_session_never_opens_mcp()
    {
        var entra = new FakeEntra();
        using var app = App(entra);
        using var browser = app.Browser();
        using var signedIn = await SignIn(browser, entra);
        var session = SetCookie(signedIn, Session.CookieName)!.Split(';')[0].Split('=', 2)[1];
        foreach (var authorization in new[] { null, $"Bearer {session}" })
        {
            using var response = await Mcp.Post(browser, "tools/list", authorization: authorization);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    [Fact]
    public async Task Neither_the_code_nor_the_state_nor_who_signed_in_is_logged()
    {
        var logs = new CapturedLogs();
        var entra = new FakeEntra();
        using var app = App(entra, logs: logs);
        using var browser = app.Browser();
        var good = await Begin(browser, entra);
        (await Return(browser, good["state"])).Dispose();
        var bad = await Begin(browser, entra);
        entra.Claims["oid"] = "99999999-9999-4999-8999-999999999999";
        (await Return(browser, bad["state"])).Dispose();
        Assert.Contains(logs.Lines, l => l.Contains("not on the list", StringComparison.Ordinal));
        string[] secrets =
        [
            FakeEntra.Code, FakeEntra.Assertion, FakeEntra.Owner, "99999999-9999", "Somebody", "somebody@",
            good["state"], good["nonce"], bad["state"], bad["nonce"], FakeEntra.Settings.SessionKey,
        ];
        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(logs.Lines, l => l.Contains(secret, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task Someone_taken_off_the_list_is_signed_out_when_the_app_next_starts()
    {
        var entra = new FakeEntra();
        using var before = App(entra);
        using var browser = before.Browser();
        using var signedIn = await SignIn(browser, entra);
        var session = SetCookie(signedIn, Session.CookieName)!.Split(';')[0].Split('=', 2)[1];

        static bool Valid(Settings settings, string token) => new Session(settings, TimeProvider.System).Valid(token);
        Assert.True(Valid(FakeEntra.Settings, session));
        Assert.False(Valid(FakeEntra.Settings with { MicrosoftAllowedObjectIds = FakeEntra.Guest }, session));
        Assert.False(Valid(FakeEntra.Settings with { MicrosoftClientId = "" }, session));
        Assert.False(Valid(FakeEntra.Settings with { SessionKey = new string('z', 64) }, session));
        Assert.False(Valid(FakeEntra.Settings with { Passcode = "changed" }, session));
    }

    [Fact]
    public void A_named_session_expires_with_the_passcodes_and_cant_be_forged()
    {
        var clock = Clocks.At("2026-12-28T12:00:00Z");
        var session = new Session(FakeEntra.Settings, clock);
        var token = session.IssueFor(FakeEntra.Owner);
        Assert.True(session.Valid(token));
        Assert.False(session.Valid(token["person.".Length..]));
        Assert.False(session.Valid($"person.{session.Issue()}"));
        Assert.False(session.Valid("person."));
        Assert.False(session.Valid(token[..^1] + "€"));
        clock.Advance(TimeSpan.FromDays(30));
        Assert.False(session.Valid(token));
    }

    [Fact]
    public void A_passcode_session_from_before_microsoft_sign_in_stays_valid()
    {
        var clock = Clocks.At("2026-12-28T12:00:00Z");
        var issued = clock.GetUtcNow().AddDays(-3).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(TestApp.Passcode));
        var token = $"{issued}.{Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(issued)))}";
        Assert.True(new Session(FakeEntra.Settings, clock).Valid(token));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/apps")]
    [InlineData("/platform")]
    [InlineData("/overall")]
    [InlineData("/slo")]
    [InlineData("/security")]
    [InlineData("/delivery")]
    public async Task Pages_stay_gated_with_microsoft_set_up(string path)
    {
        using var app = App(new FakeEntra());
        using var browser = app.Browser();
        using var response = await RoutesTests.Get(browser, path);
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal("/login", response.Headers.Location!.OriginalString);
    }

    [Theory]
    [InlineData("ERROR in GET https://x.example/login/microsoft/callback?code=0.AXkA-c0de&state=st4te failed")]
    [InlineData("INFO: 10.0.0.4:5 - \"GET /login/microsoft/callback?code=0.AXkA-c0de&state=st4te HTTP/1.1\" 500")]
    [InlineData("ERROR boom\n  url='/login/microsoft/callback?state=st4te&code=0.AXkA-c0de'")]
    [InlineData("CRITICAL {\\\"url\\\": \\\"/callback?code=0.AXkA-c0de&state=st4te\\\"}")]
    public async Task A_callback_in_any_apps_error_line_shows_no_code_or_state(string line)
    {
        var source = new FakeSource
        {
            Rows = (kql, _) => kql.Contains("ContainerAppConsoleLogs_CL", StringComparison.Ordinal) && kql.Contains("Total", StringComparison.Ordinal)
                ? [R.Of(("TimeGenerated", DateTimeOffset.UtcNow.AddHours(-1)), ("Workload", "ca-career-dev"), ("Total", 1L), ("Log_s", line))]
                : [],
        };
        using var app = new TestApp { Source = source, Settings = FakeEntra.Settings };
        using var browser = await app.SignedIn();
        using var client = Mcp.Client(app);
        var html = await RoutesTests.Text(browser, "/apps/career");
        Assert.Contains("callback", html, StringComparison.Ordinal);
        using var tool = await Mcp.Post(client, "tools/call", new { name = "errors", arguments = new { } });
        var answer = await tool.Content.ReadAsStringAsync();
        Assert.Contains("ca-career-dev", answer, StringComparison.Ordinal);
        foreach (var shown in new[] { html, answer })
        {
            Assert.DoesNotContain("c0de", shown, StringComparison.Ordinal);
            Assert.DoesNotContain("st4te", shown, StringComparison.Ordinal);
        }
    }
}
