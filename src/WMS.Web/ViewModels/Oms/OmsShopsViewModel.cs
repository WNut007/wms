using WMS.BLL.Services.Oms.Platforms;
using WMS.DAL.Common;
using WMS.DAL.Repositories.Oms;

namespace WMS.Web.ViewModels.Oms;

public sealed class OmsShopsViewModel
{
    public LookupItem Owner { get; init; } = default!;
    public IReadOnlyList<PlatformAppView> Apps { get; init; } = Array.Empty<PlatformAppView>();
    public IReadOnlyList<PlatformShopRow> Shops { get; init; } = Array.Empty<PlatformShopRow>();

    public static string Icon(string channelCode) => channelCode switch
    {
        "SHOPEE" => "ti-shopping-bag",
        "LAZADA" => "ti-heart-handshake",
        "TIKTOK" => "ti-brand-tiktok",
        _ => "ti-building-store",
    };
}

public sealed class OmsPlatformAppsViewModel
{
    public IReadOnlyList<PlatformAppView> Apps { get; init; } = Array.Empty<PlatformAppView>();
    public IReadOnlyDictionary<string, string> CallbackUrls { get; init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> WebhookUrls { get; init; } = new Dictionary<string, string>();
}

public sealed class OmsPlatformAppForm
{
    public string ChannelCode { get; set; } = "";
    public string Environment { get; set; } = "Production";
    public string AppKey { get; set; } = "";
    public string? AppSecret { get; set; }
    public string? WebhookSecret { get; set; }
    public bool ClearWebhookSecret { get; set; }
    public string? ApiBaseUrl { get; set; }
    public int? RateLimitPerMinute { get; set; }
    public string? ServiceId { get; set; }

    public PlatformAppInput ToInput() => new(
        ChannelCode.Trim().ToUpperInvariant(), Environment, AppKey.Trim(), AppSecret, WebhookSecret,
        ClearWebhookSecret, ApiBaseUrl, RateLimitPerMinute, ServiceId);
}
