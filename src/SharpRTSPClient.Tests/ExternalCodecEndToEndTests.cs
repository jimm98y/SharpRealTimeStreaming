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
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using SharpRTP;
using SharpRTSPServer;

namespace SharpRTSPClient.Tests
{
    /// <summary>
    /// A codec SharpRTP knows nothing about, "X-SAMPLE", with an RTP payload format made up here: a one-byte payload header -
    /// S (0x80) on a frame's first packet, E (0x40) on its last - then as many of the frame's bytes as fit; the last packet
    /// is marked. A frame whose first byte is 'K' is a key frame.
    /// </summary>
    internal sealed class SamplePacketizer : IRTPPacketizer
    {
        public bool IsKeyFrame(ReadOnlySpan<byte> frame) => frame.Length > 0 && frame[0] == (byte)'K';

        public bool Packetize(ReadOnlySpan<byte> frame, uint timestamp, IRTPPayloadWriter writer)
        {
            var packet = new byte[writer.MaxPayload];
            bool sent = true;
            int offset = 0;
            do
            {
                int count = Math.Min(writer.MaxPayload - 1, frame.Length - offset);
                bool last = offset + count == frame.Length;
                packet[0] = (byte)((offset == 0 ? 0x80 : 0) | (last ? 0x40 : 0));
                frame.Slice(offset, count).CopyTo(packet.AsSpan(1));
                sent &= writer.Write(packet.AsSpan(0, 1 + count), timestamp, last);
                offset += count;
            }
            while (offset < frame.Length);
            return sent;
        }
    }

    internal sealed class SampleDepacketizer : IRTPDepacketizer
    {
        private readonly List<byte> _frame = new List<byte>();
        private bool _inFrame;
        private ushort _next;

        public void Depacketize(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker, IRTPFrameSink sink)
        {
            if (payload.Length == 0)
                return;
            if (_inFrame && sequenceNumber != _next)
            {
                _inFrame = false;
                sink.Lost();
            }
            if ((payload[0] & 0x80) != 0)
            {
                _inFrame = true;
                _frame.Clear();
            }
            if (!_inFrame)
                return;
            _frame.AddRange(payload.Slice(1).ToArray());
            _next = (ushort)(sequenceNumber + 1);
            if ((payload[0] & 0x40) != 0)
            {
                _inFrame = false;
                byte[] frame = _frame.ToArray();
                sink.Frame(frame, 0, frame.Length, timestamp);
            }
        }
    }

    /// <summary>
    /// A codec added from outside SharpRTP, sent and received over RTSP the way a PeerConnection sends and receives one:
    /// through the server's <see cref="RTSPServer.Packetizers"/> and a <see cref="PayloadFormatTrack"/> with its name, and
    /// the client's <see cref="RTSPClient.Depacketizers"/>. One of SharpRTP's own codecs is replaced the same way.
    /// </summary>
    [TestClass]
    public sealed class ExternalCodecEndToEndTests
    {
        private static int FreePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        private static byte[] Frame(char first, int length, int seed)
        {
            var frame = new byte[length];
            new Random(seed).NextBytes(frame);
            frame[0] = (byte)first;
            return frame;
        }

        /// <summary>The frames the client hands out when the track is fed the given frames, the first one repeatedly until it arrives; and the codec the client reports.</summary>
        private static (List<byte[]> Frames, string Codec) Play(RTSPServer server, ITrack track, RTSPClient client, int port, IReadOnlyList<byte[]> frames, uint step)
        {
            server.AddStreamSource(new RTSPStreamSource("stream1", track));
            server.StartListen();

            var received = new List<byte[]>();
            string codec = null;
            var arrived = new ManualResetEventSlim();
            client.ReceivedData += (s, e) =>
            {
                lock (received)
                {
                    codec = e.Codec;
                    received.Add(e.Data.Data.SelectMany(u => u.ToArray()).ToArray());
                    if (received.Count >= frames.Count)
                        arrived.Set();
                }
            };
            client.Connect($"rtsp://127.0.0.1:{port}/stream1", RTPTransport.TCP, "admin", "password");
            client.Play();

            uint timestamp = 0;
            void Feed(byte[] frame)
            {
                timestamp += step;
                track.FeedInRawSamples(timestamp, new List<ReadOnlyMemory<byte>> { frame });
            }
            // feed the first frame until the client has one, then each of the others
            for (int i = 0; i < 250; i++)
            {
                lock (received)
                {
                    if (received.Count > 0)
                        break;
                }
                Feed(frames[0]);
                Thread.Sleep(20);
            }
            Thread.Sleep(300);
            lock (received)
            {
                Assert.IsNotEmpty(received, "the client received nothing the server sent");
                received.Clear();
                arrived.Reset();
            }
            foreach (byte[] frame in frames)
            {
                Feed(frame);
                Thread.Sleep(10);
            }
            Assert.IsTrue(arrived.Wait(TimeSpan.FromSeconds(5)), $"{received.Count} of {frames.Count} frames");
            client.Stop();
            lock (received)
                return (received.ToList(), codec);
        }

        [TestMethod]
        [DataRow(TrackType.Video)]
        [DataRow(TrackType.Audio)]
        [DataRow(TrackType.Metadata)]
        public void FramesOfACodecAddedFromOutsideArriveAsTheyWereSent(TrackType kind)
        {
            int port = FreePort();
            using var server = new RTSPServer(port, new InMemoryUserRepository("admin", "password"));
            server.Packetizers["X-SAMPLE"] = (format, options) => new SamplePacketizer();
            using var client = new RTSPClient { AcceptTrack = offer => true };
            client.Depacketizers["X-SAMPLE"] = format => new SampleDepacketizer();

            // a key frame that takes many packets, then frames that fit in one
            var frames = new[] { Frame('K', 10_000, 1), Frame('P', 300, 2), Frame('P', 1, 3) };
            var track = new PayloadFormatTrack(kind, new RTPPayloadFormat("X-SAMPLE", 90000), 100);
            var (received, codec) = Play(server, track, client, port, frames, 3000);

            Assert.HasCount(frames.Length, received);
            for (int i = 0; i < frames.Length; i++)
                CollectionAssert.AreEqual(frames[i], received[i], $"frame {i}");
            Assert.AreEqual("X-SAMPLE", codec.ToUpperInvariant());
        }

        [TestMethod]
        public void ACodecOfNoDepacketizerIsNotPlayed()
        {
            int port = FreePort();
            using var server = new RTSPServer(port, new InMemoryUserRepository("admin", "password"));
            server.Packetizers["X-SAMPLE"] = (format, options) => new SamplePacketizer();
            server.AddStreamSource(new RTSPStreamSource("stream1", new PayloadFormatTrack(TrackType.Video, new RTPPayloadFormat("X-SAMPLE", 90000), 100)));
            server.StartListen();

            using var client = new RTSPClient { AcceptTrack = offer => true };
            int tracks = 0;
            client.NewTrack += (s, e) => tracks++;
            var stopped = new ManualResetEventSlim();
            client.Stopped += (s, e) => stopped.Set();
            client.Connect($"rtsp://127.0.0.1:{port}/stream1", RTPTransport.TCP, "admin", "password");
            stopped.Wait(TimeSpan.FromSeconds(2));
            client.Stop();

            Assert.AreEqual(0, tracks, "no track of a codec the client cannot read");
        }

        /// <summary>Wraps SharpRTP's depacketizer for a codec and reports each payload it is given.</summary>
        private sealed class CountingDepacketizer : IRTPDepacketizer
        {
            private readonly IRTPDepacketizer _inner;
            private readonly Action _payload;

            public CountingDepacketizer(IRTPDepacketizer inner, Action payload) => (_inner, _payload) = (inner, payload);

            public void Depacketize(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker, IRTPFrameSink sink)
            {
                _payload();
                _inner.Depacketize(payload, sequenceNumber, timestamp, marker, sink);
            }
        }

        [TestMethod]
        public void ACodecOfSharpRTPReplacedOnTheClientIsReadOfTheReplacement()
        {
            int port = FreePort();
            using var server = new RTSPServer(port, new InMemoryUserRepository("admin", "password"));
            using var client = new RTSPClient { AcceptTrack = offer => true };
            int payloads = 0;
            var pcma = client.Depacketizers["PCMA"];
            client.Depacketizers["PCMA"] = format => new CountingDepacketizer(pcma(format), () => Interlocked.Increment(ref payloads));

            var frames = new[] { Frame('A', 160, 1), Frame('B', 160, 2) };
            var (received, _) = Play(server, new PCMATrack(), client, port, frames, 160);

            for (int i = 0; i < frames.Length; i++)
                CollectionAssert.AreEqual(frames[i], received[i], $"frame {i}");
            Assert.IsGreaterThanOrEqualTo(frames.Length, payloads);
        }
    }
}
