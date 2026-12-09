using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;

namespace OnixBoost.Services;

/// <summary>Best-effort detection of active full-tunnel VPN adapters that break Soft/HY2.</summary>
public static class VpnPresence
{
    private static readonly string[] NameHints =
    {
        "wireguard", "wg-quick", "nordlynx", "nordvpn", "openvpn", "ovpn",
        "tun2socks", "wintun", "tap-windows", "tap0901", "proton", "mullvad",
        "expressvpn", "surfshark", "outline", "amnezia", "cloak", "utun",
    };

    public static IReadOnlyList<string> FindActive()
    {
        var found = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback) continue;
                var name = (nic.Name + " " + nic.Description).ToLowerInvariant();
                if (name.Contains("onixboost", StringComparison.Ordinal)) continue;
                if (NameHints.Any(h => name.Contains(h, StringComparison.Ordinal)))
                    found.Add(string.IsNullOrWhiteSpace(nic.Description) ? nic.Name : nic.Description);
            }
        }
        catch { }
        return found.Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToList();
    }
}
