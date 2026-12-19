using QRCoder;

namespace WMS.Web.Services.Oms;

// Inline SVG QR codes for printed documents (no image round-trip, prints sharp).
public static class OmsQr
{
    public static string Svg(string text, int pixelsPerModule = 3)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        return new SvgQRCode(data).GetGraphic(pixelsPerModule);
    }
}
