using System.Net;
using Microsoft.AspNetCore.Html;

namespace WMS.Web.Services.Oms;

/// <summary>Markup helpers for the OMS left menu in _OmsLayout (QMS-style items and collapsible groups).</summary>
public static class OmsNavHtml
{
    /// <summary>One menu link. <paramref name="count"/> &gt; 0 shows a count pill (a corner dot in the icon rail).</summary>
    public static IHtmlContent Item(string active, string key, string? href, string icon, string label, string? tip, int count, string countCls)
    {
        var on = key == active;
        var cnt = count > 0
            ? $"<span class=\"cnt {countCls}\">{(count > 999 ? "999+" : count.ToString("N0"))}</span>"
            : "";
        return new HtmlString(
            $"<a class=\"sx-item{(on ? " active" : "")}\" href=\"{WebUtility.HtmlEncode(href)}\" title=\"{WebUtility.HtmlEncode(tip ?? label)}\"{(on ? " aria-current=\"page\"" : "")}>" +
            $"<i class=\"ti {icon}\" aria-hidden=\"true\"></i><span class=\"lbl\">{WebUtility.HtmlEncode(label)}</span>{cnt}</a>");
    }

    /// <summary>Opens a collapsible group; close it with <see cref="GroupClose"/>.</summary>
    public static IHtmlContent GroupOpen(string active, string key, string icon, string label, string[] keys)
    {
        var has = keys.Contains(active);
        var l = WebUtility.HtmlEncode(label);
        return new HtmlString(
            $"<div class=\"sx-group{(has ? " has-active" : "")}\" data-group=\"{key}\">" +
            $"<button type=\"button\" class=\"sx-gbtn\" aria-expanded=\"true\"><i class=\"ti {icon} g\" aria-hidden=\"true\"></i>" +
            $"<span class=\"lbl\">{l}</span><i class=\"ti ti-chevron-down chev\" aria-hidden=\"true\"></i></button><div class=\"sx-items\">");
    }

    public static IHtmlContent GroupClose() => new HtmlString("</div></div>");
}
