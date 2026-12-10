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
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SharpRTP;

namespace SharpRTSPServer.Tests
{
    /// <summary>
    /// Codecs added to a server, and SharpRTP's codecs replaced, through <see cref="RTSPServer.Packetizers"/>: a
    /// <see cref="PayloadFormatTrack"/> sends with the packetizer registered under its format's name, and this library's
    /// tracks send with theirs, just as a PeerConnection's tracks use the packetizers in its options.
    /// </summary>
    [TestClass]
    public class PayloadFormatTrackTests
    {
        /// <summary>One packet per frame, prefixed with a 0xAB byte: not a format SharpRTP knows, and counts every frame.</summary>
        private sealed class TaggingPacketizer : IRTPPacketizer
        {
            public int Frames;

            public bool IsKeyFrame(ReadOnlySpan<byte> frame) => frame.Length > 0 && frame[0] == (byte)'K';

            public bool Packetize(ReadOnlySpan<byte> frame, uint timestamp, IRTPPayloadWriter writer)
            {
                Frames++;
                var payload = new byte[frame.Length + 1];
                payload[0] = 0xAB;
                frame.CopyTo(payload.AsSpan(1));
                return writer.Write(payload, timestamp, true);
            }
        }

        private static int FreePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        private static List<byte[]> Packetize(ITrack track, params byte[][] samples)
        {
            var packets = RtpPackets.Take();
            track.CreateRtpPackets(samples.Select(s => new ReadOnlyMemory<byte>(s)).ToList(), 3000, packets);
            return packets.Select(p => p.ToArray()).ToList();
        }

        // the payload of a packet with no CSRC or extension
        private static byte[] Payload(byte[] packet) => packet.Skip(12).ToArray();

        [TestMethod]
        public void ItsSdpIsOfTheFormat()
        {
            var video = new PayloadFormatTrack(TrackType.Video, new RTPPayloadFormat("X-SAMPLE", 90000, 1, "mode=1;level=2"), 100);
            var audio = new PayloadFormatTrack(TrackType.Audio, new RTPPayloadFormat("X-SOUND", 48000, 2), 101);
            var data = new PayloadFormatTrack(TrackType.Metadata, new RTPPayloadFormat("X-DATA", 1000), 102);

            Assert.AreEqual("m=video 0 RTP/AVP 100\r\na=control:trackID=0\r\na=rtpmap:100 X-SAMPLE/90000\r\na=fmtp:100 mode=1;level=2\r\n", video.BuildSDP(new StringBuilder()).ToString());
            Assert.AreEqual("m=audio 0 RTP/AVP 101\r\na=control:trackID=1\r\na=rtpmap:101 X-SOUND/48000/2\r\n", audio.BuildSDP(new StringBuilder()).ToString());
            Assert.AreEqual("m=application 0 RTP/AVP 102\r\na=control:trackID=2\r\na=rtpmap:102 X-DATA/1000\r\n", data.BuildSDP(new StringBuilder()).ToString());
            Assert.AreEqual("X-SAMPLE", video.Codec);
        }

        [TestMethod]
        public void ACodecAddedToTheServerIsSentOfItsPacketizer()
        {
            var packetizer = new TaggingPacketizer();
            using var server = new RTSPServer(FreePort(), new InMemoryUserRepository("admin", "password"));
            server.Packetizers["X-SAMPLE"] = (format, options) => packetizer;
            var track = new PayloadFormatTrack(TrackType.Video, new RTPPayloadFormat("x-sample", 90000), 100);
            server.AddStreamSource(new RTSPStreamSource("stream1", track));

            var packets = Packetize(track, new byte[] { (byte)'K', 1, 2 }, new byte[] { 3, 4 });

            Assert.HasCount(1, packets, "the samples, one frame joined");
            CollectionAssert.AreEqual(new byte[] { 0xAB, (byte)'K', 1, 2, 3, 4 }, Payload(packets[0]));
            Assert.AreEqual(100, packets[0][1] & 0x7F, "the track's payload type");
            Assert.AreEqual(1, packetizer.Frames);
        }

        [TestMethod]
        public void AVideoFrameIsAKeyFrameOfItsPacketizer()
        {
            using var server = new RTSPServer(FreePort(), new InMemoryUserRepository("admin", "password"));
            server.Packetizers["X-SAMPLE"] = (format, options) => new TaggingPacketizer();
            var track = new PayloadFormatTrack(TrackType.Video, new RTPPayloadFormat("X-SAMPLE", 90000));
            server.AddStreamSource(new RTSPStreamSource("stream1", track));

            var key = RtpPackets.Take();
            track.CreateRtpPackets(new List<ReadOnlyMemory<byte>> { new byte[] { (byte)'K', 1 } }, 3000, key);
            var other = RtpPackets.Take();
            track.CreateRtpPackets(new List<ReadOnlyMemory<byte>> { new byte[] { (byte)'P', 1 } }, 6000, other);

            Assert.IsTrue(key.IsKeyFrame);
            Assert.IsFalse(other.IsKeyFrame);
        }

        [TestMethod]
        public void ACodecOfNoPacketizerIsNotSupported()
        {
            // with no server, only SharpRTP's packetizers apply, and none of them handles X-SAMPLE
            var track = new PayloadFormatTrack(TrackType.Video, new RTPPayloadFormat("X-SAMPLE", 90000));

            var thrown = Assert.ThrowsExactly<NotSupportedException>(() => Packetize(track, new byte[] { 1 }));
            StringAssert.Contains(thrown.Message, "X-SAMPLE");
        }

        [TestMethod]
        public void ACodecOfSharpRTPIsSentOfAPayloadFormatTrackToo()
        {
            var track = new PayloadFormatTrack(TrackType.Audio, new RTPPayloadFormat("PCMA", 8000), 8);

            var packets = Packetize(track, new byte[] { 1, 2, 3 });

            Assert.HasCount(1, packets);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, Payload(packets[0]));
        }

        [TestMethod]
        public void ACodecOfSharpRTPReplacedIsSentOfTheReplacement()
        {
            var packetizer = new TaggingPacketizer();
            using var server = new RTSPServer(FreePort(), new InMemoryUserRepository("admin", "password"));
            server.Packetizers["PCMA"] = (format, options) => packetizer;
            var track = new PCMATrack();
            server.AddStreamSource(new RTSPStreamSource("stream1", track));

            var packets = Packetize(track, new byte[] { 1, 2, 3 });

            CollectionAssert.AreEqual(new byte[] { 0xAB, 1, 2, 3 }, Payload(packets[0]));
            Assert.AreEqual(1, packetizer.Frames);
        }

        [TestMethod]
        public void AReplacementOfH264NotOfNalUnitsIsNotSupported()
        {
            using var server = new RTSPServer(FreePort(), new InMemoryUserRepository("admin", "password"));
            server.Packetizers["H264"] = (format, options) => new TaggingPacketizer();
            var track = new H264Track();
            server.AddStreamSource(new RTSPStreamSource("stream1", track));

            var thrown = Assert.ThrowsExactly<NotSupportedException>(() => Packetize(track, new byte[] { 0x65, 1, 2 }));
            StringAssert.Contains(thrown.Message, nameof(IRTPNalUnitPacketizer));
        }

        [TestMethod]
        public void ACodecRemovedIsNotSupported()
        {
            using var server = new RTSPServer(FreePort(), new InMemoryUserRepository("admin", "password"));
            server.Packetizers.Remove("PCMA");
            var track = new PCMATrack();
            server.AddStreamSource(new RTSPStreamSource("stream1", track));

            Assert.ThrowsExactly<NotSupportedException>(() => Packetize(track, new byte[] { 1 }));
        }
    }
}
