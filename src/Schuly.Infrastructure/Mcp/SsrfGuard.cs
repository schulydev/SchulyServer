using System.Net;
using System.Net.Sockets;

namespace Schuly.Infrastructure.Mcp
{
    /// <summary>Raised when an outgoing request would reach an address that is not on the public internet.</summary>
    public sealed class SsrfBlockedException(string message) : IOException(message);

    /// <summary>
    /// Keeps server-side fetches of attacker-chosen URLs (client metadata documents, logos) away from internal networks. The check happens at connect time on the
    /// addresses the connection actually uses, so there is no window between "resolve and check" and "resolve and connect" for DNS rebinding.
    /// </summary>
    public static class SsrfGuard
    {
        public static bool IsPublicAddress(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();

            var b = address.GetAddressBytes();
            if (address.AddressFamily == AddressFamily.InterNetwork)
                return IsPublicV4(b);
            if (address.AddressFamily != AddressFamily.InterNetworkV6)
                return false;

            // Only global unicast (2000::/3) can be the public internet. That alone rules out ::, ::1, ::/96 compatible, fc00::/7, fe80::/10, fec0::/10 and ff00::/8.
            if ((b[0] & 0xE0) != 0x20)
                return false;
            // Teredo (2001::/32) and documentation (2001:db8::/32).
            if (b[0] == 0x20 && b[1] == 0x01 && ((b[2] == 0x00 && b[3] == 0x00) || (b[2] == 0x0D && b[3] == 0xB8)))
                return false;
            // 6to4 (2002::/16) embeds an IPv4 address that must itself be public.
            if (b[0] == 0x20 && b[1] == 0x02)
                return IsPublicV4([b[2], b[3], b[4], b[5]]);
            return true;
        }

        private static bool IsPublicV4(byte[] b) => b[0] switch
        {
            0 or 10 or 127 => false,
            100 => !(b[1] >= 64 && b[1] <= 127),
            169 => b[1] != 254,
            172 => !(b[1] >= 16 && b[1] <= 31),
            192 => !((b[1] == 0 && (b[2] == 0 || b[2] == 2)) || b[1] == 168),
            198 => !(b[1] is 18 or 19 || (b[1] == 51 && b[2] == 100)),
            203 => !(b[1] == 0 && b[2] == 113),
            >= 224 => false,
            _ => true,
        };

        public static Task<IPAddress[]> SystemResolve(string host, CancellationToken ct) => Dns.GetHostAddressesAsync(host, ct);

        /// <summary>Resolves <paramref name="host"/>, refuses it if any answer is not public, and connects to one of the validated addresses.</summary>
        public static async ValueTask<Stream> ConnectAsync(string host, int port, Func<string, CancellationToken, Task<IPAddress[]>> resolve, CancellationToken ct)
        {
            var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await resolve(host, ct);
            if (addresses.Length == 0)
                throw new SocketException((int)SocketError.HostNotFound);
            if (addresses.Any(a => !IsPublicAddress(a)))
                throw new SsrfBlockedException("The host resolves to a non-public address.");

            Exception? last = null;
            foreach (var address in addresses)
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(address, port), ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (SocketException ex)
                {
                    socket.Dispose();
                    last = ex;
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }

            throw last!;
        }
    }
}
