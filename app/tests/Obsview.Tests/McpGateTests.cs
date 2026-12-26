using System.Net;
using Obsview.Web;

namespace Obsview.Tests;

/// <summary>/mcp's bearer-token gate: what reaches the MCP handler, and what the token and the passcode each open.</summary>
public sealed class McpGateTests
{
    /// <summary>A call that would query the workspace, so a source with no calls means the handler never ran.</summary>
    private static readonly Dictionary<string, object?> ToolCall = Mcp.Message("tools/call", new Dictionary<string, object> { ["name"] = "estate_summary", ["arguments"] = new Dictionary<string, object>() });

    private static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string? authorization = "Bearer " + Mcp.Token, IDictionary<string, string>? headers = null, string path = "/mcp")
    {
        using var request = Mcp.Request(method, method == HttpMethod.Post ? ToolCall : null, authorization, headers, path);
        return await client.SendAsync(request);
    }

    public static TheoryData<string, string, string?> Unconfigured()
    {
        var data = new TheoryData<string, string, string?>();
        foreach (var configured in new[] { "", "  \n" })
        {
            foreach (var method in new[] { "GET", "POST" })
            {
                foreach (var authorization in new[] { null, "Bearer ", "Bearer " + Mcp.Token })
                {
                    data.Add(configured, method, authorization);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Unconfigured))]
    public async Task With_no_token_set_up_there_is_no_such_page(string configured, string method, string? authorization)
    {
        var source = new FakeSource();
        using var app = Mcp.App(configured, source);
        using var client = Mcp.Client(app);
        using var response = await Send(client, new HttpMethod(method), authorization);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("Not Found", Mcp.Detail(await response.Content.ReadAsStringAsync()));
        Assert.Empty(source.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Bearer")]
    [InlineData("Bearer ")]
    [InlineData("Bearer" + Mcp.Token)]
    [InlineData("Bearer wrong")]
    [InlineData("Bearer " + Mcp.Token + "x")]
    [InlineData("Bearer test-mcp-toke")]
    [InlineData("Basic " + Mcp.Token)]
    [InlineData(Mcp.Token)]
    [InlineData("Bearer t\u00e9st")]
    public async Task A_missing_or_wrong_bearer_is_refused(string? authorization)
    {
        var source = new FakeSource();
        using var app = Mcp.App(source: source);
        using var client = Mcp.Client(app);
        using var response = await Send(client, HttpMethod.Post, authorization);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Bearer", response.Headers.WwwAuthenticate.ToString());
        Assert.Equal("Unauthorized", Mcp.Detail(await response.Content.ReadAsStringAsync()));
        Assert.Empty(source.Calls);
    }

    [Theory]
    [InlineData("/MCP")]
    [InlineData("/mcp/")]
    [InlineData("/Mcp/sse")]
    public async Task Every_spelling_of_the_path_is_behind_the_gate(string path)
    {
        var source = new FakeSource();
        using var app = Mcp.App(source: source);
        using var client = Mcp.Client(app);
        using var response = await Send(client, HttpMethod.Post, authorization: null, path: path);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(source.Calls);
    }

    [Theory]
    [InlineData("Bearer")]
    [InlineData("bearer")]
    [InlineData("BEARER")]
    public async Task The_scheme_is_matched_in_any_case(string scheme)
    {
        using var app = Mcp.App();
        using var client = Mcp.Client(app);
        using var response = await Send(client, HttpMethod.Post, $"{scheme} {Mcp.Token}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData(Mcp.Token + "\n", "Bearer " + Mcp.Token)]
    [InlineData("  " + Mcp.Token + "  ", "Bearer " + Mcp.Token)]
    [InlineData(Mcp.Token, "Bearer   " + Mcp.Token)]
    [InlineData(Mcp.Token, "Bearer " + Mcp.Token + "\t")]
    public async Task Whitespace_around_either_token_is_ignored(string configured, string authorization)
    {
        using var app = Mcp.App(configured);
        using var client = Mcp.Client(app);
        using var response = await Send(client, HttpMethod.Post, authorization);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("t\u00e9st-token")]
    [InlineData("token-\u00e0")]
    [InlineData("\U0001f511-token")]
    public async Task The_right_non_ascii_token_gets_through(string configured)
    {
        using var app = Mcp.App(configured);
        using var client = Mcp.Client(app);
        using var response = await Send(client, HttpMethod.Post, "Bearer " + configured);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("Bearer test")]
    [InlineData("Bearer t\u00e9st")]
    [InlineData("Bearer t\u00e9st-tokeN")]
    public async Task A_wrong_token_against_a_non_ascii_one_is_refused_never_an_error(string authorization)
    {
        using var app = Mcp.App("t\u00e9st-token");
        using var client = Mcp.Client(app);
        using var response = await Send(client, HttpMethod.Post, authorization);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("test-mcp-token", "test-mcp-token", true)]
    [InlineData("t\u00e9st", "t\u00e9st", true)]
    // The same bytes read as Latin-1 are other characters, so not the token.
    [InlineData("t\u00c3\u00a9st", "t\u00e9st", false)]
    [InlineData("test", "t\u00e9st", false)]
    [InlineData("", "", false)]
    [InlineData("a", "", false)]
    public void The_token_is_compared_as_its_utf8_bytes(string presented, string token, bool matches) =>
        Assert.Equal(matches, McpGate.Matches(presented, token));

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    [InlineData("OPTIONS")]
    public async Task Only_post_is_served_so_no_stream_holds_the_instance_up(string method)
    {
        var source = new FakeSource();
        using var app = Mcp.App(source: source);
        using var client = Mcp.Client(app);
        using var response = await Send(client, new HttpMethod(method));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(["POST"], response.Content.Headers.Allow);
        Assert.Empty(source.Calls);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("DELETE")]
    public async Task The_token_is_checked_before_the_method(string method)
    {
        using var app = Mcp.App();
        using var client = Mcp.Client(app);
        using var response = await Send(client, new HttpMethod(method), authorization: null);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(response.Content.Headers.Allow);
    }

    [Fact]
    public async Task The_passcode_cookie_never_opens_mcp()
    {
        var source = new FakeSource();
        using var app = Mcp.App(source: source);
        using var browser = await app.SignedIn();
        using var response = await Send(browser, HttpMethod.Post, authorization: null);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(source.Calls);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/apps")]
    [InlineData("/security")]
    [InlineData("/delivery")]
    public async Task The_token_never_opens_a_page(string path)
    {
        using var app = Mcp.App();
        using var client = Mcp.Client(app);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Mcp.Token);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal("/login", response.Headers.Location!.OriginalString);
    }

    public static TheoryData<string[]> ServerSideHeaders() => new()
    {
        Array.Empty<string>(),
        new[] { "Origin", "https://claude.ai" },
        new[] { "Origin", "https://claude.ai", "Sec-Fetch-Site", "cross-site" },
        new[] { "Sec-Fetch-Site", "same-site" },
        new[] { "Origin", "null" },
    };

    [Theory]
    [MemberData(nameof(ServerSideHeaders))]
    public async Task A_post_from_another_site_with_the_token_gets_past_the_csrf_check_and_keeps_the_headers(string[] pairs)
    {
        var headers = pairs.Chunk(2).ToDictionary(p => p[0], p => p[1]);
        using var app = Mcp.App();
        using var client = Mcp.Client(app);
        using var response = await Mcp.Post(client, "tools/list", headers: headers);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True((await Mcp.Reply(response)).GetProperty("result").GetProperty("tools").GetArrayLength() > 0);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.True(response.Headers.Contains("Strict-Transport-Security"));
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Pages_keep_the_csrf_check()
    {
        using var app = Mcp.App();
        using var browser = app.Browser();
        using var response = await TestApp.LogIn(browser, TestApp.Passcode, new Dictionary<string, string> { ["Origin"] = "https://claude.ai" });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Neither_token_nor_the_header_is_ever_logged()
    {
        var logs = new CapturedLogs();
        using var app = Mcp.App(logs: logs);
        using var client = Mcp.Client(app);
        (await Send(client, HttpMethod.Post)).Dispose();
        (await Send(client, HttpMethod.Post, "Bearer wrong-zz-token")).Dispose();
        (await Send(client, HttpMethod.Get)).Dispose();
        (await Mcp.Post(client, "tools/call", new Dictionary<string, object> { ["name"] = "app_summary", ["arguments"] = new Dictionary<string, object> { ["app"] = "nope" } })).Dispose();
        Assert.NotEmpty(logs.Lines);
        foreach (var secret in new[] { Mcp.Token, "wrong-zz-token", "Bearer", "Authorization" })
        {
            Assert.DoesNotContain(logs.Lines, line => line.Contains(secret, StringComparison.OrdinalIgnoreCase));
        }
    }
}
