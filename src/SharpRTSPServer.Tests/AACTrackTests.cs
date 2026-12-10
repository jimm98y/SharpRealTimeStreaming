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

namespace SharpRTSPServer.Tests
{
    [TestClass]
    public class AACTrackTests
    {
        private const uint Timestamp = 0x0A0B0C0D;

        private static readonly byte[] ConfigDescriptor = { 0x12, 0x10 };

        private static List<byte[]> Packetize(AACTrack track, params byte[][] frames)
        {
            var samples = frames.Select(f => new ReadOnlyMemory<byte>(f)).ToList();
            var packets = RtpPackets.Take();
            track.CreateRtpPackets(samples, Timestamp, packets);

            var copies = packets.Select(p => p.ToArray()).ToList();
            return copies;
        }

        private static AACTrack NewTrack() => new AACTrack(ConfigDescriptor, 44100, 2);

        [TestMethod]
        public void FrameIsPrefixedWithAnAuHeaderCarryingItsLength()
        {
            var track = NewTrack();
            byte[] frame = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray();

            byte[] packet = Assert.ContainsSingle(Packetize(track, frame));

            Assert.HasCount(12 + 4 + frame.Length, packet);

            // AU headers-length is a fixed 16 bits
            Assert.AreEqual(0x00, packet[12]);
            Assert.AreEqual(0x10, packet[13]);

            // the AU-size occupies the top 13 bits of the 16 bit AU header
            int auSize = ((packet[14] << 8) | packet[15]) >> 3;
            Assert.AreEqual(frame.Length, auSize);

            CollectionAssert.AreEqual(frame, packet.Skip(16).ToArray());
        }

        [TestMethod]
        public void AudioPacketsAlwaysSetTheMarkerBit()
        {
            var track = NewTrack();

            var packets = Packetize(track, new byte[10], new byte[20]);

            Assert.HasCount(2, packets);
            foreach (var p in packets)
            {
                Assert.AreNotEqual(0, p[1] & 0x80);
            }
        }

        [TestMethod]
        public void FrameAtTheAuSizeLimit_IsAccepted()
        {
            var track = NewTrack();
            byte[] frame = new byte[AACTrack.MAX_FRAME_LENGTH];

            // larger than a packet, so it is sent in fragments: each carries the AU header for the whole
            // frame, and the last one is marked
            var packets = Packetize(track, frame);

            Assert.IsGreaterThan(1, packets.Count);
            int sent = 0;
            foreach (byte[] packet in packets)
            {
                int auSize = ((packet[14] << 8) | packet[15]) >> 3;
                Assert.AreEqual(AACTrack.MAX_FRAME_LENGTH, auSize);
                sent += packet.Length - 16;
            }
            Assert.AreEqual(AACTrack.MAX_FRAME_LENGTH, sent);
            Assert.AreNotEqual(0, packets[packets.Count - 1][1] & 0x80);
        }

        [TestMethod]
        public void FrameTooLargeForTheAuSizeField_IsRejectedRatherThanCorrupted()
        {
            var track = NewTrack();
            byte[] frame = new byte[AACTrack.MAX_FRAME_LENGTH + 1];

            // the AU-size is 13 bits wide, so a longer frame cannot be described - it used to
            // overflow the field silently and produce an undecodable stream
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Packetize(track, frame));
        }

        private sealed class Packets : IRtpSender
        {
            public readonly List<(uint Timestamp, byte[] Packet)> Sent = new List<(uint, byte[])>();
            public bool CanAcceptNewSamples(string streamID) => true;
            public void FeedInRawRTP(string streamID, int streamType, uint rtpTimestamp, RtpPackets packets)
            {
                Sent.AddRange(packets.Select(p => (rtpTimestamp, p.ToArray())));
                packets.Release();
            }
        }

        [TestMethod]
        [DataRow(AACFramesLayout.HeadersFirst, 12 + 2 + 2 + 2 + 5)]
        [DataRow(AACFramesLayout.HeaderBeforeEach, 12 + 4 + 3 + 4 + 2)]
        public void TwoFramesOfAPacketAreSentOfTheFirstsTimestamp(AACFramesLayout layout, int length)
        {
            var sink = new Packets();
            var track = new AACTrack(ConfigDescriptor, 44100, 2) { FramesPerPacket = 2, FramesLayout = layout, Sink = sink };

            track.FeedInRawSamples(1000, new List<ReadOnlyMemory<byte>> { new byte[] { 1, 2, 3 } });
            Assert.IsEmpty(sink.Sent);
            track.FeedInRawSamples(2024, new List<ReadOnlyMemory<byte>> { new byte[] { 4, 5 } });

            var (timestamp, packet) = Assert.ContainsSingle(sink.Sent);
            Assert.AreEqual(1000u, timestamp);
            Assert.HasCount(length, packet);
            // read back the way the client reads them, in either layout
            using var frame = new Rtsp.Rtp.AACPayload("1210").ProcessPacket(new Rtsp.Rtp.RtpPacket(packet));
            var units = frame.Data.ToArray();
            Assert.HasCount(2, units);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, units[0].ToArray());
            CollectionAssert.AreEqual(new byte[] { 4, 5 }, units[1].ToArray());
        }

        [TestMethod]
        public void TrackIsOnlyReadyOnceItHasAConfigDescriptor()
        {
            var track = new AACTrack(44100, 2);
            Assert.IsFalse(track.IsReady);

            track.SetConfigDescriptor(ConfigDescriptor);
            Assert.IsTrue(track.IsReady);
        }

        [TestMethod]
        public void SdpCarriesTheConfigDescriptorAndChannelLayout()
        {
            var track = NewTrack();
            track.ID = 1;

            string sdp = track.BuildSDP(new System.Text.StringBuilder()).ToString();

            StringAssert.Contains(sdp, "m=audio 0 RTP/AVP 97");
            StringAssert.Contains(sdp, "a=control:trackID=1");
            StringAssert.Contains(sdp, "a=rtpmap:97 mpeg4-generic/44100/2");
            StringAssert.Contains(sdp, "config=1210");
            StringAssert.Contains(sdp, "mode=AAC-hbr");
            StringAssert.Contains(sdp, "sizeLength=13");
        }
    }
}
