using System.Net;

namespace WMS.Api.Infrastructure;

public static class IpAllowlist
{
    // Empty list = any IP. Entries are addresses or CIDR ranges (validated when saved on the clients screen).
    public static bool Allows(IReadOnlyList<string> list, IPAddress? ip)
    {
        if (list.Count == 0) return true;
        if (ip is null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        foreach (var e in list)
        {
            if (e.Contains('/'))
            {
                if (IPNetwork.TryParse(e, out var net) && net.Contains(ip)) return true;
            }
            else if (IPAddress.TryParse(e, out var one) && one.Equals(ip)) return true;
        }
        return false;
    }
}
