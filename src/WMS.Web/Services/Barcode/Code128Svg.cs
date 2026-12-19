using System.Text;
using QRCoder;

namespace WMS.Web.Services.Barcode;

// Code 128 (set B) as inline SVG for print pages (carton labels, manifests). No image files, prints sharp at any DPI.
public static class Code128Svg
{
    // Bar/space module widths for symbol values 0..106 (106 = stop, 7 elements).
    private static readonly string[] Patterns =
    {
        "212222","222122","222221","121223","121322","131222","122213","122312","132212","221213",
        "221312","231212","112232","122132","122231","113222","123122","123221","223211","221132",
        "221231","213212","223112","312131","311222","321122","321221","312212","322112","322211",
        "212123","212321","232121","111323","131123","131321","112313","132113","132311","211313",
        "231113","231311","112133","112331","132131","113123","113321","133121","313121","211331",
        "231131","213113","213311","213131","311123","311321","331121","312113","312311","332111",
        "314111","221411","431111","111224","111422","121124","121421","141122","141221","112214",
        "112412","122114","122411","142112","142211","241211","221114","413111","241112","134111",
        "111242","121142","121241","114212","124112","124211","411212","421112","421211","212141",
        "214121","412121","111143","111341","131141","114113","114311","411113","411311","113141",
        "114131","311141","411131","211412","211214","211232","2331112",
    };

    public static string Svg(string text, int height = 48, double module = 1.6, bool showText = false)
    {
        text ??= "";
        var codes = new List<int> { 104 };          // Start B
        foreach (var ch in text)
        {
            var v = ch - 32;
            codes.Add(v is >= 0 and <= 94 ? v : 0);
        }
        var sum = 104;
        for (var i = 1; i < codes.Count; i++) sum += codes[i] * i;
        codes.Add(sum % 103);
        codes.Add(106);

        var widths = new StringBuilder();
        foreach (var c in codes) widths.Append(Patterns[c]);
        var total = 20; // quiet zones 10 + 10
        foreach (var w in widths.ToString()) total += w - '0';

        var sb = new StringBuilder();
        var h = showText ? height + 16 : height;
        sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {total} {h}\" width=\"{(total * module).ToString(System.Globalization.CultureInfo.InvariantCulture)}\" height=\"{h}\" preserveAspectRatio=\"none\" shape-rendering=\"crispEdges\"><rect width=\"{total}\" height=\"{h}\" fill=\"#fff\"/>");
        var x = 10;
        var bar = true;
        foreach (var w in widths.ToString())
        {
            var n = w - '0';
            if (bar) sb.Append($"<rect x=\"{x}\" y=\"0\" width=\"{n}\" height=\"{height}\" fill=\"#000\"/>");
            x += n;
            bar = !bar;
        }
        if (showText)
            sb.Append($"<text x=\"{total / 2}\" y=\"{height + 13}\" text-anchor=\"middle\" font-family=\"monospace\" font-size=\"12\">{System.Net.WebUtility.HtmlEncode(text)}</text>");
        sb.Append("</svg>");
        return sb.ToString();
    }

    public static string QrSvg(string text, int pixelsPerModule = 3)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(text ?? "", QRCodeGenerator.ECCLevel.M);
        return new SvgQRCode(data).GetGraphic(pixelsPerModule);
    }
}
