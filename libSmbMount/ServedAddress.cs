using System.Net;

namespace libSmbMount
{
    /// <summary>
    /// The address this machine reaches a mount's server by, held for as long as the mount is served. It is a named
    /// object of Windows', gone the moment the serving process is, however that ended, so a mount that was killed is
    /// told from one being served without asking anything over the network. (The connection a killed mount leaves
    /// behind says nothing either way: Windows also shows a connection as disconnected while its server is merely
    /// idle, and trying a dead one takes it six seconds.)
    /// <para>
    /// It also keeps two mounts off one address: Windows connects to one SMB server per address, whatever their ports.
    /// </para>
    /// </summary>
    sealed class ServedAddress : IDisposable
    {
        readonly Mutex held;

        ServedAddress(IPAddress address, Mutex held)
        {
            Address = address;
            this.held = held;
        }

        public IPAddress Address { get; }

        //Local\: this session's. The connections a process sees, and so the ones it would take for a killed mount's,
        //are those of its own logon session, whose mounts are served from this session too.
        internal static string NameFor(string serverName) => $@"Local\clonezilla-util SMB mount at {serverName.ToLowerInvariant()}";

        /// <summary>Claims an address for a mount about to be served there; null when a mount is being served there
        /// already.</summary>
        public static ServedAddress? TryClaim(IPAddress address)
        {
            try
            {
                var mutex = new Mutex(initiallyOwned: false, NameFor(SmbBind.ServerName(address)), out var createdNew);
                if (createdNew) return new ServedAddress(address, mutex);

                mutex.Dispose();
                return null;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
            {
                return null;   //an object of that name that is not ours to open: taken all the same
            }
        }

        /// <summary>Whether a mount is being served at a server name (an address as a UNC path writes it).</summary>
        public static bool IsClaimed(string serverName)
        {
            try
            {
                if (!Mutex.TryOpenExisting(NameFor(serverName), out var mutex)) return false;

                mutex.Dispose();
                return true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                return true;   //it is there, though not ours to open
            }
        }

        public void Dispose() => held.Dispose();
    }
}
