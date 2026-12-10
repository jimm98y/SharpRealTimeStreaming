using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SharpRTP;
using static SharpRTP.Tests.PayloadFormatTests;

namespace SharpRTP.Tests
{
    [TestClass]
    public class MoreFormatTests
    {
        private static byte[] Data(int length, int seed)
        {
            var random = new Random(seed);
            var data = new byte[length];
            for (int i = 0; i < length; i++)
                data[i] = (byte)random.Next(1, 256);
            return data;
        }

        private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

        private static List<Packet> Send(RTPPayloadFormat format, IEnumerable<byte[]> frames, int maxPayload, uint step = 3000)
        {
            var packetizer = RTPPayloadFormats.CreatePacketizer(format);
            var writer = new Writer(maxPayload);
            uint timestamp = 0;
            foreach (var frame in frames)
            {
                Assert.IsTrue(packetizer.Packetize(frame, timestamp, writer));
                timestamp += step;
            }
            Assert.IsTrue(writer.Packets.All(p => p.Payload.Length <= maxPayload));
            return writer.Packets;
        }

        private static Sink Receive(RTPPayloadFormat format, IEnumerable<Packet> packets)
        {
            var depacketizer = RTPPayloadFormats.CreateDepacketizer(format);
            var sink = new Sink();
            foreach (var packet in packets)
                depacketizer.Depacketize(packet.Payload, packet.Seq, packet.Timestamp, packet.Marker, sink);
            return sink;
        }

        // H.266's NAL unit header: layer 0, the given type, temporal id 0
        private static byte[] H266Nal(int type, int length, int seed) => Concat(new byte[] { 0, 0, 0, 1, 0, (byte)((type << 3) | 1) }, Data(length, seed));

        private static byte[] H266AccessUnit(int seed, int idr = 5000) =>
            Concat(H266Nal(14, 20, seed), H266Nal(15, 30, seed + 1), H266Nal(16, 6, seed + 2), H266Nal(7, idr, seed + 3));

        [TestMethod]
        public void H266ComesBackAsItWasSent()
        {
            var format = new RTPPayloadFormat("H266", 90000);
            foreach (int maxPayload in new[] { 100, 1100 })
            {
                var frames = new[] { H266AccessUnit(1), H266AccessUnit(10, 300) };
                var packets = Send(format, frames, maxPayload);
                var sink = Receive(format, packets);
                Assert.AreEqual(0, sink.Lost);
                Assert.AreEqual(2, sink.Frames.Count);
                CollectionAssert.AreEqual(frames[0], sink.Frames[0].Data);
                CollectionAssert.AreEqual(frames[1], sink.Frames[1].Data);
                // among fragments, P is set only on the access unit's last one
                var fragments = packets.Where(p => p.Payload[1] >> 3 == 29).ToList();
                Assert.IsTrue(fragments.Count > 0);
                Assert.IsTrue(fragments.Where(p => (p.Payload[2] & 0x20) != 0).All(p => p.Marker));
            }
            // small NAL units go together in an AP, type 28
            var small = Send(format, new[] { H266AccessUnit(3, 50) }, 1100);
            Assert.AreEqual(1, small.Count);
            Assert.AreEqual(28, small[0].Payload[1] >> 3);
        }

        [TestMethod]
        public void Mp4vComesBackAsItWasSent()
        {
            var format = new RTPPayloadFormat("MP4V-ES", 90000, 1, "profile-level-id=1;config=000001B001");
            var frames = new[] { Data(3000, 1), Data(50, 2), Data(1100, 3) };
            var packets = Send(format, frames, 1100);
            Assert.AreEqual(3 + 1 + 1, packets.Count);
            var sink = Receive(format, packets);
            Assert.AreEqual(3, sink.Frames.Count);
            for (int i = 0; i < 3; i++)
                CollectionAssert.AreEqual(frames[i], sink.Frames[i].Data);
        }

        [TestMethod]
        public void TransportPacketsGoAsManyAsFit()
        {
            var format = new RTPPayloadFormat("MP2T", 90000);
            var ts = Data(188 * 10, 1);
            var packets = Send(format, new[] { ts }, 1400);
            CollectionAssert.AreEqual(new[] { 188 * 7, 188 * 3 }, packets.Select(p => p.Payload.Length).ToArray());
            var sink = Receive(format, packets);
            CollectionAssert.AreEqual(ts, sink.Frames.SelectMany(f => f.Data).ToArray());
        }

        private static readonly string Hbr = "streamtype=5;profile-level-id=15;mode=AAC-hbr;config=1210;SizeLength=13;IndexLength=3;IndexDeltaLength=3";

        [TestMethod]
        public void AacComesBackAsItWasSent()
        {
            var format = new RTPPayloadFormat("mpeg4-generic", 44100, 2, Hbr);
            foreach (int maxPayload in new[] { 100, 1400 })
            {
                var frames = new[] { Data(300, 1), Data(500, 2), Data(20, 3) };
                var packets = Send(format, frames, maxPayload, 1024);
                Assert.IsTrue(packets.Where(p => p.Marker).Count() == 3);
                var sink = Receive(format, packets);
                Assert.AreEqual(0, sink.Lost);
                Assert.AreEqual(3, sink.Frames.Count);
                for (int i = 0; i < 3; i++)
                {
                    CollectionAssert.AreEqual(frames[i], sink.Frames[i].Data);
                    Assert.AreEqual((uint)(i * 1024), sink.Frames[i].Timestamp);
                }
            }
        }

        [TestMethod]
        public void AacIsSentOfItsAdtsHeader()
        {
            var format = new RTPPayloadFormat("mpeg4-generic", 44100, 2, Hbr);
            var frame = Data(200, 4);
            int length = 7 + frame.Length;
            var adts = new byte[] { 0xFF, 0xF1, 0x50, (byte)(0x80 | (length >> 11)), (byte)(length >> 3), (byte)((length << 5) | 0x1F), 0xFC };
            var packets = Send(format, new[] { Concat(adts, frame) }, 1400);
            // an AU-headers-length of 16 bits, then the AU header: the size and an index of 0
            CollectionAssert.AreEqual(new byte[] { 0, 16, (byte)(frame.Length >> 5), (byte)(frame.Length << 3) }, packets[0].Payload.Take(4).ToArray());
            CollectionAssert.AreEqual(frame, Receive(format, packets).Frames[0].Data);
        }

        [TestMethod]
        public void AacOfAccessUnitsInOnePacketAreEachOfTheirTime()
        {
            var format = new RTPPayloadFormat("mpeg4-generic", 48000, 2, Hbr);
            var a = Data(100, 1);
            var b = Data(120, 2);
            // two AU headers, each with 13 bits of size and 3 of index or index delta
            var payload = Concat(new byte[] { 0, 32, (byte)(a.Length >> 5), (byte)(a.Length << 3), (byte)(b.Length >> 5), (byte)(b.Length << 3) }, a, b);
            var sink = new Sink();
            RTPPayloadFormats.CreateDepacketizer(format).Depacketize(payload, 7, 5000, true, sink);
            Assert.AreEqual(2, sink.Frames.Count);
            CollectionAssert.AreEqual(a, sink.Frames[0].Data);
            CollectionAssert.AreEqual(b, sink.Frames[1].Data);
            Assert.AreEqual(5000u, sink.Frames[0].Timestamp);
            Assert.AreEqual(5000u + 1024, sink.Frames[1].Timestamp);
        }

        [TestMethod]
        public void AacOfAFragmentLostIsDropped()
        {
            var format = new RTPPayloadFormat("mpeg4-generic", 44100, 2, Hbr);
            var frames = new[] { Data(300, 1), Data(300, 2), Data(300, 3) };
            var packets = Send(format, frames, 100, 1024);
            packets.RemoveAt(packets.FindIndex(p => p.Timestamp == 1024) + 1);
            var sink = Receive(format, packets);
            Assert.AreEqual(1, sink.Lost);
            Assert.AreEqual(2, sink.Frames.Count);
            CollectionAssert.AreEqual(frames[0], sink.Frames[0].Data);
            CollectionAssert.AreEqual(frames[2], sink.Frames[1].Data);
        }

        // a frame in the storage format: its header, then its speech bits, with the last byte padded with zeros
        private static byte[] AmrFrame(int type, int speechBits, int seed)
        {
            var frame = Concat(new byte[] { (byte)((type << 3) | 0x04) }, Data((speechBits + 7) / 8, seed));
            if (speechBits % 8 != 0)
                frame[frame.Length - 1] &= (byte)(0xFF << (8 - speechBits % 8));
            return frame;
        }

        [TestMethod]
        [DataRow("AMR", "octet-align=1")]
        [DataRow("AMR", null)]
        [DataRow("AMR-WB", "octet-align=1")]
        [DataRow("AMR-WB", "octet-align=0")]
        public void AmrComesBackAsItWasSent(string codec, string fmtp)
        {
            bool wideband = codec == "AMR-WB";
            var format = new RTPPayloadFormat(codec, wideband ? 16000 : 8000, 1, fmtp);
            // frames in the highest mode and a lower one, a SID and NO_DATA
            var frames = wideband
                ? new[] { AmrFrame(8, 477, 1), AmrFrame(2, 253, 2), AmrFrame(9, 40, 3), AmrFrame(15, 0, 4) }
                : new[] { AmrFrame(7, 244, 1), AmrFrame(0, 95, 2), AmrFrame(8, 39, 3), AmrFrame(15, 0, 4) };
            var packets = Send(format, new[] { Concat(frames) }, 1400);
            Assert.AreEqual(1, packets.Count);
            if (fmtp == "octet-align=1")
                Assert.AreEqual(1 + 4 + frames.Sum(f => f.Length - 1), packets[0].Payload.Length);
            var sink = Receive(format, packets);
            Assert.AreEqual(4, sink.Frames.Count);
            for (int i = 0; i < 4; i++)
            {
                CollectionAssert.AreEqual(frames[i], sink.Frames[i].Data, $"frame {i}");
                Assert.AreEqual((uint)(i * (wideband ? 320 : 160)), sink.Frames[i].Timestamp);
            }

            // when a packet is too small for them all, more packets, each with its first frame's timestamp
            packets = Send(format, new[] { Concat(frames) }, wideband ? 70 : 40);
            Assert.IsTrue(packets.Count > 1);
            sink = Receive(format, packets);
            Assert.AreEqual(4, sink.Frames.Count);
            for (int i = 0; i < 4; i++)
            {
                CollectionAssert.AreEqual(frames[i], sink.Frames[i].Data, $"frame {i} of small packets");
                Assert.AreEqual((uint)(i * (wideband ? 320 : 160)), sink.Frames[i].Timestamp);
            }
        }

        [TestMethod]
        public void AmrOfInterleavingIsNotTaken()
        {
            Assert.ThrowsExactly<NotSupportedException>(() => RTPPayloadFormats.CreatePacketizer(new RTPPayloadFormat("AMR", 8000, 1, "octet-align=1;interleaving=10")));
        }

        // the position of the SOF0 marker's second byte, where the segment length is 17
        private static int Sof(byte[] image)
        {
            for (int i = 2; i + 3 < image.Length; i++)
                if (image[i - 1] == 0xFF && image[i] == 0xC0 && image[i + 1] == 0 && image[i + 2] == 17)
                    return i;
            throw new AssertFailedException("no SOF0");
        }

#if NET
        [TestMethod]
        [DataRow("H266", null)]
        [DataRow("MP4V-ES", null)]
        [DataRow("mpeg4-generic", "mode=AAC-hbr;sizeLength=13;indexLength=3;indexDeltaLength=3")]
        [DataRow("AMR", "octet-align=1")]
        [DataRow("AMR", null)]
        [DataRow("JPEG", null)]
        [DataRow("MP2T", null)]
        public void NoAllocationOfFramesSentAndReceived(string codec, string fmtp)
        {
            var format = new RTPPayloadFormat(codec, codec == "AMR" ? 8000 : codec == "mpeg4-generic" ? 48000 : 90000, 1, fmtp);
            var frames = codec switch
            {
                "H266" => new[] { H266AccessUnit(1), H266AccessUnit(2, 300) },
                "mpeg4-generic" => new[] { Data(300, 1), Data(2000, 2) },
                "AMR" => new[] { Concat(AmrFrame(7, 244, 1), AmrFrame(0, 95, 2)), AmrFrame(8, 39, 3) },
                "JPEG" => new[] { Jpeg("test420.jpg"), Jpeg("test420.jpg") },
                "MP2T" => new[] { Data(188 * 10, 1), Data(188 * 3, 2) },
                _ => new[] { Data(3000, 1), Data(500, 2) },
            };
            var packetizer = RTPPayloadFormats.CreatePacketizer(format);
            var relay = new Relay(1100, RTPPayloadFormats.CreateDepacketizer(format));
            long allocated = -1;
            for (int round = 0; round < 5 && allocated != 0; round++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 20; i++)
                    packetizer.Packetize(frames[i & 1], (uint)(i * 3000), relay);
                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            }
            Assert.AreEqual(0, allocated, codec);
            Assert.IsTrue(relay.Frames > 0);
            Assert.AreEqual(0, relay.Lost);
        }

        // each payload written is depacketized straight away
        private sealed class Relay : IRTPPayloadWriter, IRTPFrameSink
        {
            private readonly IRTPDepacketizer _depacketizer;
            private ushort _sequence;

            internal Relay(int maxPayload, IRTPDepacketizer depacketizer)
            {
                MaxPayload = maxPayload;
                _depacketizer = depacketizer;
            }

            internal int Frames, Lost;

            public int MaxPayload { get; }

            public bool Write(ReadOnlySpan<byte> payload, uint timestamp, bool marker)
            {
                _depacketizer.Depacketize(payload, _sequence++, timestamp, marker, this);
                return true;
            }

            public void Frame(byte[] buffer, int offset, int count, uint timestamp) => Frames++;

            void IRTPFrameSink.Lost() => Lost++;
        }
#endif

        private static byte[] Jpeg(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

        [TestMethod]
        [DataRow(1)]
        [DataRow(0)]
        public void JpegComesBackOfItsScanAndTables(int type)
        {
            var image = Jpeg("test420.jpg");
            if (type == 0)
            {
                // luma sampling of 2x1, as in 4:2:2: the scan no longer matches it, but RTP does not look at the scan
                int sof = Sof(image);
                Assert.AreEqual(0x22, image[sof + 10]);
                image[sof + 10] = 0x21;
            }
            Assert.IsTrue(SharpRTP.Jpeg.TryParse(image, out var sent));
            var format = new RTPPayloadFormat("JPEG", 90000);
            var packets = Send(format, new[] { image, image }, 300);
            Assert.AreEqual(type, packets[0].Payload[4]);
            Assert.AreEqual(255, packets[0].Payload[5]);
            Assert.AreEqual(64 / 8, packets[0].Payload[6]);
            Assert.AreEqual(48 / 8, packets[0].Payload[7]);
            var sink = Receive(format, packets);
            Assert.AreEqual(2, sink.Frames.Count);
            Assert.AreEqual(0, sink.Lost);

            var made = sink.Frames[0].Data;
            Assert.IsTrue(SharpRTP.Jpeg.TryParse(made, out var received));
            Assert.AreEqual(64, received.Width);
            Assert.AreEqual(48, received.Height);
            Assert.AreEqual(type, received.Type);
            CollectionAssert.AreEqual(sent.Luma.ToArray(), received.Luma.ToArray());
            CollectionAssert.AreEqual(sent.Chroma.ToArray(), received.Chroma.ToArray());
            CollectionAssert.AreEqual(image.Skip(sent.ScanStart).Take(sent.ScanLength).ToArray(), made.Skip(received.ScanStart).Take(received.ScanLength).ToArray());
            Assert.AreEqual(0xD9, made[made.Length - 1]);
        }

        [TestMethod]
        public void JpegOfARestartIntervalHasItsHeader()
        {
            var image = Jpeg("test420.jpg").ToList();
            // a DRI after the SOI
            image.InsertRange(2, new byte[] { 0xFF, 0xDD, 0, 4, 0, 5 });
            var format = new RTPPayloadFormat("JPEG", 90000);
            var packets = Send(format, new[] { image.ToArray() }, 300);
            Assert.AreEqual(65, packets[0].Payload[4]);
            CollectionAssert.AreEqual(new byte[] { 0, 5, 0xFF, 0xFF }, packets[1].Payload.Skip(8).Take(4).ToArray());
            var made = Receive(format, packets).Frames.Single().Data;
            Assert.IsTrue(SharpRTP.Jpeg.TryParse(made, out var received));
            Assert.AreEqual(5, received.RestartInterval);
        }

        [TestMethod]
        public void JpegOfQIsMadeOfTheStandardTables()
        {
            // a packet with Q 50 and no tables in it: the standard's tables (K.1) are used unscaled
            var payload = Concat(new byte[] { 0, 0, 0, 0, 1, 50, 8, 6 }, Data(100, 1), new byte[] { 0xFF, 0xD9 });
            var sink = new Sink();
            RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat("JPEG", 90000)).Depacketize(payload, 1, 0, true, sink);
            Assert.IsTrue(SharpRTP.Jpeg.TryParse(sink.Frames.Single().Data, out var made));
            Assert.AreEqual(16, made.Luma[0]);
            Assert.AreEqual(17, made.Chroma[0]);
            Assert.AreEqual(99, made.Chroma[63]);
        }

        [TestMethod]
        public void JpegOfAPacketLostIsDroppedAndTheNextTaken()
        {
            var image = Jpeg("test420.jpg");
            var format = new RTPPayloadFormat("JPEG", 90000);
            var packets = Send(format, new[] { image, image, image }, 300);
            int perImage = packets.Count / 3;
            // drop the first image's last packet: the next image, despite the gap before it, is still whole, since its
            // first packet has an offset of 0
            packets.RemoveAt(perImage - 1);
            var sink = Receive(format, packets);
            Assert.AreEqual(1, sink.Lost);
            Assert.AreEqual(2, sink.Frames.Count);
        }

        [TestMethod]
        public void AProgressiveJpegIsNotSent()
        {
            var image = Jpeg("test420.jpg");
            image[Sof(image)] = 0xC2;
            var packetizer = RTPPayloadFormats.CreatePacketizer(new RTPPayloadFormat("JPEG", 90000));
            Assert.IsFalse(packetizer.Packetize(image, 0, new Writer(1400)));
        }
    }
}
