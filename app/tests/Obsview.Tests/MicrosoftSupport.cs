using System.Buffers.Text;
using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Obsview.Web;

namespace Obsview.Tests;

/// <summary>Microsoft's token endpoint and the app's managed identity, in memory. Every ID here is made up.</summary>
internal sealed class FakeEntra : HttpMessageHandler
{
    public const string ClientId = "11111111-aaaa-4aaa-8aaa-111111111111";
    public const string TenantId = "22222222-bbbb-4bbb-8bbb-222222222222";
    public const string Owner = "33333333-cccc-4ccc-8ccc-333333333333";
    public const string Guest = "44444444-dddd-4ddd-8ddd-444444444444";
    public const string Origin = "https://testserver";
    public const string Code = "c0de-from-microsoft";
    public const string Assertion = "the-identity-token";

    public static readonly Settings Settings = new()
    {
        Passcode = TestApp.Passcode,
        McpToken = Mcp.Token,
        AzureClientId = "55555555-eeee-4eee-8eee-555555555555",
        MicrosoftClientId = ClientId,
        MicrosoftTenantId = TenantId,
        MicrosoftAllowedObjectIds = $"{Owner},{Guest}",
        PublicUrl = Origin,
        SessionKey = new string('k', 64),
    };

    /// <summary>The claims of a good ID token but its nonce, which each sign-in fills in.</summary>
    public Dictionary<string, object?> Claims { get; } = new()
    {
        ["iss"] = $"https://login.microsoftonline.com/{TenantId}/v2.0",
        ["aud"] = ClientId,
        ["tid"] = TenantId,
        ["oid"] = Owner,
        ["exp"] = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
        ["name"] = "Somebody Private",
        ["preferred_username"] = "somebody@private.example",
    };

    public List<(string Url, Dictionary<string, string> Form)> Calls { get; } = [];

    public List<string> Scopes { get; } = [];

    public bool NoIdentity { get; set; }

    /// <summary>Replaces the whole answer.</summary>
    public Func<CancellationToken, Task<HttpResponseMessage>>? Answer { get; set; }

    public EntraClient Client(ILogger<EntraClient> logger) => new(() => new Identity(this), this, logger);

    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static string IdToken(object claims) =>
        $"e30.{Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(claims))}.unsigned";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
        lock (Calls)
        {
            Calls.Add((request.RequestUri!.ToString(), form.ToDictionary(f => f.Key, f => f.Value.ToString())));
        }

        return Answer is null ? Json(JsonSerializer.Serialize(new { id_token = IdToken(Claims) })) : await Answer(cancellationToken);
    }

    private sealed class Identity(FakeEntra entra) : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            entra.Scopes.AddRange(requestContext.Scopes);
            return entra.NoIdentity
                ? throw new InvalidOperationException($"no identity, {Assertion}")
                : ValueTask.FromResult(new AccessToken(Assertion, DateTimeOffset.UtcNow.AddHours(1)));
        }
    }
}
