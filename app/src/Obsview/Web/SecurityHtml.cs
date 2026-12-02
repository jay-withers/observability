using Microsoft.AspNetCore.Html;

namespace Obsview.Web;

/// <summary>The severity badge both Security pages draw.</summary>
public static class SecurityHtml
{
    /// <summary>A dot coloured for <paramref name="level"/> (a severity or ZAP risk), beside <paramref name="label"/>.</summary>
    public static IHtmlContent Badge(string level, string label)
    {
        var html = new HtmlContentBuilder();
        html.AppendHtml($"<span class=\"badge {Vulnerabilities.Tone(level)}\">");
        html.Append(label);
        html.AppendHtml("</span>");
        return html;
    }
}
