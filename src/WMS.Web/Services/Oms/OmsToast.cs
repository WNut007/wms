using System.Text.Json;

namespace WMS.Web.Services.Oms;

// htmx response trigger: shows a toast and (on success) tells the page to reload its parts.
public static class OmsToast
{
    public static void Set(HttpResponse response, string message, bool changed = true)
    {
        var d = new Dictionary<string, object> { ["omsToast"] = message };
        if (changed) d["omsChanged"] = true;
        response.Headers["HX-Trigger"] = JsonSerializer.Serialize(d);
    }
}
