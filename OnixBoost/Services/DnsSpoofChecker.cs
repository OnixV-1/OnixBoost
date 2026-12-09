using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace OnixBoost.Services;

public enum DnsVerdict { Ok, Spoofed, Unknown }

public sealed record DnsHostCheck(string Host, DnsVerdict Verdict, string Detail);

public sealed record DnsCheckResult(DnsHostCheck[] Hosts)
{
    public bool AnySpoofed => Hosts.Any(h => h.Verdict == DnsVerdict.Spoofed);
    public bool AllOk => Hosts.Length > 0 && Hosts.All(h => h.Verdict == DnsVerdict.Ok);
}

/// <summary>
/// Compare local DNS answers for Discord/YouTube with public resolvers.
/// Spoofed answers often break every Soft strategy.
/// </summary>
public static class DnsSpoofChecker
{
    private static readonly string[] WatchHosts =
    {
        "discord.com",
        "gateway.discord.gg",
        "www.youtube.com",
        "googlevideo.com",
    };

    private static readonly (string Name, string Ip)[] PublicResolvers =
    {
        ("Cloudflare", "1.1.1.1"),
        ("Google", "8.8.8.8"),
        ("AdGuard", "94.140.14.14"),
    };

    public static async Task<DnsCheckResult> CheckAsync(CancellationToken ct = default)
    {
        var list = new List<DnsHostCheck>();
        foreach (var host in WatchHosts)
        {
            ct.ThrowIfCancellationRequested();
            list.Add(await CheckHostAsync(host, ct));
        }
        return new DnsCheckResult(list.ToArray());
    }

    private static async Task<DnsHostCheck> CheckHostAsync(string host, CancellationToken ct)
    {
        HashSet<string> local;
        try { local = await ResolveViaSystemAsync(host, ct); }
        catch (Exception ex)
        {
            return new DnsHostCheck(host, DnsVerdict.Unknown, "local DNS: " + ex.Message);
        }

        if (local.Count == 0)
            return new DnsHostCheck(host, DnsVerdict.Unknown, "local DNS: empty");

        var publicHits = new List<string>();
        foreach (var (name, ip) in PublicResolvers)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var set = await ResolveViaUdpAsync(host, ip, ct);
                if (set.Count > 0)
                {
                    publicHits.Add(name + ":" + string.Join(",", set.Take(2)));
                    if (local.Overlaps(set))
                        return new DnsHostCheck(host, DnsVerdict.Ok, "совпало с " + name);
                }
            }
            catch { /* try next */ }
        }

        if (publicHits.Count == 0)
            return new DnsHostCheck(host, DnsVerdict.Unknown, "public DNS недоступны · local=" + string.Join(",", local.Take(2)));

        // Local answered but never overlapped public — likely ISP spoof/sinkhole
        return new DnsHostCheck(host, DnsVerdict.Spoofed,
            "подмена? local=" + string.Join(",", local.Take(2)) + " · ref=" + publicHits[0]);
    }

    private static async Task<HashSet<string>> ResolveViaSystemAsync(string host, CancellationToken ct)
    {
        var addrs = await Dns.GetHostAddressesAsync(host, ct);
        return addrs
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
            .Select(a => a.ToString())
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Minimal DNS A query over UDP to a specific resolver.</summary>
    private static async Task<HashSet<string>> ResolveViaUdpAsync(string host, string resolverIp, CancellationToken ct)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var query = BuildQuery(host);
        using var udp = new UdpClient();
        udp.Client.ReceiveTimeout = 2500;
        udp.Client.SendTimeout = 2500;
        await udp.SendAsync(query, query.Length, resolverIp, 53);
        using var reg = ct.Register(() => { try { udp.Close(); } catch { } });
        var resp = await udp.ReceiveAsync(ct);
        ParseARecords(resp.Buffer, result);
        return result;
    }

    private static byte[] BuildQuery(string host)
    {
        var id = (ushort)Random.Shared.Next(1, 65535);
        var labels = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var nameLen = labels.Sum(l => 1 + l.Length) + 1;
        var buf = new byte[12 + nameLen + 4];
        buf[0] = (byte)(id >> 8); buf[1] = (byte)id;
        buf[2] = 0x01; // RD
        buf[5] = 1; // QDCOUNT
        var o = 12;
        foreach (var label in labels)
        {
            buf[o++] = (byte)label.Length;
            foreach (var ch in label) buf[o++] = (byte)ch;
        }
        buf[o++] = 0;
        buf[o++] = 0; buf[o++] = 1; // A
        buf[o++] = 0; buf[o] = 1;   // IN
        return buf;
    }

    private static void ParseARecords(byte[] data, HashSet<string> into)
    {
        if (data.Length < 12) return;
        int qd = (data[4] << 8) | data[5];
        int an = (data[6] << 8) | data[7];
        int o = 12;
        for (var i = 0; i < qd && o < data.Length; i++)
        {
            o = SkipName(data, o);
            o += 4;
        }
        for (var i = 0; i < an && o + 10 <= data.Length; i++)
        {
            o = SkipName(data, o);
            if (o + 10 > data.Length) break;
            int type = (data[o] << 8) | data[o + 1];
            int rdlen = (data[o + 8] << 8) | data[o + 9];
            o += 10;
            if (type == 1 && rdlen == 4 && o + 4 <= data.Length)
                into.Add($"{data[o]}.{data[o + 1]}.{data[o + 2]}.{data[o + 3]}");
            o += rdlen;
        }
    }

    private static int SkipName(byte[] data, int o)
    {
        while (o < data.Length)
        {
            var len = data[o];
            if (len == 0) return o + 1;
            if ((len & 0xC0) == 0xC0) return o + 2;
            o += 1 + len;
        }
        return o;
    }
}
