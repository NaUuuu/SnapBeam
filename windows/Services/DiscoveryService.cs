using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace SnapBeam.Services;

public sealed class LanInterfaceInfo
{
    public required IPAddress Address { get; init; }
    public required IPAddress SubnetMask { get; init; }
    public required IPAddress BroadcastAddress { get; init; }
    public required string AdapterName { get; init; }
    public required int Priority { get; init; }
}

/// <summary>
/// Dual LAN auto-discovery service:
/// 1) UDP Broadcast Responder &amp; Beacon (port 45820) — works even without Bonjour on Windows
/// 2) Embedded Pure-C# mDNS / Bonjour Responder (_snapbeam._tcp.local. on 224.0.0.251:5353)
/// </summary>
public sealed class DiscoveryService : IDisposable
{
    private readonly SettingsService _settingsService;
    private CancellationTokenSource? _cts;
    private Task? _udpTask;
    private Task? _beaconTask;
    private Task? _mdnsTask;

    private const string MdnsMulticastIp = "224.0.0.251";
    private const int MdnsPort = 5353;

    public DiscoveryService(SettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    public void Start()
    {
        Stop();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _udpTask = Task.Run(() => RunUdpResponderAsync(token), token);
        _beaconTask = Task.Run(() => RunUdpBeaconAsync(token), token);
        _mdnsTask = Task.Run(() => RunMdnsResponderAsync(token), token);
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
            _cts?.Dispose();
        }
        catch { }
        _cts = null;
    }

    public void Dispose() => Stop();

    /// <summary>
    /// Returns physical LAN IPv4 interfaces sorted by priority (filtering out VPN/TUN, WSL, Docker, Loopback, APIPA).
    /// </summary>
    public static List<LanInterfaceInfo> GetLanInterfaces()
    {
        var results = new List<LanInterfaceInfo>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var desc = $"{ni.Name} {ni.Description}".ToLowerInvariant();
                if (desc.Contains("clash") || desc.Contains("mihomo") || desc.Contains("sing-box") ||
                    desc.Contains("wintun") || desc.Contains("wireguard") || desc.Contains("tailscale") ||
                    desc.Contains("zerotier") || desc.Contains("vethernet") || desc.Contains("wsl") ||
                    desc.Contains("hyper-v") || desc.Contains("vmware") || desc.Contains("virtualbox") ||
                    desc.Contains("docker") || desc.Contains("nordlynx") || desc.Contains("radmin"))
                {
                    continue;
                }

                var props = ni.GetIPProperties();
                bool hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(g.Address));

                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var bytes = uni.Address.GetAddressBytes();

                    // Filter loopback (127.x), APIPA (169.254.x), fake-ip (198.18.x / 198.19.x)
                    if (bytes[0] == 127) continue;
                    if (bytes[0] == 169 && bytes[1] == 254) continue;
                    if (bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19)) continue;

                    var mask = uni.IPv4Mask ?? IPAddress.Parse("255.255.255.0");
                    var maskBytes = mask.GetAddressBytes();
                    var bcastBytes = new byte[4];
                    for (int i = 0; i < 4; i++)
                        bcastBytes[i] = (byte)(bytes[i] | ~maskBytes[i]);

                    int priority = 0;
                    if (hasGateway) priority += 100;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) priority += 30;
                    else if (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet) priority += 40;
                    if (bytes[0] == 192 && bytes[1] == 168) priority += 20;
                    else if (bytes[0] == 10) priority += 15;
                    else if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) priority += 10;

                    results.Add(new LanInterfaceInfo
                    {
                        Address = uni.Address,
                        SubnetMask = mask,
                        BroadcastAddress = new IPAddress(bcastBytes),
                        AdapterName = ni.Name,
                        Priority = priority
                    });
                }
            }
        }
        catch { }

        return results.OrderByDescending(x => x.Priority).ToList();
    }

    public static string GetPrimaryLanIp()
    {
        var list = GetLanInterfaces();
        return list.FirstOrDefault()?.Address.ToString() ?? "127.0.0.1";
    }

    private static string PickBestLocalIpForRemote(IPAddress remoteIp)
    {
        var interfaces = GetLanInterfaces();
        if (interfaces.Count == 0) return "127.0.0.1";

        var remoteBytes = remoteIp.GetAddressBytes();
        if (remoteBytes.Length == 4)
        {
            foreach (var iface in interfaces)
            {
                var localBytes = iface.Address.GetAddressBytes();
                var maskBytes = iface.SubnetMask.GetAddressBytes();
                bool sameSubnet = true;
                for (int i = 0; i < 4; i++)
                {
                    if ((localBytes[i] & maskBytes[i]) != (remoteBytes[i] & maskBytes[i]))
                    {
                        sameSubnet = false;
                        break;
                    }
                }
                if (sameSubnet) return iface.Address.ToString();
            }
        }

        return interfaces[0].Address.ToString();
    }

    private byte[] BuildDiscoveryJsonBytes(string localIp)
    {
        var s = _settingsService.Settings;
        var payload = new
        {
            app = "SnapBeam",
            version = "1.0.0",
            id = s.InstanceId,
            name = s.DeviceName,
            ip = localIp,
            port = s.Port
        };
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
    }

    private async Task RunUdpResponderAsync(CancellationToken ct)
    {
        var port = _settingsService.Settings.DiscoveryPort;
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));
            udp.EnableBroadcast = true;
        }
        catch (Exception ex)
        {
            try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "snapbeam.log"), $"[{DateTime.Now:O}] UDP bind error: {ex}\n"); } catch { }
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(ct);
                var msg = Encoding.UTF8.GetString(result.Buffer);
                if (msg.StartsWith("SNAPBEAM_DISCOVER", StringComparison.Ordinal))
                {
                    var bestIp = PickBestLocalIpForRemote(result.RemoteEndPoint.Address);
                    var reply = BuildDiscoveryJsonBytes(bestIp);
                    await udp.SendAsync(reply, reply.Length, result.RemoteEndPoint);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task RunUdpBeaconAsync(CancellationToken ct)
    {
        var port = _settingsService.Settings.DiscoveryPort;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var interfaces = GetLanInterfaces();
                foreach (var iface in interfaces)
                {
                    try
                    {
                        using var sender = new UdpClient(new IPEndPoint(iface.Address, 0));
                        sender.EnableBroadcast = true;
                        var data = BuildDiscoveryJsonBytes(iface.Address.ToString());
                        await sender.SendAsync(data, data.Length, new IPEndPoint(iface.BroadcastAddress, port));
                        await sender.SendAsync(data, data.Length, new IPEndPoint(IPAddress.Broadcast, port));
                    }
                    catch { }
                }
            }
            catch { }

            try { await Task.Delay(2500, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task RunMdnsResponderAsync(CancellationToken ct)
    {
        using var udp = new UdpClient();
        try
        {
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
            var multicastAddr = IPAddress.Parse(MdnsMulticastIp);

            foreach (var iface in GetLanInterfaces())
            {
                try { udp.JoinMulticastGroup(multicastAddr, iface.Address); } catch { }
            }
            try { udp.JoinMulticastGroup(multicastAddr); } catch { }
        }
        catch
        {
            return;
        }

        // Send initial unsolicited announcements so waiting iPhones discover immediately
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < 3 && !ct.IsCancellationRequested; i++)
            {
                SendMdnsAnnouncementToAllInterfaces();
                try { await Task.Delay(1500, ct); } catch { break; }
            }
        }, ct);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(ct);
                var buf = result.Buffer;
                if (buf.Length < 12) continue;

                // Only respond to queries (QR bit == 0)
                if ((buf[2] & 0x80) != 0) continue;

                // Quick case-insensitive scan for "_snapbeam" or "_services" in DNS query payload
                var ascii = Encoding.ASCII.GetString(buf);
                if (ascii.Contains("_snapbeam", StringComparison.OrdinalIgnoreCase))
                {
                    var bestIp = PickBestLocalIpForRemote(result.RemoteEndPoint.Address);
                    if (IPAddress.TryParse(bestIp, out var ipAddr))
                    {
                        var response = BuildMdnsResponsePacket(ipAddr);
                        await SendMdnsPacketAsync(ipAddr, response);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }

    private void SendMdnsAnnouncementToAllInterfaces()
    {
        foreach (var iface in GetLanInterfaces())
        {
            try
            {
                var packet = BuildMdnsResponsePacket(iface.Address);
                _ = SendMdnsPacketAsync(iface.Address, packet);
            }
            catch { }
        }
    }

    private static async Task SendMdnsPacketAsync(IPAddress localIp, byte[] packet)
    {
        try
        {
            using var sender = new UdpClient(new IPEndPoint(localIp, 0));
            sender.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
            await sender.SendAsync(packet, packet.Length, new IPEndPoint(IPAddress.Parse(MdnsMulticastIp), MdnsPort));
        }
        catch { }
    }

    private byte[] BuildMdnsResponsePacket(IPAddress ipv4)
    {
        var s = _settingsService.Settings;
        var safeHost = SanitizeDnsLabel(s.DeviceName);
        var instanceLabel = SanitizeDnsLabel($"{s.DeviceName}-{s.InstanceId[..4]}");

        var serviceType = "_snapbeam._tcp.local";
        var instanceFull = $"{instanceLabel}.{serviceType}";
        var hostFull = $"{safeHost}.local";

        using var ms = new MemoryStream(512);

        // DNS Header (12 bytes): ID=0, Flags=0x8400 (Response + Authoritative), QD=0, AN=4, NS=0, AR=0
        WriteUInt16BE(ms, 0x0000);
        WriteUInt16BE(ms, 0x8400);
        WriteUInt16BE(ms, 0);
        WriteUInt16BE(ms, 4);
        WriteUInt16BE(ms, 0);
        WriteUInt16BE(ms, 0);

        // 1) PTR: _snapbeam._tcp.local -> <instance>._snapbeam._tcp.local
        WriteDnsName(ms, serviceType);
        WriteUInt16BE(ms, 12);     // PTR
        WriteUInt16BE(ms, 0x0001); // IN (shared)
        WriteUInt32BE(ms, 120);
        var ptrData = EncodeDnsName(instanceFull);
        WriteUInt16BE(ms, (ushort)ptrData.Length);
        ms.Write(ptrData);

        // 2) SRV: <instance>._snapbeam._tcp.local -> port, <host>.local
        WriteDnsName(ms, instanceFull);
        WriteUInt16BE(ms, 33);     // SRV
        WriteUInt16BE(ms, 0x8001); // IN + cache flush
        WriteUInt32BE(ms, 120);
        var hostData = EncodeDnsName(hostFull);
        WriteUInt16BE(ms, (ushort)(6 + hostData.Length));
        WriteUInt16BE(ms, 0);              // Priority
        WriteUInt16BE(ms, 0);              // Weight
        WriteUInt16BE(ms, (ushort)s.Port); // Port
        ms.Write(hostData);

        // 3) TXT: id=..., name=..., ver=1.0.0
        WriteDnsName(ms, instanceFull);
        WriteUInt16BE(ms, 16);     // TXT
        WriteUInt16BE(ms, 0x8001); // IN + cache flush
        WriteUInt32BE(ms, 120);
        var txtData = EncodeTxtRecords($"id={s.InstanceId}", $"name={s.DeviceName}", "ver=1.0.0");
        WriteUInt16BE(ms, (ushort)txtData.Length);
        ms.Write(txtData);

        // 4) A: <host>.local -> IPv4
        WriteDnsName(ms, hostFull);
        WriteUInt16BE(ms, 1);      // A
        WriteUInt16BE(ms, 0x8001); // IN + cache flush
        WriteUInt32BE(ms, 120);
        var ipBytes = ipv4.GetAddressBytes();
        WriteUInt16BE(ms, (ushort)ipBytes.Length);
        ms.Write(ipBytes);

        return ms.ToArray();
    }

    private static string SanitizeDnsLabel(string input)
    {
        var sb = new StringBuilder();
        foreach (var ch in input)
        {
            if (char.IsLetterOrDigit(ch) || ch == '-') sb.Append(ch);
            else if (ch == ' ' || ch == '_') sb.Append('-');
        }
        var cleaned = sb.ToString().Trim('-');
        if (string.IsNullOrEmpty(cleaned)) cleaned = "SnapBeam-PC";
        return cleaned.Length > 48 ? cleaned[..48] : cleaned;
    }

    private static byte[] EncodeDnsName(string name)
    {
        using var ms = new MemoryStream();
        WriteDnsName(ms, name);
        return ms.ToArray();
    }

    private static void WriteDnsName(Stream s, string name)
    {
        foreach (var label in name.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            if (bytes.Length > 63) bytes = bytes[..63];
            s.WriteByte((byte)bytes.Length);
            s.Write(bytes);
        }
        s.WriteByte(0);
    }

    private static byte[] EncodeTxtRecords(params string[] entries)
    {
        using var ms = new MemoryStream();
        foreach (var entry in entries)
        {
            var bytes = Encoding.UTF8.GetBytes(entry);
            if (bytes.Length > 255) bytes = bytes[..255];
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        return ms.ToArray();
    }

    private static void WriteUInt16BE(Stream s, ushort val)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buf, val);
        s.Write(buf);
    }

    private static void WriteUInt32BE(Stream s, uint val)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, val);
        s.Write(buf);
    }
}
