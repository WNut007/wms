using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Options;
using WMS.BLL.Services.Oms.External;

namespace WMS.Web.Services.Oms.External;

// POSTs a webhook to a customer's own warehouse system. The URL is typed in by a
// tenant user, so the client refuses to connect to loopback, private, link-local
// and other internal addresses (checked on the address actually dialled, which
// also covers DNS names that resolve to such addresses) and never follows redirects.
public sealed class ExternalWmsWebhookSender : IExternalWmsWebhookSender
{
    public const string ClientName = "oms-external-wms";
    private readonly IHttpClientFactory _clients;

    public ExternalWmsWebhookSender(IHttpClientFactory clients) => _clients = clients;

    public async Task<WebhookSendResult> SendAsync(string url, IReadOnlyDictionary<string, string> headers, string body, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
        try
        {
            using var resp = await _clients.CreateClient(ClientName).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            return resp.IsSuccessStatusCode
                ? new WebhookSendResult(true, (int)resp.StatusCode, null)
                : new WebhookSendResult(false, (int)resp.StatusCode, resp.ReasonPhrase);
        }
        catch (HttpRequestException ex)
        {
            return new WebhookSendResult(false, null, ex.InnerException?.Message ?? ex.Message);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new WebhookSendResult(false, null, "timeout");
        }
    }

    public static SocketsHttpHandler CreateHandler(IServiceProvider sp)
    {
        var options = sp.GetRequiredService<IOptions<ExternalWmsOptions>>().Value;
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = async (ctx, ct) =>
            {
                var addresses = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct);
                var allowed = addresses.Where(a => options.AllowPrivateWebhookAddresses || IsPublic(a)).ToList();
                if (allowed.Count == 0)
                    throw new HttpRequestException($"Webhook host {ctx.DnsEndPoint.Host} is not a public address.");
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(allowed.ToArray(), ctx.DnsEndPoint.Port, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
    }

    public static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return false;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return !(b[0] == 10
                || b[0] == 0
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)     // carrier-grade NAT
                || (b[0] == 169 && b[1] == 254)                    // link-local / cloud metadata
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 192 && b[1] == 0 && b[2] == 0)
                || (b[0] == 198 && (b[1] == 18 || b[1] == 19))
                || b[0] >= 224);                                   // multicast / reserved
        }
        if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast) return false;
        var first = ip.GetAddressBytes()[0];
        return (first & 0xFE) != 0xFC;                             // unique local fc00::/7
    }
}
