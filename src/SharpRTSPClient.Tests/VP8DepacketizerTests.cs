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
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace SharpRTSPClient.Tests
{
    /// <summary>
    /// VP8 taken apart by the server's track and put back together by the client: with frames made
    /// up here, and with real ones - vp8.ivf, 30 frames of 320x240 from Media Foundation's encoder.
    /// </summary>
    [TestClass]
    public sealed class VP8DepacketizerTests
    {
        /// <summary>A key frame of 320x240 - its frame tag, start code and size - then filler.</summary>
        private static byte[] KeyFrame(int length)
        {
            var frame = new byte[length];
            for (int i = 0; i < length; i++) frame[i] = (byte)(i * 3);
            byte[] header = { 0x10, 0x0C, 0x00, 0x9D, 0x01, 0x2A, 0x40, 0x01, 0xF0, 0x00 };
            header.CopyTo(frame, 0);
            return frame;
        }

        private static byte[] InterFrame(int length)
        {
            var frame = new byte[length];
            for (int i = 0; i < length; i++) frame[i] = (byte)(i * 5);
            frame[0] = 0x31;
            return frame;
        }

        /// <summary>The frames of an IVF file, unchanged: the file has a 32 byte header, then each frame with its size and time.</summary>
        internal static List<byte[]> ReadIvf(string name)
        {
            byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
            Assert.AreEqual("DKIF", System.Text.Encoding.ASCII.GetString(file, 0, 4));
            Assert.AreEqual("VP80", System.Text.Encoding.ASCII.GetString(file, 8, 4));

            var frames = new List<byte[]>();
            for (int at = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(6)); at + 12 <= file.Length;)
            {
                int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(at));
                frames.Add(file.AsSpan(at + 12, length).ToArray());
                at += 12 + length;
            }
            return frames;
        }

        private ushort _sequence = 1000;

        /// <summary>
        /// The packets the server's track makes of one frame, numbered as the server would number
        /// them on the way out.
        /// </summary>
        private List<byte[]> Packetize(SharpRTSPServer.VP8Track track, uint timestamp, params byte[][] parts)
        {
            var packets = SharpRTSPServer.RtpPackets.Take();
            track.CreateRtpPackets(parts.Select(f => (ReadOnlyMemory<byte>)f).ToList(), timestamp, packets);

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

        private static List<byte[]> Depacketize(IRTPDepacketizer depacketizer, IEnumerable<byte[]> packets) =>
            FramesOf(depacketizer, packets).Select(frames =>
            {
                Assert.HasCount(1, frames, "a VP8 frame is handed up as one");
                return frames[0];
            }).ToList();

        [TestMethod]
        public void AFrameCutIntoManyPacketsComesBackWhole()
        {
            var track = new SharpRTSPServer.VP8Track { PacketMTU = 200 };
            byte[] key = KeyFrame(3000);
            byte[] inter = InterFrame(900);

            var packets = Packetize(track, 3000, key).Concat(Packetize(track, 6000, inter)).ToList();
            Assert.IsGreaterThan(10, packets.Count, "the frames should have been cut up");

            var frames = Depacketize(RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat("VP8", 90000)), packets);

            Assert.HasCount(2, frames);
            CollectionAssert.AreEqual(key, frames[0], "the descriptors should be gone and nothing else");
            CollectionAssert.AreEqual(inter, frames[1]);
        }

        [TestMethod]
        public void TheFramesOfAnEncoderComeBackAsTheyWereSent()
        {
            var frames = ReadIvf("vp8.ivf");
            Assert.HasCount(30, frames);
            Assert.AreEqual(0, frames[0][0] & 0x01, "the file starts on a key frame");

            var track = new SharpRTSPServer.VP8Track { PacketMTU = 300 };
            var packets = frames.SelectMany((f, i) => Packetize(track, (uint)(i * 3000), f)).ToList();
            Assert.IsGreaterThan(frames.Count, packets.Count, "the key frame, at least, should have been cut up");

            var received = Depacketize(RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat("VP8", 90000)), packets);

            Assert.HasCount(frames.Count, received);
            for (int i = 0; i < frames.Count; i++)
            {
                CollectionAssert.AreEqual(frames[i], received[i], $"frame {i}");
            }
        }

        [TestMethod]
        public void NothingIsHandedUpBeforeTheFirstKeyFrame()
        {
            var track = new SharpRTSPServer.VP8Track();

            var packets = Packetize(track, 3000, InterFrame(100))
                .Concat(Packetize(track, 6000, InterFrame(100)))
                .Concat(Packetize(track, 9000, KeyFrame(100)))
                .Concat(Packetize(track, 12000, InterFrame(100)))
                .ToList();

            var frames = Depacketize(RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat("VP8", 90000)), packets);

            Assert.HasCount(2, frames, "a decoder can do nothing with what comes before a key frame");
            Assert.AreEqual(0x10, frames[0][0], "and the first it is given is the key frame");
        }

        [TestMethod]
        public void AFrameThatLostAPacketIsDroppedAndTheNextOneIsNot()
        {
            var track = new SharpRTSPServer.VP8Track { PacketMTU = 200 };

            var first = Packetize(track, 3000, KeyFrame(1000));
            var second = Packetize(track, 6000, KeyFrame(1000));
            var third = Packetize(track, 9000, InterFrame(100));

            first.RemoveAt(2);

            var frames = Depacketize(RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat("VP8", 90000)), first.Concat(second).Concat(third));

            Assert.HasCount(2, frames, "the broken frame goes, the whole frames after it do not");
            Assert.AreEqual(1000, frames[0].Length);
            Assert.AreEqual(100, frames[1].Length);
        }

        [TestMethod]
        public void ALostEndOfFrameDoesNotJoinItOntoTheNext()
        {
            var track = new SharpRTSPServer.VP8Track { PacketMTU = 200 };
            byte[] next = KeyFrame(1000);

            var first = Packetize(track, 3000, KeyFrame(1000));
            var second = Packetize(track, 6000, next);

            // the last packet of the first frame is lost, and with it the marker
            first.RemoveAt(first.Count - 1);

            var frames = Depacketize(RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat("VP8", 90000)), first.Concat(second));
            Assert.HasCount(1, frames);
            CollectionAssert.AreEqual(next, frames[0]);
        }

        [TestMethod]
        public void ALostStartOfFrameDropsTheRestOfIt()
        {
            var track = new SharpRTSPServer.VP8Track { PacketMTU = 200 };

            var first = Packetize(track, 3000, KeyFrame(1000));
            var second = Packetize(track, 6000, InterFrame(1000));

            // the first packet of the second frame, the one with S set, is lost
            second.RemoveAt(0);

            var frames = Depacketize(RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat("VP8", 90000)), first.Concat(second));
            Assert.HasCount(1, frames, "what follows a lost start is no frame");
            Assert.AreEqual(1000, frames[0].Length);
        }

        [TestMethod]
        public void TheDescriptorIsReadOfEveryField()
        {
            // a key frame's tag and start code, after each descriptor
            byte[] key = { 0x10, 0x02, 0x00, 0x9D, 0x01, 0x2A, 0x40, 0x01, 0xF0, 0x00, 0xAA };
            ushort sequence = 1;
            byte[] Packet(byte[] descriptor) =>
                new byte[] { 0x80, 0xE0, 0, (byte)sequence++, 0, 0, 0x0B, 0xB8, 0, 0, 0, 1 }.Concat(descriptor).Concat(key).ToArray();
            List<byte[]> Of(byte[] descriptor) => Depacketize(RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat("VP8", 90000)), new[] { Packet(descriptor) });

            // no X: one byte
            CollectionAssert.AreEqual(key, Assert.ContainsSingle(Of(new byte[] { 0x10 })));
            // X, a 7-bit picture ID, TL0PICIDX, TID and KEYIDX
            CollectionAssert.AreEqual(key, Assert.ContainsSingle(Of(new byte[] { 0x90, 0xF0, 0x05, 0x01, 0x40 })));
            // X and a 15-bit picture ID
            CollectionAssert.AreEqual(key, Assert.ContainsSingle(Of(new byte[] { 0x90, 0x80, 0x81, 0x23 })));
            // S set for a partition other than 0: not the start of a frame
            Assert.IsEmpty(Of(new byte[] { 0x91, 0x80, 0x81, 0x23 }));
        }

        [TestMethod]
        public void ADescriptorThatSaysMoreFollowsThanThereIsIsNoFrame()
        {
            foreach (byte[] payload in new[] { new byte[] { 0x80 }, new byte[] { 0x90, 0x80 }, new byte[] { 0x90, 0x80, 0x80 } })
            {
                byte[] packet = new byte[] { 0x80, 0xE0, 0, 1, 0, 0, 0x0B, 0xB8, 0, 0, 0, 1 }.Concat(payload).ToArray();
                Assert.IsEmpty(Depacketize(RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat("VP8", 90000)), new[] { packet }), BitConverter.ToString(payload));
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
        public void TheClientPlaysTheFramesOfAnEncoderFromTheServer()
        {
            var frames = ReadIvf("vp8.ivf");
            int port = FreePort();

            using var server = new SharpRTSPServer.RTSPServer(port, new SharpRTSPServer.InMemoryUserRepository("admin", "password"));
            var video = new SharpRTSPServer.VP8Track();
            server.AddStreamSource(new SharpRTSPServer.RTSPStreamSource("stream1", video, null));
            server.StartListen();

            using var client = new RTSPClient();

            string codec = null;
            object configuration = null;
            var received = new List<byte[]>();
            var arrived = new ManualResetEventSlim();

            client.NewTrack += (s, e) => { codec = e.Codec; configuration = e.StreamConfigurationData; };
            client.ReceivedData += (s, e) =>
            {
                lock (received)
                {
                    // released once the handler returns, so copied
                    received.Add(e.Data.Data.First().ToArray());
                    if (received.Count == frames.Count)
                        arrived.Set();
                }
            };

            client.Connect($"rtsp://127.0.0.1:{port}/stream1", RTPTransport.TCP, "admin", "password");
            client.Play();

            // the file over and over, with timestamps that keep increasing: the client starts at its key frame, the first frame
            uint timestamp = 0;
            for (int i = 0; i < 20 * frames.Count && !arrived.IsSet; i++)
            {
                timestamp += 3000;
                video.FeedInRawSamples(timestamp, new List<ReadOnlyMemory<byte>> { frames[i % frames.Count] });
                Thread.Sleep(5);
            }

            Assert.IsTrue(arrived.Wait(TimeSpan.FromSeconds(5)), $"the client received {received.Count} frames of {frames.Count}");
            Assert.AreEqual("VP8", codec);
            Assert.IsInstanceOfType<VP8StreamConfigurationData>(configuration);
            lock (received)
            {
                for (int i = 0; i < frames.Count; i++)
                {
                    CollectionAssert.AreEqual(frames[i], received[i], $"frame {i} should arrive as it was sent");
                }
            }

            client.Stop();
        }
    }
}
