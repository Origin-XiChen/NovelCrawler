using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Mobile;

/// <summary>网卡枚举与地址分类（与 novel/netinfo.py 同语义）：热点 &gt; 虚拟组网 &gt; 有线 &gt; 无线 &gt; 其他。</summary>
public static class NetInfo
{
    public const string KindHotspot = "hotspot";
    public const string KindVirtual = "virtual";
    public const string KindEthernet = "ethernet";
    public const string KindWifi = "wifi";
    public const string KindOther = "other";

    private static readonly Dictionary<string, int> Rank = new(StringComparer.Ordinal)
    {
        [KindHotspot] = 0,
        [KindVirtual] = 1,
        [KindEthernet] = 2,
        [KindWifi] = 3,
        [KindOther] = 4,
    };

    private static readonly Dictionary<string, string> Label = new(StringComparer.Ordinal)
    {
        [KindHotspot] = "移动热点",
        [KindVirtual] = "虚拟组网",
        [KindEthernet] = "有线局域网",
        [KindWifi] = "无线局域网",
        [KindOther] = "其他网卡",
    };

    private static readonly string[] VirtualKeys =
    {
        "zerotier", "radmin", "tailscale", "hamachi", "wireguard", "wintun",
        "tap-windows", "tap-win", "openvpn", "softether", "vpn", "vmware",
        "virtualbox", "hyper-v", "vethernet", "wsl", "docker", "npcap", "loopback",
        "虚拟", "加速", "tunnel", "tun",
    };

    private static readonly string[] WifiKeys = { "wlan", "wi-fi", "wifi", "wireless", "802.11", "无线" };

    private static readonly string[] EthernetKeys = { "ethernet", "以太网", "gbe", "gigabit", "pcie", "realtek", "intel" };

    private const string HotspotNet = "192.168.137.";
    private const int IfTypeEthernet = 6;
    private const int IfTypeIeee80211 = 71;
    private const int IfTypeLoopback = 24;
    private const int IfTypeTunnel = 131;
    private const int OperStatusUp = 1;

    private sealed class Adapter
    {
        public string Ip = "";
        public string Name = "";
        public string Desc = "";
        public int IfType;
    }

    public sealed class NetAdapter
    {
        public string Ip = "";
        public string Kind = KindOther;
        public string Label = "";
        public string Name = "";
        public int Rank;
        public bool Recommended;
    }

    private static readonly object Gate = new();
    private static List<NetAdapter> _cache = new();
    private static double _cacheAt;

    private const double CacheTtl = 5.0;

    private static double NowSeconds() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    public static List<NetAdapter> Adapters(bool force = false)
    {
        lock (Gate)
        {
            var now = NowSeconds();
            if (!force && _cache.Count > 0 && now - _cacheAt < CacheTtl) return _cache.ToList();

            var items = OperatingSystem.IsWindows() ? WinAdapters() : FallbackAdapters();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<NetAdapter>();
            foreach (var item in items)
            {
                if (!seen.Add(item.Ip)) continue;
                var kind = Classify(item);
                result.Add(new NetAdapter
                {
                    Ip = item.Ip,
                    Kind = kind,
                    Label = Label.TryGetValue(kind, out var label) ? label : "其他网卡",
                    Name = item.Name,
                    Rank = Rank.TryGetValue(kind, out var rank) ? rank : 9,
                });
            }
            result = result
                .OrderBy(item => item.Rank)
                .ThenBy(item => item.Ip, StringComparer.Ordinal)
                .ToList();
            for (var i = 0; i < result.Count; i++) result[i].Recommended = i == 0;
            _cache = result;
            _cacheAt = now;
            return result.ToList();
        }
    }

    public static List<string> LocalIps(bool force = false) =>
        Adapters(force).Select(item => item.Ip).ToList();

    public static JsonArray AdaptersJson(bool force = false)
    {
        var result = new JsonArray();
        foreach (var item in Adapters(force))
        {
            result.Add(new JsonObject
            {
                ["ip"] = item.Ip,
                ["kind"] = item.Kind,
                ["label"] = item.Label,
                ["name"] = item.Name,
                ["rank"] = item.Rank,
                ["recommended"] = item.Recommended,
            });
        }
        return result;
    }

    public static string BestIp(bool force = false)
    {
        foreach (var item in Adapters(force)) return item.Ip;
        return "127.0.0.1";
    }

    /// <summary>给手机用的候选地址列表：[{url, ip, kind, label, name, recommended}]。</summary>
    public static JsonArray Candidates(int port, string scheme = "http", bool force = false)
    {
        var portText = port.ToString();
        var result = new JsonArray();
        foreach (var item in Adapters(force))
        {
            var host = item.Ip.Contains(':') && !item.Ip.StartsWith('[') ? $"[{item.Ip}]" : item.Ip;
            var url = $"{scheme}://{host}" + (portText.Length > 0 ? $":{portText}" : "");
            result.Add(new JsonObject
            {
                ["url"] = url,
                ["ip"] = item.Ip,
                ["kind"] = item.Kind,
                ["label"] = item.Label,
                ["name"] = item.Name,
                ["recommended"] = item.Recommended,
            });
        }
        return result;
    }

    private static string Classify(Adapter item)
    {
        var ip = item.Ip;
        if (ip.StartsWith(HotspotNet, StringComparison.Ordinal)) return KindHotspot;
        var text = $"{item.Name} {item.Desc}".ToLowerInvariant();
        if (text.Contains("wi-fi direct") || text.Contains("wifi direct") ||
            text.Contains("hosted network") || text.Contains("移动热点"))
        {
            return KindHotspot;
        }
        if (VirtualKeys.Any(key => text.Contains(key))) return KindVirtual;
        if (WifiKeys.Any(key => text.Contains(key))) return KindWifi;
        if (EthernetKeys.Any(key => text.Contains(key))) return KindEthernet;
        return item.IfType switch
        {
            IfTypeIeee80211 => KindWifi,
            IfTypeEthernet => KindEthernet,
            IfTypeTunnel => KindVirtual,
            _ => KindOther,
        };
    }

    // ---------------- Windows: GetAdaptersAddresses ----------------

    [StructLayout(LayoutKind.Sequential)]
    private struct SockaddrIn
    {
        public ushort Family;
        public ushort Port;
        public uint Addr;
        public long Zero1;
        public long Zero2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SocketAddress
    {
        public IntPtr lpSockaddr;
        public int iSockaddrLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IpAdapterUnicastAddress
    {
        public uint Length;
        public uint Flags;
        public IntPtr Next;
        public SocketAddress Address;
        public int PrefixOrigin;
        public int SuffixOrigin;
        public int DadState;
        public uint ValidLifetime;
        public uint PreferredLifetime;
        public uint LeaseLifetime;
        public byte OnLinkPrefixLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IpAdapterAddresses
    {
        public uint Length;
        public uint IfIndex;
        public IntPtr Next;
        public IntPtr AdapterName;
        public IntPtr FirstUnicastAddress;
        public IntPtr FirstAnycastAddress;
        public IntPtr FirstMulticastAddress;
        public IntPtr FirstDnsServerAddress;
        public IntPtr DnsSuffix;
        public IntPtr Description;
        public IntPtr FriendlyName;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public byte[] PhysicalAddress;

        public uint PhysicalAddressLength;
        public uint Flags;
        public uint Mtu;
        public uint IfType;
        public int OperStatus;
        public uint Ipv6IfIndex;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public uint[] ZoneIndices;

        public IntPtr FirstPrefix;
    }

    [DllImport("iphlpapi.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetAdaptersAddresses(uint family, uint flags, IntPtr reserved,
        IntPtr addresses, ref uint size);

    private static List<Adapter> WinAdapters()
    {
        var outItems = new List<Adapter>();
        const uint afInet = 2;
        const uint flags = 0x02 | 0x04 | 0x08; // SKIP_ANYCAST | SKIP_MULTICAST | SKIP_DNS_SERVER
        var size = 16u * 1024;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                buffer = Marshal.AllocHGlobal((int)size);
                var ret = GetAdaptersAddresses(afInet, flags, IntPtr.Zero, buffer, ref size);
                if (ret == 0)
                {
                    var node = buffer;
                    while (node != IntPtr.Zero)
                    {
                        var adapter = Marshal.PtrToStructure<IpAdapterAddresses>(node);
                        var friendly = adapter.FriendlyName != IntPtr.Zero
                            ? Marshal.PtrToStringUni(adapter.FriendlyName) ?? ""
                            : "";
                        var description = adapter.Description != IntPtr.Zero
                            ? Marshal.PtrToStringUni(adapter.Description) ?? ""
                            : "";
                        if (adapter.OperStatus == OperStatusUp && adapter.IfType != IfTypeLoopback)
                        {
                            var unicast = adapter.FirstUnicastAddress;
                            while (unicast != IntPtr.Zero)
                            {
                                var entry = Marshal.PtrToStructure<IpAdapterUnicastAddress>(unicast);
                                var ip = ReadIpv4(entry.Address.lpSockaddr);
                                if (ip.Length > 0 &&
                                    !ip.StartsWith("127.", StringComparison.Ordinal) &&
                                    !ip.StartsWith("169.254.", StringComparison.Ordinal))
                                {
                                    outItems.Add(new Adapter
                                    {
                                        Ip = ip,
                                        Name = friendly.Length > 0 ? friendly : description,
                                        Desc = description,
                                        IfType = (int)adapter.IfType,
                                    });
                                }
                                unicast = entry.Next;
                            }
                        }
                        node = adapter.Next;
                    }
                    return outItems;
                }
                if (ret != 111) return outItems; // 111 = ERROR_BUFFER_OVERFLOW
            }
            return outItems;
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
        }
    }

    private static string ReadIpv4(IntPtr sockaddr)
    {
        if (sockaddr == IntPtr.Zero) return "";
        var family = (ushort)Marshal.ReadInt16(sockaddr);
        if (family != 2) return "";
        var a = Marshal.ReadByte(sockaddr, 4);
        var b = Marshal.ReadByte(sockaddr, 5);
        var c = Marshal.ReadByte(sockaddr, 6);
        var d = Marshal.ReadByte(sockaddr, 7);
        return $"{a}.{b}.{c}.{d}";
    }

    private static List<Adapter> FallbackAdapters()
    {
        var ips = new List<string>();
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.ReceiveTimeout = 500;
            socket.Connect(new IPEndPoint(IPAddress.Parse("8.8.8.8"), 80));
            ips.Add(((IPEndPoint)socket.LocalEndPoint!).Address.ToString());
        }
        catch (SocketException)
        {
        }
        try
        {
            var host = Dns.GetHostEntry(Dns.GetHostName());
            foreach (var address in host.AddressList)
            {
                if (address.AddressFamily != AddressFamily.InterNetwork) continue;
                var ip = address.ToString();
                if (ips.Contains(ip)) continue;
                if (ip.StartsWith("127.", StringComparison.Ordinal) ||
                    ip.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                ips.Add(ip);
            }
        }
        catch (SocketException)
        {
        }
        return ips.Select(ip => new Adapter { Ip = ip }).ToList();
    }
}