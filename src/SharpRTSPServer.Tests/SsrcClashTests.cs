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
using System.Reflection;

namespace SharpRTSPServer.Tests
{
    /// <summary>
    /// Among a thousand tracks, two now and then draw the same SSRC: a drawn one that is taken is drawn again, and one set
    /// by hand is refused.
    /// </summary>
    [TestClass]
    public class SsrcClashTests
    {
        private static readonly byte[] Sps = { 0x67, 0x42, 0x00, 0x1E };
        private static readonly byte[] Pps = { 0x68, 0xCE, 0x3C, 0x80 };

        // as if the track had drawn this SSRC: set behind the setter's back, since the setter would treat it as set by hand
        private static void Drew(TrackBase track, uint ssrc) =>
            typeof(TrackBase).GetField("_ssrc", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(track, ssrc);

        [TestMethod]
        public void ADrawnSsrcTakenByAnotherStreamIsDrawnAgain()
        {
            using var server = new RTSPServer(TestPorts.FindFree(), null);
            var first = new H264Track(Sps, Pps);
            server.AddStreamSource(new RTSPStreamSource("one", first, null));

            var second = new H264Track(Sps, Pps);
            Drew(second, first.SSRC);
            server.AddStreamSource(new RTSPStreamSource("two", second, null));

            Assert.AreNotEqual(first.SSRC, second.SSRC);
        }

        [TestMethod]
        public void ADrawnSsrcTakenWithinItsOwnStreamIsDrawnAgain()
        {
            using var server = new RTSPServer(TestPorts.FindFree(), null);
            var video = new H264Track(Sps, Pps);
            var audio = new AACTrack(new byte[] { 0x12, 0x10 }, 44100, 2);
            Drew(audio, video.SSRC);
            server.AddStreamSource(new RTSPStreamSource("one", video, audio));

            Assert.AreNotEqual(video.SSRC, audio.SSRC);
        }

        [TestMethod]
        public void AnSsrcSetByHandThatIsTakenIsRefused()
        {
            using var server = new RTSPServer(TestPorts.FindFree(), null);
            var first = new H264Track(Sps, Pps);
            server.AddStreamSource(new RTSPStreamSource("one", first, null));

            var second = new H264Track(Sps, Pps) { SSRC = first.SSRC };
            Assert.ThrowsExactly<ArgumentException>(() => server.AddStreamSource(new RTSPStreamSource("two", second, null)));
            Assert.AreEqual(first.SSRC, second.SSRC, "not the server's to change");
        }

        [TestMethod]
        public void ADrawnSsrcIsNotChangedToMakeWayForOneSetByHand()
        {
            using var server = new RTSPServer(TestPorts.FindFree(), null);
            var first = new H264Track(Sps, Pps);
            uint drawn = first.SSRC;
            server.AddStreamSource(new RTSPStreamSource("one", first, null));

            // the stream already added may be playing, so its SSRC stays
            Assert.ThrowsExactly<ArgumentException>(() =>
                server.AddStreamSource(new RTSPStreamSource("two", new H264Track(Sps, Pps) { SSRC = drawn }, null)));
            Assert.AreEqual(drawn, first.SSRC);
        }
    }
}
