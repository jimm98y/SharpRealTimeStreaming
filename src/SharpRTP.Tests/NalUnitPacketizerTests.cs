using System;
using System.Collections.Generic;
using System.Linq;
using SharpRTP;
using static SharpRTP.Tests.PayloadFormatTests;

namespace SharpRTP.Tests
{
    /// <summary>An access unit's NAL units passed separately, as SharpRTSPServer's tracks accept them.</summary>
    [TestClass]
    public class NalUnitPacketizerTests
    {
        private static readonly byte[] Start4 = { 0, 0, 0, 1 }, Start3 = { 0, 0, 1 };

        private static RTPPayloadFormat Format(string name) => new RTPPayloadFormat(name, 90000);

        private static byte[] Data(int length, int seed)
        {
            var random = new Random(seed);
            var data = new byte[length];
            for (int i = 0; i < length; i++)
                data[i] = (byte)random.Next(1, 256);
            return data;
        }

        // a NAL unit of the given type, without a start code
        private static byte[] Nal(string codec, int type, int length, int seed)
        {
            byte[] header = codec switch
            {
                "H264" => new[] { (byte)(0x60 | type) },
                "H265" => new[] { (byte)(type << 1), (byte)1 },
                _ => new[] { (byte)0, (byte)((type << 3) | 1) },
            };
            return header.Concat(Data(length, seed)).ToArray();
        }

        // for each codec: parameter sets, a key frame slice sent in fragments, and small slices sent together and apart
        private static List<byte[]> AccessUnit(string codec)
        {
            var (vps, sps, pps, key, slice) = codec switch
            {
                "H264" => (7, 7, 8, 5, 1),
                "H265" => (32, 33, 34, 19, 1),
                _ => (14, 15, 16, 8, 1),
            };
            return new List<byte[]>
            {
                Nal(codec, vps, 20, 1),
                Nal(codec, sps, 30, 2),
                Nal(codec, pps, 8, 3),
                Nal(codec, key, 3000, 4),
                Nal(codec, slice, 500, 5),
                Nal(codec, slice, 600, 6),
                Nal(codec, slice, 700, 7),
                Nal(codec, slice, 40, 8),
            };
        }

        private static List<Packet> Send(string codec, Func<IRTPNalUnitPacketizer, IRTPPayloadWriter, bool> packetize)
        {
            var packetizer = (IRTPNalUnitPacketizer)RTPPayloadFormats.CreatePacketizer(Format(codec));
            var writer = new Writer(1200);
            Assert.IsTrue(packetize(packetizer, writer));
            return writer.Packets;
        }

        private static void AreSame(List<Packet> expected, List<Packet> actual)
        {
            Assert.AreEqual(expected.Count, actual.Count);
            for (int i = 0; i < expected.Count; i++)
            {
                CollectionAssert.AreEqual(expected[i].Payload, actual[i].Payload, $"packet {i}");
                Assert.AreEqual(expected[i].Marker, actual[i].Marker, $"packet {i}");
                Assert.AreEqual(expected[i].Timestamp, actual[i].Timestamp, $"packet {i}");
            }
        }

        [TestMethod]
        [DataRow("H264")]
        [DataRow("H265")]
        [DataRow("H266")]
        public void NalUnitsApartAreSentAsOfAnnexB(string codec)
        {
            var nals = AccessUnit(codec);
            // with start codes of 4 bytes and of 3
            var annexB = nals.SelectMany((n, i) => (i % 2 == 0 ? Start4 : Start3).Concat(n)).ToArray();
            var expected = Send(codec, (p, w) => p.Packetize(annexB, 9000, w));
            Assert.IsTrue(expected.Count > 4);
            Assert.IsTrue(expected.Take(expected.Count - 1).All(p => !p.Marker) && expected.Last().Marker);

            var bare = Send(codec, (p, w) => p.Packetize(nals.Select(n => (ReadOnlyMemory<byte>)n).ToList(), 9000, w));
            AreSame(expected, bare);

            // with their start codes still on them: the start codes are skipped
            var started = Send(codec, (p, w) => p.Packetize(nals.Select((n, i) => (ReadOnlyMemory<byte>)(i % 2 == 0 ? Start3 : Start4).Concat(n).ToArray()).ToList(), 9000, w));
            AreSame(expected, started);

            // as slices of a larger buffer
            var buffer = new byte[annexB.Length + 10];
            annexB.CopyTo(buffer, 5);
            var slices = new List<ReadOnlyMemory<byte>>();
            int at = 5;
            for (int i = 0; i < nals.Count; i++)
            {
                at += i % 2 == 0 ? 4 : 3;
                slices.Add(new ReadOnlyMemory<byte>(buffer, at, nals[i].Length));
                at += nals[i].Length;
            }
            AreSame(expected, Send(codec, (p, w) => p.Packetize(slices, 9000, w)));

            // received as the whole access unit, with 4-byte start codes
            var sink = new Sink();
            var depacketizer = RTPPayloadFormats.CreateDepacketizer(Format(codec));
            foreach (var packet in bare)
                depacketizer.Depacketize(packet.Payload, packet.Seq, packet.Timestamp, packet.Marker, sink);
            Assert.AreEqual(1, sink.Frames.Count);
            CollectionAssert.AreEqual(nals.SelectMany(n => Start4.Concat(n)).ToArray(), sink.Frames[0].Data);
        }

        [TestMethod]
        [DataRow("H264")]
        [DataRow("H265")]
        [DataRow("H266")]
        public void NalUnitsApartTellAKeyFrame(string codec)
        {
            var packetizer = (IRTPNalUnitPacketizer)RTPPayloadFormats.CreatePacketizer(Format(codec));
            var nals = AccessUnit(codec);
            Assert.IsTrue(packetizer.IsKeyFrame(nals.Select(n => (ReadOnlyMemory<byte>)n).ToList()));
            Assert.IsTrue(packetizer.IsKeyFrame(nals.Skip(3).Select(n => (ReadOnlyMemory<byte>)n).ToList()));
            Assert.IsFalse(packetizer.IsKeyFrame(nals.Skip(4).Select(n => (ReadOnlyMemory<byte>)n).ToList()));
            Assert.IsTrue(packetizer.IsKeyFrame(new List<ReadOnlyMemory<byte>> { Start4.Concat(nals[3]).ToArray() }));
            Assert.IsFalse(packetizer.IsKeyFrame(new List<ReadOnlyMemory<byte>>()));
        }

        // the vectorized start code search finds the same start codes as a byte-by-byte search
        [TestMethod]
        public void StartCodesAreFoundAsOfEachByte()
        {
            var random = new Random(7);
            for (int round = 0; round < 2000; round++)
            {
                // mostly zeros and ones, for start codes of 3 and 4 bytes, runs of zeros, and codes at either end
                var data = new byte[random.Next(0, 40)];
                for (int i = 0; i < data.Length; i++)
                    data[i] = (byte)(random.Next(3) == 0 ? random.Next(256) : random.Next(2));
                for (int from = 0; from <= data.Length; from++)
                {
                    int expected = OfEachByte(data, from, out int expectedLength);
                    int actual = AnnexB.NextStartCode(data, from, out int length);
                    Assert.AreEqual(expected, actual, $"{BitConverter.ToString(data)} from {from}");
                    Assert.AreEqual(expectedLength, length, $"{BitConverter.ToString(data)} from {from}");
                }
            }
        }

        private static int OfEachByte(byte[] data, int from, out int length)
        {
            for (int i = from; i + 2 < data.Length; i++)
            {
                if (data[i] != 0 || data[i + 1] != 0)
                    continue;
                if (data[i + 2] == 1)
                {
                    length = 3;
                    return i;
                }
                if (i + 3 < data.Length && data[i + 2] == 0 && data[i + 3] == 1)
                {
                    length = 4;
                    return i;
                }
            }
            length = 0;
            return -1;
        }

        [TestMethod]
        public void NoPacketOfNoNalUnit()
        {
            var writer = new Writer(1200);
            var packetizer = (IRTPNalUnitPacketizer)RTPPayloadFormats.CreatePacketizer(Format("H264"));
            Assert.IsTrue(packetizer.Packetize(new List<ReadOnlyMemory<byte>>(), 0, writer));
            Assert.AreEqual(0, writer.Packets.Count);
            Assert.ThrowsExactly<ArgumentNullException>(() => packetizer.Packetize(null, 0, writer));
        }

        [TestMethod]
        public void OnlyPacketizersOfNalUnitsTakeThemApart()
        {
            foreach (var codec in new[] { "H264", "H265", "H266" })
                Assert.IsInstanceOfType<IRTPNalUnitPacketizer>(RTPPayloadFormats.CreatePacketizer(Format(codec)), codec);
            foreach (var codec in new[] { "VP8", "VP9", "AV1" })
                Assert.IsNotInstanceOfType<IRTPNalUnitPacketizer>(RTPPayloadFormats.CreatePacketizer(Format(codec)), codec);
        }

#if NET
        [TestMethod]
        public void NoAllocationOfNalUnitsApart()
        {
            var packetizer = (IRTPNalUnitPacketizer)RTPPayloadFormats.CreatePacketizer(Format("H265"));
            var nals = AccessUnit("H265").Select(n => (ReadOnlyMemory<byte>)n).ToList();
            var writer = new Counter();
            long allocated = -1;
            for (int round = 0; round < 5 && allocated != 0; round++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 20; i++)
                {
                    packetizer.IsKeyFrame(nals);
                    packetizer.Packetize(nals, (uint)(i * 3000), writer);
                }
                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            }
            Assert.AreEqual(0, allocated);
            Assert.IsTrue(writer.Packets > 0);
        }

        private sealed class Counter : IRTPPayloadWriter
        {
            internal int Packets;

            public int MaxPayload => 1200;

            public bool Write(ReadOnlySpan<byte> payload, uint timestamp, bool marker)
            {
                Packets++;
                return true;
            }
        }
#endif
    }
}
