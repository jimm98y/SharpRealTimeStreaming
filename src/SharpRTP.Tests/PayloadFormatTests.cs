using System;
using System.Collections.Generic;
using System.Linq;
using SharpRTP;

namespace SharpRTP.Tests
{
    [TestClass]
    public class PayloadFormatTests
    {
        private static readonly byte[] Start = { 0, 0, 0, 1 };

        // bytes with no start code in them: none is 0
        private static byte[] Data(int length, int seed)
        {
            var random = new Random(seed);
            var data = new byte[length];
            for (int i = 0; i < length; i++)
                data[i] = (byte)random.Next(1, 256);
            return data;
        }

        private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

        private static byte[] Nal(byte[] header, int length, int seed) => Concat(Start, header, Data(length, seed));

        internal static byte[] H264AccessUnit(int seed, int idr = 5000) =>
            Concat(Nal(new byte[] { 0x67 }, 12, seed), Nal(new byte[] { 0x68 }, 4, seed + 1), Nal(new byte[] { 0x65 }, idr, seed + 2));

        internal static byte[] H265AccessUnit(int seed, int idr = 5000) =>
            Concat(Nal(new byte[] { 0x40, 0x01 }, 20, seed), Nal(new byte[] { 0x42, 0x01 }, 30, seed + 1), Nal(new byte[] { 0x44, 0x01 }, 6, seed + 2), Nal(new byte[] { 0x26, 0x01 }, idr, seed + 3));

        // a temporal delimiter, a sequence header and a frame, each with its size field
        internal static byte[] Av1TemporalUnit(int seed, int frame = 5000)
        {
            var sequence = Data(11, seed);
            var data = Data(frame, seed + 1);
            var size = new List<byte>();
            for (int v = data.Length; ; )
            {
                byte b = (byte)(v & 0x7F);
                v >>= 7;
                size.Add(v != 0 ? (byte)(b | 0x80) : b);
                if (v == 0)
                    break;
            }
            return Concat(new byte[] { 0x12, 0 }, new byte[] { 0x0A, (byte)sequence.Length }, sequence, new byte[] { 0x32 }, size.ToArray(), data);
        }

        // the start of a VP9 key frame - profile 0, 8 bits, 640x360 (VP9 6.2) - and of a VP8 one, 640x480 (RFC 6386 9.1)
        internal static readonly byte[] Vp9Key = { 0x82, 0x49, 0x83, 0x42, 0x00, 0x27, 0xF0, 0x16, 0x70 };
        internal static readonly byte[] Vp8Key = { 0x10, 0x02, 0x00, 0x9D, 0x01, 0x2A, 0x80, 0x02, 0xE0, 0x01 };

        private static RTPPayloadFormat Format(string name, string fmtp = null) =>
            new RTPPayloadFormat(name, name == "opus" ? 48000 : name.StartsWith("PCM") || name == "G722" ? 8000 : 90000, name == "opus" ? 2 : 1, fmtp);

        [TestMethod]
        [DataRow("H264")]
        [DataRow("H265")]
        [DataRow("AV1")]
        [DataRow("VP9")]
        [DataRow("VP8")]
        [DataRow("opus")]
        [DataRow("PCMU")]
        [DataRow("PCMA")]
        [DataRow("G722")]
        [DataRow("G726-32")]
        [DataRow("AAL2-G726-32")]
        public void FramesComeBackAsTheyWereSent(string codec)
        {
            // for video, the smallest payloads too, where an OBU header or a fragment is split across packets; audio frames go whole
            bool video = codec is "H264" or "H265" or "AV1" or "VP9" or "VP8";
            foreach (int maxPayload in new[] { 16, 17, 18, 19, 20, 23, 31, 100, 1100, 1400 }.Where(m => video || m >= 100))
            {
                var frames = Frames(codec, 3);
                var packets = Send(codec, frames, maxPayload);
                Assert.IsTrue(packets.All(p => p.Payload.Length <= maxPayload), $"{codec} of {maxPayload}: a payload larger");
                var sink = Receive(codec, packets);
                Assert.AreEqual(0, sink.Lost, codec);
                Assert.AreEqual(frames.Count, sink.Frames.Count, codec);
                for (int i = 0; i < frames.Count; i++)
                {
                    CollectionAssert.AreEqual(frames[i], sink.Frames[i].Data, $"{codec} of {maxPayload}: frame {i}");
                    Assert.AreEqual((uint)(i * 3000), sink.Frames[i].Timestamp);
                }
            }
        }

        [TestMethod]
        [DataRow("H264")]
        [DataRow("H265")]
        [DataRow("AV1")]
        [DataRow("VP9")]
        [DataRow("VP8")]
        public void AFrameOfAPacketLostIsDropped(string codec)
        {
            var frames = Frames(codec, 4);
            var packets = Send(codec, frames, 1100);
            // the second frame's second packet
            int second = packets.FindIndex(p => p.Timestamp == 3000) + 1;
            Assert.AreEqual(3000u, packets[second].Timestamp);
            packets.RemoveAt(second);
            var sink = Receive(codec, packets);
            Assert.AreEqual(1, sink.Lost, codec);
            Assert.AreEqual(3, sink.Frames.Count, codec);
            CollectionAssert.AreEqual(frames[0], sink.Frames[0].Data);
            CollectionAssert.AreEqual(frames[2], sink.Frames[1].Data);
            CollectionAssert.AreEqual(frames[3], sink.Frames[2].Data);
        }

        [TestMethod]
        [DataRow("H264")]
        [DataRow("H265")]
        [DataRow("AV1")]
        [DataRow("VP9")]
        [DataRow("VP8")]
        public void AFrameOfItsMarkerLostIsDropped(string codec)
        {
            var frames = Frames(codec, 3);
            var packets = Send(codec, frames, 1100);
            int last = packets.FindLastIndex(p => p.Timestamp == 0);
            Assert.IsTrue(packets[last].Marker);
            packets.RemoveAt(last);
            var sink = Receive(codec, packets);
            // after the gap, the next frame's start may be lost too: H.264, H.265 and AV1 packets do not say where a frame
            // starts, so that frame is dropped as well; VP8 and VP9 mark a frame's first packet, so it is kept
            bool startSaid = codec == "VP8" || codec == "VP9";
            Assert.AreEqual(startSaid ? 1 : 2, sink.Lost, codec);
            Assert.AreEqual(startSaid ? 2 : 1, sink.Frames.Count, codec);
            if (startSaid)
                CollectionAssert.AreEqual(frames[1], sink.Frames[0].Data);
            CollectionAssert.AreEqual(frames[2], sink.Frames[sink.Frames.Count - 1].Data);
        }

        [TestMethod]
        public void SmallNalUnitsGoTogether()
        {
            var packets = Send("H264", new List<byte[]> { H264AccessUnit(1, 100) }, 1100);
            Assert.AreEqual(1, packets.Count);
            Assert.AreEqual(24, packets[0].Payload[0] & 0x1F); // STAP-A
            Assert.IsTrue(packets[0].Marker);

            packets = Send("H265", new List<byte[]> { H265AccessUnit(1, 100) }, 1100);
            Assert.AreEqual(1, packets.Count);
            Assert.AreEqual(48, (packets[0].Payload[0] >> 1) & 0x3F); // AP
        }

        [TestMethod]
        public void H265OfDonlIsTaken()
        {
            var format = new RTPPayloadFormat("H265", 90000, 1, "sprop-max-don-diff=2;profile-id=1");
            var depacketizer = RTPPayloadFormats.CreateDepacketizer(format);
            var sink = new Sink();
            var vps = new byte[] { 0x40, 0x01, 9, 9 };
            var sps = new byte[] { 0x42, 0x01, 8 };
            var idr = Concat(new byte[] { 0x26, 0x01 }, Data(3000, 5));
            ushort seq = 100;
            // an AP: DONL, size, VPS; DOND, size, SPS
            depacketizer.Depacketize(Concat(new byte[] { 48 << 1, 1, 0, 7, 0, (byte)vps.Length }, vps, new byte[] { 1, 0, (byte)sps.Length }, sps), seq++, 0, false, sink);
            // a single NAL unit with DONL
            var pps = new byte[] { 0x44, 0x01, 7 };
            depacketizer.Depacketize(Concat(pps.Take(2).ToArray(), new byte[] { 0, 9 }, pps.Skip(2).ToArray()), seq++, 0, false, sink);
            // the IDR in FUs: DONL only in the first
            depacketizer.Depacketize(Concat(new byte[] { 49 << 1, 1, 0x80 | 19, 0, 10 }, idr.Skip(2).Take(1500).ToArray()), seq++, 0, false, sink);
            depacketizer.Depacketize(Concat(new byte[] { 49 << 1, 1, 0x40 | 19 }, idr.Skip(1502).ToArray()), seq++, 0, true, sink);
            Assert.AreEqual(0, sink.Lost);
            Assert.AreEqual(1, sink.Frames.Count);
            CollectionAssert.AreEqual(Concat(Start, vps, Start, sps, Start, pps, Start, idr), sink.Frames[0].Data);
        }

        [TestMethod]
        public void H264OfTheInterleavedModeIsNotTaken()
        {
            var depacketizer = RTPPayloadFormats.CreateDepacketizer(Format("H264"));
            var sink = new Sink();
            depacketizer.Depacketize(new byte[] { 0x19, 0, 0, 0, 2, 0x65, 1 }, 1, 0, true, sink); // STAP-B
            Assert.AreEqual(0, sink.Frames.Count);
            Assert.AreEqual(1, sink.Lost);
        }

        [TestMethod]
        public void AVp9KeyFrameFirstPacketHasItsSize()
        {
            // a key frame: profile 0, 8 bits, 640x360 (VP9 6.2)
            var key = new byte[] { 0x82, 0x49, 0x83, 0x42, 0x00, 0x27, 0xF0, 0x16, 0x70 };
            var frame = Concat(key, Data(2000, 3));
            var packets = Send("VP9", new List<byte[]> { frame }, 1100);
            byte first = packets[0].Payload[0];
            Assert.AreEqual(0x02, first & 0x02, "V");
            Assert.AreEqual(0, first & 0x40, "P");
            Assert.AreEqual(0x10, packets[0].Payload[3]);
            Assert.AreEqual(640, (packets[0].Payload[4] << 8) | packets[0].Payload[5]);
            Assert.AreEqual(360, (packets[0].Payload[6] << 8) | packets[0].Payload[7]);
            Assert.AreEqual(0, packets[1].Payload[0] & 0x02, "V of the second");
        }

        [TestMethod]
        public void AFormatOfNoneIsNull()
        {
            Assert.IsNull(RTPPayloadFormats.CreatePacketizer(Format("H263-1998")));
            Assert.IsNull(RTPPayloadFormats.CreateDepacketizer(Format("H263-1998")));
            Assert.IsNotNull(RTPPayloadFormats.CreatePacketizer(Format("h264")));
            Assert.IsTrue(RTPPayloadFormats.Depacketizers.ContainsKey("OPUS"));
        }

        [TestMethod]
        public void TheFmtpIsRead()
        {
            var format = new RTPPayloadFormat("H264", 90000, 0, " packetization-mode=1; profile-level-id=42e01f;sprop-parameter-sets=Z0IAH+kCgL8=,aM4G4g==;flag");
            Assert.AreEqual(1, format.Channels);
            Assert.AreEqual(1, format.GetInt("PACKETIZATION-MODE", 0));
            Assert.AreEqual("Z0IAH+kCgL8=,aM4G4g==", format.Parameters["sprop-parameter-sets"]);
            Assert.AreEqual(string.Empty, format.Parameters["flag"]);
            Assert.AreEqual(7, format.GetInt("profile-level-id", 7));
            Assert.AreEqual(3, new RTPPayloadFormat("opus", 48000).GetInt("stereo", 3));
        }

        [TestMethod]
        public void AWriterOfTooSmallAPayloadIsRefused()
        {
            var packetizer = RTPPayloadFormats.CreatePacketizer(Format("VP8"));
            Assert.ThrowsExactly<ArgumentException>(() => packetizer.Packetize(new byte[100], 0, new Writer(8)));
        }

#if NET
        [TestMethod]
        [DataRow("H264")]
        [DataRow("H265")]
        [DataRow("AV1")]
        [DataRow("VP9")]
        [DataRow("VP8")]
        [DataRow("opus")]
        public void NoAllocationOfFramesSentAndReceived(string codec)
        {
            var frames = Frames(codec, 2);
            var packetizer = RTPPayloadFormats.CreatePacketizer(Format(codec));
            var depacketizer = RTPPayloadFormats.CreateDepacketizer(Format(codec));
            var writer = new Relay(1100, depacketizer);
            long allocated = -1;
            for (int round = 0; round < 5 && allocated != 0; round++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 20; i++)
                    packetizer.Packetize(frames[i & 1], (uint)(i * 3000), writer);
                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            }
            Assert.AreEqual(0, allocated, codec);
            Assert.IsTrue(writer.Frames > 0);
            Assert.AreEqual(0, writer.Lost);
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

        internal static List<byte[]> Frames(string codec, int count)
        {
            var frames = new List<byte[]>();
            for (int i = 0; i < count; i++)
            {
                frames.Add(codec switch
                {
                    "H264" => H264AccessUnit(i * 10),
                    "H265" => H265AccessUnit(i * 10),
                    "AV1" => Av1TemporalUnit(i * 10),
                    "VP9" => Concat(Vp9Key, Data(5000 + i, i)),
                    "VP8" => Concat(Vp8Key, Data(5000 + i, i)),
                    _ => Data(80, i),
                });
            }
            return frames;
        }

        internal sealed class Packet
        {
            public byte[] Payload;
            public uint Timestamp;
            public bool Marker;
            public ushort Seq;
        }

        private static List<Packet> Send(string codec, List<byte[]> frames, int maxPayload)
        {
            var packetizer = RTPPayloadFormats.CreatePacketizer(Format(codec));
            var writer = new Writer(maxPayload);
            for (int i = 0; i < frames.Count; i++)
                Assert.IsTrue(packetizer.Packetize(frames[i], (uint)(i * 3000), writer));
            return writer.Packets;
        }

        private static Sink Receive(string codec, List<Packet> packets)
        {
            var depacketizer = RTPPayloadFormats.CreateDepacketizer(Format(codec));
            var sink = new Sink();
            // the packets' sequence numbers as sent, across their wrap: where one was removed, there is a gap
            foreach (var packet in packets)
                depacketizer.Depacketize(packet.Payload, packet.Seq, packet.Timestamp, packet.Marker, sink);
            return sink;
        }

        internal sealed class Writer : IRTPPayloadWriter
        {
            internal readonly List<Packet> Packets = new List<Packet>();
            private ushort _sequence = 65530;

            internal Writer(int maxPayload) => MaxPayload = maxPayload;

            public int MaxPayload { get; }

            public bool Write(ReadOnlySpan<byte> payload, uint timestamp, bool marker)
            {
                Packets.Add(new Packet { Payload = payload.ToArray(), Timestamp = timestamp, Marker = marker, Seq = _sequence++ });
                return true;
            }
        }

        internal sealed class Sink : IRTPFrameSink
        {
            internal readonly List<(byte[] Data, uint Timestamp)> Frames = new List<(byte[], uint)>();
            internal int Lost;

            public void Frame(byte[] buffer, int offset, int count, uint timestamp) => Frames.Add((buffer.AsSpan(offset, count).ToArray(), timestamp));

            void IRTPFrameSink.Lost() => Lost++;
        }
    }
}
