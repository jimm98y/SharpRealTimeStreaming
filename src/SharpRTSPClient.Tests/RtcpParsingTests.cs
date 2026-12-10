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

using SharpRTCP;
using System;
using System.Collections.Generic;
using System.Linq;

namespace SharpRTSPClient.Tests
{
    /// <summary>
    /// The RTCP parser reads bytes straight off the wire. On UDP transport those bytes can come from
    /// anyone who can reach the client's RTCP port, so malformed input must never throw.
    /// </summary>
    [TestClass]
    public class RtcpParsingTests
    {
        private const int SenderReport = 200;
        private const int ReceiverReport = 201;
        private const int Bye = 203;

        private const uint OurSsrc = 0x1234ABCD;
        private const uint ServerSsrc = 0x0BADF00D;

        /// <summary>
        /// Builds a single RTCP packet with the given type and body. Length is derived from the real size.
        /// </summary>
        private static byte[] Packet(int packetType, uint ssrc, int bodyBytes = 0)
        {
            byte[] packet = new byte[8 + bodyBytes];
            packet[0] = 0x80; // version 2, no padding, count 0
            packet[1] = (byte)packetType;
            int lengthInWords = (packet.Length / 4) - 1;
            packet[2] = (byte)(lengthInWords >> 8);
            packet[3] = (byte)lengthInWords;
            packet[4] = (byte)(ssrc >> 24);
            packet[5] = (byte)(ssrc >> 16);
            packet[6] = (byte)(ssrc >> 8);
            packet[7] = (byte)ssrc;
            return packet;
        }

        private static byte[] SenderReportPacket(uint ssrc) => Packet(SenderReport, ssrc, bodyBytes: 20);

        private static IReadOnlyList<ReadOnlyMemory<byte>> Parse(RTSPClient client, byte[] data, ChannelState channel)
        {
            return client.ParseRTCPAndGenerateResponse(new Memory<byte>(data), OurSsrc, channel);
        }

        /// <summary>A channel that has not seen any RTP yet.</summary>
        private static ChannelState FreshChannel() => new ChannelState();

        /// <summary>A channel already streaming from the given SSRC.</summary>
        private static ChannelState ChannelStreamingFrom(uint ssrc)
        {
            var channel = new ChannelState();
            channel.LearnRemoteSSRC(ssrc);
            return channel;
        }

        [TestMethod]
        public void SenderReport_IsAnsweredWithAReceiverReportCarryingOurSsrc()
        {
            using var client = new RTSPClient();
            var reports = Parse(client, SenderReportPacket(ServerSsrc), FreshChannel());

            byte[] report = Assert.ContainsSingle(reports).ToArray();
            Assert.HasCount(8, report);
            Assert.AreEqual(2, report[0] >> 6);            // version
            Assert.AreEqual(ReceiverReport, report[1]);    // packet type
            Assert.AreEqual(OurSsrc, (uint)((report[4] << 24) | (report[5] << 16) | (report[6] << 8) | report[7]));
        }

#if NET
        [TestMethod]
        public void SenderReport_AnsweredAllocatingNothing()
        {
            // every report is answered, so the reply is written each time; debug logging is off, as a host would have it
            using var client = new RTSPClient { ReceiverReportInterval = TimeSpan.Zero, Logger = NullLog.Instance };
            var channel = FreshChannel();
            var packet = new Memory<byte>(SenderReportPacket(ServerSsrc));
            // the warm-up does what the measured loop does, assertion included, so one-time allocations of a first call are excluded
            for (int i = 0; i < 100; i++)
                Assert.AreEqual(1, client.ParseRTCPAndGenerateResponse(packet, OurSsrc, channel).Count);

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
                Assert.AreEqual(1, client.ParseRTCPAndGenerateResponse(packet, OurSsrc, channel).Count);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.AreEqual(0L, allocated, $"{allocated} bytes over 1000 sender reports");
        }
#endif

        [TestMethod]
        public void CompoundPacket_EveryElementIsWalked()
        {
            // answering every report, so that what is counted here is how far the walk got rather
            // than how often this client chooses to answer
            using var client = new RTSPClient { ReceiverReportInterval = TimeSpan.Zero };

            // Receiver Report, then two Sender Reports - we should answer both SRs and not fall off the end
            byte[] data = Packet(ReceiverReport, ServerSsrc)
                .Concat(SenderReportPacket(ServerSsrc))
                .Concat(SenderReportPacket(ServerSsrc))
                .ToArray();

            Assert.HasCount(2, Parse(client, data, FreshChannel()));
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(2)]
        [DataRow(3)]
        [DataRow(4)]
        [DataRow(5)]
        [DataRow(6)]
        [DataRow(7)]
        public void TruncatedHeader_IsIgnoredInsteadOfThrowing(int length)
        {
            using var client = new RTSPClient();
            Assert.IsEmpty(Parse(client, new byte[length], FreshChannel()));
        }

        [TestMethod]
        public void PacketDeclaringMoreBytesThanTheDatagramHolds_IsIgnored()
        {
            using var client = new RTSPClient();
            // an 8 byte datagram claiming to be 0xFFFF words long
            byte[] data = { 0x80, SenderReport, 0xFF, 0xFF, 1, 2, 3, 4 };

            Assert.IsEmpty(Parse(client, data, FreshChannel()));
        }

        [TestMethod]
        public void SenderReportTruncatedBeforeTheRtpTimestamp_IsIgnored()
        {
            using var client = new RTSPClient();
            // a well formed but too short Sender Report - the timestamp fields are simply not there
            Assert.IsEmpty(Parse(client, Packet(SenderReport, ServerSsrc, bodyBytes: 4), FreshChannel()));
        }

        [TestMethod]
        [DataRow(12)]
        [DataRow(16)]
        public void SenderReportTruncatedBeforeItsPacketCount_IsIgnored(int bodyBytes)
        {
            using var client = new RTSPClient();
            // its timestamps are there, but not all of what follows them - including the packet count
            var channel = FreshChannel();
            Assert.IsEmpty(Parse(client, Packet(SenderReport, ServerSsrc, bodyBytes), channel));
            Assert.IsFalse(channel.HasSenderSync, "nothing of a report that is not all there is used");
        }

        [TestMethod]
        public void PacketDeclaringZeroLength_DoesNotLoopForever()
        {
            using var client = new RTSPClient();
            byte[] data = { 0x80, SenderReport, 0x00, 0x00, 1, 2, 3, 4 };

            // must return rather than spin on a packet that advances the cursor by nothing
            Assert.IsEmpty(Parse(client, data, FreshChannel()));
        }

        [TestMethod]
        public void RandomBytes_NeverThrow()
        {
            using var client = new RTSPClient();
            var random = new Random(20240607);

            for (int i = 0; i < 20_000; i++)
            {
                byte[] buffer = new byte[random.Next(0, 96)];
                random.NextBytes(buffer);

                // bias towards real RTCP packet types so we reach the type specific parsing
                if (buffer.Length > 1 && random.Next(2) == 0)
                {
                    buffer[1] = (byte)(200 + random.Next(8));
                }

                byte[] input = buffer;
                try
                {
                    Parse(client, input, FreshChannel());
                }
                catch (Exception ex)
                {
                    Assert.Fail($"threw {ex.GetType().Name} on [{string.Join(",", buffer)}]");
                }
            }
        }

        [TestMethod]
        public void Bye_FromTheStreamingSource_StopsTheClient()
        {
            using var client = new RTSPClient();
            StoppedReason? reason = null;
            client.Stopped += (s, e) => reason = e.Reason;

            Parse(client, Packet(Bye, ServerSsrc), ChannelStreamingFrom(ServerSsrc));

            Assert.AreEqual(StoppedReason.RtcpBye, reason);
        }

        [TestMethod]
        public void Bye_BeforeAnyMediaHasArrived_StopsTheClient()
        {
            using var client = new RTSPClient();
            StoppedReason? reason = null;
            client.Stopped += (s, e) => reason = e.Reason;

            // we have not seen any RTP yet, so there is nothing to compare the BYE against
            Parse(client, Packet(Bye, ServerSsrc), FreshChannel());

            Assert.AreEqual(StoppedReason.RtcpBye, reason);
        }

        [TestMethod]
        public void Bye_FromAnSsrcWeAreNotStreamingFrom_IsIgnored()
        {
            using var client = new RTSPClient();
            StoppedReason? reason = null;
            client.Stopped += (s, e) => reason = e.Reason;

            // a spoofed BYE - on UDP anyone who can reach the RTCP port could send this
            Parse(client, Packet(Bye, 0xDEADBEEF), ChannelStreamingFrom(ServerSsrc));

            Assert.IsNull(reason);
        }
    }
}
