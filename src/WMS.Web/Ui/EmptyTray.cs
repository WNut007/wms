using Microsoft.AspNetCore.Html;

namespace WMS.Web;

/// <summary>
/// Shared "nothing here / not found" illustration (empty tray, filled + soft shadow,
/// no tile or border). Used by every empty state in OMS and WMS so they all look the same.
/// Colours come from theme tokens via CSS (oms.css, svg.et-ico).
/// </summary>
public static class EmptyTray
{
    public static readonly HtmlString Icon = new(
        "<svg class=\"et-ico\" viewBox=\"0 0 96 72\" aria-hidden=\"true\" focusable=\"false\">" +
        "<ellipse class=\"et-sh\" cx=\"48\" cy=\"63\" rx=\"36\" ry=\"4\"/>" +
        "<path class=\"et-b\" d=\"M14 40 L24 22 H72 L82 40 V54 Q82 57 79 57 H17 Q14 57 14 54 Z\"/>" +
        "<path class=\"et-i\" d=\"M14 40 H34 L38 46 H58 L62 40 H82 V54 Q82 57 79 57 H17 Q14 57 14 54 Z\"/>" +
        "<path class=\"et-d\" d=\"M40 6 V12 M48 3 V13 M56 6 V12\"/>" +
        "</svg>");
}
