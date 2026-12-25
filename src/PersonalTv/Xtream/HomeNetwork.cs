using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace PersonalTv.Xtream;

/// <summary>
/// Keeps addresses that somebody without administrator rights typed in out of the home network. Otherwise the server
/// would knock at the router or at other devices for them.
/// </summary>
internal static class HomeNetwork
{
    /// <summary>Connects like the system would.</summary>
    public static async ValueTask<Stream> Anywhere(SocketsHttpConnectionContext context, CancellationToken cancellation) =>
        await Connect(
            await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellation).ConfigureAwait(false),
            context.DnsEndPoint.Port,
            cancellation).ConfigureAwait(false);

    /// <summary>
    /// Connects only to the internet. Looks at the address itself and not at the name, because a name can lead
    /// anywhere, and somewhere else the next time.
    /// </summary>
    public static async ValueTask<Stream> OnlyInternet(SocketsHttpConnectionContext context, CancellationToken cancellation)
    {
        var places = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellation).ConfigureAwait(false);
        places = [.. places.Where(place => !Holds(place))];
        return places.Length == 0
            ? throw new XtreamException(XtreamProblem.NotAllowed)
            : await Connect(places, context.DnsEndPoint.Port, cancellation).ConfigureAwait(false);
    }

    private static async Task<Stream> Connect(IPAddress[] places, int port, CancellationToken cancellation)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(places, port, cancellation).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Whether an address is not on the internet.</summary>
    public static bool Holds(IPAddress place)
    {
        if (place.IsIPv4MappedToIPv6)
        {
            place = place.MapToIPv4();
        }

        if (IPAddress.IsLoopback(place))
        {
            return true;
        }

        if (place.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return place.IsIPv6LinkLocal || place.IsIPv6UniqueLocal || place.IsIPv6SiteLocal || place.IsIPv6Multicast
                || place.Equals(IPAddress.IPv6Any);
        }

        var bytes = place.GetAddressBytes();
        return (bytes[0], bytes[1]) switch
        {
            (0 or 10 or 127, _) or (192, 168) or (169, 254) or (172, >= 16 and <= 31) or (100, >= 64 and <= 127) => true,
            _ => bytes[0] >= 224,
        };
    }
}
