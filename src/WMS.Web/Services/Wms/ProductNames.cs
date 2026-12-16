namespace WMS.Web.Services.Wms;

// Product name on printed WMS documents (Nut007 2026-12-16): screens show Thai + English; documents use the
// Storer's language (oms.OwnerSettings.DocLanguage th | en | both), which the printer can switch per print.
public static class ProductNames
{
    public static readonly string[] Languages = { "th", "en", "both" };

    public static string? Pick(string? lang) => lang is "th" or "en" or "both" ? lang : null;

    public static string Doc(string name, string? nameEn, string? lang) => lang switch
    {
        "en" => string.IsNullOrWhiteSpace(nameEn) ? name : nameEn!,
        "both" => string.IsNullOrWhiteSpace(nameEn) ? name : name + " / " + nameEn,
        _ => name,
    };

    public static string Label(string lang) => lang switch { "en" => "อังกฤษ", "both" => "ไทย + อังกฤษ", _ => "ไทย" };
}
