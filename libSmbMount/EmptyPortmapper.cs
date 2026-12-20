using libCommon.Logging;
using Microsoft.Win32;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace libSmbMount
{
    /// <summary>
    /// An ONC RPC portmapper with nothing registered, on the loopback address this machine reaches a mount's server
    /// by. It tells Windows' Client for NFS, at once, that there is no NFS server at that address.
    /// <para>
    /// Without it, where Client for NFS is installed, opening some files on the mount (a Java archive, some ZIPs)
    /// takes 36 seconds each. Windows looks such a file up again by its network path from outside the user's logon
    /// session (for Defender's scan, to judge by where the CPU time goes). The drive's mapping, and with it the
    /// server's port, belong to the user's session, so the lookup starts afresh: Windows' SMB client finds no such
    /// share on the standard port, and the other network providers are asked in turn. Client for NFS asks the
    /// portmapper on port 111 of the server's address for the NFS mount service, and with nothing listening there it
    /// tries eight times over those 36 seconds, the program that opened the file waiting meanwhile. Told that no such
    /// service is registered, it gives up in milliseconds.
    /// </para>
    /// </summary>
    sealed class EmptyPortmapper : IDisposable
    {
        /// <summary>The portmapper's port ([RFC 1833]).</summary>
        public const int Port = 111;

        const uint PortmapperProgram = 100000;
        const int LongestCall = 4096;
        static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

        readonly TcpListener listener;
        readonly CancellationTokenSource stopping = new();

        EmptyPortmapper(TcpListener listener)
        {
            this.listener = listener;
            _ = AcceptAsync();
        }

        /// <summary>
        /// Starts one on the address this machine reaches a mount's server by, where it is called for: a loopback
        /// address (it is never offered to other machines), with Client for NFS installed. Null otherwise.
        /// </summary>
        public static EmptyPortmapper? StartWhereNeeded(IPAddress address)
        {
            if (!IPAddress.IsLoopback(address) || !ClientForNfsInstalled()) return null;

            var portmapper = TryStart(address);
            if (portmapper != null)
            {
                LogFileOnly.Logger.Information($"Windows' Client for NFS is installed: answering on {new IPEndPoint(address, Port)} that no NFS server is there, so that it does not hold up the opening of files.");
            }
            return portmapper;
        }

        /// <summary>Starts one on <paramref name="address"/>. Null when its port there is taken: by a portmapper of
        /// someone's, which answers in our stead.</summary>
        internal static EmptyPortmapper? TryStart(IPAddress address)
        {
            var listener = new TcpListener(address, Port);
            try
            {
                listener.Start();
            }
            catch (SocketException)
            {
                listener.Dispose();
                return null;
            }
            return new EmptyPortmapper(listener);
        }

        /// <summary>Whether Windows' Client for NFS is among the network providers asked to find a network path.</summary>
        internal static bool ClientForNfsInstalled()
        {
            if (!OperatingSystem.IsWindows()) return false;

            try
            {
                using var order = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\NetworkProvider\Order");
                return order?.GetValue("ProviderOrder") is string providers
                    && providers.Split(',', StringSplitOptions.TrimEntries).Contains("Nfsnp", StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                return false;
            }
        }

        async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync(stopping.Token).ConfigureAwait(false);
                    _ = AnswerAsync(client);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                //stopped
            }
        }

        //A connection's calls, each answered as it comes ([RFC 5531] 11: over TCP a record is preceded by its length,
        //whose top bit marks the last fragment). A client that sends anything else is not a portmapper's, and is
        //hung up on.
        async Task AnswerAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
                    var stream = client.GetStream();
                    var mark = new byte[4];
                    while (true)
                    {
                        idle.CancelAfter(IdleTimeout);
                        await stream.ReadExactlyAsync(mark, idle.Token).ConfigureAwait(false);

                        var marked = BinaryPrimitives.ReadUInt32BigEndian(mark);
                        var length = (int)(marked & 0x7FFFFFFF);
                        if ((marked & 0x80000000) == 0 || length > LongestCall) return;

                        var call = new byte[length];
                        await stream.ReadExactlyAsync(call, idle.Token).ConfigureAwait(false);
                        if (Reply(call) is not { } reply) return;

                        await stream.WriteAsync(reply, idle.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
                {
                    //the client went away, said nothing for too long, or the mount is ending
                }
            }
        }

        /// <summary>
        /// The reply to one call, framed for TCP; null for what is not an RPC call. Whatever service is asked after is
        /// not registered: GETPORT (portmapper version 2) is answered port 0 and GETADDR (versions 3 and 4) an empty
        /// address, which are the same four zero bytes.
        /// </summary>
        internal static byte[]? Reply(ReadOnlySpan<byte> call)
        {
            //xid, CALL (0), RPC version 2, program, its version, procedure; credentials, verifier and arguments follow
            if (call.Length < 24) return null;
            if (BinaryPrimitives.ReadUInt32BigEndian(call[4..]) != 0 || BinaryPrimitives.ReadUInt32BigEndian(call[8..]) != 2) return null;

            var program = BinaryPrimitives.ReadUInt32BigEndian(call[12..]);
            var procedure = BinaryPrimitives.ReadUInt32BigEndian(call[20..]);

            const uint success = 0, programUnavailable = 1, procedureUnavailable = 3;
            var (status, resultLength) = program != PortmapperProgram
                ? (programUnavailable, 0)
                : procedure switch
                {
                    0 => (success, 0),              //NULL: a ping
                    3 => (success, 4),              //GETPORT, GETADDR: not registered
                    _ => (procedureUnavailable, 0),
                };

            //length (last fragment), xid, REPLY (1), MSG_ACCEPTED (0), a verifier of no kind and no length, the status,
            //the result
            var reply = new byte[4 + 24 + resultLength];
            BinaryPrimitives.WriteUInt32BigEndian(reply, 0x80000000 | (uint)(24 + resultLength));
            call[..4].CopyTo(reply.AsSpan(4));
            BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(8), 1);
            BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(24), status);
            return reply;
        }

        public void Dispose()
        {
            stopping.Cancel();
            listener.Dispose();
        }
    }
}
