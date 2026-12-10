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
using System.Text;
using System.Threading;
using SharpRTSPServer;

namespace SharpRTSPClient.Tests
{
    /// <summary>
    /// Each codec the server has a track for, played by the client: the frames the client hands out are the frames the
    /// server was given - for H.264, H.265 and H.266 each NAL unit separately, after its start code; for AV1 each OBU
    /// separately, with its size field; for JPEG an image with the same scan data.
    /// </summary>
    [TestClass]
    public sealed class AllCodecsEndToEndTests
    {
        private static int FreePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        private static byte[] Data(int length, int seed, byte first)
        {
            var data = new byte[length];
            for (int i = 0; i < length; i++)
                data[i] = (byte)(1 + (i * 7 + seed) % 250);
            data[0] = first;
            return data;
        }

        private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

        private static readonly byte[] StartCode = { 0, 0, 0, 1 };

        // a NAL unit with a two byte header
        private static byte[] Nal(byte first, byte second, int length, int seed)
        {
            byte[] nal = Data(length, seed, first);
            nal[1] = second;
            return nal;
        }

        // an OBU without a size field: its header, giving its type, and its payload
        private static byte[] Obu(int type, int length, int seed) => Data(length, seed, (byte)(type << 3));

        // the OBU with a size field added, as a decoder takes it
        private static byte[] Sized(byte[] obu)
        {
            var sized = new List<byte> { (byte)(obu[0] | 0x02) };
            for (uint size = (uint)(obu.Length - 1); ; size >>= 7)
            {
                if (size < 0x80)
                {
                    sized.Add((byte)size);
                    break;
                }
                sized.Add((byte)(size | 0x80));
            }
            sized.AddRange(obu.Skip(1));
            return sized.ToArray();
        }

        private static byte[] Vp8(bool key, int length, int seed)
        {
            byte[] frame = Data(length, seed, key ? (byte)0x10 : (byte)0x11);
            if (key)
                new byte[] { 0x10, 0x02, 0x00, 0x9D, 0x01, 0x2A, 0x40, 0x01, 0xF0, 0x00 }.CopyTo(frame, 0);
            return frame;
        }

        private static byte[] Vp9(bool key, int length, int seed)
        {
            byte[] frame = Data(length, seed, 0x86);
            if (key)
                new byte[] { 0x82, 0x49, 0x83, 0x42, 0x20, 0x13, 0xF0, 0x0E, 0xF0 }.CopyTo(frame, 0);
            return frame;
        }

        // a baseline 4:2:0 JPEG, 64x48, with two quantization tables and the given scan data
        private static byte[] Jpeg(byte[] scan)
        {
            var jpeg = new List<byte> { 0xFF, 0xD8 };
            for (int id = 0; id < 2; id++)
            {
                jpeg.AddRange(new byte[] { 0xFF, 0xDB, 0x00, 67, (byte)id });
                jpeg.AddRange(Enumerable.Range(1, 64).Select(v => (byte)(v + id)));
            }
            jpeg.AddRange(new byte[] { 0xFF, 0xC0, 0x00, 0x11, 0x08, 0x00, 0x30, 0x00, 0x40, 0x03, 0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01 });
            jpeg.AddRange(new byte[] { 0xFF, 0xDA, 0x00, 0x0C, 0x03, 0x01, 0x00, 0x02, 0x11, 0x03, 0x11, 0x00, 0x3F, 0x00 });
            jpeg.AddRange(scan);
            jpeg.AddRange(new byte[] { 0xFF, 0xD9 });
            return jpeg.ToArray();
        }

        /// <summary>A codec's track, the samples of each frame fed to it, and what the client should hand out for each frame.</summary>
        private sealed class Case
        {
            public ITrack Track;
            public uint Step;
            public List<byte[][]> Frames = new List<byte[][]>();
            public Func<byte[][], byte[]> Expected = samples => Concat(samples);
            // how many units the client hands out for each frame; when not set, the units are not counted
            public Func<byte[][], int> Units;
            // for JPEG: the client builds the image from the RTP payload headers, so only its scan data is the same
            public bool ScanOnly;
        }

        private static Case Make(string codec)
        {
            switch (codec)
            {
                case "H264":
                {
                    byte[] sps = { 0x67, 0x42, 0x00, 0x1E, 0xD9, 0x00, 0xB0, 0x3D, 0xA1 }, pps = { 0x68, 0xCE, 0x3C, 0x80 };
                    var c = new Case { Track = new H264Track(sps, pps), Step = 3000 };
                    c.Frames.Add(new[] { sps, pps, Data(600, 1, 0x65) });
                    c.Frames.Add(new[] { Data(400, 2, 0x41) });
                    c.Frames.Add(new[] { Data(5000, 3, 0x41) });
                    c.Frames.Add(new[] { Data(200, 4, 0x41), Data(300, 5, 0x41) });
                    c.Expected = samples => Concat(samples.Select(s => Concat(StartCode, s)).ToArray());
                    c.Units = samples => samples.Length;
                    return c;
                }
                case "H265":
                {
                    byte[] vps = { 0x40, 0x01, 0x0C, 0x01 }, sps = { 0x42, 0x01, 0x01, 0x01, 0x60 }, pps = { 0x44, 0x01, 0xC1, 0x72 };
                    var c = new Case { Track = new H265Track(vps, sps, pps), Step = 3000 };
                    c.Frames.Add(new[] { vps, sps, pps, Nal(0x26, 0x01, 600, 1) });
                    c.Frames.Add(new[] { Nal(0x02, 0x01, 5000, 2) });
                    c.Frames.Add(new[] { Nal(0x02, 0x01, 300, 3), Nal(0x02, 0x01, 300, 4) });
                    c.Expected = samples => Concat(samples.Select(s => Concat(StartCode, s)).ToArray());
                    c.Units = samples => samples.Length;
                    return c;
                }
                case "H266":
                {
                    byte[] dci = { 0x00, 0x69, 0x01 }, vps = { 0x00, 0x71, 0x01 }, sps = { 0x00, 0x79, 0x01 }, pps = { 0x00, 0x81, 0x01 };
                    var c = new Case { Track = new H266Track(dci, vps, sps, pps), Step = 3000 };
                    c.Frames.Add(new[] { vps, sps, pps, Nal(0x00, 0x41, 600, 1) });
                    c.Frames.Add(new[] { Nal(0x00, 0x01, 5000, 2) });
                    c.Expected = samples => Concat(samples.Select(s => Concat(StartCode, s)).ToArray());
                    c.Units = samples => samples.Length;
                    return c;
                }
                case "AV1":
                {
                    byte[] sequenceHeader = Obu(1, 12, 1);
                    var track = new AV1Track();
                    track.SetOBUs(new List<byte[]> { sequenceHeader });
                    var c = new Case { Track = track, Step = 3000 };
                    c.Frames.Add(new[] { sequenceHeader, Obu(6, 600, 2) });
                    c.Frames.Add(new[] { Obu(6, 5000, 3) });
                    c.Frames.Add(new[] { Obu(3, 40, 4), Obu(4, 900, 5) });
                    c.Expected = samples => Concat(samples.Select(Sized).ToArray());
                    c.Units = samples => samples.Length;
                    return c;
                }
                case "VP8":
                {
                    var c = new Case { Track = new VP8Track(), Step = 3000 };
                    c.Frames.Add(new[] { Vp8(true, 700, 1) });
                    c.Frames.Add(new[] { Vp8(false, 5000, 2) });
                    c.Frames.Add(new[] { Vp8(false, 100, 3) });
                    return c;
                }
                case "VP9":
                {
                    var c = new Case { Track = new VP9Track(), Step = 3000 };
                    c.Frames.Add(new[] { Vp9(true, 700, 1) });
                    c.Frames.Add(new[] { Vp9(false, 5000, 2) });
                    c.Frames.Add(new[] { Vp9(false, 100, 3) });
                    return c;
                }
                case "JPEG":
                {
                    var c = new Case { Track = new MJpegTrack(), Step = 3000, ScanOnly = true };
                    c.Frames.Add(new[] { Jpeg(Data(600, 1, 0x11)) });
                    c.Frames.Add(new[] { Jpeg(Data(5000, 2, 0x12)) });
                    c.Expected = samples => samples[0].Skip(2 + 2 * 69 + 19 + 14).ToArray();
                    return c;
                }
                case "MP4V-ES":
                {
                    var c = new Case { Track = new MP4VTrack(new byte[] { 0x00, 0x00, 0x01, 0xB0, 0x01 }), Step = 3000 };
                    c.Frames.Add(new[] { Concat(new byte[] { 0x00, 0x00, 0x01, 0xB6, 0x10 }, Data(600, 1, 0x20)) });
                    c.Frames.Add(new[] { Concat(new byte[] { 0x00, 0x00, 0x01, 0xB6, 0x50 }, Data(5000, 2, 0x20)) });
                    return c;
                }
                case "vnd.onvif.metadata":
                {
                    var c = new Case { Track = new MetadataTrack(), Step = 9000 };
                    c.Frames.Add(new[] { Encoding.UTF8.GetBytes("<tt:MetadataStream>" + new string('a', 100) + "</tt:MetadataStream>") });
                    c.Frames.Add(new[] { Encoding.UTF8.GetBytes("<tt:MetadataStream>" + new string('b', 4000) + "</tt:MetadataStream>") });
                    return c;
                }
                case "AAC":
                {
                    var c = new Case { Track = new AACTrack(new byte[] { 0x11, 0x90 }, 48000, 2), Step = 1024 };
                    c.Frames.Add(new[] { Data(300, 1, 0x21) });
                    c.Frames.Add(new[] { Data(400, 2, 0x21) });
                    c.Frames.Add(new[] { Data(3000, 3, 0x21) });
                    return c;
                }
                case "AMR":
                {
                    // 12.2 kbit/s, 244 bits of speech: the last byte ends in 4 bits of zero padding
                    byte[] Speech(int seed)
                    {
                        byte[] frame = Data(32, seed, 0x3C);
                        frame[31] &= 0xF0;
                        return frame;
                    }
                    var c = new Case { Track = new AMRTrack(), Step = 160 };
                    c.Frames.Add(new[] { Speech(1) });
                    c.Frames.Add(new[] { Speech(2) });
                    return c;
                }
                case "opus":
                {
                    var c = new Case { Track = new OpusTrack(), Step = 960 };
                    c.Frames.Add(new[] { Data(120, 1, 0x78) });
                    c.Frames.Add(new[] { Data(80, 2, 0x78) });
                    return c;
                }
                case "PCMA":
                case "PCMU":
                {
                    var c = new Case { Track = codec == "PCMA" ? (ITrack)new PCMATrack() : new PCMUTrack(), Step = 160 };
                    c.Frames.Add(new[] { Data(160, 1, 0x55) });
                    c.Frames.Add(new[] { Data(160, 2, 0x55) });
                    return c;
                }
                case "G726":
                {
                    var c = new Case { Track = new G726Track(), Step = 160 };
                    c.Frames.Add(new[] { Data(80, 1, 0x33) });
                    c.Frames.Add(new[] { Data(80, 2, 0x33) });
                    return c;
                }
                default:
                    throw new ArgumentException(codec);
            }
        }

        [TestMethod]
        [DataRow("H264")]
        [DataRow("H265")]
        [DataRow("H266")]
        [DataRow("AV1")]
        [DataRow("VP8")]
        [DataRow("VP9")]
        [DataRow("JPEG")]
        [DataRow("MP4V-ES")]
        [DataRow("vnd.onvif.metadata")]
        [DataRow("AAC")]
        [DataRow("AMR")]
        [DataRow("opus")]
        [DataRow("PCMA")]
        [DataRow("PCMU")]
        [DataRow("G726")]
        public void TheClientHandsOutTheFramesTheServerWasGiven(string codec)
        {
            Case c = Make(codec);
            int port = FreePort();

            using var server = new RTSPServer(port, new InMemoryUserRepository("admin", "password"));
            server.AddStreamSource(new RTSPStreamSource("stream1", c.Track));
            server.StartListen();

            using var client = new RTSPClient { AcceptTrack = offer => true };

            var received = new List<(byte[] Data, int Units)>();
            var arrived = new ManualResetEventSlim();
            client.ReceivedData += (s, e) =>
            {
                // the units go back to the client once this returns
                var units = e.Data.Data.Select(u => u.ToArray()).ToList();
                lock (received)
                {
                    received.Add((Concat(units.ToArray()), units.Count));
                    if (received.Count >= c.Frames.Count)
                        arrived.Set();
                }
            };

            client.Connect($"rtsp://127.0.0.1:{port}/stream1", RTPTransport.TCP, "admin", "password");
            client.Play();

            // feed the first frame until the client has one - it starts playing at a key frame - then the others
            uint timestamp = 0;
            void Feed(byte[][] samples)
            {
                timestamp += c.Step;
                c.Track.FeedInRawSamples(timestamp, samples.Select(s => (ReadOnlyMemory<byte>)s).ToList());
            }
            for (int i = 0; i < 250; i++)
            {
                lock (received)
                {
                    if (received.Count > 0)
                        break;
                }
                Feed(c.Frames[0]);
                Thread.Sleep(20);
            }
            Thread.Sleep(300);
            lock (received)
            {
                Assert.IsNotEmpty(received, $"{codec}: the client received nothing the server sent");
                received.Clear();
                arrived.Reset();
            }

            foreach (byte[][] frame in c.Frames)
            {
                Feed(frame);
                Thread.Sleep(10);
            }
            Assert.IsTrue(arrived.Wait(TimeSpan.FromSeconds(5)), $"{codec}: {received.Count} of {c.Frames.Count} frames");
            client.Stop();

            lock (received)
            {
                Assert.HasCount(c.Frames.Count, received, codec);
                for (int i = 0; i < c.Frames.Count; i++)
                {
                    byte[] expected = c.Expected(c.Frames[i]);
                    byte[] data = received[i].Data;
                    if (c.ScanOnly)
                    {
                        Assert.AreEqual(0xFF, data[0]);
                        Assert.AreEqual(0xD8, data[1]);
                        data = data.Skip(data.Length - expected.Length).ToArray();
                    }
                    CollectionAssert.AreEqual(expected, data, $"{codec}: frame {i}");
                    if (c.Units != null)
                        Assert.AreEqual(c.Units(c.Frames[i]), received[i].Units, $"{codec}: the units of frame {i}");
                }
            }
        }
    }
}
