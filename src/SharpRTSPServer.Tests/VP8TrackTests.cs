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
using System.Text;

namespace SharpRTSPServer.Tests
{
    /// <summary>
    /// What the VP8 track puts on the wire, read back as RFC 7741 describes it.
    /// </summary>
    [TestClass]
    public sealed class VP8TrackTests
    {
        /// <summary>
        /// The start of a VP8 key frame of the given size - its frame tag, start code, and size -
        /// followed by filler to the requested length. RFC 6386 9.1.
        /// </summary>
        internal static byte[] KeyFrame(int width, int height, int length)
        {
            var frame = new byte[Math.Max(length, 10)];
            for (int i = 10; i < frame.Length; i++) frame[i] = (byte)(i * 3);

            // the frame tag: key frame, version 0, show_frame, the first partition's size
            int tag = 0 | (0 << 1) | (1 << 4) | (100 << 5);
            frame[0] = (byte)tag;
            frame[1] = (byte)(tag >> 8);
            frame[2] = (byte)(tag >> 16);
            frame[3] = 0x9D;
            frame[4] = 0x01;
            frame[5] = 0x2A;
            frame[6] = (byte)width;
            frame[7] = (byte)(width >> 8);
            frame[8] = (byte)height;
            frame[9] = (byte)(height >> 8);
            return frame;
        }

        /// <summary>A VP8 inter frame: the P bit of its frame tag set, then filler.</summary>
        internal static byte[] InterFrame(int length)
        {
            var frame = Enumerable.Range(0, length).Select(i => (byte)(i * 7)).ToArray();
            frame[0] = 0x31;
            return frame;
        }

        private static List<ReadOnlyMemory<byte>> One(byte[] sample) =>
            new List<ReadOnlyMemory<byte>> { new ReadOnlyMemory<byte>(sample) };

        private static int PictureId(ReadOnlySpan<byte> packet) => ((packet[14] & 0x7F) << 8) | packet[15];

        [TestMethod]
        public void TheSdpNamesVp8AtNinetyKilohertz()
        {
            var track = new VP8Track { ID = 1 };
            string sdp = track.BuildSDP(new StringBuilder()).ToString();

            Assert.Contains("m=video 0 RTP/AVP 97", sdp, sdp);
            Assert.Contains("a=rtpmap:97 VP8/90000", sdp, sdp);
            Assert.Contains("a=control:trackID=1", sdp, sdp);
            Assert.DoesNotContain("a=fmtp", sdp, "VP8 has nothing to say out of band");
            Assert.IsTrue(track.IsReady, "VP8 has nothing out of band to wait for");
        }

        [TestMethod]
        public void AKeyFrameSaysItIsOneAndStartsAtPartitionZero()
        {
            var track = new VP8Track();
            byte[] frame = KeyFrame(1280, 720, 300);

            var packets = RtpPackets.Take();
            track.CreateRtpPackets(One(frame), 9000, packets);

            try
            {
                Assert.IsTrue(packets.IsKeyFrame, "a key frame is one a client can be started on");
                Assert.HasCount(1, packets);

                var packet = packets[0].Span;
                Assert.AreEqual(0x90, packet[12], "X, and S of partition 0: the frame starts here");
                Assert.AreEqual(0x80, packet[13], "I: the picture ID, and nothing else of the extension");
                Assert.AreEqual(0x80, packet[14] & 0x80, "M: the picture ID is 15 bits");
                Assert.AreEqual(0x80, packet[1] & 0x80, "the marker ends the frame");
                CollectionAssert.AreEqual(frame, packet.Slice(16).ToArray(), "the frame follows the descriptor unchanged");
            }
            finally
            {
                packets.Release();
            }
        }

        [TestMethod]
        public void AnInterFrameIsNotAKeyFrame()
        {
            var track = new VP8Track();

            var packets = RtpPackets.Take();
            track.CreateRtpPackets(One(InterFrame(200)), 9000, packets);

            try
            {
                Assert.IsFalse(packets.IsKeyFrame, "a client cannot start on an inter frame");
                Assert.AreEqual(0x90, packets[0].Span[12]);
            }
            finally
            {
                packets.Release();
            }
        }

        [TestMethod]
        public void SomethingOfAKeyFramesTagButNoStartCodeIsNotAKeyFrame()
        {
            var track = new VP8Track();

            var packets = RtpPackets.Take();
            track.CreateRtpPackets(One(new byte[] { 0x10, 0x02, 0x00, 0x00, 0x00, 0x00, 0x40, 0x01, 0xF0, 0x00 }), 3000, packets);

            try
            {
                Assert.IsFalse(packets.IsKeyFrame, "nothing a decoder could start on was recognised");
            }
            finally
            {
                packets.Release();
            }
        }

        [TestMethod]
        public void AFrameLargerThanThePacketIsCutAndStartedAndMarkedOnce()
        {
            var track = new VP8Track { PacketMTU = 300 };
            byte[] frame = KeyFrame(640, 480, 2000);

            var packets = RtpPackets.Take();
            track.CreateRtpPackets(One(frame), 9000, packets);

            try
            {
                Assert.IsGreaterThan(2, packets.Count, "a frame larger than the MTU should be cut up");

                int pictureId = PictureId(packets[0].Span);
                var sent = new List<byte>();

                for (int i = 0; i < packets.Count; i++)
                {
                    var packet = packets[i].Span;
                    bool first = i == 0, last = i == packets.Count - 1;

                    Assert.IsLessThanOrEqualTo(300, packet.Length, $"packet {i} is over the MTU");
                    Assert.AreEqual(first ? 0x90 : 0x80, packet[12], $"packet {i}: S only on the first, partition 0 on all");
                    Assert.AreEqual(last, (packet[1] & 0x80) != 0, $"packet {i}: marker only on the last");
                    Assert.AreEqual(pictureId, PictureId(packet), "every packet of a frame has its picture ID");

                    sent.AddRange(packet.Slice(16).ToArray());
                }

                CollectionAssert.AreEqual(frame, sent, "every byte of the frame should be sent once, in order");
            }
            finally
            {
                packets.Release();
            }
        }

        [TestMethod]
        public void ThePictureIdMovesOnByOneAFrame()
        {
            var track = new VP8Track();
            var ids = new List<int>();

            for (int i = 0; i < 3; i++)
            {
                var packets = RtpPackets.Take();
                track.CreateRtpPackets(One(InterFrame(50)), (uint)(i * 3000), packets);
                ids.Add(PictureId(packets[0].Span));
                packets.Release();
            }

            Assert.AreEqual((ids[0] + 1) & 0x7FFF, ids[1]);
            Assert.AreEqual((ids[1] + 1) & 0x7FFF, ids[2]);
        }

        [TestMethod]
        public void ThePartsOfAFrameGoAsOneFrame()
        {
            var track = new VP8Track();
            byte[] key = KeyFrame(320, 240, 60);

            var packets = RtpPackets.Take();
            track.CreateRtpPackets(new List<ReadOnlyMemory<byte>> { key.AsMemory(0, 25), key.AsMemory(25) }, 3000, packets);

            try
            {
                Assert.IsTrue(packets.IsKeyFrame, "of the frame's first part");
                Assert.HasCount(2, packets);
                Assert.AreEqual(0x90, packets[0].Span[12], "the frame starts in the first part");
                Assert.AreEqual(0x80, packets[1].Span[12], "and goes on in the second");
                Assert.AreEqual(0, packets[0].Span[1] & 0x80, "the first part does not end the frame");
                Assert.AreEqual(0x80, packets[1].Span[1] & 0x80, "the last one does");
                Assert.AreEqual(PictureId(packets[0].Span), PictureId(packets[1].Span), "one frame, one picture ID");
                CollectionAssert.AreEqual(key, packets[0].Span.Slice(16).ToArray().Concat(packets[1].Span.Slice(16).ToArray()).ToArray());
            }
            finally
            {
                packets.Release();
            }
        }
    }
}
