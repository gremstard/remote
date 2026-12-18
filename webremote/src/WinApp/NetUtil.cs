using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace WebRemote.WinApp;

static class NetUtil
{
    /// <summary>All usable local IPv4 addresses; the Windows Mobile Hotspot address (192.168.137.x) first.</summary>
    public static List<(IPAddress Ip, string Adapter)> LocalIPv4()
    {
        var list = new List<(IPAddress, string)>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var b = ua.Address.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254) continue; // link-local / no DHCP
                list.Add((ua.Address, ni.Name));
            }
        }
        return list.OrderBy(x => IsHotspot(x.Item1) ? 0 : x.Item2.Contains("Local Area Connection*", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
                   .ThenBy(x => x.Item2).ToList();
    }

    public static bool IsHotspot(IPAddress ip) { var b = ip.GetAddressBytes(); return b[0] == 192 && b[1] == 168 && b[2] == 137; }
}
