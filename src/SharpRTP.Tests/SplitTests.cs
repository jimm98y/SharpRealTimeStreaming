using System;
using System.Collections.Generic;
using System.Linq;

namespace SharpRTP.Tests
{
    /// <summary>A depacketized frame split into its units - NAL units of Annex B, OBUs of AV1 - as RTSPClient hands them out.</summary>
    [TestClass]
    public class SplitTests
    {
        private static List<byte[]> SplitAnnexB(params byte[] accessUnit)
        {
            var units = new List<ReadOnlyMemory<byte>>();
            AnnexB.Split(accessUnit, units);
            return units.Select(u => u.ToArray()).ToList();
        }

        private static List<byte[]> SplitAv1(byte[] temporalUnit, bool temporalDelimiter = false)
        {
            var obus = new List<ReadOnlyMemory<byte>>();
            Av1.Split(temporalUnit, obus, temporalDelimiter);
            return obus.Select(u => u.ToArray()).ToList();
        }

        [TestMethod]
        public void TheNalUnitsOfAnAccessUnitAreEachBehindTheirStartCode()
        {
            var units = SplitAnnexB(0, 0, 0, 1, 0x67, 1, 2, 0, 0, 1, 0x68, 3, 0, 0, 0, 1, 0x65, 4, 5, 6);

            Assert.HasCount(3, units);
            CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 1, 0x67, 1, 2 }, units[0]);
            CollectionAssert.AreEqual(new byte[] { 0, 0, 1, 0x68, 3 }, units[1], "a start code of 3 bytes");
            CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 1, 0x65, 4, 5, 6 }, units[2]);
        }

        [TestMethod]
        public void TheUnitsAreSlicesOfTheFrame()
        {
            byte[] accessUnit = { 0, 0, 0, 1, 0x65, 4, 5, 6 };
            var units = new List<ReadOnlyMemory<byte>>();
            AnnexB.Split(accessUnit, units);

            Assert.IsTrue(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(units[0], out ArraySegment<byte> segment));
            Assert.AreSame(accessUnit, segment.Array, "nothing copied");
        }

        [TestMethod]
        public void OfNoStartCodeTheAccessUnitIsOneNalUnit()
        {
            var units = SplitAnnexB(0x65, 1, 2);

            Assert.HasCount(1, units);
            CollectionAssert.AreEqual(new byte[] { 0x65, 1, 2 }, units[0]);
            Assert.IsEmpty(SplitAnnexB());
        }

        [TestMethod]
        public void WhatIsBeforeTheFirstStartCodeAndAStartCodeOfNothingAreLeftOut()
        {
            var units = SplitAnnexB(9, 9, 0, 0, 0, 1, 0x65, 1, 0, 0, 0, 1);

            Assert.HasCount(1, units);
            CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 1, 0x65, 1 }, units[0]);
        }

        [TestMethod]
        public void TheNalUnitsOfTheDepacketizerComeBackAsTheyWereSent()
        {
            // of SharpRTP's own: the H.265 a packetizer sends, put back together and split again
            byte[][] nalUnits =
            {
                new byte[] { 0x40, 0x01, 1, 2, 3 },
                new byte[] { 0x42, 0x01, 4, 5 },
                new byte[] { 0x26, 0x01 }.Concat(Enumerable.Range(0, 5000).Select(i => (byte)(i % 251 + 1))).ToArray(),
            };
            var packetizer = (IRTPNalUnitPacketizer)RTPPayloadFormats.CreatePacketizer(new RTPPayloadFormat("H265", 90000));
            var packets = new Packets();
            packetizer.Packetize(nalUnits.Select(n => new ReadOnlyMemory<byte>(n)).ToList(), 3000, packets);
            var depacketizer = RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat("H265", 90000));
            var frames = new Frames();
            ushort sequence = 0;
            foreach (var (payload, marker) in packets.Sent)
                depacketizer.Depacketize(payload, sequence++, 3000, marker, frames);

            Assert.HasCount(1, frames.Received);
            var units = SplitAnnexB(frames.Received[0]);
            Assert.HasCount(nalUnits.Length, units);
            for (int i = 0; i < nalUnits.Length; i++)
                CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 1 }.Concat(nalUnits[i]).ToArray(), units[i], $"NAL unit {i}");
        }

        // OBUs of a size field: the temporal delimiter, a sequence header of 3 bytes, a frame of 2 of an extension byte
        private static readonly byte[] TemporalUnit = { 0x12, 0x00, 0x0A, 0x03, 1, 2, 3, 0x36, 0x08, 0x02, 4, 5 };

        [TestMethod]
        public void TheObusOfATemporalUnitAreEachOfItsHeaderAndSize()
        {
            var obus = SplitAv1(TemporalUnit);

            Assert.HasCount(2, obus, "the temporal delimiter left out");
            CollectionAssert.AreEqual(new byte[] { 0x0A, 0x03, 1, 2, 3 }, obus[0]);
            CollectionAssert.AreEqual(new byte[] { 0x36, 0x08, 0x02, 4, 5 }, obus[1]);
        }

        [TestMethod]
        public void TheTemporalDelimiterIsKeptWhenAskedFor()
        {
            var obus = SplitAv1(TemporalUnit, temporalDelimiter: true);

            Assert.HasCount(3, obus);
            CollectionAssert.AreEqual(new byte[] { 0x12, 0x00 }, obus[0]);
        }

        [TestMethod]
        public void AnObuOfNoSizeFieldRunsToTheEnd()
        {
            var obus = SplitAv1(new byte[] { 0x0A, 0x01, 9, 0x30, 4, 5, 6 });

            Assert.HasCount(2, obus);
            CollectionAssert.AreEqual(new byte[] { 0x0A, 0x01, 9 }, obus[0]);
            CollectionAssert.AreEqual(new byte[] { 0x30, 4, 5, 6 }, obus[1]);
        }

#if NET
        [TestMethod]
        public void SplittingAllocatesNothing()
        {
            byte[] accessUnit = { 0, 0, 0, 1, 0x67, 1, 2, 0, 0, 1, 0x68, 3, 0, 0, 0, 1, 0x65, 4, 5, 6 };
            var units = new List<ReadOnlyMemory<byte>>(8);
            long allocated = -1;
            for (int round = 0; round < 5 && allocated != 0; round++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 100; i++)
                {
                    units.Clear();
                    AnnexB.Split(accessUnit, units);
                    units.Clear();
                    Av1.Split(TemporalUnit, units);
                }
                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            }
            Assert.AreEqual(0, allocated);
        }

#endif
        [TestMethod]
        public void NoCollectionIsRefused()
        {
            Assert.ThrowsExactly<ArgumentNullException>(() => AnnexB.Split(new byte[] { 1 }, null));
            Assert.ThrowsExactly<ArgumentNullException>(() => Av1.Split(new byte[] { 1 }, null));
        }

        private sealed class Packets : IRTPPayloadWriter
        {
            public readonly List<(byte[] Payload, bool Marker)> Sent = new List<(byte[], bool)>();

            public int MaxPayload => 1200;

            public bool Write(ReadOnlySpan<byte> payload, uint timestamp, bool marker)
            {
                Sent.Add((payload.ToArray(), marker));
                return true;
            }
        }

        private sealed class Frames : IRTPFrameSink
        {
            public readonly List<byte[]> Received = new List<byte[]>();

            public void Frame(byte[] buffer, int offset, int count, uint timestamp) => Received.Add(buffer.AsSpan(offset, count).ToArray());

            public void Lost()
            {
            }
        }
    }
}
