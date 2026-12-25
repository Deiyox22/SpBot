using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace A2B.Auralis;

/// <summary>Asks this machine's DNS servers directly: the hosts file, which sends the name here, must not answer.</summary>
internal static class Dns
{
    private static (IPAddress Address, DateTime Until)? _known;

    public static async Task<IPAddress> ResolveAsync(string host, CancellationToken token)
    {
        if (_known is { } known && known.Until > DateTime.UtcNow)
        {
            return known.Address;
        }

        var servers = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Count)
            .SelectMany(n => n.GetIPProperties().DnsAddresses).Where(a => !a.IsIPv6SiteLocal).Distinct().ToList();
        foreach (var server in servers)
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(3));
                using var udp = new UdpClient(server.AddressFamily);
                udp.Connect(server, 53);
                var id = (ushort)Random.Shared.Next(65536);
                await udp.SendAsync(Question(id, host), limit.Token);
                var answer = (await udp.ReceiveAsync(limit.Token)).Buffer;
                if (FirstAddress(answer, id) is { } address && !IPAddress.IsLoopback(address))
                {
                    _known = (address, DateTime.UtcNow.AddMinutes(5));
                    return address;
                }
            }
            catch (Exception e) when (e is SocketException || (e is OperationCanceledException && !token.IsCancellationRequested))
            {
            }
        }

        throw new IOException($"the address of {host} was not found");
    }

    private static byte[] Question(ushort id, string host)
    {
        var bytes = new List<byte> { (byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in host.Split('.'))
        {
            bytes.Add((byte)label.Length);
            bytes.AddRange(Encoding.ASCII.GetBytes(label));
        }

        bytes.AddRange([0, 0, 1, 0, 1]);
        return [.. bytes];
    }

    internal static IPAddress? FirstAddress(byte[] m, ushort id)
    {
        try
        {
            if (BinaryPrimitives.ReadUInt16BigEndian(m) != id)
            {
                return null;
            }

            var at = Skip(m, 12) + 4;
            for (var left = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(6)); left > 0; left--)
            {
                at = Skip(m, at);
                var type = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(at));
                var length = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(at + 8));
                if (type == 1 && length == 4)
                {
                    return new IPAddress(m.AsSpan(at + 10, 4));
                }

                at += 10 + length;
            }
        }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException)
        {
        }

        return null;
    }

    private static int Skip(byte[] m, int at)
    {
        while (m[at] != 0)
        {
            if (m[at] >= 0xC0)
            {
                return at + 2;
            }

            at += m[at] + 1;
        }

        return at + 1;
    }
}
