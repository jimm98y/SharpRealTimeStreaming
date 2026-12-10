using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SharpRTP;
using static SharpRTP.Tests.PayloadFormatTests;

namespace SharpRTP.Tests
{
    /// <summary>What SharpRTSPServer's tracks and SharpRTSPClient's payload processors do is done here as well.</summary>
    [TestClass]
    public class RtspParityTests
    {
        private static readonly byte[] Start = { 0, 0, 0, 1 };

        private static byte[] Data(int length, int seed)
        {
            var random = new Random(seed);
            var data = new byte[length];
            for (int i = 0; i < length; i++)
                data[i] = (byte)random.Next(1, 256);
            return data;
        }

        private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

        private static RTPPayloadFormat Format(string name, string fmtp = null) => new RTPPayloadFormat(name, 90000, 1, fmtp);

        private static readonly RTPPayloadFormat Aac = new RTPPayloadFormat("mpeg4-generic", 48000, 2, "streamtype=5;profile-level-id=1;mode=AAC-hbr;sizelength=13;indexlength=3;indexdeltalength=3;config=1190");

        private static List<Packet> Send(RTPPayloadFormat format, IEnumerable<byte[]> frames, int maxPayload, uint step, RTPPacketizerOptions options = null)
        {
            var packetizer = RTPPayloadFormats.CreatePacketizer(format, options);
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

        private static Sink Receive(IRTPDepacketizer depacketizer, IEnumerable<Packet> packets)
        {
            var sink = new Sink();
            foreach (var packet in packets)
                depacketizer.Depacketize(packet.Payload, packet.Seq, packet.Timestamp, packet.Marker, sink);
            return sink;
        }

        private static Sink Receive(RTPPayloadFormat format, IEnumerable<Packet> packets) => Receive(RTPPayloadFormats.CreateDepacketizer(format), packets);

        // an AV1 temporal unit without a sequence header: a temporal delimiter and a frame
        private static byte[] Av1Frame(int seed) => Concat(new byte[] { 0x12, 0 }, new byte[] { 0x32, 100 }, Data(100, seed));

        // H.266's NAL unit header: layer 0, the given type, temporal id 0
        private static byte[] H266Nal(int type, int length, int seed) => Concat(Start, new byte[] { 0, (byte)((type << 3) | 1) }, Data(length, seed));

        [TestMethod]
        public void PacketizersTellTheFramesAViewerCanStartOn()
        {
            void Is(bool expected, string codec, byte[] frame) =>
                Assert.AreEqual(expected, RTPPayloadFormats.CreatePacketizer(Format(codec)).IsKeyFrame(frame), codec);

            // H.264: an SPS, an IDR - with or without a start code; a P slice
            Is(true, "H264", H264AccessUnit(1));
            Is(true, "H264", Concat(new byte[] { 0x65 }, Data(100, 1)));
            Is(false, "H264", Concat(Start, new byte[] { 0x41 }, Data(100, 1)));
            // H.265: a VPS, an IDR_W_RADL; a TRAIL_R
            Is(true, "H265", H265AccessUnit(1));
            Is(true, "H265", Concat(Start, new byte[] { 0x26, 0x01 }, Data(100, 1)));
            Is(false, "H265", Concat(Start, new byte[] { 0x02, 0x01 }, Data(100, 1)));
            // H.266: an IDR_W_RADL, an SPS; a TRAIL
            Is(true, "H266", H266Nal(7, 100, 1));
            Is(true, "H266", Concat(H266Nal(15, 10, 1), H266Nal(0, 100, 2)));
            Is(false, "H266", H266Nal(0, 100, 1));
            // AV1: with a sequence header; without one
            Is(true, "AV1", Av1TemporalUnit(1));
            Is(false, "AV1", Av1Frame(1));
            // VP8 and VP9: a key frame; an inter frame
            Is(true, "VP8", Concat(Vp8Key, Data(100, 1)));
            Is(false, "VP8", Concat(new byte[] { 0x11 }, Data(100, 1)));
            Is(true, "VP9", Concat(Vp9Key, Data(100, 1)));
            Is(false, "VP9", Concat(new byte[] { 0x86 }, Data(100, 1)));
            // MPEG-4 Visual: an I-VOP with the VOL before it, and the headers alone; a P-VOP
            Is(true, "MP4V-ES", Concat(new byte[] { 0, 0, 1, 0x20, 8, 8 }, new byte[] { 0, 0, 1, 0xB6, 0x10 }, Data(100, 1)));
            Is(true, "MP4V-ES", new byte[] { 0, 0, 1, 0xB0, 1, 0, 0, 1, 0x20, 8 });
            Is(false, "MP4V-ES", Concat(new byte[] { 0, 0, 1, 0xB6, 0x50 }, Data(100, 1)));
            // audio, images, transport streams and documents: every frame
            foreach (var codec in new[] { "opus", "PCMU", "PCMA", "G722", "G726-32", "AMR", "JPEG", "MP2T", "vnd.onvif.metadata" })
                Is(true, codec, Data(100, 1));
            Assert.IsTrue(RTPPayloadFormats.CreatePacketizer(Aac).IsKeyFrame(Data(100, 1)));
        }

        [TestMethod]
        [DataRow("VP8")]
        [DataRow("VP9")]
        [DataRow("AV1")]
        public void NoFrameBeforeTheFirstKeyFrame(string codec)
        {
            byte[] Key(int seed) => codec switch
            {
                "VP8" => Concat(Vp8Key, Data(3000, seed)),
                "VP9" => Concat(Vp9Key, Data(3000, seed)),
                _ => Av1TemporalUnit(seed, 3000),
            };
            byte[] Inter(int seed) => codec switch
            {
                "VP8" => Concat(new byte[] { 0x11 }, Data(3000, seed)),
                "VP9" => Concat(new byte[] { 0x86 }, Data(3000, seed)),
                _ => Av1Frame(seed),
            };
            var frames = new[] { Inter(1), Inter(2), Key(3), Inter(4) };
            var sink = Receive(Format(codec), Send(Format(codec), frames, 1100, 3000));
            // the two frames before it are dropped, each reported as lost so that a key frame can be requested
            Assert.AreEqual(2, sink.Lost);
            Assert.AreEqual(2, sink.Frames.Count);
            CollectionAssert.AreEqual(frames[2], sink.Frames[0].Data);
            CollectionAssert.AreEqual(frames[3], sink.Frames[1].Data);
            Assert.AreEqual(6000u, sink.Frames[0].Timestamp);
        }

        [TestMethod]
        public void AFrameLargerThan16MBIsDropped()
        {
            var depacketizer = RTPPayloadFormats.CreateDepacketizer(Format("MP4V-ES"));
            var sink = new Sink();
            var piece = Data(1400, 1);
            ushort seq = 0;
            for (int i = 0; i < 16 * 1024 * 1024 / 1400 + 2; i++)
                depacketizer.Depacketize(piece, seq++, 0, false, sink);
            depacketizer.Depacketize(piece, seq++, 0, true, sink);
            Assert.AreEqual(1, sink.Lost);
            Assert.AreEqual(0, sink.Frames.Count);
            // the next one is taken
            depacketizer.Depacketize(piece, seq++, 3000, true, sink);
            Assert.AreEqual(1, sink.Frames.Count);
        }

        [TestMethod]
        public void EveryAudioPacketIsMarked()
        {
            foreach (var codec in new[] { "opus", "PCMU", "PCMA", "G722", "G726-16" })
                Assert.IsTrue(Send(Format(codec), new[] { Data(80, 1), Data(80, 2) }, 1400, 960).All(p => p.Marker), codec);
            var amr = new RTPPayloadFormat("AMR", 8000, 1, "octet-align=1");
            // NO_DATA frames, which have no speech bits
            Assert.IsTrue(Send(amr, new[] { new byte[] { 0x7C, 0x7C }, new byte[] { 0x7C } }, 1400, 320).All(p => p.Marker));
            Assert.IsTrue(Send(Aac, new[] { Data(300, 1), Data(3000, 2) }, 1400, 1024).Last().Marker);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void AacOfFramesPerPacketHoldsThemForOnePacket(bool headerBeforeEach)
        {
            var frames = Enumerable.Range(0, 7).Select(i => Data(200 + i, i)).ToArray();
            var options = new RTPPacketizerOptions { FramesPerPacket = 3, HeaderBeforeEachFrame = headerBeforeEach };
            var packets = Send(Aac, frames, 1400, 1024, options);
            // two packets of three frames each, with the first frame's timestamp; the seventh is still held back
            Assert.AreEqual(2, packets.Count);
            Assert.AreEqual(0u, packets[0].Timestamp);
            Assert.AreEqual(3072u, packets[1].Timestamp);
            Assert.IsTrue(packets.All(p => p.Marker));
            var payload = packets[0].Payload;
            if (headerBeforeEach)
            {
                // an AU header section with one 16-bit header, then its access unit, three times
                Assert.AreEqual(2 + 2 + 200 + 2 + 2 + 201 + 2 + 2 + 202, payload.Length);
                Assert.AreEqual(16, (payload[0] << 8) | payload[1]);
                Assert.AreEqual(16, (payload[4 + 200] << 8) | payload[4 + 200 + 1]);
            }
            else
            {
                // one section of three AU headers, then the access units
                Assert.AreEqual(2 + 6 + 200 + 201 + 202, payload.Length);
                Assert.AreEqual(48, (payload[0] << 8) | payload[1]);
                Assert.AreEqual(201, ((payload[4] << 8) | payload[5]) >> 3);
            }

            var sink = Receive(Aac, packets);
            Assert.AreEqual(0, sink.Lost);
            Assert.AreEqual(6, sink.Frames.Count);
            for (int i = 0; i < 6; i++)
            {
                CollectionAssert.AreEqual(frames[i], sink.Frames[i].Data, $"frame {i}");
                Assert.AreEqual((uint)(i * 1024), sink.Frames[i].Timestamp, $"frame {i}");
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void AacOfFramesPerPacketSendsAsManyAsFit(bool headerBeforeEach)
        {
            // two 500-byte frames fit in a 1100-byte payload; a 2000-byte frame goes alone, in fragments
            var frames = new[] { Data(500, 1), Data(500, 2), Data(500, 3), Data(2000, 4), Data(300, 5), Data(500, 6) };
            var options = new RTPPacketizerOptions { FramesPerPacket = 3, HeaderBeforeEachFrame = headerBeforeEach };
            var packets = Send(Aac, frames, 1100, 1024, options);
            CollectionAssert.AreEqual(new uint[] { 0, 2048, 3072, 3072, 4096 }, packets.Select(p => p.Timestamp).ToArray());
            CollectionAssert.AreEqual(new[] { true, true, false, true, true }, packets.Select(p => p.Marker).ToArray());
            var sink = Receive(Aac, packets);
            Assert.AreEqual(0, sink.Lost);
            Assert.AreEqual(6, sink.Frames.Count);
            for (int i = 0; i < 6; i++)
            {
                CollectionAssert.AreEqual(frames[i], sink.Frames[i].Data, $"frame {i}");
                Assert.AreEqual((uint)(i * 1024), sink.Frames[i].Timestamp, $"frame {i}");
            }
        }

        private static byte[] Jpeg() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "test420.jpg"));

        [TestMethod]
        public void AJpegReceivedIsOfJfif()
        {
            var format = Format("JPEG");
            var made = Receive(format, Send(format, new[] { Jpeg() }, 1400, 3000)).Frames.Single().Data;
            CollectionAssert.AreEqual(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 16, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0 }, made.Take(11).ToArray());
        }

        // an image's first packet with its tables taken out: a length of 0 means the tables given before for that Q
        private static byte[] WithoutTables(byte[] payload)
        {
            Assert.AreEqual(255, payload[5]);
            int tables = (payload[10] << 8) | payload[11];
            return Concat(payload.Take(8).ToArray(), new byte[] { 0, payload[9], 0, 0 }, payload.Skip(12 + tables).ToArray());
        }

        [TestMethod]
        public void JpegTablesOfALengthOf0AreThoseGivenBefore()
        {
            var format = Format("JPEG");
            var packets = Send(format, new[] { Jpeg(), Jpeg() }, 1400, 3000);
            var whole = Receive(format, packets).Frames;
            Assert.AreEqual(2, whole.Count);
            int second = packets.FindIndex(p => p.Timestamp == 3000);
            packets[second].Payload = WithoutTables(packets[second].Payload);
            var sink = Receive(format, packets);
            Assert.AreEqual(0, sink.Lost);
            Assert.AreEqual(2, sink.Frames.Count);
            CollectionAssert.AreEqual(whole[1].Data, sink.Frames[1].Data);

            // if none were given before, the image is dropped
            sink = Receive(format, packets.Skip(second));
            Assert.AreEqual(1, sink.Lost);
            Assert.AreEqual(0, sink.Frames.Count);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void AJpegOfNoSizeInItsHeaderIsOfOnvifsExtension(bool afterReplay)
        {
            var format = Format("JPEG");
            var packets = Send(format, new[] { Jpeg() }, 1400, 3000);
            var whole = Receive(format, packets).Frames.Single().Data;
            foreach (var packet in packets)
                packet.Payload[6] = packet.Payload[7] = 0;
            Assert.AreEqual(1, Receive(format, packets).Lost);

            // fill, then a SOF0 of 64x48, then a DRI of 0
            var jpeg = new byte[] { 0xFF, 0xFF, 0xC0, 0, 17, 8, 0, 48, 0, 64, 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1, 0xFF, 0xDD, 0, 4, 0, 0, 0xFF, 0xFF };
            var depacketizer = RTPPayloadFormats.CreateDepacketizer(format);
            var reader = (IRTPHeaderExtensionReader)depacketizer;
            if (afterReplay)
                reader.ReadHeaderExtension(0xABAC, Concat(Data(12, 1), new byte[] { 0xFF, 0xD8, 0, (byte)(jpeg.Length / 4) }, jpeg));
            else
                reader.ReadHeaderExtension(0xFFD8, jpeg);
            var sink = Receive(depacketizer, packets);
            Assert.AreEqual(0, sink.Lost);
            CollectionAssert.AreEqual(whole, sink.Frames.Single().Data);

            // an extension with another profile is ignored
            depacketizer = RTPPayloadFormats.CreateDepacketizer(format);
            ((IRTPHeaderExtensionReader)depacketizer).ReadHeaderExtension(0xBEDE, jpeg);
            Assert.AreEqual(1, Receive(depacketizer, packets).Lost);
        }

        [TestMethod]
        public void OnvifMetadataIsFramedOfTheMarker()
        {
            var format = new RTPPayloadFormat("vnd.onvif.metadata", 90000);
            var documents = new[] { Data(3000, 1), Data(200, 2) };
            var packets = Send(format, documents, 1100, 3000);
            Assert.AreEqual(4, packets.Count);
            var sink = Receive(format, packets);
            Assert.AreEqual(2, sink.Frames.Count);
            CollectionAssert.AreEqual(documents[0], sink.Frames[0].Data);
            CollectionAssert.AreEqual(documents[1], sink.Frames[1].Data);
        }

#if NET
        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void NoAllocationOfAacOfFramesPerPacket(bool headerBeforeEach)
        {
            var packetizer = RTPPayloadFormats.CreatePacketizer(Aac, new RTPPacketizerOptions { FramesPerPacket = 4, HeaderBeforeEachFrame = headerBeforeEach });
            var depacketizer = RTPPayloadFormats.CreateDepacketizer(Aac);
            var relay = new Relay(1100, depacketizer);
            var frames = new[] { Data(300, 1), Data(2000, 2) };
            long allocated = -1;
            for (int round = 0; round < 5 && allocated != 0; round++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 20; i++)
                    packetizer.Packetize(frames[i & 1], (uint)(i * 1024), relay);
                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            }
            Assert.AreEqual(0, allocated);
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
    }
}
