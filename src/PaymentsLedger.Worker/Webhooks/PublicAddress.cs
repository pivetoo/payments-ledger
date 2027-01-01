using System.Net;
using System.Net.Sockets;

namespace PaymentsLedger.Worker.Webhooks;

/// <summary>
/// Keeps merchants from using webhooks to reach internal systems. The check happens while connecting, on the
/// address that is really used: checking the name earlier would leave time to point it somewhere else.
/// </summary>
public static class PublicAddress
{
    private static readonly IPNetwork[] ReservedIPv4 =
    [
        .. new[]
        {
            "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12",
            // Looks public, but is an internal service of Azure.
            "168.63.129.16/32",
            "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15",
            "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/4", "240.0.0.0/4"
        }.Select(network => IPNetwork.Parse(network))
    ];

    private static readonly IPNetwork GlobalIPv6 = IPNetwork.Parse("2000::/3");

    /// <summary>Includes the ranges that carry an IPv4 address inside, which could be an internal one.</summary>
    private static readonly IPNetwork[] ReservedIPv6 =
    [
        .. new[] { "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20" }.Select(network => IPNetwork.Parse(network))
    ];

    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.AddressFamily == AddressFamily.InterNetwork
            ? !ReservedIPv4.Any(network => network.Contains(address))
            : GlobalIPv6.Contains(address) && !ReservedIPv6.Any(network => network.Contains(address));
    }

    /// <summary>Opens the connection of an HTTP request, only to public addresses.</summary>
    public static async ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var (host, port) = (context.DnsEndPoint.Host, context.DnsEndPoint.Port);
        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
        var allowed = addresses.Where(IsPublic).ToArray();

        if (allowed.Length == 0)
        {
            throw new InternalAddressException();
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

public sealed class InternalAddressException() : Exception("The host name does not point to a public address.");
