using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Obsview.Web;

/// <summary>
/// What /mcp sends of a log line: anyone can get text into one, so its first line only, without
/// addresses, user agents, credentials or query strings. The pages show lines whole, but for query strings.
/// </summary>
public static partial class Redact
{
    private const string Mask = "…";

    // What a dump of a request may carry that its sender chose or that lets someone in.
    private const string Private = @"[\w-]*(?:agent|authorization|cookie)[\w-]*";

    // A timeout, so no line can hold a request up; one that runs out sends nothing.
    private const int Timeout = 200;

    [GeneratedRegex(@"(?<![0-9.])(?:[0-9]{1,3}\.){3}[0-9]{1,3}(?!\.?[0-9])", RegexOptions.None, Timeout)]
    private static partial Regex IPv4();

    [GeneratedRegex(@"(?<!\w)(?=[:0-9A-Fa-f]*[0-9A-Fa-f])(?:[0-9A-Fa-f]{0,4}:){2,8}[0-9A-Fa-f]{0,4}(?![\w:])", RegexOptions.None, Timeout)]
    private static partial Regex IPv6();

    /// <summary>A quoted key or a header tuple: <c>'user-agent': '…'</c>, <c>(b'user-agent', b'…')</c>.</summary>
    [GeneratedRegex(@"(b?[""']" + Private + @"[""']\s*[:,]\s*b?)([""'])(?:(?!\2)[^\\]|\\.)*\2?", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex Quoted();

    [GeneratedRegex(@"(\b(?:" + Private + @"|ua)=)(?:""(?:[^""\\\n]|\\.)*""?|[^\s,;&]*)", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex Pair();

    [GeneratedRegex(@"(\b(?:" + Private + @"|ua)[ \t]*:[ \t]*)[^\r\n]*", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex Header();

    /// <summary>A combined access-log line ends with the user agent, quoted.</summary>
    [GeneratedRegex(@"(""[A-Z]+ [^""\n]* HTTP/[0-9.]+""[ \t]+[0-9]{3}\b[^\n]*?"")[^""\n]*(""?[ \t]*)$", RegexOptions.None, Timeout)]
    private static partial Regex Access();

    [GeneratedRegex(@"(?<=[\w/.-])\?[^\s""'<>)\]]+", RegexOptions.None, Timeout)]
    private static partial Regex Query();

    public static string? Sample(string? message)
    {
        if (message is null)
        {
            return null;
        }

        var first = message.Split('\n')[0].TrimEnd('\r');
        try
        {
            return Masked(first);
        }
        catch (RegexMatchTimeoutException)
        {
            return Mask;
        }
    }

    private static string Masked(string text)
    {
        text = IPv4().Replace(text, m => m.Value.Split('.').All(part => int.Parse(part, CultureInfo.InvariantCulture) <= 255) ? Mask : m.Value);
        text = IPv6().Replace(text, m => WithoutAddress(m.Value));
        text = Quoted().Replace(text, m => $"{m.Groups[1].Value}{m.Groups[2].Value}{Mask}{m.Groups[2].Value}");
        text = Header().Replace(Pair().Replace(text, "$1" + Mask), "$1" + Mask);
        text = Access().Replace(text, "$1" + Mask + "$2");
        return Query().Replace(text, "?" + Mask);
    }

    /// <summary>A label before it, as in <c>addr:2001:db8::1</c>, may itself look like hex.</summary>
    private static string WithoutAddress(string found)
    {
        foreach (var at in found.Select((c, i) => (c, i)).Where(x => x.c == ':').Select(x => x.i + 1).Prepend(0))
        {
            if (IPAddress.TryParse(found[at..], out var address) && address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                return found[..at] + Mask;
            }
        }

        return found;
    }
}
