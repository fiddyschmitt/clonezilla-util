using LibSmb;
using libCommon.Logging;
using libVFS.Folders;
using libVFS.Mounting;
using Serilog;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace libSmbMount
{
    /// <summary>
    /// Serves a virtual file system as a read-only share of an SMB server in this process (LibSmb), with no driver to
    /// install. Where Windows can connect to the server's port (Windows 11 24H2 and later:
    /// <see cref="WindowsSmbClient.SupportsTcpPort"/>) this logon session is connected to the share for as long as it
    /// is served, and programs open it by its network path (\\127.x.y.z\clonezilla-util). It takes no drive letter
    /// unless one is asked for: a letter is one more thing to run out of, and to be left behind by a mount that is
    /// killed. Elsewhere the share is still served, for other machines, and nothing on this one can open it.
    /// </summary>
    public sealed class SmbMountProvider(SmbBind bind) : IMountProvider
    {
        /// <summary>The one account clients sign in with. Windows refuses a guest's share by default, since a guest's
        /// session cannot be signed; the password is made up afresh for each mount.</summary>
        public const string User = "clonezilla";

        public string Name => "SMB";

        public bool MountsLocally => WindowsSmbClient.SupportsTcpPort;

        //at the share's network path, which the mount names
        public bool DefaultsToADriveLetter => false;

        /// <summary>What <see cref="Prepare"/> says when Windows can connect to the server's port.</summary>
        public const string TcpPortSupportedNotice =
            "This version of Windows can connect to an SMB server on a non-standard port (net use /TCPPORT), so this machine can open the share.";

        /// <summary>What <see cref="Prepare"/> says when it cannot, after naming the Windows version.</summary>
        public const string TcpPortUnsupportedNotice =
            "cannot connect to an SMB server on a non-standard port (that needs net use /TCPPORT, new in Windows 11 24H2), and Windows itself holds the standard one. "
            + "The share is served, but this machine cannot open it. Use Dokan instead: --provider dokan.";

        public void Prepare()
        {
            if (WindowsSmbClient.SupportsTcpPort)
                ConsoleNotice.Good(TcpPortSupportedNotice);
            else
                ConsoleNotice.Problem($"{WindowsSmbClient.WindowsVersion} {TcpPortUnsupportedNotice}");
        }

        public bool TryResolveMountPoint(string requested, out string mountPoint, out string error)
        {
            mountPoint = "";
            error = $@"'{requested}' cannot be used as a mount point: an SMB share is reached at its network path, and can be mapped to a drive letter as well (e.g. L:\). Leave --mount out, or use Dokan to mount on a folder.";
            return false;
        }

        /// <summary>The share's name, which over SMB is also the volume's label. Always this, whatever label a mount is
        /// asked for, so that what a mount that was killed left behind can be told for ours.</summary>
        public const string ShareName = "clonezilla-util";

        //A mount of ours that was killed leaves this logon session connected to a server that is gone, and a drive
        //letter it was given mapped to it: a disconnected network drive, for good, in the way of any mount at that
        //letter, whichever provider serves it. So whatever killed mounts of ours left is removed, at this mount point
        //or not: it costs milliseconds (see RemoveWhatKilledMountsLeft).
        public void ClearDeadMount(string mountPoint) => RemoveWhatKilledMountsLeft();

        public IMount? TryMount(string volumeLabel, RootFolder root, string mountPoint, out string failureReason)
        {
            var password = RandomNumberGenerator.GetString("ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789", 20);
            var share = new SmbShare(ShareName, new SmbVfsShare(root), readOnly: true);

            //nothing here can open it (Prepare said why): served for other machines, who need to know how to connect
            if (!MountsLocally) return ServeForOtherMachines(share, password, out failureReason);

            //first, so that the letters and addresses of mounts that were killed are free again
            RemoveWhatKilledMountsLeft();

            if (!TryListen(share, password, out var server, out var servedAt, out failureReason)) return null;

            var listening = server.LocalEndPoint;
            server.Faulted += ex => Log.Error(ex, $"The SMB server on {listening} stopped accepting connections.");
            EnsureThreadsForBlockingReads();

            var unc = $@"\\{SmbBind.ServerName(servedAt.Address)}\{ShareName}";
            var device = MountPoints.IsDriveLetter(mountPoint) ? mountPoint[..2] : null;   //"L:", when a letter was asked for
            EmptyPortmapper? noNfsServerHere = null;

            void Abandon()
            {
                noNfsServerHere?.Dispose();
                Stop(server);
                servedAt.Dispose();
            }

            //An address of our own choosing has nothing connected to it by now. One we were told to listen on (--smb-bind)
            //can: what a mount there that was killed left behind. It is nobody else's: the address is claimed, so no
            //mount is being served there, and the share is of our name.
            RemoveConnectionsTo(unc);

            //The caller found nothing answering at the letter, and what killed mounts of ours left is gone by now. So a
            //letter still mapped is someone's share that is out of reach at the moment, and theirs to keep.
            if (device != null && WindowsSmbClient.MappedShare(device) is { } current)
            {
                Abandon();
                failureReason = $"{device} is already mapped to {current}; choose another letter, or disconnect it (net use {device} /delete)";
                return null;
            }

            //before the share is there for anything to open a file through (see EmptyPortmapper for what it spares)
            noNfsServerHere = EmptyPortmapper.StartWhereNeeded(servedAt.Address);

            if (!WindowsSmbClient.TryConnect(unc, listening.Port, User, password, out var error))
            {
                Abandon();
                failureReason = $"connecting to {unc} on port {listening.Port} failed: {error}";
                return null;
            }

            if (device != null && !WindowsSmbClient.TryMapLetter(device, unc, out error))
            {
                WindowsSmbClient.TryDisconnect(unc, out _);
                Abandon();
                failureReason = $"mapping {device} to {unc} failed: {error}";
                return null;
            }

            Log.Information(device == null
                ? $"Serving over SMB at {listening}: {unc}"
                : $"Serving over SMB at {listening}: {unc}, mapped to {device}");
            if (!bind.IsLoopbackOnly) PrintHowToConnect($@"\\{PublicServerName(listening)}\{ShareName}", listening.Port, password);

            failureReason = "";
            return new SmbMount(server, device != null ? mountPoint : unc, unc, device, noNfsServerHere, servedAt);
        }

        //Served, with nothing on this machine connected to it: its mount point is where other machines find it.
        IMount? ServeForOtherMachines(SmbShare share, string password, out string failureReason)
        {
            SmbServer server;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    server = Listen(share, password, SmbBind.NewLoopbackAddress());
                    break;
                }
                catch (SocketException) when (bind.Address == null && attempt < ListenAttempts)
                {
                }
                catch (Exception ex) when (ex is SocketException or ArgumentException)
                {
                    failureReason = $"the SMB server could not listen on {Describe(bind)}: {ex.Message}";
                    return null;
                }
            }

            var listening = server.LocalEndPoint;
            server.Faulted += ex => Log.Error(ex, $"The SMB server on {listening} stopped accepting connections.");
            EnsureThreadsForBlockingReads();

            var servedAs = $@"\\{PublicServerName(listening)}\{ShareName}";
            Log.Information($"Serving over SMB at {listening}, share '{ShareName}'.");
            PrintHowToConnect(servedAs, listening.Port, password);

            failureReason = "";
            return new SmbMount(server, servedAs, connectedShare: null, device: null, noNfsServerHere: null, servedAt: null);
        }

        const int ListenAttempts = 5;

        //Claims the address this machine will reach the server by, and starts the server where it was asked to listen.
        //Where that address is a loopback address made up for the mount, another is made up should that one be taken:
        //by a mount being served there, or (listening there too) by the very port being in use at it.
        bool TryListen(SmbShare share, string password, out SmbServer server, out ServedAddress servedAt, out string failureReason)
        {
            server = null!;
            servedAt = null!;

            for (var attempt = 1; ; attempt++)
            {
                var ownLoopback = SmbBind.NewLoopbackAddress();
                var localAddress = bind.LocalAddress(ownLoopback);

                var claim = ServedAddress.TryClaim(localAddress);
                if (claim == null)
                {
                    if (bind.ReachedByOwnLoopback && attempt < ListenAttempts) continue;

                    failureReason = $"another mount is being served at {localAddress}, and Windows connects to one SMB server per address, whatever the port. Leave --smb-bind out to have each mount listen on an address of its own";
                    return false;
                }

                try
                {
                    server = Listen(share, password, ownLoopback);
                    servedAt = claim;
                    failureReason = "";
                    return true;
                }
                catch (Exception ex) when (ex is SocketException or ArgumentException)
                {
                    claim.Dispose();
                    if (ex is SocketException && bind.Address == null && attempt < ListenAttempts) continue;

                    failureReason = $"the SMB server could not listen on {Describe(bind)}: {ex.Message}";
                    return false;
                }
            }
        }

        SmbServer Listen(SmbShare share, string password, IPAddress ownLoopback) =>
            SmbServer.Start(
                new SmbServerOptions
                {
                    EndPoint = bind.ToEndPoint(ownLoopback),
                    User = User,
                    Password = password,
                    Logger = new SerilogBridge(),

                    //The server limits the files a connection holds open in its file system, for one whose open
                    //files cost it handles. An open file of the tree is a few objects in memory, and no other mount
                    //provider limits them, so neither does this one.
                    MaxOpenFiles = int.MaxValue,
                },
                [share]);

        //A read is decoded on the server's thread for its request, as a Dokan callback is on Dokan's: it blocks that
        //thread for as long as the read takes. The server runs its requests on the thread pool, which adds threads
        //only slowly once every one is busy, so make sure it has enough from the start for a connection's worth of
        //reads (the server works on 64 of a connection's requests at a time) to block without holding up the rest.
        static void EnsureThreadsForBlockingReads()
        {
            const int needed = 64 + 16;
            ThreadPool.GetMinThreads(out var workers, out var completionPorts);
            if (workers < needed) ThreadPool.SetMinThreads(needed, completionPorts);
        }

        /// <summary>
        /// Removes what mounts that were killed left in this logon session: their connections to servers that are
        /// gone, and the drive letters such mounts were given, which would stay behind as disconnected network
        /// drives. A process that is killed cannot clear up after itself, so the next mount does, and it costs
        /// milliseconds. Only what a killed mount of ours left (see <see cref="IsLeftByAKilledMount"/>); a mount being
        /// served is never touched. Returns how many connections it removed.
        /// </summary>
        public static int RemoveWhatKilledMountsLeft()
        {
            var removed = 0;
            try
            {
                //a letter before the connection it stands on
                foreach (var connection in WindowsSmbClient.Connections().OrderBy(connection => connection.Device == null))
                {
                    if (IsLeftByAKilledMount(connection.Share) && Remove(connection)) removed++;
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Looking for what mounts that were killed left behind failed.");
            }
            return removed;
        }

        //Whether a share this logon session is connected to is a mount of ours that is no longer served: a share of
        //our name, on a loopback address of the kind our servers make up for themselves, which no mount holds. (Not
        //whether it answers: finding that a server is gone takes Windows six seconds, and a letter mapped to someone's
        //share that is out of reach at the moment is theirs.)
        static bool IsLeftByAKilledMount(string share)
        {
            var parts = share.Trim('\\').Split('\\');
            return parts.Length == 2
                && parts[1].Equals(ShareName, StringComparison.OrdinalIgnoreCase)
                && SmbBind.IsOwnLoopbackAddress(parts[0])
                && !ServedAddress.IsClaimed(parts[0]);
        }

        static void RemoveConnectionsTo(string unc)
        {
            foreach (var connection in WindowsSmbClient.Connections().OrderBy(connection => connection.Device == null))
            {
                if (connection.Share.Equals(unc, StringComparison.OrdinalIgnoreCase)) Remove(connection);
            }
        }

        static bool Remove(WindowsSmbClient.Connection connection)
        {
            if (!WindowsSmbClient.TryDisconnect(connection.Device ?? connection.Share, out _)) return false;

            Log.Information(connection.Device != null
                ? $"{connection.Device} was still mapped to {connection.Share}, left by an earlier run that did not unmount; removed that mapping."
                : $"{connection.Share} was still connected, left by an earlier run that did not unmount; removed that connection.");
            return true;
        }

        //the name another machine reaches the server by: this machine's, unless the server listens on one address
        static string PublicServerName(IPEndPoint listening)
        {
            var address = listening.Address;
            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return Environment.MachineName;
            return SmbBind.ServerName(address);
        }

        static string Describe(SmbBind bind)
            => bind.Address == null ? "a loopback address" : new IPEndPoint(bind.Address, bind.Port).ToString();

        //Printed, not logged: it holds the password, and the lines are meant to be copied.
        static void PrintHowToConnect(string servedAs, int port, string password)
        {
            var host = servedAs.TrimStart('\\').Split('\\')[0];
            var share = servedAs.TrimStart('\\').Split('\\')[1];

            Console.WriteLine();
            Console.WriteLine($"The share is {servedAs} on port {port}, read-only. User: {User}  Password: {password}");
            Console.WriteLine();
            Console.WriteLine($"    Windows 11 24H2 or later:  net use {servedAs} /TCPPORT:{port} /USER:{User} {password}");
            Console.WriteLine($"    Linux:                     sudo mount -t cifs //{host}/{share} /mnt/{share} -o port={port},vers=3.0,ro,user={User}");
            Console.WriteLine($"    macOS (Finder, Go > Connect to Server):  smb://{User}@{host}:{port}/{share}");
            Console.WriteLine();
        }

        static void Stop(SmbServer server)
        {
            try
            {
                if (!server.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(15)))
                {
                    Log.Warning("The SMB server did not stop within 15 seconds; exiting anyway.");
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Stopping the SMB server failed.");
            }
        }

        /// <param name="connectedShare">The share this logon session was connected to (\\server\share); null when the
        /// share is served for other machines only.</param>
        /// <param name="device">The drive letter it was given as well ("L:"), when one was asked for.</param>
        sealed class SmbMount(SmbServer server, string mountPoint, string? connectedShare, string? device, EmptyPortmapper? noNfsServerHere, ServedAddress? servedAt) : IMount
        {
            int unmounted;

            public string MountPoint => mountPoint;

            //the share is connected by the time TryMount returns; this is for the client's first requests to be answered
            public TimeSpan SettleTime => TimeSpan.FromSeconds(10);

            /// <summary>
            /// Disconnects this logon session from the share (and takes the drive letter away, if it has one), then
            /// stops the server. In that order: Windows then lets go of both at once and nothing is left behind. A
            /// process that ends without this leaves a connection to a server that is gone, and a letter given to it
            /// as a disconnected network drive, until the next mount removes them.
            /// </summary>
            public void Unmount()
            {
                if (Interlocked.Exchange(ref unmounted, 1) != 0) return;   //already unmounted

                if (device != null && !WindowsSmbClient.TryDisconnect(device, out var error))
                {
                    Log.Warning($"Could not remove the mapping of {device} ({error}); the next mount will remove it.");
                }
                if (connectedShare != null && !WindowsSmbClient.TryDisconnect(connectedShare, out error))
                {
                    Log.Warning($"Could not disconnect from {connectedShare} ({error}); the next mount will remove the connection.");
                }

                noNfsServerHere?.Dispose();
                Stop(server);
                servedAt?.Dispose();   //last: until here the mount is one being served
            }
        }
    }
}
