using System;

namespace SharpRTP.Tests
{
    /// <summary>
    /// The H.264, AV1, VP9 and VP8 access unit depacketizers, given packets one by one: a frame that lost a packet, its
    /// marker or its start is dropped and the next one is taken; and payload descriptors with every field are read.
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

            // a lost marker: a packet with the next access unit's timestamp drops the previous one
            Assert.AreEqual(AccessUnitState.Incomplete, depacketizer.Add(FuA(0x80, 1), 14, 9000, false));
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(FuA(0x80, 2), 16, 12000, false));
        }

        [TestMethod]
        public void ATemporalUnitOfAv1OfAPacketLostIsDropped()
        {
            var depacketizer = new Av1Depacketizer();
            // a frame OBU without a size field, in two fragments; the second is lost
            Assert.AreEqual(AccessUnitState.Incomplete, depacketizer.Add(new byte[] { 0x40, 3, 0x30, 1, 2 }, 10, 3000, false));
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x80, 2, 5, 6 }, 12, 3000, true));

            // W = 1: the one element has no length field
            Assert.AreEqual(AccessUnitState.Complete, depacketizer.Add(new byte[] { 0x10, 0x30, 1, 2 }, 13, 6000, true), "the next one whole");
            CollectionAssert.AreEqual(new byte[] { 0x12, 0, 0x32, 2, 1, 2 }, Frame(depacketizer));

            // the continuation of a fragment whose start was never received
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x90, 1, 2 }, 14, 9000, true));
            // a fragment that says it continues, in the last packet
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x50, 0x30, 1 }, 15, 12000, true));
            // a lost marker: a packet with the next temporal unit's timestamp drops the previous one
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

            // a descriptor with every field: L with TL0PICIDX, a 7-bit picture ID, a scalability structure with G, and a P_DIFF
            Assert.AreEqual(AccessUnitState.Complete, depacketizer.Add(new byte[] { 0xAE, 0x05, 0x00, 0x07, 0x18, 0, 64, 0, 48, 1, 0x04, 1, 9 }, 14, 9000, true));
            CollectionAssert.AreEqual(new byte[] { 9 }, Frame(depacketizer));

            // a frame's first packet without B: its start was lost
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

            // without X; then a descriptor with every field: a 7-bit picture ID, TL0PICIDX, TID and KEYIDX
            Assert.AreEqual(AccessUnitState.Complete, depacketizer.Add(new byte[] { 0x10, 9 }, 14, 9000, true));
            CollectionAssert.AreEqual(new byte[] { 9 }, Frame(depacketizer));
            Assert.AreEqual(AccessUnitState.Complete, depacketizer.Add(new byte[] { 0x90, 0xF0, 0x05, 0x01, 0x40, 3 }, 15, 12000, true));
            CollectionAssert.AreEqual(new byte[] { 3 }, Frame(depacketizer));

            // a frame's first packet has S set for a partition other than 0: the frame's start was lost
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x91, 0x80, 0x80, 4, 1 }, 16, 15000, true));
        }

        [TestMethod]
        public void AFrameAfterOneWhoseLastPacketWasLostIsKept()
        {
            // the gap belongs to the previous frame: if the first packet has S set with partition 0 (or B set for VP9),
            // the next frame is whole
            var vp8 = new Vp8Depacketizer();
            // with a 7-bit picture ID
            Assert.AreEqual(AccessUnitState.Incomplete, vp8.Add(new byte[] { 0x90, 0x80, 0x00, 1, 1 }, 10, 3000, false));
            // 11, which carries the marker, is lost: the frame is dropped when the next one begins
            Assert.AreEqual(AccessUnitState.Lost, vp8.Add(new byte[] { 0x90, 0x80, 0x01, 2, 7 }, 12, 6000, false));
            Assert.AreEqual(AccessUnitState.Complete, vp8.Add(new byte[] { 0x80, 0x80, 0x01, 8 }, 13, 6000, true));
            CollectionAssert.AreEqual(new byte[] { 2, 7, 8 }, Frame(vp8));

            var vp9 = new Vp9Depacketizer();
            Assert.AreEqual(AccessUnitState.Incomplete, vp9.Add(new byte[] { 0x88, 0x80, 1, 1 }, 10, 3000, false));
            Assert.AreEqual(AccessUnitState.Lost, vp9.Add(new byte[] { 0x88, 0x80, 2, 7 }, 12, 6000, false));
            Assert.AreEqual(AccessUnitState.Complete, vp9.Add(new byte[] { 0x84, 0x80, 2, 8 }, 13, 6000, true));
            CollectionAssert.AreEqual(new byte[] { 7, 8 }, Frame(vp9));

            // a gap before a packet that does not start a frame: the frame's start is lost, so the frame is dropped
            Assert.AreEqual(AccessUnitState.Lost, vp9.Add(new byte[] { 0x84, 0x80, 3, 9 }, 15, 9000, true));
        }
    }
}
