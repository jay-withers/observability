using System.Security.Cryptography;
using System.Text;

namespace Obsview.Web;

/// <summary>
/// /mcp's own door: a bearer token, never the passcode cookie, and POST only. With no token set
/// there is no such page.
/// </summary>
public static class McpGate
{
    public const string Path = "/mcp";

    /// <summary>Routing ignores case, so <c>/MCP</c> and <c>/mcp/</c> reach the handler too.</summary>
    public static bool Covers(PathString path) => path.StartsWithSegments(Path, StringComparison.OrdinalIgnoreCase);

    /// <summary>As UTF-8 bytes, the way Kestrel decodes the header, in constant time. An empty token matches nothing.</summary>
    public static bool Matches(string presented, string token)
    {
        ArgumentNullException.ThrowIfNull(presented);
        ArgumentNullException.ThrowIfNull(token);
        return token.Length > 0 && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(token));
    }

    public static IApplicationBuilder UseMcpGate(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        if (!Covers(context.Request.Path))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var token = context.RequestServices.GetRequiredService<Settings>().McpToken.Trim();
        if (token.Length == 0)
        {
            await Refuse(context, StatusCodes.Status404NotFound, "Not Found").ConfigureAwait(false);
            return;
        }

        if (!Matches(Bearer(context.Request), token))
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
            await Refuse(context, StatusCodes.Status401Unauthorized, "Unauthorized").ConfigureAwait(false);
            return;
        }

        // No GET: a standing event stream would keep the replica from scaling to zero.
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.Headers.Allow = "POST";
            await Refuse(context, StatusCodes.Status405MethodNotAllowed, "Method Not Allowed").ConfigureAwait(false);
            return;
        }

        await next(context).ConfigureAwait(false);
    });

    private static string Bearer(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        var space = header.IndexOf(' ', StringComparison.Ordinal);
        return space > 0 && header[..space].Equals("Bearer", StringComparison.OrdinalIgnoreCase) ? header[(space + 1)..].Trim() : "";
    }

    private static Task Refuse(HttpContext context, int status, string detail)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new Dictionary<string, string>(StringComparer.Ordinal) { ["detail"] = detail });
    }
}
