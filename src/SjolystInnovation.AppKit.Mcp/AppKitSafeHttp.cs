using System.Net;
using System.Net.Sockets;

namespace SjolystInnovation.AppKit.Mcp;

/// <summary>
/// Outbound HTTP that only reaches public internet addresses, for fetching URLs that callers supply.
/// </summary>
public static class AppKitSafeHttp
{
    /// <summary>
    /// Returns false for loopback, private, link-local, shared (CGNAT), multicast, reserved,
    /// documentation and other special-purpose addresses, in IPv4 and IPv6.
    /// IPv6 forms that embed an IPv4 address are judged by that address.
    /// </summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (address.IsIPv4MappedToIPv6)
        {
            return IsPublicV4(address.MapToIPv4());
        }

        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => IsPublicV4(address),
            AddressFamily.InterNetworkV6 => IsPublicV6(address),
            _ => false,
        };
    }

    /// <summary>
    /// Returns a <see cref="SocketsHttpHandler.ConnectCallback"/> that resolves the host name and
    /// connects only to the public addresses it got back. It connects to the vetted address itself,
    /// so the name is never resolved a second time. Set <c>UseProxy = false</c> on the handler,
    /// because a proxy would resolve the name on its own.
    /// </summary>
    public static Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> CreateConnectCallback() =>
        CreateConnectCallback(Dns.GetHostAddressesAsync, IsPublicAddress);

    internal static Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> CreateConnectCallback(
        Func<string, CancellationToken, Task<IPAddress[]>> resolve) =>
        CreateConnectCallback(resolve, IsPublicAddress);

    internal static Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> CreateConnectCallback(
        Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        Func<IPAddress, bool> isAllowed)
    {
        ArgumentNullException.ThrowIfNull(resolve);
        ArgumentNullException.ThrowIfNull(isAllowed);

        return async (context, cancellationToken) =>
        {
            var host = context.DnsEndPoint.Host;
            var port = context.DnsEndPoint.Port;
            var literal = host.StartsWith('[') && host.EndsWith(']') ? host[1..^1] : host;

            var addresses = IPAddress.TryParse(literal, out var parsed)
                ? [parsed]
                : await resolve(host, cancellationToken).ConfigureAwait(false);

            var allowed = addresses.Where(isAllowed).ToArray();
            if (allowed.Length == 0)
            {
                throw new HttpRequestException($"Refused to connect to {host}: it has no public address.");
            }

            SocketException? lastError = null;
            foreach (var address in allowed)
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (SocketException ex)
                {
                    socket.Dispose();
                    lastError = ex;
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }

            throw new HttpRequestException($"Could not connect to {host}.", lastError);
        };
    }

    private static bool IsPublicV4(IPAddress address)
    {
        Span<byte> b = stackalloc byte[4];
        address.TryWriteBytes(b, out _);

        return !(
            b[0] == 0 // 0.0.0.0/8, this network
            || b[0] == 10 // 10.0.0.0/8, private
            || (b[0] == 100 && (b[1] & 0xC0) == 64) // 100.64.0.0/10, shared address space (CGNAT)
            || b[0] == 127 // 127.0.0.0/8, loopback
            || (b[0] == 169 && b[1] == 254) // 169.254.0.0/16, link-local
            || (b[0] == 172 && (b[1] & 0xF0) == 16) // 172.16.0.0/12, private
            || (b[0] == 192 && b[1] == 0 && b[2] == 0) // 192.0.0.0/24, IETF protocol assignments
            || (b[0] == 192 && b[1] == 0 && b[2] == 2) // 192.0.2.0/24, documentation
            || (b[0] == 192 && b[1] == 88 && b[2] == 99) // 192.88.99.0/24, 6to4 relay anycast
            || (b[0] == 192 && b[1] == 168) // 192.168.0.0/16, private
            || (b[0] == 198 && (b[1] & 0xFE) == 18) // 198.18.0.0/15, benchmarking
            || (b[0] == 198 && b[1] == 51 && b[2] == 100) // 198.51.100.0/24, documentation
            || (b[0] == 203 && b[1] == 0 && b[2] == 113) // 203.0.113.0/24, documentation
            || b[0] >= 224); // 224.0.0.0/4 multicast, 240.0.0.0/4 reserved, and broadcast
    }

    private static bool IsPublicV6(IPAddress address)
    {
        Span<byte> b = stackalloc byte[16];
        address.TryWriteBytes(b, out _);

        // ::/96 holds the unspecified address, loopback and the deprecated IPv4-compatible form.
        if (b[..12].IndexOfAnyExcept((byte)0) < 0)
        {
            return false;
        }

        // 64:ff9b::/96, NAT64. Judge the embedded IPv4 address.
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4..12].IndexOfAnyExcept((byte)0) < 0)
        {
            return IsPublicV4(new IPAddress(b[12..16]));
        }

        // 2002::/16, 6to4. Judge the embedded IPv4 address.
        if (b[0] == 0x20 && b[1] == 0x02)
        {
            return IsPublicV4(new IPAddress(b[2..6]));
        }

        return !(
            (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4] == 0x00 && b[5] == 0x01) // 64:ff9b:1::/48, local-use NAT64
            || (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00) // 2001::/32, Teredo
            || (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) // 2001:db8::/32, documentation
            || (b[0] & 0xFE) == 0xFC // fc00::/7, unique local
            || (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) // fe80::/10, link-local
            || (b[0] == 0xFE && (b[1] & 0xC0) == 0xC0) // fec0::/10, site-local
            || b[0] == 0xFF); // ff00::/8, multicast
    }
}
