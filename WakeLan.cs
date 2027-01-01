using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace WindowRelay;

internal sealed record WakeLan(string Id, string Name, string Mac, IPAddress Local, IPAddress Broadcast)
{
    internal static string Normalize(string? text)
    {
        string s = text?.Trim() ?? "";
        if (s.Length == 17 && s[2] is ':' or '-')
        {
            string[] pairs = s.Split(s[2]);
            if (pairs.Length != 6 || pairs.Any(p => p.Length != 2)) return "";
            s = string.Concat(pairs);
        }
        if (s.Length != 12 || s.Any(c => !Uri.IsHexDigit(c))) return "";
        var bytes = Convert.FromHexString(s);
        return (bytes[0] & 1) != 0 || bytes.All(b => b == 0) ? "" : BitConverter.ToString(bytes);
    }

    internal static byte[] Packet(string target)
    {
        string mac = Normalize(target);
        if (mac == "") throw new ArgumentException("Enter the other PC’s Ethernet MAC address.");
        var bytes = PhysicalAddress.Parse(mac).GetAddressBytes();
        var packet = new byte[102];
        packet.AsSpan(0, 6).Fill(0xff);
        for (int i = 6; i < packet.Length; i += 6) bytes.CopyTo(packet, i);
        return packet;
    }

    internal static IPAddress? SubnetBroadcast(IPAddress address, int prefix)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address) ||
            !Link.Local(address) || prefix is < 1 or > 30) return null;
        byte[] bytes = address.GetAddressBytes();
        // Do not let a wide subnet spill beyond the private IPv4 range.
        if (prefix < (bytes[0] == 10 ? 8 : bytes[0] == 172 ? 12 : 16)) return null;
        for (int bit = prefix; bit < 32; bit++) bytes[bit / 8] |= (byte)(128 >> (bit % 8));
        return new IPAddress(bytes);
    }

    internal static WakeLan[] Adapters()
    {
        var result = new List<WakeLan>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n =>
            n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is
                NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT))
        {
            string mac = Normalize(nic.GetPhysicalAddress().ToString());
            if (mac == "") continue;
            var info = nic.GetIPProperties();
            foreach (var ip in info.UnicastAddresses)
            {
                if (ip.Address.AddressFamily != AddressFamily.InterNetwork ||
                    SubnetBroadcast(ip.Address, ip.PrefixLength) is not { } broadcast) continue;
                var route = new WakeLan(nic.Id, nic.Name, mac, ip.Address, broadcast);
                if (info.GatewayAddresses.Count > 0) result.Insert(0, route);
                else result.Add(route);
                break;
            }
        }
        return result.ToArray();
    }

    internal void Send(string target, int port = 9)
    {
        if (Normalize(target) == Mac) throw new ArgumentException("That address belongs to this PC.");
        using var udp = new UdpClient(new IPEndPoint(Local, 0)) { EnableBroadcast = true };
        var packet = Packet(target);
        udp.Send(packet, packet.Length, new IPEndPoint(Broadcast, port));
    }
}
