using Microsoft.Win32;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace libSmbMount
{
    /// <summary>
    /// Windows' own SMB client, as far as having this machine open a share of ours needs it. Windows' own file sharing
    /// holds port 445, so our server listens on another port, and the client connects to another port only from
    /// Windows 11 24H2 and Windows Server 2025 on (what <c>net use /TCPPORT</c> is for). Once this logon session is
    /// connected that way, programs open the share by its network path like any other. A drive letter is one more
    /// name for it, given only when one is asked for.
    /// </summary>
    public static class WindowsSmbClient
    {
        /// <summary>The first Windows build whose SMB client connects to a port other than 445 (Windows 11 24H2,
        /// Windows Server 2025).</summary>
        public const int FirstBuildWithTcpPort = 26100;

        /// <summary>For tests: "0" has this Windows taken for one that cannot connect to another port, "1" for one that
        /// can.</summary>
        public const string TcpPortOverrideVariable = "CLONEZILLA_SMB_TCPPORT";

        /// <summary>Whether this Windows can connect to an SMB server on a port other than 445 (net use /TCPPORT).</summary>
        public static bool SupportsTcpPort => Environment.GetEnvironmentVariable(TcpPortOverrideVariable) switch
        {
            "0" => false,
            "1" => true,
            _ => BuildSupportsTcpPort(Environment.OSVersion.Version),
        };

        internal static bool BuildSupportsTcpPort(Version windows) => windows.Major > 10 || (windows.Major == 10 && windows.Build >= FirstBuildWithTcpPort);

        /// <summary>This Windows as a person knows it, for messages: "Windows 10.0.19045".</summary>
        public static string WindowsVersion => $"Windows {Environment.OSVersion.Version.ToString(3)}";

        /// <summary>A connection of this logon session to a share: under a drive letter ("L:") or under none, and
        /// whether its server was answering when Windows last tried it.</summary>
        public sealed record Connection(string? Device, string Share, bool Connected);

        /// <summary>
        /// Connects this logon session to a share on the given port, signing in with the server's one account, under
        /// no drive letter: programs then open the share by its network path. Windows never remembers such a connection
        /// for the next logon. False with Windows' explanation when it refused.
        /// <para>
        /// Through the API net.exe itself uses for /TCPPORT, not through net.exe: without a drive letter net.exe first
        /// looks the path up, which has every network provider on the machine asked about it. Where the WebClient
        /// service runs, that alone takes two seconds (it tries port 80 at the address). Here the SMB provider is named,
        /// so only it is asked, and the password is on no command line.
        /// </para>
        /// </summary>
        public static bool TryConnect(string unc, int port, string user, string password, out string error)
        {
            var result = AddConnection(unc, port, user, password);
            error = result == 0 ? "" : Explain(result);
            return result == 0;
        }

        static int AddConnection(string unc, int port, string user, string password)
        {
            //the account and its password in the form the API takes them: an identity, marshalled by SSPI
            var status = SspiEncodeStringsAsAuthIdentity(user, null, password, out var identity);
            if (status != 0) return status;

            try
            {
                status = SspiMarshalAuthIdentity(identity, out var length, out var marshalled);
                if (status != 0) return status;

                try
                {
                    var share = new NetResource { Type = ResourceTypeDisk, RemoteName = unc, Provider = SmbProviderName.Value };
                    var options = TcpPortOption(port);
                    return WNetAddConnection4W(IntPtr.Zero, ref share, marshalled, length, ConnectTemporary, options, options.Length);
                }
                finally
                {
                    Marshal.Copy(new byte[length], 0, marshalled, length);   //it held the password
                    SspiLocalFree(marshalled);
                }
            }
            finally
            {
                SspiFreeAuthIdentity(identity);
            }
        }

        //The use option that names the server's port (LMUse.h): USE_OPTION_TRANSPORT_PARAMETERS { ULONG Tag; USHORT
        //Length; USHORT Reserved; } followed by TRANSPORT_INFO { TRANSPORT_TYPE Type; BOOLEAN SkipCertificateCheck;
        //USHORT TcpPort; USHORT QuicPort; USHORT RdmaPort; ULONG Flags; }.
        internal static byte[] TcpPortOption(int port)
        {
            const uint transportParameters = 0x50617254;   //'ParT'
            const uint tcpPortSet = 1;                      //TcpPortSetFlag
            const int header = 8;

            var option = new byte[header + 16];
            BitConverter.TryWriteBytes(option.AsSpan(0), transportParameters);
            BitConverter.TryWriteBytes(option.AsSpan(4), (ushort)option.Length);
            BitConverter.TryWriteBytes(option.AsSpan(header + 6), (ushort)port);
            BitConverter.TryWriteBytes(option.AsSpan(header + 12), tcpPortSet);
            return option;
        }

        //The SMB client's name as a network provider ("Microsoft Windows Network", in the language Windows was
        //installed in). Null when it cannot be read: every provider is then asked, which is slower and no less right.
        static readonly Lazy<string?> SmbProviderName = new(() =>
        {
            if (!OperatingSystem.IsWindows()) return null;

            try
            {
                using var provider = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\NetworkProvider");
                return provider?.GetValue("Name") as string is { Length: > 0 } name ? name : null;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                return null;
            }
        });

        /// <summary>
        /// Gives a share this logon session is connected to (<see cref="TryConnect"/>) a drive letter ("L:") as well,
        /// for this logon only. (net.exe's way of keeping a letter from coming back at the next logon, /PERSISTENT:NO,
        /// also becomes the user's setting for the connections they make themselves.) False with Windows' explanation
        /// when it refused.
        /// </summary>
        public static bool TryMapLetter(string device, string unc, out string error)
        {
            var share = new NetResource { Type = ResourceTypeDisk, LocalName = device, RemoteName = unc, Provider = SmbProviderName.Value };
            var result = WNetAddConnection2W(ref share, null, null, ConnectTemporary);
            error = result == 0 ? "" : Explain(result);
            return result == 0;
        }

        /// <summary>
        /// Ends a connection, closing what is open through it: a drive letter's ("L:"), or, named by its share
        /// (\\server\share), the one under no letter. It takes milliseconds whether or not the server still answers.
        /// False with Windows' explanation when there was none to end, or it refused.
        /// </summary>
        public static bool TryDisconnect(string deviceOrShare, out string error)
        {
            var result = WNetCancelConnection2W(deviceOrShare, 0, force: true);
            error = result == 0 ? "" : Explain(result);
            return result == 0;
        }

        /// <summary>
        /// This logon session's connections to shares, under a drive letter or under none, whether or not their servers
        /// still answer. Read from Windows' own list (what net use prints), which asks nothing of any server. Empty when
        /// Windows would not say.
        /// </summary>
        public static IReadOnlyList<Connection> Connections()
        {
            var connections = new List<Connection>();
            var resume = 0;

            while (true)
            {
                var result = NetUseEnum(null, 1, out var buffer, MaxPreferredLength, out var count, out _, ref resume);
                if (result is not (0 or ErrorMoreData)) break;

                try
                {
                    //USE_INFO_1: three pointers (local name, remote name, password), then four DWORDs, status first
                    var entrySize = 3 * IntPtr.Size + 16;
                    for (var i = 0; i < count; i++)
                    {
                        var entry = buffer + i * entrySize;
                        var device = Marshal.PtrToStringUni(Marshal.ReadIntPtr(entry));
                        var share = Marshal.PtrToStringUni(Marshal.ReadIntPtr(entry, IntPtr.Size));
                        var status = Marshal.ReadInt32(entry, 3 * IntPtr.Size);

                        if (string.IsNullOrEmpty(share)) continue;
                        connections.Add(new Connection(string.IsNullOrEmpty(device) ? null : device, share.TrimEnd('\\'), status == UseOk));
                    }
                }
                finally
                {
                    _ = NetApiBufferFree(buffer);
                }

                if (result == 0) break;
            }

            return connections;
        }

        /// <summary>The share a drive letter ("L:") is mapped to, connected or not, remembered from an earlier logon or
        /// not; null when the letter is free or a local drive.</summary>
        public static string? MappedShare(string device)
        {
            var length = 1024;
            var buffer = new char[length];
            var result = WNetGetConnectionW(device, buffer, ref length);
            if (result == ErrorMoreData && length > buffer.Length)
            {
                buffer = new char[length];
                result = WNetGetConnectionW(device, buffer, ref length);
            }

            if (result is not (0 or ErrorConnectionUnavail)) return null;

            var name = new string(buffer).TrimEnd('\0');
            var end = name.IndexOf('\0');
            if (end >= 0) name = name[..end];
            return name.Length > 0 ? name : null;
        }

        //a Windows error code in Windows' words
        static string Explain(int error) => $"{new Win32Exception(error).Message.TrimEnd('.', ' ')} (error {error})";

        const int ErrorConnectionUnavail = 1201;
        const int ErrorMoreData = 234;
        const int MaxPreferredLength = -1;
        const int UseOk = 0;
        const int ResourceTypeDisk = 1;
        const int ConnectTemporary = 4;   //CONNECT_TEMPORARY: not remembered for the next logon

        //NETRESOURCEW
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct NetResource
        {
            public int Scope;
            public int Type;
            public int DisplayType;
            public int Usage;
            public string? LocalName;
            public string? RemoteName;
            public string? Comment;
            public string? Provider;
        }

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        static extern int WNetGetConnectionW(string localName, [Out] char[] remoteName, ref int length);

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        static extern int WNetAddConnection2W(ref NetResource resource, string? password, string? userName, int flags);

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        static extern int WNetAddConnection4W(IntPtr owner, ref NetResource resource, IntPtr authBuffer, int authBufferSize, int flags, byte[] useOptions, int useOptionsSize);

        [DllImport("sspicli.dll", CharSet = CharSet.Unicode)]
        static extern int SspiEncodeStringsAsAuthIdentity(string userName, string? domainName, string packedCredentials, out IntPtr identity);

        [DllImport("sspicli.dll")]
        static extern int SspiMarshalAuthIdentity(IntPtr identity, out int length, out IntPtr marshalled);

        [DllImport("sspicli.dll")]
        static extern void SspiFreeAuthIdentity(IntPtr identity);

        [DllImport("sspicli.dll")]
        static extern void SspiLocalFree(IntPtr buffer);

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        static extern int WNetCancelConnection2W(string name, int flags, [MarshalAs(UnmanagedType.Bool)] bool force);

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
        static extern int NetUseEnum(string? server, int level, out IntPtr buffer, int preferredMaximumLength, out int entriesRead, out int totalEntries, ref int resumeHandle);

        [DllImport("netapi32.dll")]
        static extern int NetApiBufferFree(IntPtr buffer);
    }
}
