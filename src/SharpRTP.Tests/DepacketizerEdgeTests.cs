using System;

namespace SharpRTP.Tests
{
    /// <summary>
    /// The depacketizers of access units of H.264, AV1, VP9 and VP8 given packets one by one: a frame of a packet lost, of
    /// its marker lost or of its start lost dropped, the next one taken; and payload descriptors of every field read.
    /// </summary>
    [TestClass]
    public class DepacketizerEdgeTests
    {
        private static byte[] Frame(IFrameDepacketizer depacketizer) => depacketizer.Buffer.AsSpan(0, depacketizer.Length).ToArray();

        [TestMethod]
        public void AnAccessUnitOfH264OfAPacketLostIsDropped()
        {
            var depacketizer = new H264Depacketizer();
            byte[] FuA(byte position, byte fill) => new byte[] { 0x7C, (byte)(position | 5), fill, fill };

            Assert.AreEqual(AccessUnitState.Incomplete, depacketizer.Add(FuA(0x80, 1), 10, 3000, false));
            // 11 lost
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(FuA(0x40, 3), 12, 3000, true));
            Assert.AreEqual(AccessUnitState.Complete, depacketizer.Add(new byte[] { 0x41, 9, 9 }, 13, 6000, true), "the next one whole");
            CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 1, 0x41, 9, 9 }, Frame(depacketizer));

            // a marker lost: of the next access unit's timestamp, the last one dropped
            Assert.AreEqual(AccessUnitState.Incomplete, depacketizer.Add(FuA(0x80, 1), 14, 9000, false));
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(FuA(0x80, 2), 16, 12000, false));
        }

        [TestMethod]
        public void ATemporalUnitOfAv1OfAPacketLostIsDropped()
        {
            var depacketizer = new Av1Depacketizer();
            // a frame OBU of no size field, in two fragments: the second lost
            Assert.AreEqual(AccessUnitState.Incomplete, depacketizer.Add(new byte[] { 0x40, 3, 0x30, 1, 2 }, 10, 3000, false));
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x80, 2, 5, 6 }, 12, 3000, true));

            // W of 1: the element of no length
            Assert.AreEqual(AccessUnitState.Complete, depacketizer.Add(new byte[] { 0x10, 0x30, 1, 2 }, 13, 6000, true), "the next one whole");
            CollectionAssert.AreEqual(new byte[] { 0x12, 0, 0x32, 2, 1, 2 }, Frame(depacketizer));

            // a fragment's continuation of no start
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x90, 1, 2 }, 14, 9000, true));
            // a fragment that was to go on, in the last packet
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x50, 0x30, 1 }, 15, 12000, true));
            // a marker lost: of the next temporal unit's timestamp, the last one dropped
            Assert.AreEqual(AccessUnitState.Incomplete, depacketizer.Add(new byte[] { 0x10, 0x30, 1 }, 16, 15000, false));
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x10, 0x30, 2 }, 17, 18000, false));
        }

        [TestMethod]
        public void AFrameOfVp9OfAPacketLostIsDropped()
        {
            var depacketizer = new Vp9Depacketizer();
            Assert.AreEqual(AccessUnitState.Incomplete, depacketizer.Add(new byte[] { 0x88, 0x80, 1, 1, 2 }, 10, 3000, false));
            // 11 lost
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x84, 0x80, 1, 5, 6 }, 12, 3000, true));
            Assert.AreEqual(AccessUnitState.Complete, depacketizer.Add(new byte[] { 0xCC, 0x80, 2, 7, 8 }, 13, 6000, true), "the next one whole");
            CollectionAssert.AreEqual(new byte[] { 7, 8 }, Frame(depacketizer));

            // of descriptors of every field: L of TL0PICIDX, a picture ID of 7 bits, a scalability structure of G, of a P_DIFF
            Assert.AreEqual(AccessUnitState.Complete, depacketizer.Add(new byte[] { 0xAE, 0x05, 0x00, 0x07, 0x18, 0, 64, 0, 48, 1, 0x04, 1, 9 }, 14, 9000, true));
            CollectionAssert.AreEqual(new byte[] { 9 }, Frame(depacketizer));

            // a first packet of no B: its start lost
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x84, 0x80, 4, 1 }, 15, 12000, true));
        }

        [TestMethod]
        public void AFrameOfVp8OfAPacketLostIsDropped()
        {
            var depacketizer = new Vp8Depacketizer();
            Assert.AreEqual(AccessUnitState.Incomplete, depacketizer.Add(new byte[] { 0x90, 0x80, 0x80, 1, 1, 2 }, 10, 3000, false));
            // 11 lost
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x80, 0x80, 0x80, 1, 5, 6 }, 12, 3000, true));
            Assert.AreEqual(AccessUnitState.Complete, depacketizer.Add(new byte[] { 0x90, 0x80, 0x80, 2, 7, 8 }, 13, 6000, true), "the next one whole");
            CollectionAssert.AreEqual(new byte[] { 7, 8 }, Frame(depacketizer));

            // of no X; of a descriptor of every field: a picture ID of 7 bits, TL0PICIDX, TID and KEYIDX
            Assert.AreEqual(AccessUnitState.Complete, depacketizer.Add(new byte[] { 0x10, 9 }, 14, 9000, true));
            CollectionAssert.AreEqual(new byte[] { 9 }, Frame(depacketizer));
            Assert.AreEqual(AccessUnitState.Complete, depacketizer.Add(new byte[] { 0x90, 0xF0, 0x05, 0x01, 0x40, 3 }, 15, 12000, true));
            CollectionAssert.AreEqual(new byte[] { 3 }, Frame(depacketizer));

            // a first packet of S of a partition not 0: the frame's start lost
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x91, 0x80, 0x80, 4, 1 }, 16, 15000, true));
        }

        [TestMethod]
        public void AFrameAfterOneWhoseLastPacketWasLostIsKept()
        {
            // the gap is the frame before's: of a first packet of S of partition 0, or of B, the next frame is whole
            var vp8 = new Vp8Depacketizer();
            // of a picture ID of 7 bits
            Assert.AreEqual(AccessUnitState.Incomplete, vp8.Add(new byte[] { 0x90, 0x80, 0x00, 1, 1 }, 10, 3000, false));
            // 11, the marker, lost: the frame dropped as the next begins
            Assert.AreEqual(AccessUnitState.Lost, vp8.Add(new byte[] { 0x90, 0x80, 0x01, 2, 7 }, 12, 6000, false));
            Assert.AreEqual(AccessUnitState.Complete, vp8.Add(new byte[] { 0x80, 0x80, 0x01, 8 }, 13, 6000, true));
            CollectionAssert.AreEqual(new byte[] { 2, 7, 8 }, Frame(vp8));

            var vp9 = new Vp9Depacketizer();
            Assert.AreEqual(AccessUnitState.Incomplete, vp9.Add(new byte[] { 0x88, 0x80, 1, 1 }, 10, 3000, false));
            Assert.AreEqual(AccessUnitState.Lost, vp9.Add(new byte[] { 0x88, 0x80, 2, 7 }, 12, 6000, false));
            Assert.AreEqual(AccessUnitState.Complete, vp9.Add(new byte[] { 0x84, 0x80, 2, 8 }, 13, 6000, true));
            CollectionAssert.AreEqual(new byte[] { 7, 8 }, Frame(vp9));

            // a gap before a packet not a frame's start: its start lost, the frame dropped
            Assert.AreEqual(AccessUnitState.Lost, vp9.Add(new byte[] { 0x84, 0x80, 3, 9 }, 15, 9000, true));
        }
    }
}
