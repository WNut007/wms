using System.Net;
using System.Text;

namespace WMS.UnitTests.Services.Oms.Platforms;

// Answers platform calls from canned JSON by path and records every request,
// so adapter tests run with no network and no keys.
internal sealed class FakePlatformHttp : HttpMessageHandler
{
    private readonly List<(string PathContains, HttpStatusCode Status, string Body)> _routes = new();
    public List<(HttpMethod Method, Uri Uri, string? Body)> Requests { get; } = new();

    public FakePlatformHttp On(string pathContains, string json, HttpStatusCode status = HttpStatusCode.OK)
    {
        _routes.Add((pathContains, status, json));
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        Requests.Add((request.Method, request.RequestUri!, body));
        var route = _routes.FirstOrDefault(r => request.RequestUri!.AbsolutePath.Contains(r.PathContains, StringComparison.Ordinal));
        if (route.Body is null) return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
        return new HttpResponseMessage(route.Status) { Content = new StringContent(route.Body, Encoding.UTF8, "application/json") };
    }

    public static Dictionary<string, string> QueryOf(Uri uri) =>
        uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => p.Length > 1 ? Uri.UnescapeDataString(p[1].Replace('+', ' ')) : "");
}
