using System;
using System.Collections.Generic;
using System.Linq;
using SharpRTP;
using static SharpRTP.Tests.PayloadFormatTests;

namespace SharpRTP.Tests
{
    /// <summary>Work done the quicker way - reusing what is unchanged from before, or handling whole bytes - comes out as the slower way's would.</summary>
    [TestClass]
    public class FastPathTests
    {
        private static byte[] Data(int length, int seed)
        {
            var random = new Random(seed);
            var data = new byte[length];
            for (int i = 0; i < length; i++)
                data[i] = (byte)random.Next(1, 256);
            return data;
        }

        // a packet holding a whole JPEG image (RFC 2435): with a restart interval if the type is 64 or more, with tables if Q is 128 or more
        private static byte[] JpegPacket(int type, int q, int width, int height, byte[] tables, int seed)
        {
            var payload = new List<byte> { 0, 0, 0, 0, (byte)type, (byte)q, (byte)(width / 8), (byte)(height / 8) };
            if (type >= 64)
                payload.AddRange(new byte[] { 0, 4, 0xFF, 0xFF });
            if (q >= 128)
            {
                payload.AddRange(new byte[] { 0, 0, (byte)(tables.Length >> 8), (byte)tables.Length });
                payload.AddRange(tables);
            }
            payload.AddRange(Data(300, seed));
            payload.AddRange(new byte[] { 0xFF, 0xD9 });
            return payload.ToArray();
        }

        [TestMethod]
        public void JpegHeadersOfTheImageBeforeAreTheSameAsMadeAgain()
        {
            byte[] tablesA = Data(128, 1), tablesB = Data(128, 2), tablesC = Data(64, 3);
            var packets = new[]
            {
                JpegPacket(1, 50, 64, 48, null, 1),
                JpegPacket(1, 50, 64, 48, null, 2),   // all the same: the previous headers are reused
                JpegPacket(1, 60, 64, 48, null, 3),   // another Q
                JpegPacket(1, 60, 32, 48, null, 4),   // another width
                JpegPacket(1, 60, 32, 16, null, 5),   // another height
                JpegPacket(0, 60, 32, 16, null, 6),   // another type
                JpegPacket(65, 60, 32, 16, null, 7),  // with a restart interval
                JpegPacket(1, 60, 32, 16, null, 8),   // without one again
                JpegPacket(1, 200, 32, 16, tablesA, 9),
                JpegPacket(1, 200, 32, 16, tablesA, 10),
                JpegPacket(1, 255, 32, 16, tablesB, 11), // tables in the packet: different ones of the same length
                JpegPacket(1, 255, 32, 16, tablesC, 12), // of a different length
                JpegPacket(1, 60, 32, 16, null, 13),  // a Q below 128 again, whose tables were already made for it earlier
            };
            var format = new RTPPayloadFormat("JPEG", 90000);
            var reused = RTPPayloadFormats.CreateDepacketizer(format);
            var sink = new Sink();
            for (int i = 0; i < packets.Length; i++)
            {
                reused.Depacketize(packets[i], (ushort)i, (uint)(i * 3000), true, sink);
                var fresh = new Sink();
                RTPPayloadFormats.CreateDepacketizer(format).Depacketize(packets[i], 0, (uint)(i * 3000), true, fresh);
                Assert.AreEqual(1, fresh.Frames.Count, $"image {i}");
                Assert.AreEqual(i + 1, sink.Frames.Count, $"image {i}");
                CollectionAssert.AreEqual(fresh.Frames[0].Data, sink.Frames[i].Data, $"image {i}");
            }
        }

        [TestMethod]
        [DataRow("mode=AAC-hbr;sizeLength=13;indexLength=3;indexDeltaLength=3")]                          // 2-byte AU headers
        [DataRow("mode=AAC-lbr;sizeLength=6;indexLength=2;indexDeltaLength=2")]                           // 1 byte
        [DataRow("mode=AAC-hbr;sizeLength=13;indexLength=3;indexDeltaLength=3;randomAccessIndication=1")] // 17 bits
        [DataRow("mode=AAC-hbr;sizeLength=13;indexLength=3;indexDeltaLength=3;CTSDeltaLength=4")]         // with a CTS flag: 17 bits
        public void AacHeadersOfWholeBytesAreReadAsOfTheirBits(string fmtp)
        {
            var format = new RTPPayloadFormat("mpeg4-generic", 48000, 2, "streamtype=5;profile-level-id=1;config=1190;" + fmtp);
            bool lbr = fmtp.Contains("lbr");
            var frames = Enumerable.Range(0, 12).Select(i => Data(lbr ? 20 + i : 200 + 7 * i, i)).ToList();
            foreach (var each in new[] { false, true })
            {
                var packetizer = RTPPayloadFormats.CreatePacketizer(format, new RTPPacketizerOptions { FramesPerPacket = 3, HeaderBeforeEachFrame = each });
                var writer = new Writer(1400);
                for (int i = 0; i < frames.Count; i++)
                    Assert.IsTrue(packetizer.Packetize(frames[i], (uint)(i * 1024), writer));
                Assert.AreEqual(4, writer.Packets.Count);
                var sink = new Sink();
                var depacketizer = RTPPayloadFormats.CreateDepacketizer(format);
                foreach (var packet in writer.Packets)
                    depacketizer.Depacketize(packet.Payload, packet.Seq, packet.Timestamp, packet.Marker, sink);
                Assert.AreEqual(0, sink.Lost);
                Assert.AreEqual(frames.Count, sink.Frames.Count);
                for (int i = 0; i < frames.Count; i++)
                {
                    CollectionAssert.AreEqual(frames[i], sink.Frames[i].Data, $"frame {i}");
                    Assert.AreEqual((uint)(i * 1024), sink.Frames[i].Timestamp, $"frame {i}");
                }
            }
        }

        // a writer given each payload in parts: put together, they must equal the payload a single-span writer is given
        private sealed class PartsWriter : IRTPPayloadPartsWriter
        {
            internal readonly List<Packet> Packets = new List<Packet>();
            internal int Parts;

            internal PartsWriter(int maxPayload) => MaxPayload = maxPayload;

            public int MaxPayload { get; }

            public bool Write(ReadOnlySpan<byte> payload, uint timestamp, bool marker)
            {
                Packets.Add(new Packet { Payload = payload.ToArray(), Timestamp = timestamp, Marker = marker });
                return true;
            }

            public bool Write(ReadOnlySpan<byte> header, ReadOnlySpan<byte> data, uint timestamp, bool marker)
            {
                Assert.IsTrue(header.Length + data.Length <= MaxPayload);
                Parts++;
                Packets.Add(new Packet { Payload = header.ToArray().Concat(data.ToArray()).ToArray(), Timestamp = timestamp, Marker = marker });
                return true;
            }
        }

        [TestMethod]
        [DataRow("H264", null)]
        [DataRow("H265", null)]
        [DataRow("AV1", null)]
        [DataRow("VP8", null)]
        [DataRow("VP9", null)]
        [DataRow("JPEG", null)]
        [DataRow("mpeg4-generic", "streamtype=5;profile-level-id=1;mode=AAC-hbr;sizeLength=13;indexLength=3;indexDeltaLength=3;config=1190")]
        public void APayloadOfItsPartsIsThePayloadOfOne(string codec, string fmtp)
        {
            var format = new RTPPayloadFormat(codec, codec == "mpeg4-generic" ? 48000 : 90000, 1, fmtp);
            var frames = codec == "JPEG"
                ? new List<byte[]> { System.IO.File.ReadAllBytes(System.IO.Path.Combine(AppContext.BaseDirectory, "test420.jpg")) }
                : codec == "mpeg4-generic" ? new List<byte[]> { Data(3000, 1), Data(200, 2) } : Frames(codec, 3);
            // for JPEG, leave room for its tables in the first packet
            foreach (int maxPayload in new[] { codec == "JPEG" ? 300 : 100, 1400 })
            {
                var one = new Writer(maxPayload);
                var parts = new PartsWriter(maxPayload);
                var packetizer = RTPPayloadFormats.CreatePacketizer(format);
                var other = RTPPayloadFormats.CreatePacketizer(format);
                for (int i = 0; i < frames.Count; i++)
                {
                    Assert.IsTrue(packetizer.Packetize(frames[i], (uint)(i * 3000), one));
                    Assert.IsTrue(other.Packetize(frames[i], (uint)(i * 3000), parts));
                }
                // VP8 and VP9 picture IDs start at random in each packetizer; everything else must match
                Assert.AreEqual(one.Packets.Count, parts.Packets.Count, codec);
                int id = codec == "VP8" ? 4 : codec == "VP9" ? 3 : 0;
                for (int i = 0; i < one.Packets.Count; i++)
                {
                    CollectionAssert.AreEqual(one.Packets[i].Payload.Skip(id).ToArray(), parts.Packets[i].Payload.Skip(id).ToArray(), $"{codec} of {maxPayload}: packet {i}");
                    Assert.AreEqual(one.Packets[i].Marker, parts.Packets[i].Marker);
                    Assert.AreEqual(one.Packets[i].Timestamp, parts.Packets[i].Timestamp);
                }
                if (codec != "AV1")
                    Assert.IsTrue(parts.Parts > 0, codec);
            }
        }

        [TestMethod]
        [DataRow("octet-align=1", 0xF0)]
        [DataRow(null, 0xF0)]
        public void AmrPacketsAskForNoMode(string fmtp, int mask)
        {
            // the 4-bit CMR comes first: 15 means no mode request (RFC 4867 4.3.1, 4.4.1); when octet-aligned, 4 reserved bits follow it
            var packetizer = RTPPayloadFormats.CreatePacketizer(new RTPPayloadFormat("AMR", 8000, 1, fmtp));
            var writer = new Writer(1400);
            byte[] frame = new byte[32];
            frame[0] = 0x3C;
            Assert.IsTrue(packetizer.Packetize(frame, 0, writer));
            Assert.AreEqual(0xF0, writer.Packets[0].Payload[0] & mask);
            if (fmtp != null)
                Assert.AreEqual(0xF0, writer.Packets[0].Payload[0]);
        }

        [TestMethod]
        public void Mpeg4VisualIsCutWhereAStartCodeBegins()
        {
            // a start code near the end of what a packet could hold: the packet ends before it and the next begins at it (RFC 6416 5.1)
            var packetizer = RTPPayloadFormats.CreatePacketizer(new RTPPayloadFormat("MP4V-ES", 90000));
            byte[] frame = Data(600, 1);
            new byte[] { 0, 0, 1, 0xB6 }.CopyTo(frame, 150);
            var writer = new Writer(156);
            Assert.IsTrue(packetizer.Packetize(frame, 0, writer));
            Assert.AreEqual(150, writer.Packets[0].Payload.Length);
            CollectionAssert.AreEqual(new byte[] { 0, 0, 1, 0xB6 }, writer.Packets[1].Payload.Take(4).ToArray());
            CollectionAssert.AreEqual(frame, writer.Packets.SelectMany(p => p.Payload).ToArray());
            // with no start code in the packet's second half, as much as fits
            byte[] plain = Data(600, 2);
            writer = new Writer(156);
            Assert.IsTrue(packetizer.Packetize(plain, 0, writer));
            Assert.AreEqual(156, writer.Packets[0].Payload.Length);
        }

        [TestMethod]
        public void OfH264AndH265TheFirstSliceTellsTheKeyFrame()
        {
            byte[] Au(params byte[][] nals) => nals.SelectMany(n => new byte[] { 0, 0, 0, 1 }.Concat(n)).ToArray();
            var h264 = RTPPayloadFormats.CreatePacketizer(new RTPPayloadFormat("H264", 90000));
            // an access unit delimiter, SEI, then the parameter sets and the IDR
            Assert.IsTrue(h264.IsKeyFrame(Au(new byte[] { 0x09, 0x10 }, new byte[] { 0x06, 5, 5 }, new byte[] { 0x67, 1, 2 }, new byte[] { 0x68, 1 }, new byte[] { 0x65, 1, 2, 3 })));
            Assert.IsTrue(h264.IsKeyFrame(Au(new byte[] { 0x09, 0x10 }, new byte[] { 0x65, 1, 2, 3 }, new byte[] { 0x65, 4, 5, 6 })));
            Assert.IsFalse(h264.IsKeyFrame(Au(new byte[] { 0x09, 0x10 }, new byte[] { 0x41, 1, 2, 3 }, new byte[] { 0x41, 4, 5, 6 })));
            var h265 = RTPPayloadFormats.CreatePacketizer(new RTPPayloadFormat("H265", 90000));
            Assert.IsTrue(h265.IsKeyFrame(Au(new byte[] { 0x46, 1, 0x10 }, new byte[] { 0x40, 1, 9 }, new byte[] { 0x42, 1, 9 }, new byte[] { 0x44, 1, 9 }, new byte[] { 0x26, 1, 9 })));
            Assert.IsTrue(h265.IsKeyFrame(Au(new byte[] { 0x2A, 1, 9 }))); // CRA
            Assert.IsFalse(h265.IsKeyFrame(Au(new byte[] { 0x46, 1, 0x10 }, new byte[] { 0x02, 1, 9 }, new byte[] { 0x02, 1, 9 })));
        }
    }
}
