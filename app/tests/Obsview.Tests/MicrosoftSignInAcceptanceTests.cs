using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Obsview.Web;

namespace Obsview.Tests;

/// <summary>Microsoft sign-in from outside, over HTTP: what was asked for, not how it is built.</summary>
public sealed class MicrosoftSignInAcceptanceTests
{
    private const string Start = "/login/microsoft";
    private const string Callback = "/login/microsoft/callback";
    private const string Button = "Sign in with Microsoft";

    private static TestApp App(FakeEntra entra, Settings? settings = null, TimeProvider? clock = null, CapturedLogs? logs = null) =>
        new() { Entra = entra, Settings = settings ?? FakeEntra.Settings, Clock = clock, Logs = logs };

    private static async Task<string> Begin(HttpClient browser, FakeEntra entra)
    {
        using var response = await RoutesTests.Get(browser, Start);
        var query = QueryHelpers.ParseQuery(response.Headers.Location!.Query);
        entra.Claims["nonce"] = query["nonce"].ToString();
        return query["state"].ToString();
    }

    private static async Task<HttpResponseMessage> SignIn(HttpClient browser, FakeEntra entra) =>
        await RoutesTests.Get(browser, $"{Callback}?code={FakeEntra.Code}&state={await Begin(browser, entra)}");

    /// <summary>The cookie a browser would send back, <c>name=value</c>.</summary>
    private static string SessionCookie(HttpResponseMessage response) =>
        response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(Session.CookieName + "=", StringComparison.Ordinal)).Split(';')[0];

    private static async Task<HttpStatusCode> Home(TestApp app, string cookie)
    {
        using var client = Mcp.Client(app);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("Cookie", cookie);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    [Theory]
    [InlineData(2_592_000)]
    [InlineData(3_600)]
    public async Task A_microsoft_session_lasts_exactly_as_long_as_a_passcode_one(int seconds)
    {
        var clock = Clocks.At("2026-12-28T12:00:00Z");
        var entra = new FakeEntra();
        entra.Claims["exp"] = clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds();
        using var app = App(entra, FakeEntra.Settings with { CookieMaxAgeSeconds = seconds }, clock);
        using var browser = app.Browser();
        using var microsoft = await SignIn(browser, entra);
        using var other = app.Browser();
        using var passcode = await TestApp.LogIn(other, TestApp.Passcode);
        var cookies = new[] { SessionCookie(microsoft), SessionCookie(passcode) };
        clock.Advance(TimeSpan.FromSeconds(seconds - 1));
        foreach (var cookie in cookies)
        {
            Assert.Equal(HttpStatusCode.OK, await Home(app, cookie));
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        foreach (var cookie in cookies)
        {
            Assert.Equal(HttpStatusCode.SeeOther, await Home(app, cookie));
        }
    }

    [Fact]
    public async Task A_restart_with_a_new_list_ends_only_the_removed_persons_session()
    {
        var entra = new FakeEntra();
        string owner, guest, passcode;
        using (var before = App(entra))
        {
            using var first = before.Browser();
            using var asOwner = await SignIn(first, entra);
            owner = SessionCookie(asOwner);
            entra.Claims["oid"] = FakeEntra.Guest;
            using var second = before.Browser();
            using var asGuest = await SignIn(second, entra);
            guest = SessionCookie(asGuest);
            using var third = before.Browser();
            using var byPasscode = await TestApp.LogIn(third, TestApp.Passcode);
            passcode = SessionCookie(byPasscode);
        }

        using var after = App(entra, FakeEntra.Settings with { MicrosoftAllowedObjectIds = FakeEntra.Owner });
        Assert.Equal(HttpStatusCode.SeeOther, await Home(after, guest));
        Assert.Equal(HttpStatusCode.OK, await Home(after, owner));
        Assert.Equal(HttpStatusCode.OK, await Home(after, passcode));
        using var again = after.Browser();
        using var refused = await SignIn(again, entra);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_passcode_cookie_from_before_the_change_still_opens_the_app(bool microsoft)
    {
        var issued = DateTimeOffset.UtcNow.AddDays(-29).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(TestApp.Passcode));
        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(issued)));
        using var app = microsoft ? App(new FakeEntra()) : new TestApp();
        Assert.Equal(HttpStatusCode.OK, await Home(app, $"{Session.CookieName}={issued}.{signature}"));
    }

    [Fact]
    public async Task Ids_are_matched_whatever_their_case_and_spacing()
    {
        var entra = new FakeEntra { Claims = { ["oid"] = FakeEntra.Guest.ToUpperInvariant() } };
        using var app = App(entra, FakeEntra.Settings with
        {
            MicrosoftTenantId = FakeEntra.TenantId.ToUpperInvariant(),
            MicrosoftAllowedObjectIds = $" {FakeEntra.Owner} ,, {FakeEntra.Guest.ToUpperInvariant()} , {FakeEntra.Guest},",
        });
        using var browser = app.Browser();
        using var response = await SignIn(browser, entra);
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, await Home(app, SessionCookie(response)));
    }

    [Fact]
    public async Task The_passcode_works_after_a_refusal_in_the_same_browser()
    {
        var entra = new FakeEntra { Claims = { ["oid"] = "99999999-9999-4999-8999-999999999999" } };
        using var app = App(entra);
        using var browser = app.Browser();
        using var refused = await SignIn(browser, entra);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        using var signedIn = await TestApp.LogIn(browser, TestApp.Passcode);
        Assert.Equal(HttpStatusCode.SeeOther, signedIn.StatusCode);
        using var home = await RoutesTests.Get(browser, "/");
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
    }

    [Fact]
    public async Task Two_browsers_cant_finish_each_others_sign_in()
    {
        var entra = new FakeEntra();
        using var app = App(entra);
        using var mine = app.Browser();
        using var theirs = app.Browser();
        var state = await Begin(theirs, entra);
        await Begin(mine, entra);
        using var response = await RoutesTests.Get(mine, $"{Callback}?code={FakeEntra.Code}&state={state}");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(entra.Calls);
    }

    [Theory]
    [InlineData("state=a&state=b&code=c")]
    [InlineData("state=%00&code=%FF%FE")]
    [InlineData("")]
    [InlineData("error=%3Cscript%3Ealert(1)%3C/script%3E&error_description=%3Cscript%3E")]
    public async Task An_odd_callback_is_a_403_that_echoes_nothing(string query)
    {
        using var app = App(new FakeEntra());
        using var browser = app.Browser();
        await Begin(browser, new FakeEntra());
        using var response = await RoutesTests.Get(browser, $"{Callback}?{query}");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain("<script>", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mcps_token_works_as_before_and_a_session_adds_nothing()
    {
        var entra = new FakeEntra();
        using var app = App(entra);
        using var server = Mcp.Client(app);
        using var good = await Mcp.Post(server, "tools/list");
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
        using var browser = app.Browser();
        (await SignIn(browser, entra)).Dispose();
        using var bad = await Mcp.Post(browser, "tools/list", authorization: "Bearer wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
    }

    [Fact]
    public async Task With_no_mcp_token_a_microsoft_session_finds_no_mcp()
    {
        var entra = new FakeEntra();
        using var app = App(entra, FakeEntra.Settings with { McpToken = "" });
        using var browser = app.Browser();
        (await SignIn(browser, entra)).Dispose();
        using var response = await Mcp.Post(browser, "tools/list");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("error=server_error&error_description=AADSTS50105+somebody@private.example")]
    public async Task No_failure_logs_a_secret(string returned)
    {
        const string Description = "AADSTS7000215: somebody@private.example " + FakeEntra.Owner + " " + FakeEntra.Code;
        var logs = new CapturedLogs();
        var entra = new FakeEntra { Answer = _ => throw new HttpRequestException(Description, new InvalidOperationException(Description)) };
        using var app = App(entra, logs: logs);
        using var browser = app.Browser();
        var state = await Begin(browser, entra);
        var rest = returned.Length == 0 ? "code=" + FakeEntra.Code : returned;
        using var response = await RoutesTests.Get(browser, $"{Callback}?state={state}&{rest}");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(logs.Lines, l => l.Contains("Microsoft sign-in failed", StringComparison.Ordinal));
        string[] secrets =
        [
            state, FakeEntra.Code, FakeEntra.Owner, FakeEntra.Guest, FakeEntra.Assertion, "somebody@",
            FakeEntra.Settings.SessionKey, FakeEntra.Settings.McpToken,
        ];
        foreach (var secret in secrets)
        {
            var line = logs.Lines.FirstOrDefault(l => l.Contains(secret, StringComparison.OrdinalIgnoreCase));
            Assert.True(line is null, $"{secret} is in: {line}");
        }
    }

    [Theory]
    [InlineData("the callback as a request line", "INFO: 10.0.0.4:5 - \"GET /login/microsoft/callback?code=0.AXkA-s3kret&state=s3kret HTTP/1.1\" 500")]
    [InlineData("an escaped ampersand", "ERROR {\"url\":\"https://x.example/login/microsoft/callback?code=0.AXkA-s3kret\\u0026state=s3kret\"}")]
    [InlineData("a Starlette scope", "ERROR scope {'path': '/login/microsoft/callback', 'query_string': b'code=0.AXkA-s3kret&state=s3kret'}")]
    [InlineData("a dictionary", "ERROR sign-in failed: {'code': '0.AXkA-s3kret', 'state': 's3kret'}")]
    [InlineData("a token request", "ERROR POST /oauth2/v2.0/token body=grant_type=authorization_code&code=0.AXkA-s3kret&client_secret=s3kret")]
    public async Task No_sign_in_secret_shows_in_another_apps_error_line(string shape, string logged)
    {
        var source = new FakeSource
        {
            Rows = (kql, _) => kql.Contains("ContainerAppConsoleLogs_CL", StringComparison.Ordinal) && kql.Contains("Total", StringComparison.Ordinal)
                ? [R.Of(("TimeGenerated", DateTimeOffset.UtcNow.AddHours(-1)), ("Workload", "ca-career-dev"), ("Total", 1L), ("Log_s", logged))]
                : [],
        };
        using var app = new TestApp { Source = source, Settings = FakeEntra.Settings };
        using var browser = await app.SignedIn();
        using var client = Mcp.Client(app);
        using var tool = await Mcp.Post(client, "tools/call", new { name = "errors", arguments = new { } });
        var shown = new[] { ("the page", await RoutesTests.Text(browser, "/apps/career")), ("/mcp", await tool.Content.ReadAsStringAsync()) };
        var leaks = shown.Where(s => s.Item2.Contains("s3kret", StringComparison.Ordinal));
        Assert.True(!leaks.Any(), $"{shape} leaks on: {string.Join(", ", leaks.Select(l => l.Item1))}");
        Assert.All(shown, s => Assert.Contains("career", s.Item2, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_button_isnt_offered_until_it_is_set_up()
    {
        using var app = new TestApp();
        using var browser = app.Browser();
        var html = await RoutesTests.Text(browser, "/login");
        Assert.DoesNotContain("Microsoft", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Button, html, StringComparison.Ordinal);
        Assert.Contains("name=\"passcode\"", html, StringComparison.Ordinal);
    }
}
