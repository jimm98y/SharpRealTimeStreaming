// SharpRTSPClient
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
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;

namespace SharpRTSPClient.Tests
{
    /// <summary>
    /// A client that is stopped and connected again authenticates from scratch. The digest it
    /// built for the previous connection names that connection's nonce, which a camera has
    /// forgotten by then and refuses with a plain 401: sent again first thing, it made the
    /// client give up as though the password were wrong.
    /// </summary>
    [TestClass]
    public sealed class ReconnectAuthenticationTests
    {
        private const string Sdp =
            "v=0\r\no=- 0 0 IN IP4 0.0.0.0\r\ns=Test\r\nc=IN IP4 0.0.0.0\r\n" +
            "m=video 0 RTP/AVP 96\r\na=control:trackID=0\r\na=rtpmap:96 H264/90000\r\n" +
            "a=fmtp:96 packetization-mode=1; sprop-parameter-sets=Z0IAHpZUBaHogA==,aM48gA==\r\n";

        [TestMethod]
        [DataRow(false, DisplayName = "OPTIONS challenged")]
        [DataRow(true, DisplayName = "OPTIONS answered without credentials")]
        public void AClientConnectedAgainAfterStopAuthenticatesAfresh(bool optionsWithoutAuthentication)
        {
            using var server = new FakeRtspServer(Sdp)
            {
                RequireAuthentication = true,
                RefuseUnknownNonce = true,
                OptionsWithoutAuthentication = optionsWithoutAuthentication,
            };

            var stops = new ConcurrentQueue<StoppedReason>();
            using var setUp = new SemaphoreSlim(0);
            using var client = new RTSPClient { AutoPlay = false };
            client.AcceptTrack = t => t.Kind == TrackKind.Video;
            client.SetupMessageCompleted += (s, e) => setUp.Release();
            client.Stopped += (s, e) => stops.Enqueue(e.Reason);

            client.Connect(server.BaseUri, RTPTransport.TCP, "admin", "password");
            Assert.IsTrue(setUp.Wait(8000), "the first connection never finished SETUP");

            client.Stop();

            // a new connection, and a camera that has forgotten the old one's nonce
            server.Nonce = "0000000000000002";

            client.Connect(server.BaseUri, RTPTransport.TCP, "admin", "password");
            Assert.IsTrue(setUp.Wait(8000), "the second connection never finished SETUP; stopped with: " + string.Join(", ", stops));
            CollectionAssert.DoesNotContain(stops.ToArray(), StoppedReason.Unauthorized);
        }

        [TestMethod]
        [DataRow(RTPTransport.TCP, false, DisplayName = "TCP, OPTIONS challenged")]
        [DataRow(RTPTransport.TCP, true, DisplayName = "TCP, OPTIONS answered without credentials")]
        [DataRow(RTPTransport.UDP, false, DisplayName = "UDP, OPTIONS challenged")]
        [DataRow(RTPTransport.UDP, true, DisplayName = "UDP, OPTIONS answered without credentials")]
        public void AClientReconnectingOnItsOwnAuthenticatesAfresh(RTPTransport transport, bool optionsWithoutAuthentication)
        {
            using var server = new FakeRtspServer(Sdp)
            {
                RequireAuthentication = true,
                RefuseUnknownNonce = true,
                OptionsWithoutAuthentication = optionsWithoutAuthentication,
            };

            var stops = new ConcurrentQueue<StoppedReason>();
            using var client = new RTSPClient();
            client.AcceptTrack = t => t.Kind == TrackKind.Video;
            client.Stopped += (s, e) => stops.Enqueue(e.Reason);

            client.Connect(server.BaseUri, transport, "admin", "password", autoReconnect: true);
            Assert.IsTrue(server.WaitForRequest("PLAY", 8000), "the client never sent PLAY");
            Thread.Sleep(300); // the reply to PLAY handled: the session is playing

            // the connection is lost, and the camera forgets the nonce it gave it
            server.Nonce = "0000000000000002";
            server.DropConnection();

            // the session carries on over the new connection, authorized with the new nonce
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline && !server.RawRequests.Any(r => r.Contains("nonce=\"0000000000000002\"")) && stops.IsEmpty)
                Thread.Sleep(20);

            Assert.IsTrue(stops.IsEmpty, "the client stopped with: " + string.Join(", ", stops));
            Assert.IsTrue(server.RawRequests.Any(r => r.Contains("nonce=\"0000000000000002\"")), "nothing was authorized with the new nonce");
        }
    }
}
