using libSmbMount;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using static clonezilla_util_tests.Mount.TestUtility;
using PortmapperCalls = clonezilla_util_tests.Smb.EmptyPortmapperTests;

namespace clonezilla_util_tests.Mount.Smb
{
    // What is the SMB provider's own: what it says about this Windows before it mounts, where it listens, where its
    // mount is (the share's network path, under no drive letter unless one is asked for), what it leaves behind, and
    // how its mounts get on with each other and with Dokan's. What a mount serves is tested for both providers alike,
    // by the classes run once per provider (MountProvider).
    [TestClass]
    [DoNotParallelize]
    public class SmbProviderTests
    {
        const string SmallDrive = @"E:\clonezilla-util-test resources\clonezilla images\2022-06-27-20-img_small_drive-uncompressed";
        const string Sda1Md5 = "c3f38733914d360530455ba3b4073868";
        const int TimeoutMs = 10 * 60_000;
        static readonly TimeSpan Quick = TimeSpan.FromMinutes(5);

        //an SMB mount of the small drive: where it is by default, unless the options name a letter (" -m L:")
        static string Mount(string options = "") => $"""mount --input "{SmallDrive}" --provider smb{options}""";

        //root: where a mount is, ending in a backslash
        static void AssertServes(string root) =>
            Assert.AreEqual(Sda1Md5, libCommon.Utility.CalculateMD5(root + @"sda1\sda1.txt"), $"sda1.txt read through {root}");

        static string Output(LiveMount mount) => string.Join(Environment.NewLine, mount.Output);

        //this logon session's connections to the share a mount is (or was) at, with a drive letter and without
        static List<WindowsSmbClient.Connection> ConnectionsTo(string root) =>
            [.. WindowsSmbClient.Connections().Where(connection => connection.Share.Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))];

        static readonly Regex NetworkPath = new(@"^\\\\127\.\d+\.\d+\.\d+\\clonezilla-util\\$");

        //This Windows connects to an SMB server on a port of its own (it runs these tests), so the mount says so, in
        //green on a console, and is at the share's network path. It takes no drive letter: there are only so many, and
        //a mount that is killed would leave its letter behind as a disconnected network drive.
        [TestMethod, Timeout(TimeoutMs)]
        public void WhereWindowsTakesTcpPort_ItSaysSo_AndMountsAtItsNetworkPath_UnderNoLetter()
        {
            Assert.IsTrue(WindowsSmbClient.SupportsTcpPort, "these tests need a Windows whose SMB client takes net use /TCPPORT (Windows 11 24H2 or later)");
            Assert.AreEqual(ConsoleColor.Green, libCommon.Logging.ConsoleNotice.ColourOf(Serilog.Events.LogEventLevel.Information));

            WhileMounted(Main.ExeUnderTest, Mount(), mount =>
            {
                StringAssert.Contains(Output(mount), SmbMountProvider.TcpPortSupportedNotice);
                Assert.IsFalse(Output(mount).Contains("Use Dokan instead"), "Dokan was recommended on a Windows that can open the share");

                StringAssert.Matches(mount.Root, NetworkPath, "where the exe says the mount is");
                var serving = mount.Output.Single(line => line.Contains("Serving over SMB at "));
                StringAssert.EndsWith(serving, mount.Root.TrimEnd('\\'), "the share being served is where the mount is");
                Assert.IsFalse(serving.Contains("mapped to"), "a drive letter was mapped though none was asked for");

                var connections = ConnectionsTo(mount.Root);
                Assert.AreEqual(1, connections.Count, "this logon session is connected to the share once");
                Assert.IsNull(connections[0].Device, "the connection took a drive letter");

                AssertServes(mount.Root);
            }, Quick);
        }

        //--mount with a letter: the share gets that letter as well, and programs see a network drive
        [TestMethod, Timeout(TimeoutMs)]
        public void ALetterAskedFor_IsMappedToTheShare()
        {
            WhileMounted(Main.ExeUnderTest, Mount(" -m L:"), mount =>
            {
                Assert.AreEqual(@"L:\", mount.Root);
                StringAssert.Matches(Output(mount), new Regex(@"Serving over SMB at 127\.\d+\.\d+\.\d+:\d+: \\\\127\.\d+\.\d+\.\d+\\clonezilla-util, mapped to L:"));

                Assert.AreEqual(DriveType.Network, new DriveInfo(@"L:\").DriveType);
                var share = WindowsSmbClient.MappedShare("L:");
                Assert.IsNotNull(share, "L: is mapped to no share");
                StringAssert.Matches(share + @"\", NetworkPath);

                AssertServes(@"L:\");
                AssertServes(share + @"\");   //the network path serves all the same
            }, Quick);
        }

        //A Windows before 11 24H2 cannot connect to another port, and its own file sharing holds 445. The mount says so
        //(in red on a console), recommends Dokan, connects nothing on this machine, and still serves: other machines
        //can connect. Here the exe is told to take this Windows for such a one, and the test connects as another
        //machine would, with what the exe printed.
        [TestMethod, Timeout(TimeoutMs)]
        public void WhereWindowsLacksTcpPort_ItWarnsAndRecommendsDokan_AndStillServes()
        {
            Assert.AreEqual(ConsoleColor.Red, libCommon.Logging.ConsoleNotice.ColourOf(Serilog.Events.LogEventLevel.Warning));

            var unsupported = new Dictionary<string, string> { [WindowsSmbClient.TcpPortOverrideVariable] = "0" };
            WhileMounted(Main.ExeUnderTest, Mount(), mount =>
            {
                mount.WaitForOutput("Running. Press Enter to exit.", TimeSpan.FromSeconds(60));
                var output = Output(mount);

                StringAssert.Contains(output, SmbMountProvider.TcpPortUnsupportedNotice);
                StringAssert.Contains(output, "Use Dokan instead: --provider dokan");
                Assert.IsFalse(output.Contains(SmbMountProvider.TcpPortSupportedNotice), "both notices were shown");
                StringAssert.Contains(output, "(not mounted on this machine)");
                Assert.AreEqual("", mount.Root, "the exe said the mount is on this machine");

                //"The share is \\127.x.y.z\clonezilla-util on port N, read-only. User: clonezilla  Password: ..."
                var share = Regex.Match(output, @"The share is (\\\\[^\\]+\\clonezilla-util) on port (\d+), read-only\. User: (\S+)  Password: (\S+)");
                Assert.IsTrue(share.Success, $"how to connect was not printed. Output:{Environment.NewLine}{output}");

                var (unc, port, user, password) = (share.Groups[1].Value, share.Groups[2].Value, share.Groups[3].Value, share.Groups[4].Value);
                Assert.AreEqual(0, ConnectionsTo(unc).Count, "this machine was connected to the share all the same");

                //the line printed for Windows 11 24H2 or later
                StringAssert.Contains(output, $"net use {unc} /TCPPORT:{port} /USER:{user} {password}");
                Assert.AreEqual(0, Net("use", unc, $"/TCPPORT:{port}", $"/USER:{user}", password), "connecting with what was printed");
                try
                {
                    AssertServes(unc + @"\");
                }
                finally
                {
                    Net("use", unc, "/delete", "/y");
                }
            }, Quick, unsupported);
        }

        //--smb-bind: the server listens where it is told to, and the mount is at that address
        [TestMethod, Timeout(TimeoutMs)]
        public void ABindAddressAndPort_AreListenedOn()
        {
            //a loopback address and port of the test's choosing (not 127.0.0.1: Windows keeps one port per server name,
            //and something else on this machine may be serving SMB there)
            var address = $"127.201.{Random.Shared.Next(1, 255)}.{Random.Shared.Next(1, 255)}";
            var port = FreePort(IPAddress.Parse(address));

            WhileMounted(Main.ExeUnderTest, Mount($" --smb-bind {address}:{port}"), mount =>
            {
                StringAssert.Contains(Output(mount), $@"Serving over SMB at {address}:{port}: \\{address}\clonezilla-util");
                Assert.AreEqual($@"\\{address}\clonezilla-util\", mount.Root);
                AssertServes(mount.Root);

                using var client = new TcpClient();
                client.Connect(IPAddress.Parse(address), port);
                Assert.IsTrue(client.Connected, "nothing listens where it was told to");
            }, Quick);
        }

        //an address without a port gets a free one
        [TestMethod, Timeout(TimeoutMs)]
        public void ABindAddressAlone_GetsAFreePort()
        {
            var address = $"127.202.{Random.Shared.Next(1, 255)}.{Random.Shared.Next(1, 255)}";

            WhileMounted(Main.ExeUnderTest, Mount($" --smb-bind {address}"), mount =>
            {
                StringAssert.Matches(Output(mount), new Regex($@"Serving over SMB at {Regex.Escape(address)}:[1-9]\d*: "));
                Assert.AreEqual($@"\\{address}\clonezilla-util\", mount.Root);
                AssertServes(mount.Root);
            }, Quick);
        }

        //Windows connects to one SMB server per address, whatever the port, so a second mount told to listen on the
        //address of one being served is refused, and says what to do instead. The first is none the worse.
        [TestMethod, Timeout(TimeoutMs)]
        public void ASecondMountOnTheSameAddress_IsRefused()
        {
            var address = $"127.203.{Random.Shared.Next(1, 255)}.{Random.Shared.Next(1, 255)}";

            WhileMounted(Main.ExeUnderTest, Mount($" --smb-bind {address}"), first =>
            {
                var psi = new ProcessStartInfo(Main.ExeUnderTest, Mount($" --smb-bind {address}") + " --no-explorer")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var second = Process.Start(psi)!;
                try
                {
                    var stdout = second.StandardOutput.ReadToEndAsync();
                    var stderr = second.StandardError.ReadToEndAsync();
                    Assert.IsTrue(second.WaitForExit(Quick), "the second mount neither mounted nor gave up");
                    var said = stdout.Result + stderr.Result;

                    Assert.AreEqual(5, second.ExitCode, said);
                    StringAssert.Contains(said, $"another mount is being served at {address}");
                    StringAssert.Contains(said, "Leave --smb-bind out");
                }
                finally
                {
                    try { if (!second.HasExited) { second.Kill(); second.WaitForExit(); } } catch { }
                }

                Assert.AreEqual(1, ConnectionsTo(first.Root).Count, "the first mount's connection was taken away");
                AssertServes(first.Root);
            }, Quick);
        }

        //Each mount listens on a loopback address of its own, because Windows keeps one port per server name: two mounts
        //on 127.0.0.1 could not both be connected. A mount that starts removes what killed mounts left behind, and must
        //not take a mount being served for one of those.
        [TestMethod, Timeout(TimeoutMs)]
        public void TwoMounts_ServeSideBySide()
        {
            WhileMounted(Main.ExeUnderTest, Mount(), first =>
            {
                WhileMounted(Main.ExeUnderTest, Mount(), second =>
                {
                    Assert.AreNotEqual(first.Root, second.Root, "both mounts are at one address");
                    Assert.AreEqual(1, ConnectionsTo(first.Root).Count, "the second mount took the first's connection away");
                    AssertServes(first.Root);
                    AssertServes(second.Root);
                }, Quick);

                //the first is none the worse for the second having come and gone
                Assert.AreEqual(1, ConnectionsTo(first.Root).Count);
                AssertServes(first.Root);
            }, Quick);
        }

        //A mount that is killed cannot clear up after itself: this logon session stays connected to a server that is
        //gone. It takes no drive letter with it and shows in no Explorer window, but it is still listed (net use), so
        //the next mount removes it, whichever provider serves that one.
        [TestMethod, Timeout(TimeoutMs)]
        public void WhatAKilledMountLeaves_IsRemovedByTheNextMount_WhicheverProvider()
        {
            const string removed = "left by an earlier run that did not unmount; removed that connection";
            var killed = "";

            WhileMounted(Main.ExeUnderTest, Mount(), mount => { killed = mount.Root; AssertServes(mount.Root); }, Quick);   //killed as it returns
            Assert.AreEqual(1, ConnectionsTo(killed).Count, "the killed mount's connection is expected to stay behind");
            Assert.IsNull(ConnectionsTo(killed)[0].Device);

            WhileMounted(Main.ExeUnderTest, $"""mount --input "{SmallDrive}" -m L:""", mount =>
            {
                StringAssert.Contains(Output(mount), removed);
                Assert.AreEqual(0, ConnectionsTo(killed).Count, "a Dokan mount left the killed mount's connection where it was");
                AssertServes(mount.Root);
            }, Quick);

            WhileMounted(Main.ExeUnderTest, Mount(), mount => { killed = mount.Root; AssertServes(mount.Root); }, Quick);
            Assert.AreEqual(1, ConnectionsTo(killed).Count);

            WhileMounted(Main.ExeUnderTest, Mount(), mount =>
            {
                StringAssert.Contains(Output(mount), removed);
                Assert.AreEqual(0, ConnectionsTo(killed).Count, "an SMB mount left the killed mount's connection where it was");
                Assert.AreEqual(1, ConnectionsTo(mount.Root).Count);
                AssertServes(mount.Root);
            }, Quick);
        }

        //A mount that was given a letter and then killed leaves the letter mapped to a server that is gone. The next
        //mount takes it back at once, whichever provider serves it: a letter still mapped to a share cannot be given
        //to Dokan either.
        [TestMethod, Timeout(TimeoutMs)]
        public void AKilledMountsLetter_IsTakenBackByTheNextMount_WhicheverProvider()
        {
            const string removed = "left by an earlier run that did not unmount; removed that mapping";

            WhileMounted(Main.ExeUnderTest, Mount(" -m L:"), _ => AssertServes(@"L:\"), Quick);   //killed as it returns
            Assert.IsNotNull(WindowsSmbClient.MappedShare("L:"), "the killed mount's letter is expected to stay mapped");

            WhileMounted(Main.ExeUnderTest, $"""mount --input "{SmallDrive}" -m L:""", mount =>
            {
                StringAssert.Contains(Output(mount), removed);
                Assert.AreEqual(DriveType.Fixed, new DriveInfo(@"L:\").DriveType, "served by Dokan");
                AssertServes(@"L:\");
            }, Quick);

            WhileMounted(Main.ExeUnderTest, Mount(" -m L:"), _ => AssertServes(@"L:\"), Quick);
            WhileMounted(Main.ExeUnderTest, Mount(" -m L:"), mount =>
            {
                StringAssert.Contains(Output(mount), removed);
                AssertServes(@"L:\");
            }, Quick);

            //and a mount that takes no letter gives the killed one's back as well
            WhileMounted(Main.ExeUnderTest, Mount(), mount =>
            {
                StringAssert.Contains(Output(mount), removed);
                Assert.IsNull(WindowsSmbClient.MappedShare("L:"), "the killed mount's letter is still mapped");
                AssertServes(mount.Root);
            }, Quick);
        }

        //Where Windows' Client for NFS is installed, opening some files on the mount (a Java archive, say) took 36
        //seconds: Windows looks such a file up by its network path outside the user's session, and Client for NFS
        //spent that long finding no NFS server at the mount's address. The mount tells it so at once: asked on the
        //portmapper's port where the NFS mount service is, it answers that there is none.
        [TestMethod, Timeout(TimeoutMs)]
        public void WhereClientForNfsIsInstalled_ItIsToldAtOnceThereIsNoNfsServer()
        {
            WhileMounted(Main.ExeUnderTest, Mount(), mount =>
            {
                var served = Regex.Match(Output(mount), @"Serving over SMB at (127\.\d+\.\d+\.\d+):\d+: ");
                Assert.IsTrue(served.Success, $"where the mount listens was not logged. Output:{Environment.NewLine}{Output(mount)}");
                var address = IPAddress.Parse(served.Groups[1].Value);

                if (!EmptyPortmapper.ClientForNfsInstalled())
                {
                    Console.WriteLine("Client for NFS is not installed on this machine: nothing asks, so the mount has nothing to answer.");
                    return;
                }

                using var client = new TcpClient();
                client.Connect(address, EmptyPortmapper.Port);
                var stream = client.GetStream();
                stream.ReadTimeout = 20_000;
                stream.Write(PortmapperCalls.Framed(PortmapperCalls.GetPortOfNfsMount(0x4E46)));

                //28 bytes follow; the call's xid; REPLY; accepted; no verifier; success; port 0: not registered
                var reply = new byte[32];
                stream.ReadExactly(reply);
                var words = Enumerable.Range(0, 8).Select(i => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(i * 4))).ToArray();
                CollectionAssert.AreEqual(new uint[] { 0x8000001C, 0x4E46, 1, 0, 0, 0, 0, 0 }, words);
            }, Quick);
        }

        //Enter ends the mount, which then disconnects from its share (and takes its letter away, if it was given one):
        //nothing is left behind.
        [TestMethod, Timeout(TimeoutMs)]
        [DataRow("", DisplayName = "at its network path")]
        [DataRow(" -m L:", DisplayName = "with a drive letter")]
        public void Enter_Unmounts_AndLeavesNothingBehind(string where)
        {
            WhileMounted(Main.ExeUnderTest, Mount(where), mount =>
            {
                mount.WaitForOutput("Running. Press Enter to exit.", TimeSpan.FromSeconds(60));
                AssertServes(mount.Root);

                var share = (MountProviders.IsDriveLetter(mount.Root) ? WindowsSmbClient.MappedShare(mount.Root[..2]) : mount.Root.TrimEnd('\\'))!;
                Assert.IsTrue(ConnectionsTo(share).Count > 0, "the mount is expected to be connected to its share while it serves");

                mount.Process.StandardInput.WriteLine();
                Assert.IsTrue(mount.Process.WaitForExit(TimeSpan.FromSeconds(60)), "the exe did not exit after Enter");
                Assert.AreEqual(0, mount.Process.ExitCode);

                Assert.AreEqual(0, ConnectionsTo(share).Count, "this logon session is still connected to the share after a clean exit");
                if (MountProviders.IsDriveLetter(mount.Root))
                {
                    Assert.IsNull(WindowsSmbClient.MappedShare(mount.Root[..2]), "the letter is still mapped after a clean exit");
                    Assert.IsFalse(Directory.Exists(mount.Root));
                }
            }, Quick);
        }

        static int FreePort(IPAddress address)
        {
            var listener = new TcpListener(address, 0);
            listener.Start();
            try
            {
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            finally
            {
                listener.Stop();
            }
        }

        //net.exe with these arguments: its exit code
        static int Net(params string[] arguments)
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "net.exe")) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in arguments) psi.ArgumentList.Add(argument);
            using var net = Process.Start(psi)!;
            if (!net.WaitForExit(TimeSpan.FromSeconds(90)))
            {
                try { net.Kill(); } catch { }
                return -1;
            }
            return net.ExitCode;
        }
    }
}
