using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Obsview.Tests;

/// <summary>/mcp spoken as claude.ai's connector speaks it: JSON-RPC posts with a bearer token and no cookie.</summary>
internal static class Mcp
{
    public const string Token = "test-mcp-token";

    public static readonly Dictionary<string, object> Initialize = new()
    {
        ["protocolVersion"] = "2025-11-25",
        ["capabilities"] = new Dictionary<string, object>(),
        ["clientInfo"] = new Dictionary<string, object> { ["name"] = "test", ["version"] = "1" },
    };

    /// <summary>The app with /mcp on: demo data unless a source is given.</summary>
    public static TestApp App(string token = Token, ILogsSource? source = null, CapturedLogs? logs = null, TimeProvider? clock = null) => new()
    {
        Settings = new Settings { Passcode = TestApp.Passcode, McpToken = token },
        Source = source,
        Logs = logs,
        Clock = clock,
    };

    /// <summary>Keeps no cookies, as a server calling /mcp keeps none.</summary>
    public static HttpClient Client(TestApp app) => app.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://testserver"),
        AllowAutoRedirect = false,
        HandleCookies = false,
    });

    public static Dictionary<string, object?> Message(string method, object? parameters = null) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = 1,
        ["method"] = method,
        ["params"] = parameters ?? new Dictionary<string, object>(),
    };

    /// <summary>A request to /mcp, or <paramref name="path"/>, with the right token unless told otherwise.</summary>
    public static HttpRequestMessage Request(
        HttpMethod method,
        object? body = null,
        string? authorization = "Bearer " + Token,
        IDictionary<string, string>? headers = null,
        string path = "/mcp")
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        return request;
    }

    public static async Task<HttpResponseMessage> Post(HttpClient client, string method, object? parameters = null, string? authorization = "Bearer " + Token, IDictionary<string, string>? headers = null)
    {
        using var request = Request(HttpMethod.Post, Message(method, parameters), authorization, headers);
        return await client.SendAsync(request);
    }

    /// <summary>The JSON-RPC message in a reply, whether sent as JSON or as a server-sent event.</summary>
    public static async Task<JsonElement> Reply(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            text = text.Split('\n')
                .Where(line => line.StartsWith("data:", StringComparison.Ordinal))
                .Select(line => line["data:".Length..].Trim())
                .Last(data => data.Length > 0);
        }

        return JsonElement.Parse(text);
    }

    /// <summary>A tool's result: whether it failed, and its text.</summary>
    public static async Task<(bool Failed, string Text)> Call(HttpClient client, string tool, object? arguments = null)
    {
        using var response = await Post(client, "tools/call", new Dictionary<string, object> { ["name"] = tool, ["arguments"] = arguments ?? new Dictionary<string, object>() });
        var reply = await Reply(response);
        Assert.True(reply.TryGetProperty("result", out var result), reply.ToString());
        return (result.TryGetProperty("isError", out var failed) && failed.GetBoolean(), result.GetProperty("content")[0].GetProperty("text").GetString()!);
    }

    /// <summary>A tool's answer, which must not be an error, as JSON.</summary>
    public static async Task<JsonElement> Tool(HttpClient client, string tool, object? arguments = null)
    {
        var (failed, text) = await Call(client, tool, arguments);
        Assert.False(failed, text);
        return JsonElement.Parse(text);
    }

    /// <summary>The message a tool answers with when it refuses.</summary>
    public static async Task<string> Refusal(HttpClient client, string tool, object? arguments = null)
    {
        var (failed, text) = await Call(client, tool, arguments);
        Assert.True(failed, text);
        return text;
    }

    public static string Detail(string json) => JsonElement.Parse(json).GetProperty("detail").GetString()!;

    /// <summary>The offsets the cut notes give, which must agree.</summary>
    public static int? NextOffset(JsonElement page)
    {
        if (!page.TryGetProperty("cut", out var cut))
        {
            return null;
        }

        var offsets = cut.EnumerateArray()
            .Select(note => note.GetString()!)
            .Select(note => int.Parse(note.Split("offset=")[1].Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture))
            .Distinct()
            .ToList();
        return Assert.Single(offsets);
    }
}
