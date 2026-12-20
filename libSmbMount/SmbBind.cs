using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace libSmbMount
{
    /// <summary>
    /// Where the SMB server listens: an address and a port, either of which may be left for the server to choose.
    /// <para>
    /// Left alone, it listens on a loopback address of its own (127.x.y.z, never 127.0.0.1) and a free port, so only
    /// this machine can connect. An address of its own, because Windows' SMB client knows a server by its name and
    /// keeps one port per name: two servers reached as \\127.0.0.1 on different ports cannot both be connected, and for
    /// some fifteen seconds after one is killed another cannot take its place. With an address each, any number of
    /// mounts run side by side (and beside anything else serving SMB on 127.0.0.1), and one can be mounted again the
    /// moment the last was killed.
    /// </para>
    /// </summary>
    public sealed class SmbBind
    {
        SmbBind(IPAddress? address, int port)
        {
            Address = address;
            Port = port;
        }

        /// <summary>The loopback address of its own and a free port: this machine only.</summary>
        public static SmbBind Default { get; } = new(null, 0);

        /// <summary>The address to listen on; null for a loopback address of the server's own.</summary>
        public IPAddress? Address { get; }

        /// <summary>The port to listen on; 0 for a free one.</summary>
        public int Port { get; }

        /// <summary>
        /// Reads what the user gave: an address ("0.0.0.0", "192.168.1.10", "::1"), an address and port
        /// ("0.0.0.0:1445", "[::]:1445"), or "localhost" for 127.0.0.1, with or without a port. False with the reason
        /// for anything else.
        /// </summary>
        public static bool TryParse(string text, out SmbBind bind, out string error)
        {
            bind = Default;
            error = "";
            const string expected = "Give an address, or an address and port: 127.0.0.1, 0.0.0.0:1445, [::1]:1445.";

            var trimmed = text.Trim();
            if (trimmed.Length == 0)
            {
                error = $"The SMB bind address is empty. {expected}";
                return false;
            }

            //"localhost" is the usual way to say it, and names nothing a server could not bind
            if (trimmed.StartsWith("localhost", StringComparison.OrdinalIgnoreCase)
                && (trimmed.Length == 9 || trimmed[9] == ':'))
            {
                trimmed = "127.0.0.1" + trimmed[9..];
            }

            //a number alone would read as an address (IPEndPoint takes 1445 for 0.0.5.165): surely a port was meant
            if (trimmed.All(char.IsAsciiDigit))
            {
                error = $"'{text}' is a port without an address. {expected}";
                return false;
            }

            if (!IPEndPoint.TryParse(trimmed, out var endPoint))
            {
                error = $"'{text}' is not an address the SMB server can listen on. {expected}";
                return false;
            }

            bind = new SmbBind(endPoint.Address, endPoint.Port);
            return true;
        }

        /// <summary>Whether only this machine can reach the server.</summary>
        public bool IsLoopbackOnly => Address == null || IPAddress.IsLoopback(Address);

        /// <summary>
        /// Whether this machine reaches the server by a loopback address made up for the mount (see the class): when
        /// the server was left to choose where it listens, and when it listens on every address. Otherwise it is
        /// reached by the one address it was told to listen on.
        /// </summary>
        internal bool ReachedByOwnLoopback => Address == null || Address.Equals(IPAddress.Any) || Address.Equals(IPAddress.IPv6Any);

        /// <summary>The end point to listen on: <paramref name="ownLoopback"/> when no address was given.</summary>
        internal IPEndPoint ToEndPoint(IPAddress ownLoopback) => new(Address ?? ownLoopback, Port);

        /// <summary>The address this machine reaches the server by: <paramref name="ownLoopback"/>, or the one address
        /// it was told to listen on (<see cref="ReachedByOwnLoopback"/>).</summary>
        internal IPAddress LocalAddress(IPAddress ownLoopback) => ReachedByOwnLoopback ? ownLoopback : Address!;

        /// <summary>An address as a server's name in a UNC path. An IPv6 address is written as Windows takes one there.</summary>
        internal static string ServerName(IPAddress address)
        {
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                //\\fe80--1s4.ipv6-literal.net: a UNC path takes no ':' or '%', so they are written '-' and 's'
                return address.ToString().Replace(':', '-').Replace('%', 's') + ".ipv6-literal.net";
            }
            return address.ToString();
        }

        //Any address in 127.0.0.0/8 is this machine, with nothing to configure. Not 127.0.0.x, where other servers
        //live. Drawn at random from the 16 million others; a mount claims the one it drew (ServedAddress), and draws
        //again should another mount be served there.
        internal static IPAddress NewLoopbackAddress()
        {
            Span<byte> random = stackalloc byte[3];
            RandomNumberGenerator.Fill(random);
            return new IPAddress([127, (byte)(1 + random[0] % 254), random[1], (byte)(1 + random[2] % 254)]);
        }

        /// <summary>Whether an address is one <see cref="NewLoopbackAddress"/> gives: a mount of ours was, or is, there.</summary>
        internal static bool IsOwnLoopbackAddress(string serverName)
            => IPAddress.TryParse(serverName, out var address)
               && address.AddressFamily == AddressFamily.InterNetwork
               && address.GetAddressBytes() is [127, not 0, _, _];
    }
}
