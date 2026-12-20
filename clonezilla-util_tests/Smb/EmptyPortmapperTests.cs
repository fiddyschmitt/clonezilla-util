using libSmbMount;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace clonezilla_util_tests.Smb
{
    // The portmapper an SMB mount answers with on its own loopback address: nothing is registered. Windows' Client
    // for NFS, where installed, asks it for the NFS mount service whenever Windows looks a file of the mount up by its
    // network path, and with nothing answering it held the file's opening up for 36 seconds.
    [TestClass]
    public class EmptyPortmapperTests
    {
        const uint Portmapper = 100000;
        const uint NfsMount = 100005;

        //An RPC call as it goes over TCP, less its length: xid, CALL, RPC version 2, program, version, procedure, no
        //credentials, no verifier, then the arguments.
        internal static byte[] Call(uint xid, uint program, uint version, uint procedure, params uint[] arguments)
        {
            uint[] words = [xid, 0, 2, program, version, procedure, 0, 0, 0, 0, .. arguments];
            var call = new byte[words.Length * 4];
            for (var i = 0; i < words.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(call.AsSpan(i * 4), words[i]);
            return call;
        }

        /// <summary>What Client for NFS asks: on which port is version 3 of the mount service, over TCP (6)?</summary>
        internal static byte[] GetPortOfNfsMount(uint xid) => Call(xid, Portmapper, 2, 3, NfsMount, 3, 6, 0);

        /// <summary>A call with the length that precedes it over TCP, marked as the record's last fragment.</summary>
        internal static byte[] Framed(byte[] call)
        {
            var framed = new byte[4 + call.Length];
            BinaryPrimitives.WriteUInt32BigEndian(framed, 0x80000000 | (uint)call.Length);
            call.CopyTo(framed, 4);
            return framed;
        }

        static uint[] Words(byte[] reply) => [.. Enumerable.Range(0, reply.Length / 4).Select(i => BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(i * 4)))];

        //the very bytes Windows' Client for NFS sent (build 28000), and the answer that had it give up at once
        [TestMethod]
        public void GetPort_AsWindowsAsksIt_IsAnsweredNotRegistered()
        {
            var call = Convert.FromHexString("0000035B0000000000000002000186A0000000020000000300000000000000000000000000000000000186A5000000030000000600000000");
            CollectionAssert.AreEqual(call, GetPortOfNfsMount(0x35B), "the call the tests build is the one Windows sends");

            var reply = EmptyPortmapper.Reply(call);

            //28 bytes, last fragment; the call's xid; REPLY; accepted; no verifier; success; port 0
            Assert.IsNotNull(reply);
            CollectionAssert.AreEqual(new uint[] { 0x8000001C, 0x35B, 1, 0, 0, 0, 0, 0 }, Words(reply));
        }

        [TestMethod]
        [DataRow(2u, DisplayName = "GETPORT (version 2): port 0")]
        [DataRow(3u, DisplayName = "GETADDR (version 3): an empty address")]
        [DataRow(4u, DisplayName = "GETADDR (version 4): an empty address")]
        public void WhateverIsAskedAfter_IsNotRegistered(uint version)
        {
            var reply = EmptyPortmapper.Reply(Call(7, Portmapper, version, 3, NfsMount, 3, 6, 0));

            Assert.IsNotNull(reply);
            CollectionAssert.AreEqual(new uint[] { 0x8000001C, 7, 1, 0, 0, 0, 0, 0 }, Words(reply));
        }

        [TestMethod]
        public void APing_IsAnswered()
        {
            var reply = EmptyPortmapper.Reply(Call(9, Portmapper, 2, 0));

            Assert.IsNotNull(reply);
            CollectionAssert.AreEqual(new uint[] { 0x80000018, 9, 1, 0, 0, 0, 0 }, Words(reply));   //success, and nothing more
        }

        [TestMethod]
        [DataRow(100000u, 4u, 3u, DisplayName = "the portmapper's DUMP: no such procedure (3)")]
        [DataRow(100003u, 0u, 1u, DisplayName = "NFS itself: no such program (1)")]
        [DataRow(100005u, 1u, 1u, DisplayName = "the mount service: no such program (1)")]
        public void AnythingElse_IsRefused(uint program, uint procedure, uint status)
        {
            var reply = EmptyPortmapper.Reply(Call(11, program, 3, procedure));

            Assert.IsNotNull(reply);
            CollectionAssert.AreEqual(new uint[] { 0x80000018, 11, 1, 0, 0, 0, status }, Words(reply));
        }

        [TestMethod]
        public void WhatIsNoCall_GetsNoAnswer()
        {
            Assert.IsNull(EmptyPortmapper.Reply(new byte[23]), "too short to be a call");

            var aReply = Call(1, Portmapper, 2, 3);
            aReply[7] = 1;   //REPLY, not CALL
            Assert.IsNull(EmptyPortmapper.Reply(aReply), "a reply, not a call");

            var anotherRpc = Call(1, Portmapper, 2, 3);
            anotherRpc[11] = 3;   //RPC version 3
            Assert.IsNull(EmptyPortmapper.Reply(anotherRpc), "not RPC version 2");
        }

        //over TCP, on a loopback address: every call of a connection is answered, as Client for NFS sends several
        [TestMethod, Timeout(60_000)]
        public void OverTcp_EachCallOfAConnectionIsAnswered()
        {
            var address = SmbBind.NewLoopbackAddress();
            using var portmapper = Start(address);

            using var client = new TcpClient();
            client.Connect(address, EmptyPortmapper.Port);
            var stream = client.GetStream();
            stream.ReadTimeout = 20_000;

            foreach (var xid in new uint[] { 0x101, 0x102, 0x103 })
            {
                stream.Write(Framed(GetPortOfNfsMount(xid)));

                var reply = new byte[32];
                stream.ReadExactly(reply);
                CollectionAssert.AreEqual(new uint[] { 0x8000001C, xid, 1, 0, 0, 0, 0, 0 }, Words(reply));
            }
        }

        //what does not speak RPC is hung up on, and the next client is none the worse
        [TestMethod, Timeout(60_000)]
        public void OverTcp_NonsenseIsHungUpOn()
        {
            var address = SmbBind.NewLoopbackAddress();
            using var portmapper = Start(address);

            using (var stranger = new TcpClient())
            {
                stranger.Connect(address, EmptyPortmapper.Port);
                var stream = stranger.GetStream();
                stream.ReadTimeout = 20_000;
                stream.Write("GET / HTTP/1.1\r\n\r\n"u8);   //its first four bytes are no record's length

                //closed, or reset: the rest of what was sent went unread
                int read;
                try { read = stream.Read(new byte[16]); } catch (IOException) { read = 0; }
                Assert.AreEqual(0, read, "the connection was not closed");
            }

            using var client = new TcpClient();
            client.Connect(address, EmptyPortmapper.Port);
            client.GetStream().Write(Framed(GetPortOfNfsMount(0x201)));
            var reply = new byte[32];
            client.GetStream().ReadExactly(reply);
            Assert.AreEqual(0x201u, Words(reply)[1]);
        }

        //its port already taken at the address (by a portmapper of someone's): none is started, and nothing fails
        [TestMethod, Timeout(60_000)]
        public void WhereThePortIsTaken_NoneIsStarted()
        {
            var address = SmbBind.NewLoopbackAddress();
            using var first = Start(address);

            Assert.IsNull(EmptyPortmapper.TryStart(address));
        }

        //once disposed it listens no longer: the mount is over
        [TestMethod, Timeout(60_000)]
        public void Disposed_ItListensNoLonger()
        {
            var address = SmbBind.NewLoopbackAddress();
            Start(address).Dispose();

            using var again = EmptyPortmapper.TryStart(address);
            Assert.IsNotNull(again, "the port was not given up");
        }

        //never for other machines to see: only a loopback address gets one
        [TestMethod]
        [DataRow("192.168.1.10")]
        [DataRow("0.0.0.0")]
        [DataRow("::")]
        public void AnAddressOtherMachinesReach_GetsNone(string address)
        {
            Assert.IsNull(EmptyPortmapper.StartWhereNeeded(IPAddress.Parse(address)));
        }

        static EmptyPortmapper Start(IPAddress address)
        {
            var portmapper = EmptyPortmapper.TryStart(address);
            if (portmapper == null) Assert.Inconclusive($"port {EmptyPortmapper.Port} cannot be listened on at {address}: something on this machine holds it on every address");
            return portmapper!;
        }
    }
}
