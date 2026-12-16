using libSmbMount;
using System.Net;

namespace clonezilla_util_tests.Smb
{
    // --smb-bind: where the SMB server listens. Left out, it is a loopback address of the server's own and a free port;
    // given, it is an address with or without a port.
    [TestClass]
    public class SmbBindTests
    {
        [TestMethod]
        [DataRow("127.0.0.1", "127.0.0.1", 0)]
        [DataRow("127.0.0.1:1445", "127.0.0.1", 1445)]
        [DataRow("0.0.0.0:1445", "0.0.0.0", 1445)]
        [DataRow("192.168.1.10", "192.168.1.10", 0)]
        [DataRow("localhost", "127.0.0.1", 0)]
        [DataRow("LocalHost:5000", "127.0.0.1", 5000)]
        [DataRow("::1", "::1", 0)]
        [DataRow("[::1]:1445", "::1", 1445)]
        [DataRow("[::]:1445", "::", 1445)]
        [DataRow("  0.0.0.0:1445  ", "0.0.0.0", 1445)]
        public void AnAddress_WithOrWithoutAPort_IsTaken(string text, string address, int port)
        {
            Assert.IsTrue(SmbBind.TryParse(text, out var bind, out var error), error);
            Assert.AreEqual(IPAddress.Parse(address), bind.Address);
            Assert.AreEqual(port, bind.Port);
        }

        [TestMethod]
        [DataRow("")]
        [DataRow("1445")]              //a port alone: IPEndPoint would read it as the address 0.0.5.165
        [DataRow("not-an-address")]
        [DataRow("localhostess")]
        [DataRow("127.0.0.1:99999")]
        [DataRow("127.0.0.1:port")]
        public void AnythingElse_IsRefusedWithAReason(string text)
        {
            Assert.IsFalse(SmbBind.TryParse(text, out _, out var error));
            Assert.IsTrue(error.Length > 0, "no reason given");
        }

        [TestMethod]
        public void ByDefault_ALoopbackAddressOfItsOwn_AndAFreePort()
        {
            Assert.IsNull(SmbBind.Default.Address);
            Assert.AreEqual(0, SmbBind.Default.Port);
            Assert.IsTrue(SmbBind.Default.IsLoopbackOnly);

            //an address in 127.0.0.0/8 that is not 127.0.0.x, different each time: Windows keeps one port per server
            //name, so two mounts on 127.0.0.1 could not both be connected
            var addresses = Enumerable.Range(0, 200).Select(_ => SmbBind.Default.ToEndPoint(SmbBind.NewLoopbackAddress()).Address).ToList();
            foreach (var address in addresses)
            {
                var bytes = address.GetAddressBytes();
                Assert.AreEqual(127, bytes[0], address.ToString());
                Assert.AreNotEqual(0, bytes[1], address.ToString());
                Assert.IsTrue(bytes[3] is > 0 and < 255, address.ToString());
                Assert.IsTrue(IPAddress.IsLoopback(address), address.ToString());
                Assert.IsTrue(SmbBind.IsOwnLoopbackAddress(address.ToString()), address.ToString());
            }
            Assert.IsTrue(addresses.Distinct().Count() > 190, "the addresses repeat");
        }

        [TestMethod]
        [DataRow("127.0.0.1", true)]
        [DataRow("127.9.8.7", true)]
        [DataRow("::1", true)]
        [DataRow("0.0.0.0", false)]
        [DataRow("192.168.1.10", false)]
        [DataRow("::", false)]
        public void OnlyALoopbackAddress_KeepsOtherMachinesOut(string address, bool loopbackOnly)
        {
            Assert.IsTrue(SmbBind.TryParse(address, out var bind, out var error), error);
            Assert.AreEqual(loopbackOnly, bind.IsLoopbackOnly);
        }

        //the name this machine reaches the server by: the address it listens on, as a UNC path takes one
        [TestMethod]
        [DataRow("127.0.0.1", "127.0.0.1")]
        [DataRow("127.44.3.9", "127.44.3.9")]
        [DataRow("192.168.1.10", "192.168.1.10")]
        [DataRow("::1", "--1.ipv6-literal.net")]
        [DataRow("fe80::1%4", "fe80--1s4.ipv6-literal.net")]
        public void AServerOnOneAddress_IsReachedByThatAddress(string address, string serverName)
        {
            Assert.IsTrue(SmbBind.TryParse(address.Contains(':') ? $"[{address}]:1445" : $"{address}:1445", out var bind, out var error), error);
            Assert.IsFalse(bind.ReachedByOwnLoopback);

            var reachedBy = bind.LocalAddress(ownLoopback: IPAddress.Parse("127.44.3.9"));
            Assert.AreEqual(IPAddress.Parse(address), reachedBy);
            Assert.AreEqual(IPAddress.Parse(address), bind.ToEndPoint(IPAddress.Parse("127.44.3.9")).Address, "it listens where it was told to");
            Assert.AreEqual(serverName, SmbBind.ServerName(reachedBy));
        }

        //listening on every address, it is reached by a loopback address of its own, like a server left to choose
        [TestMethod]
        [DataRow("0.0.0.0")]
        [DataRow("::")]
        public void AServerOnEveryAddress_IsReachedByALoopbackAddressOfItsOwn(string address)
        {
            Assert.IsTrue(SmbBind.TryParse(address.Contains(':') ? $"[{address}]:1445" : $"{address}:1445", out var bind, out var error), error);
            Assert.IsTrue(bind.ReachedByOwnLoopback);

            var own = SmbBind.NewLoopbackAddress();
            Assert.AreEqual(own, bind.LocalAddress(own));
            Assert.AreEqual(IPAddress.Parse(address), bind.ToEndPoint(own).Address, "it still listens on every address");
            Assert.IsTrue(SmbBind.IsOwnLoopbackAddress(SmbBind.ServerName(bind.LocalAddress(own))));
        }

        //left to choose, it listens on the loopback address made up for it and is reached by it
        [TestMethod]
        public void AServerLeftToChoose_ListensOnAndIsReachedByItsOwnLoopbackAddress()
        {
            var own = SmbBind.NewLoopbackAddress();
            Assert.IsTrue(SmbBind.Default.ReachedByOwnLoopback);
            Assert.AreEqual(own, SmbBind.Default.LocalAddress(own));
            Assert.AreEqual(new IPEndPoint(own, 0), SmbBind.Default.ToEndPoint(own));
        }

        //what a killed mount left connected is removed only when its server is one of ours by the look of it
        [TestMethod]
        [DataRow("127.44.3.9", true)]
        [DataRow("127.0.0.1", false)]       //anyone's server: AnyFS serves SMB there
        [DataRow("127.0.0.53", false)]
        [DataRow("192.168.1.10", false)]
        [DataRow("fileserver", false)]
        [DataRow("::1", false)]
        public void OnlyAnAddressWeMakeUp_IsTakenForOurs(string serverName, bool ours)
        {
            Assert.AreEqual(ours, SmbBind.IsOwnLoopbackAddress(serverName));
        }

        //Windows 11 24H2 and Windows Server 2025 are build 26100: the first whose SMB client takes net use /TCPPORT
        [TestMethod]
        [DataRow(10, 0, 19045, false)]   //Windows 10 22H2
        [DataRow(10, 0, 22631, false)]   //Windows 11 23H2
        [DataRow(10, 0, 20348, false)]   //Windows Server 2022
        [DataRow(10, 0, 26100, true)]    //Windows 11 24H2, Windows Server 2025
        [DataRow(10, 0, 28000, true)]
        [DataRow(6, 3, 9600, false)]     //Windows 8.1
        public void TcpPort_NeedsBuild26100(int major, int minor, int build, bool supported)
        {
            Assert.AreEqual(supported, WindowsSmbClient.BuildSupportsTcpPort(new Version(major, minor, build)));
        }
    }
}
