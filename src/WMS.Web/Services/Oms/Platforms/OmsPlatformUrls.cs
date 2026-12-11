namespace WMS.Web.Services.Oms.Platforms;

// The URLs a tenant registers in each platform's developer console. Behind a
// reverse proxy set Oms:PublicBaseUrl so they match what the platform calls.
public static class OmsPlatformUrls
{
    public static string BaseUrl(HttpRequest request, IConfiguration config)
    {
        var configured = config["Oms:PublicBaseUrl"];
        return string.IsNullOrWhiteSpace(configured)
            ? $"{request.Scheme}://{request.Host}{request.PathBase}"
            : configured.TrimEnd('/');
    }

    public static string Callback(HttpRequest request, IConfiguration config, string channelCode) =>
        $"{BaseUrl(request, config)}/Oms/Shops/Callback/{channelCode.ToLowerInvariant()}";

    public static string Webhook(HttpRequest request, IConfiguration config, string channelCode, string tenantCode) =>
        $"{BaseUrl(request, config)}/hooks/oms/{channelCode.ToLowerInvariant()}/{Uri.EscapeDataString(tenantCode)}";
}
