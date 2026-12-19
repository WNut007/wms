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

    /// <summary>
    /// Menu link with a small status tag (WMS rebuild): "เดิม" = still the old screen, "รอทำ" = planned, not built
    /// (href null renders a disabled item). Tags go away as screens are rebuilt.
    /// </summary>
    public static IHtmlContent ItemTag(string active, string key, string? href, string icon, string label, string? tip, int count, string countCls, string tag, string tagCls)
    {
        if (href is null)
            return new HtmlString(
                $"<a class=\"sx-item sx-off\" aria-disabled=\"true\" title=\"{WebUtility.HtmlEncode(tip ?? label)}\">" +
                $"<i class=\"ti {icon}\" aria-hidden=\"true\"></i><span class=\"lbl\">{WebUtility.HtmlEncode(label)}</span><span class=\"sx-tag {tagCls}\">{WebUtility.HtmlEncode(tag)}</span></a>");
        var html = Item(active, key, href, icon, label, tip, count, countCls).ToString()!;
        return new HtmlString(html.Replace("</a>", $"<span class=\"sx-tag {tagCls}\">{WebUtility.HtmlEncode(tag)}</span></a>"));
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

    /// <summary>
    /// Sub-group inside a group (e.g. ตั้งค่าคลัง › กลยุทธ์): a small collapsible heading with indented items.
    /// Not part of the group accordion; open by default. Close with <see cref="SubClose"/>.
    /// </summary>
    public static IHtmlContent SubOpen(string active, string key, string icon, string label, string[] keys)
    {
        var has = keys.Contains(active);
        return new HtmlString(
            $"<div class=\"sx-sg{(has ? " has-active" : "")}\" data-sub=\"{key}\">" +
            $"<button type=\"button\" class=\"sx-sgbtn\" aria-expanded=\"true\"><i class=\"ti {icon}\" aria-hidden=\"true\"></i>" +
            $"<span class=\"lbl\">{WebUtility.HtmlEncode(label)}</span><i class=\"ti ti-chevron-down chev\" aria-hidden=\"true\"></i></button><div class=\"sx-sgi\">");
    }

    public static IHtmlContent SubClose() => new HtmlString("</div></div>");
}
