using libSmbMount;
using System.Net;

namespace clonezilla_util_tests.Smb
{
    // What an SMB mount asks of Windows' own SMB client, short of mounting: how the server's port is named to it, and
    // what it says of this logon session's connections. (Connecting, mapping and disconnecting are tested with mounts:
    // Mount.Smb.SmbProviderTests.)
    [TestClass]
    public class WindowsSmbClientTests
    {
        //The use option that carries the server's port, as LMUse.h (Windows SDK 10.0.26100) lays it out:
        //USE_OPTION_TRANSPORT_PARAMETERS { ULONG Tag 'ParT'; USHORT Length; USHORT Reserved } followed by TRANSPORT_INFO
        //{ Type; BOOLEAN SkipCertificateCheck; USHORT TcpPort; USHORT QuicPort; USHORT RdmaPort; ULONG Flags }, with
        //TcpPortSetFlag (1). These bytes connected to a server on port 44567 (Windows build 28000).
        [TestMethod]
        public void TheServersPort_IsNamedAsLMUseHLaysItOut()
        {
            CollectionAssert.AreEqual(
                Convert.FromHexString("54726150" + "1800" + "0000" + "00000000" + "00" + "00" + "17AE" + "0000" + "0000" + "01000000"),
                WindowsSmbClient.TcpPortOption(44567));
        }

        [TestMethod]
        [DataRow(1)]
        [DataRow(445)]
        [DataRow(65535)]
        public void AnyPort_FitsItsTwoBytes(int port)
        {
            var option = WindowsSmbClient.TcpPortOption(port);

            Assert.AreEqual(24, option.Length);
            Assert.AreEqual(port, BitConverter.ToUInt16(option, 14));
        }

        //Windows' list of this logon session's connections can be read, and names each share by its network path
        [TestMethod]
        public void TheConnectionsOfThisLogonSession_AreListed()
        {
            foreach (var connection in WindowsSmbClient.Connections())
            {
                StringAssert.StartsWith(connection.Share, @"\\");
                Assert.IsFalse(connection.Share.EndsWith('\\'), connection.Share);
                if (connection.Device != null) StringAssert.Matches(connection.Device, new System.Text.RegularExpressions.Regex(@"^[A-Za-z]:$|^LPT\d|^COM\d"));
            }
        }

        //ending a connection there is none of: refused, with Windows' reason, and nothing thrown
        [TestMethod]
        public void DisconnectingFromWhatIsNotConnected_IsRefusedWithAReason()
        {
            Assert.IsFalse(WindowsSmbClient.TryDisconnect(@"\\127.250.250.250\clonezilla-util-no-such-share", out var error));
            Assert.IsTrue(error.Length > 0, "no reason given");
        }

        [TestMethod]
        public void ALocalDrive_IsMappedToNoShare()
        {
            Assert.IsNull(WindowsSmbClient.MappedShare(Path.GetPathRoot(Environment.SystemDirectory)![..2]));
        }
    }

    // The address a mount is served at, held for as long as it is: how a mount that was killed is told from one being
    // served, and how two mounts are kept off one address.
    [TestClass]
    public class ServedAddressTests
    {
        [TestMethod]
        public void AnAddress_IsHeldByOneMountAtATime_AndGivenUpWithIt()
        {
            var address = SmbBind.NewLoopbackAddress();
            var name = SmbBind.ServerName(address);
            Assert.IsFalse(ServedAddress.IsClaimed(name), "an address nobody serves at is taken for claimed");

            using (var claim = ServedAddress.TryClaim(address))
            {
                Assert.IsNotNull(claim);
                Assert.AreEqual(address, claim.Address);
                Assert.IsTrue(ServedAddress.IsClaimed(name));
                Assert.IsNull(ServedAddress.TryClaim(address), "a second mount was given the address of one being served");
                Assert.IsTrue(ServedAddress.IsClaimed(name), "the refused claim took the first one's away");
            }

            Assert.IsFalse(ServedAddress.IsClaimed(name), "the address is still held after the mount ended");
            using var again = ServedAddress.TryClaim(address);
            Assert.IsNotNull(again, "the address cannot be served at again");
        }

        [TestMethod]
        public void EachAddress_IsHeldOnItsOwn()
        {
            using var one = ServedAddress.TryClaim(IPAddress.Parse("127.251.3.4"));
            Assert.IsNotNull(one);

            Assert.IsFalse(ServedAddress.IsClaimed("127.251.3.5"));
            using var other = ServedAddress.TryClaim(IPAddress.Parse("127.251.3.5"));
            Assert.IsNotNull(other);
        }

        //a server's name is its address however it is cased (an IPv6 address has letters)
        [TestMethod]
        public void AServersName_IsTheSameHoweverItIsCased()
        {
            Assert.AreEqual(ServedAddress.NameFor("FE80--1S4.IPV6-LITERAL.NET"), ServedAddress.NameFor("fe80--1s4.ipv6-literal.net"));
        }
    }
}
