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

using Rtsp.Rtp;
using SharpRTP;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace SharpRTSPClient.Tests
{
    /// <summary>
    /// VP9 taken apart by the server's track and put back together by the client.
    /// </summary>
    [TestClass]
    public sealed class VP9DepacketizerTests
    {
        /// <summary>A profile 0 key frame of 320x240, then filler.</summary>
        private static byte[] KeyFrame(int length)
        {
            // frame_marker 2, profile 0, show_existing 0, KEY_FRAME, show_frame 1, error_resilient 0,
            // sync code, color_space 1 and color_range 0, then 319 and 239 as 16 bits each
            byte[] header = { 0x82, 0x49, 0x83, 0x42, 0x20, 0x13, 0xF0, 0x0E, 0xF0 };
            var frame = new byte[length];
            for (int i = 0; i < length; i++) frame[i] = (byte)(i * 3);
            header.CopyTo(frame, 0);
            return frame;
        }

        private static byte[] InterFrame(int length)
        {
            var frame = new byte[length];
            for (int i = 0; i < length; i++) frame[i] = (byte)(i * 5);
            frame[0] = 0x86;
            return frame;
        }

        private ushort _sequence = 1000;

        /// <summary>
        /// The packets the server's track makes of one picture, numbered as the server would number
        /// them on the way out.
        /// </summary>
        private List<byte[]> Packetize(SharpRTSPServer.VP9Track track, uint timestamp, params byte[][] frames)
        {
            var packets = SharpRTSPServer.RtpPackets.Take();
            track.CreateRtpPackets(frames.Select(f => (ReadOnlyMemory<byte>)f).ToList(), timestamp, packets);

            var result = new List<byte[]>();
            for (int i = 0; i < packets.Count; i++)
            {
                byte[] packet = packets[i].ToArray();
                packet[2] = (byte)(_sequence >> 8);
                packet[3] = (byte)_sequence;
                _sequence++;
                result.Add(packet);
            }

            packets.Release();
            return result;
        }

        /// <summary>The frames SharpRTP's depacketizer completes with each packet, whose RTP header is read as the client reads it.</summary>
        private static List<List<byte[]>> FramesOf(IRTPDepacketizer depacketizer, IEnumerable<byte[]> packets)
        {
            var sink = new Frames();
            var framesOf = new List<List<byte[]>>();
            foreach (byte[] packet in packets)
            {
                var rtp = new RtpPacket(packet);
                depacketizer.Depacketize(rtp.Payload, (ushort)rtp.SequenceNumber, rtp.Timestamp, rtp.IsMarker, sink);
                if (sink.Received.Count > 0)
                    framesOf.Add(new List<byte[]>(sink.Received));
                sink.Received.Clear();
            }
            return framesOf;
        }

        private sealed class Frames : IRTPFrameSink
        {
            public readonly List<byte[]> Received = new List<byte[]>();

            public void Frame(byte[] buffer, int offset, int count, uint timestamp) => Received.Add(buffer.AsSpan(offset, count).ToArray());

            public void Lost()
            {
            }
        }

        private static List<List<byte[]>> Depacketize(IRTPDepacketizer depacketizer, IEnumerable<byte[]> packets) => FramesOf(depacketizer, packets);

        [TestMethod]
        public void AFrameCutIntoManyPacketsComesBackWhole()
        {
            var track = new SharpRTSPServer.VP9Track { PacketMTU = 200 };
            byte[] key = KeyFrame(3000);
            byte[] inter = InterFrame(900);

            var packets = Packetize(track, 3000, key).Concat(Packetize(track, 6000, inter)).ToList();
            Assert.IsGreaterThan(10, packets.Count, "the frames should have been cut up");

            var pictures = Depacketize(RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat("VP9", 90000)), packets);

            Assert.HasCount(2, pictures);
            Assert.HasCount(1, pictures[0]);
            CollectionAssert.AreEqual(key, pictures[0][0], "the descriptors should be gone and nothing else");
            CollectionAssert.AreEqual(inter, pictures[1][0]);
        }

        [TestMethod]
        public void TheFramesOfOnePictureComeBackAsTheirSuperframe()
        {
            var track = new SharpRTSPServer.VP9Track();
            byte[] key = KeyFrame(100);
            byte[] inter = InterFrame(80);

            var pictures = Depacketize(RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat("VP9", 90000)), Packetize(track, 3000, key, inter));

            // sent as a superframe (VP9 Annex B), a decoder is given the frames and the index of their sizes
            Assert.HasCount(1, pictures);
            byte[] superframe = Assert.ContainsSingle(pictures[0]);
            byte marker = (byte)(0xC0 | (key.Length > 255 ? 1 << 3 : 0) | 1);
            Assert.AreEqual(marker, superframe[superframe.Length - 1], "the index ends the superframe");
            CollectionAssert.AreEqual(key.Concat(inter).ToArray(), superframe.Take(key.Length + inter.Length).ToArray());
        }

        [TestMethod]
        public void NothingIsHandedUpBeforeTheFirstKeyFrame()
        {
            var track = new SharpRTSPServer.VP9Track();

            var packets = Packetize(track, 3000, InterFrame(100))
                .Concat(Packetize(track, 6000, InterFrame(100)))
                .Concat(Packetize(track, 9000, KeyFrame(100)))
                .Concat(Packetize(track, 12000, InterFrame(100)))
                .ToList();

            var pictures = Depacketize(RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat("VP9", 90000)), packets);

            Assert.HasCount(2, pictures, "a decoder can do nothing with what comes before a key frame");
            Assert.AreEqual(0x82, pictures[0][0][0], "and the first it is given is the key frame");
        }

        [TestMethod]
        public void AFrameThatLostAPacketIsDroppedAndTheNextOneIsNot()
        {
            var track = new SharpRTSPServer.VP9Track { PacketMTU = 200 };

            var first = Packetize(track, 3000, KeyFrame(1000));
            var second = Packetize(track, 6000, InterFrame(1000));
            var third = Packetize(track, 9000, InterFrame(100));

            second.RemoveAt(2);

            var pictures = Depacketize(RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat("VP9", 90000)), first.Concat(second).Concat(third));

            // The broken picture goes; the one after it is whole, and concealing the one it refers to
            // is the decoder's business.
            Assert.HasCount(2, pictures, "the broken inter frame goes, the whole pictures around it do not");
            Assert.AreEqual(0x82, pictures[0][0][0]);
            Assert.AreEqual(100, pictures[1][0].Length);
        }

        [TestMethod]
        public void AfterAKeyFrameThatLostAPacketNothingIsHandedUpUntilTheNext()
        {
            var track = new SharpRTSPServer.VP9Track { PacketMTU = 200 };

            var first = Packetize(track, 3000, KeyFrame(1000));
            var second = Packetize(track, 6000, InterFrame(1000));
            var third = Packetize(track, 9000, KeyFrame(100));

            first.RemoveAt(2);

            var pictures = Depacketize(RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat("VP9", 90000)), first.Concat(second).Concat(third));

            // without the key frame, a decoder can do nothing with frames that refer to it: the next key frame is the first handed out
            byte[] picture = Assert.ContainsSingle(Assert.ContainsSingle(pictures));
            Assert.AreEqual(100, picture.Length);
            Assert.AreEqual(0x82, picture[0]);
        }

        [TestMethod]
        public void ALostEndOfPictureDoesNotJoinItOntoTheNext()
        {
            var track = new SharpRTSPServer.VP9Track { PacketMTU = 200 };
            byte[] key = KeyFrame(1000);
            byte[] next = KeyFrame(1000);

            var first = Packetize(track, 3000, key);
            var second = Packetize(track, 6000, next);

            // the last packet of the first picture is lost, and with it the marker and the E bit
            first.RemoveAt(first.Count - 1);

            var pictures = Depacketize(RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat("VP9", 90000)), first.Concat(second));
            Assert.HasCount(1, pictures);
            CollectionAssert.AreEqual(next, pictures[0][0]);
        }

        [TestMethod]
        public void TheDescriptorIsReadInEitherMode()
        {
            // a key frame's uncompressed header, then an inter frame's, after each descriptor
            byte[] key = { 0x82, 0x49, 0x83, 0x42, 0x20, 0x13, 0xF0, 0x0E, 0xF0, 0xAA };
            byte[] inter = { 0x86, 0xBB };
            ushort sequence = 1;
            byte[] Packet(byte[] descriptor, byte[] frame) =>
                new byte[] { 0x80, 0xE0, 0, (byte)sequence, 0, 0, 0x0B, (byte)(0xB8 + sequence++), 0, 0, 0, 1 }.Concat(descriptor).Concat(frame).ToArray();

            // flexible: a 7-bit picture ID, layer indices, B and E; the inter frame with a reference diff
            var flexible = Depacketize(RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat("VP9", 90000)), new[]
            {
                Packet(new byte[] { 0xBC, 0x05, 0x00 }, key),
                Packet(new byte[] { 0xFC, 0x06, 0x00, 0x02 }, inter),
            });
            Assert.HasCount(2, flexible);
            CollectionAssert.AreEqual(key, Assert.ContainsSingle(flexible[0]));
            CollectionAssert.AreEqual(inter, Assert.ContainsSingle(flexible[1]));

            // non-flexible, 15 bit picture ID, layer indices and TL0PICIDX, and an SS of one spatial layer with its
            // size and a picture group of one picture with one reference
            byte[] nonFlexible =
            {
                0xAE, 0x81, 0x23, 0x00, 0x07,
                0x18, 0x01, 0x40, 0x00, 0xB4,
                0x01, 0x04, 0x01,
            };
            var pictures = Depacketize(RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat("VP9", 90000)), new[] { Packet(nonFlexible, key) });
            CollectionAssert.AreEqual(key, Assert.ContainsSingle(Assert.ContainsSingle(pictures)));
        }

        [TestMethod]
        public void ADescriptorThatSaysMoreFollowsThanThereIsIsNoFrame()
        {
            foreach (byte[] payload in new[] { new byte[] { 0x80 }, new byte[] { 0x92, 0x01 } })
            {
                byte[] packet = new byte[] { 0x80, 0xE0, 0, 1, 0, 0, 0x0B, 0xB8, 0, 0, 0, 1 }.Concat(payload).ToArray();
                Assert.IsEmpty(Depacketize(RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat("VP9", 90000)), new[] { packet }), BitConverter.ToString(payload));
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

        [TestMethod]
        public void TheClientPlaysVp9FromTheServer()
        {
            int port = FreePort();

            using var server = new SharpRTSPServer.RTSPServer(port, new SharpRTSPServer.InMemoryUserRepository("admin", "password"));
            var video = new SharpRTSPServer.VP9Track();
            server.AddStreamSource(new SharpRTSPServer.RTSPStreamSource("stream1", video, null));
            server.StartListen();

            using var client = new RTSPClient();

            string codec = null;
            byte[] received = null;
            var arrived = new ManualResetEventSlim();

            client.NewTrack += (s, e) => codec = e.Codec;
            client.ReceivedData += (s, e) =>
            {
                if (received == null)
                {
                    // released once the handler returns, so copied
                    received = e.Data.Data.First().ToArray();
                    arrived.Set();
                }
            };

            client.Connect($"rtsp://127.0.0.1:{port}/stream1", RTPTransport.TCP, "admin", "password");
            client.Play();

            byte[] key = KeyFrame(5000);
            var samples = new List<ReadOnlyMemory<byte>> { new ReadOnlyMemory<byte>(key) };

            for (int i = 0; i < 100 && !arrived.IsSet; i++)
            {
                video.FeedInRawSamples((uint)((i + 1) * 3000), samples);
                Thread.Sleep(20);
            }

            Assert.IsTrue(arrived.Wait(TimeSpan.FromSeconds(5)), "the client received nothing the server sent");
            Assert.AreEqual("VP9", codec);
            CollectionAssert.AreEqual(key, received, "the key frame should arrive as it was sent");

            client.Stop();
        }
    }
}
