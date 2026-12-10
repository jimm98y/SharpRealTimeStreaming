// SharpRTSPServer
// Copyright (C) 2026 Lukas Volf
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System;
using System.Threading;

namespace SharpRTSPServer.Tests
{
    /// <summary>
    /// The session timeout: what the server tells a client about it, and when it drops one that has
    /// gone quiet.
    /// </summary>
    [TestClass]
    public sealed class SessionTimeoutTests
    {
        private const string UserName = "admin";
        private const string Password = "password";
        private const string StreamId = "stream1";
        private const string TcpTransport = "Transport: RTP/AVP/TCP;unicast;interleaved=0-1";

        private static readonly byte[] Sps = { 0x67, 0x42, 0x00, 0x1E };
        private static readonly byte[] Pps = { 0x68, 0xCE, 0x3C, 0x80 };

        private readonly RTSPServer _server;
        private readonly int _port;

        private string BaseUri => $"rtsp://127.0.0.1:{_port}/{StreamId}";

        public SessionTimeoutTests()
        {
            _port = TestPorts.FindFree();
            _server = new RTSPServer(_port, new InMemoryUserRepository(UserName, Password));
            _server.AddStreamSource(new RTSPStreamSource(StreamId, new H264Track(Sps, Pps), null));
        }

        [TestCleanup]
        public void Cleanup()
        {
            _server.Dispose();
        }

        private RtspTestClient.Response Setup(RtspTestClient client)
        {
            Assert.AreEqual(200, client.Send("OPTIONS", BaseUri).StatusCode);
            Assert.AreEqual(200, client.Send("DESCRIBE", BaseUri, "Accept: application/sdp").StatusCode);

            var setup = client.Send("SETUP", $"{BaseUri}/trackID=0", TcpTransport);
            Assert.AreEqual(200, setup.StatusCode);
            return setup;
        }

        private static string AdvertisedTimeout(RtspTestClient.Response setup) =>
            setup.Match(@"Session:[^\r\n]*;\s*timeout=(\d+)");

        private int ConnectionsOnTheStream()
        {
            _server.CheckTimeouts(StreamId, out int count, out _);
            return count;
        }

        [TestMethod]
        public void TheDefaultIsTheSixtySecondsOfTheRfc()
        {
            Assert.AreEqual(TimeSpan.FromSeconds(60), RTSPServer.DEFAULT_SESSION_TIMEOUT);
            Assert.AreEqual(RTSPServer.DEFAULT_SESSION_TIMEOUT, _server.SessionTimeout);

            _server.StartListen();
            using var client = new RtspTestClient(_port, UserName, Password);

            // given as 60, or not given at all, which a client takes to mean 60 (RFC 2326 12.37)
            string advertised = AdvertisedTimeout(Setup(client));
            Assert.IsTrue(advertised == null || advertised == "60", $"timeout={advertised}");
        }

        [TestMethod]
        public void SetupTellsTheClientTheConfiguredTimeout()
        {
            _server.SessionTimeout = TimeSpan.FromMinutes(5);
            _server.StartListen();
            using var client = new RtspTestClient(_port, UserName, Password);

            var setup = Setup(client);

            Assert.AreEqual("300", AdvertisedTimeout(setup));
            Assert.IsFalse(string.IsNullOrEmpty(setup.Session));
        }

        [TestMethod]
        public void APartOfASecondIsToldAsTheWholeSecondAboveIt()
        {
            // rounded down, a client pacing its keepalives by it would send some for nothing;
            // rounded to 0, it would be given nothing it could use
            _server.SessionTimeout = TimeSpan.FromSeconds(89.5);
            _server.StartListen();
            using var client = new RtspTestClient(_port, UserName, Password);

            Assert.AreEqual("90", AdvertisedTimeout(Setup(client)));
        }

        [TestMethod]
        public void AConnectionQuietForLongerThanTheTimeoutIsDropped()
        {
            _server.SessionTimeout = TimeSpan.FromMilliseconds(300);
            _server.StartListen();
            using var client = new RtspTestClient(_port, UserName, Password);
            Setup(client);

            Thread.Sleep(900);

            Assert.AreEqual(0, ConnectionsOnTheStream());
        }

        [TestMethod]
        public void AConnectionWithinALongerTimeoutIsKept()
        {
            _server.SessionTimeout = TimeSpan.FromMinutes(5);
            _server.StartListen();
            using var client = new RtspTestClient(_port, UserName, Password);
            string session = Setup(client).Session;

            Thread.Sleep(900);

            Assert.AreEqual(1, ConnectionsOnTheStream());
            Assert.AreEqual(200, client.Send("GET_PARAMETER", BaseUri, $"Session: {session}").StatusCode);
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(-1)] // Timeout.InfiniteTimeSpan
        public void WithoutATimeoutAQuietConnectionIsKeptAndNoTimeoutIsNamed(int milliseconds)
        {
            // zero is no timeout, not a timeout of nothing: every connection quiet for any time at
            // all would be past it
            _server.SessionTimeout = TimeSpan.FromMilliseconds(milliseconds);
            _server.StartListen();
            using var client = new RtspTestClient(_port, UserName, Password);
            var setup = Setup(client);

            Assert.IsNull(AdvertisedTimeout(setup));

            Thread.Sleep(600);

            Assert.AreEqual(1, ConnectionsOnTheStream());
            Assert.AreEqual(200, client.Send("GET_PARAMETER", BaseUri, $"Session: {setup.Session}").StatusCode);
        }

        [TestMethod]
        public void WithoutATimeoutAConnectionThatWasClosedIsStillDropped()
        {
            _server.SessionTimeout = Timeout.InfiniteTimeSpan;
            _server.StartListen();

            using (var client = new RtspTestClient(_port, UserName, Password))
            {
                Setup(client);
                Assert.AreEqual(1, ConnectionsOnTheStream());
            }

            // the server has to notice the close first, so waited for rather than slept on
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (ConnectionsOnTheStream() != 0 && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }

            Assert.AreEqual(0, ConnectionsOnTheStream());
        }

        [TestMethod]
        public void ATimeoutTooLongToCountBackFromNowIsNoError()
        {
            _server.SessionTimeout = TimeSpan.MaxValue;
            _server.StartListen();
            using var client = new RtspTestClient(_port, UserName, Password);

            Assert.AreEqual(int.MaxValue.ToString(), AdvertisedTimeout(Setup(client)));
            Assert.AreEqual(1, ConnectionsOnTheStream());
        }
    }
}
