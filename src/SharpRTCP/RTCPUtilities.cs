// SharpRTCP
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
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace SharpRTCP
{
    /// <summary>
    /// Reads and writes RTCP (RFC 3550 6). For each packet type, <c>Write…</c> writes the packet into a buffer and returns its
    /// length, <c>Create…</c> returns it in a new array, and <c>Get…Length</c> gives its length; <c>TryRead…</c> reads one
    /// packet, and <c>Read…</c> reads all such packets in a compound packet. Covers sender and receiver reports and their
    /// report blocks, CNAME source descriptions, Picture Loss Indications (RFC 4585 6.3.1) and goodbyes, and tells RTCP apart
    /// from the RTP it is multiplexed with (RFC 5761).
    /// </summary>
    public static class RTCPUtilities
    {
        /// <summary>The version of RTP and RTCP.</summary>
        public const int Version = 2;

        /// <summary>Version, padding, count, type, length - and the sender's SSRC.</summary>
        public const int HeaderLength = 8;

        /// <summary>One report block, as RFC 3550 section 6.4.1 lays it out.</summary>
        public const int ReportBlockLength = 24;

        /// <summary>The maximum number of report blocks in a report: the count field is 5 bits wide.</summary>
        public const int MaxReportBlocks = 31;

        /// <summary>The length of a Picture Loss Indication.</summary>
        public const int PictureLossIndicationLength = 12;

        /// <summary>The length of a goodbye for one source, with no reason given.</summary>
        public const int GoodbyeLength = 8;

        // a sender report's header followed by its sender information: the NTP and RTP timestamps and the packet and octet counts
        private const int SenderInformationEnd = 28;

        private const int SDESItemCNAME = 1;
        private const int PsfbFormatPictureLossIndication = 1;

        #region Packets

        /// <summary>
        /// Writes the header of an RTCP packet: version 2, the count (of report blocks, chunks or sources, or a feedback
        /// packet's format), the type, the length in 32 bit words minus one, and the sender's SSRC.
        /// </summary>
        public static void WriteHeader(Span<byte> packet, int count, int packetType, int length, uint ssrc, bool hasPadding = false)
        {
            packet[0] = (byte)((Version << 6) + ((hasPadding ? 1 : 0) << 5) + count);
            packet[1] = (byte)packetType;
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(2), (ushort)length);
            BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(4), ssrc);
        }

        /// <summary>
        /// Whether a datagram whose first byte is in RTP's range (RFC 7983: 128 to 191) is RTCP: it is if the second byte is an
        /// RTCP packet type, 192 to 223, a range that RTP payload types multiplexed with RTCP leave free (RFC 5761 4).
        /// </summary>
        public static bool IsRTCP(ReadOnlySpan<byte> datagram)
            => datagram.Length >= HeaderLength && (datagram[0] & 0xC0) == 0x80 && datagram[1] >= 192 && datagram[1] <= 223;

        /// <summary>
        /// The offset and length of each packet in a compound packet (RFC 3550 6.1), where each packet states its own length.
        /// Packets after one that is not well formed - another version, or running past the end - are left out.
        /// </summary>
        public static List<(int Offset, int Length)> SplitCompoundPacket(ReadOnlySpan<byte> compound)
        {
            var packets = new List<(int, int)>();
            for (int at = 0, length; (length = GetPacketLength(compound, at)) > 0; at += length)
            {
                packets.Add((at, length));
            }
            return packets;
        }

        /// <summary>
        /// The length of the packet at an offset in a compound packet, read as <see cref="SplitCompoundPacket"/> reads it but
        /// without allocating a list: 0 at the end, or if the packet is not well formed.
        /// </summary>
        public static int GetPacketLength(ReadOnlySpan<byte> compound, int offset)
        {
            if (offset < 0 || offset + 4 > compound.Length || (compound[offset] >> 6) != Version)
            {
                return 0;
            }

            int length = (BinaryPrimitives.ReadUInt16BigEndian(compound.Slice(offset + 2)) + 1) * 4;
            return offset + length > compound.Length ? 0 : length;
        }

        /// <summary>Joins packets end to end into a compound packet.</summary>
        public static byte[] CreateCompoundPacket(params byte[][] packets)
        {
            int length = 0;
            foreach (byte[] packet in packets)
            {
                length += packet.Length;
            }

            byte[] compound = new byte[length];
            int at = 0;
            foreach (byte[] packet in packets)
            {
                Buffer.BlockCopy(packet, 0, compound, at, packet.Length);
                at += packet.Length;
            }
            return compound;
        }

        #endregion // Packets

        #region Report blocks

        /// <summary>Reads a report block (RFC 3550 6.4.1) of <see cref="ReportBlockLength"/> bytes.</summary>
        public static ReportBlock ReadReportBlock(ReadOnlySpan<byte> block)
        {
            // twenty four bits, signed: a receiver that received duplicates reports a negative loss
            int cumulative = (block[5] << 16) | (block[6] << 8) | block[7];
            if (cumulative >= 0x800000)
            {
                cumulative -= 0x1000000;
            }

            return new ReportBlock
            {
                HasData = true,
                SSRC = BinaryPrimitives.ReadUInt32BigEndian(block),
                FractionLost = block[4],
                CumulativeLost = cumulative,
                ExtendedHighestSequence = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(8)),
                Jitter = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(12)),
                LastSenderReport = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(16)),
                DelaySinceLastSenderReport = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(20)),
            };
        }

        /// <summary>Writes a report block (RFC 3550 6.4.1) about its source.</summary>
        /// <returns><see cref="ReportBlockLength"/>.</returns>
        public static int WriteReportBlock(Span<byte> block, ReportBlock report)
        {
            // twenty four bits, signed, so a receiver that received duplicates can report a negative loss
            int lost = report.CumulativeLost;
            lost = lost > 0x7FFFFF ? 0x7FFFFF : lost < -0x800000 ? -0x800000 : lost;

            BinaryPrimitives.WriteUInt32BigEndian(block, report.SSRC);
            block[4] = report.FractionLost;
            block[5] = (byte)((lost >> 16) & 0xFF);
            block[6] = (byte)((lost >> 8) & 0xFF);
            block[7] = (byte)(lost & 0xFF);
            BinaryPrimitives.WriteUInt32BigEndian(block.Slice(8), report.ExtendedHighestSequence);
            BinaryPrimitives.WriteUInt32BigEndian(block.Slice(12), report.Jitter);
            BinaryPrimitives.WriteUInt32BigEndian(block.Slice(16), report.LastSenderReport);
            BinaryPrimitives.WriteUInt32BigEndian(block.Slice(20), report.DelaySinceLastSenderReport);
            return ReportBlockLength;
        }

        // reads a report's blocks: as many as its count says, as long as they fit in the packet
        private static void ReadReportBlocks(ReadOnlySpan<byte> packet, int at, List<ReportBlock> blocks)
        {
            int count = packet[0] & 0x1F;
            for (int i = 0; i < count && at + ReportBlockLength <= packet.Length; i++)
            {
                blocks.Add(ReadReportBlock(packet.Slice(at, ReportBlockLength)));
                at += ReportBlockLength;
            }
        }

        // writes the report blocks after the preceding fields: at most MaxReportBlocks of them
        private static int WriteReportBlocks(Span<byte> packet, int at, IReadOnlyList<ReportBlock> blocks, int count)
        {
            for (int i = 0; i < count; i++)
            {
                at += WriteReportBlock(packet.Slice(at, ReportBlockLength), blocks[i]);
            }
            return at;
        }

        private static int BlockCount(IReadOnlyList<ReportBlock> blocks) => Math.Min(blocks?.Count ?? 0, MaxReportBlocks);

        /// <summary>
        /// The report blocks from the receiver and sender reports in a compound packet, each with the SSRC of its reporter:
        /// what a sender reads to learn how its streams are arriving, whichever kind of report the receiver used.
        /// </summary>
        public static List<(uint Reporter, ReportBlock Block)> ReadReportBlocks(ReadOnlySpan<byte> compound)
        {
            var blocks = new List<(uint, ReportBlock)>();
            ReadReportBlocks(compound, blocks);
            return blocks;
        }

        /// <summary>
        /// <see cref="ReadReportBlocks(ReadOnlySpan{byte})"/> into a list, which is cleared first. Allocates nothing if the
        /// list already has enough capacity.
        /// </summary>
        public static void ReadReportBlocks(ReadOnlySpan<byte> compound, List<(uint Reporter, ReportBlock Block)> blocks)
        {
            blocks.Clear();
            for (int at = 0, length; (length = GetPacketLength(compound, at)) > 0; at += length)
            {
                var packet = compound.Slice(at, length);
                int first = packet[1] == PacketType.ReceiverReport && packet.Length >= HeaderLength ? HeaderLength
                    : packet[1] == PacketType.SenderReport && packet.Length >= SenderInformationEnd ? SenderInformationEnd
                    : 0;
                if (first == 0)
                {
                    continue;
                }

                uint reporter = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4));
                int count = packet[0] & 0x1F;
                for (int i = 0, block = first; i < count && block + ReportBlockLength <= packet.Length; i++, block += ReportBlockLength)
                {
                    blocks.Add((reporter, ReadReportBlock(packet.Slice(block, ReportBlockLength))));
                }
            }
        }

        #endregion // Report blocks

        #region Sender reports

        /// <summary>The length of a sender report (RFC 3550 6.4.1) with the given number of report blocks.</summary>
        public static int GetSenderReportLength(int blockCount) => SenderInformationEnd + ReportBlockLength * Math.Min(blockCount, MaxReportBlocks);

        /// <summary>Writes a sender report (RFC 3550 6.4.1): its header, its sender information, and one block per report.</summary>
        /// <returns>Its length: <see cref="GetSenderReportLength"/> for its number of blocks.</returns>
        public static int WriteSenderReport(Span<byte> packet, SenderReport report)
        {
            int count = BlockCount(report.Reports);
            int length = GetSenderReportLength(count);
            WriteHeader(packet, count, PacketType.SenderReport, length / 4 - 1, report.SSRC);
            BinaryPrimitives.WriteUInt64BigEndian(packet.Slice(8), report.NTPTimestamp);
            BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(16), report.RTPTimestamp);
            BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(20), report.PacketCount);
            BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(24), report.OctetCount);
            return WriteReportBlocks(packet, SenderInformationEnd, report.Reports, count);
        }

        /// <summary>A sender report (RFC 3550 6.4.1), in a new array.</summary>
        public static byte[] CreateSenderReport(SenderReport report)
        {
            byte[] packet = new byte[GetSenderReportLength(BlockCount(report.Reports))];
            WriteSenderReport(packet, report);
            return packet;
        }

        /// <summary>Reads a sender report and its report blocks from one RTCP packet; false for another type, or a packet too short.</summary>
        public static bool TryReadSenderReport(ReadOnlySpan<byte> packet, out SenderReport report)
        {
            report = null;
            if (packet.Length < SenderInformationEnd || packet[1] != PacketType.SenderReport)
            {
                return false;
            }

            report = new SenderReport();
            ReadSenderReport(packet, report);
            return true;
        }

        /// <summary>
        /// Reads a sender report and its report blocks from one RTCP packet into <paramref name="report"/>, which the caller
        /// keeps: allocates nothing once its list of blocks has grown. False for another type, or a packet too short, leaving
        /// the report unchanged.
        /// </summary>
        public static bool TryReadSenderReport(ReadOnlySpan<byte> packet, SenderReport report)
        {
            if (report == null)
            {
                throw new ArgumentNullException(nameof(report));
            }
            if (packet.Length < SenderInformationEnd || packet[1] != PacketType.SenderReport)
            {
                return false;
            }

            ReadSenderReport(packet, report);
            return true;
        }

        // reads a sender report from a packet already checked for type and length into an existing report, overwriting its contents
        private static void ReadSenderReport(ReadOnlySpan<byte> packet, SenderReport report)
        {
            report.SSRC = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4));
            report.NTPTimestamp = BinaryPrimitives.ReadUInt64BigEndian(packet.Slice(8));
            report.RTPTimestamp = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(16));
            report.PacketCount = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(20));
            report.OctetCount = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(24));
            report.Reports.Clear();
            ReadReportBlocks(packet, SenderInformationEnd, report.Reports);
        }

        /// <summary>The sender reports in a compound packet.</summary>
        public static List<SenderReport> ReadSenderReports(ReadOnlySpan<byte> compound)
        {
            var reports = new List<SenderReport>();
            ReadSenderReports(compound, reports);
            return reports;
        }

        /// <summary>
        /// <see cref="ReadSenderReports(ReadOnlySpan{byte})"/> into a list, overwriting the reports already in it and removing
        /// any left over. Allocates nothing if the list already holds as many reports as the packet has.
        /// </summary>
        public static void ReadSenderReports(ReadOnlySpan<byte> compound, List<SenderReport> reports)
        {
            int count = 0;
            for (int at = 0, length; (length = GetPacketLength(compound, at)) > 0; at += length)
            {
                var packet = compound.Slice(at, length);
                if (packet.Length < SenderInformationEnd || packet[1] != PacketType.SenderReport)
                {
                    continue;
                }

                if (count == reports.Count)
                {
                    reports.Add(new SenderReport());
                }
                ReadSenderReport(packet, reports[count++]);
            }
            reports.RemoveRange(count, reports.Count - count);
        }

        #endregion // Sender reports

        #region Receiver reports

        /// <summary>The length of a receiver report (RFC 3550 6.4.2) with the given number of report blocks.</summary>
        public static int GetReceiverReportLength(int blockCount) => HeaderLength + ReportBlockLength * Math.Min(blockCount, MaxReportBlocks);

        /// <summary>
        /// Writes a receiver report (RFC 3550 6.4.2): its header, and one block per report. With no blocks - nothing has
        /// arrived to report on - it is still sent, because it also tells the sender the receiver is still there.
        /// </summary>
        /// <returns>Its length: <see cref="GetReceiverReportLength"/> for its number of blocks.</returns>
        public static int WriteReceiverReport(Span<byte> packet, ReceiverReport report)
        {
            int count = BlockCount(report.Reports);
            WriteHeader(packet, count, PacketType.ReceiverReport, GetReceiverReportLength(count) / 4 - 1, report.SSRC);
            return WriteReportBlocks(packet, HeaderLength, report.Reports, count);
        }

        /// <summary>A receiver report (RFC 3550 6.4.2), in a new array.</summary>
        public static byte[] CreateReceiverReport(ReceiverReport report)
        {
            byte[] packet = new byte[GetReceiverReportLength(BlockCount(report.Reports))];
            WriteReceiverReport(packet, report);
            return packet;
        }

        /// <summary>Reads a receiver report and its report blocks from one RTCP packet; false for another type, or a packet too short.</summary>
        public static bool TryReadReceiverReport(ReadOnlySpan<byte> packet, out ReceiverReport report)
        {
            report = null;
            if (packet.Length < HeaderLength || packet[1] != PacketType.ReceiverReport)
            {
                return false;
            }

            report = new ReceiverReport { SSRC = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4)) };
            ReadReportBlocks(packet, HeaderLength, report.Reports);
            return true;
        }

        /// <summary>The receiver reports in a compound packet.</summary>
        public static List<ReceiverReport> ReadReceiverReports(ReadOnlySpan<byte> compound)
        {
            var reports = new List<ReceiverReport>();
            foreach (var (offset, length) in SplitCompoundPacket(compound))
            {
                if (TryReadReceiverReport(compound.Slice(offset, length), out ReceiverReport report))
                {
                    reports.Add(report);
                }
            }
            return reports;
        }

        #endregion // Receiver reports

        #region Source descriptions

        /// <summary>The length of a source description carrying the CNAME of one source.</summary>
        public static int GetSourceDescriptionLength(string cname)
        {
            int nameLength = Math.Min(Encoding.UTF8.GetByteCount(cname ?? ""), 255);

            // its header, the item's type and length, the name, and the null that ends the items, padded to 32 bits
            return (HeaderLength + 2 + nameLength + 1 + 3) & ~3;
        }

        /// <summary>
        /// Writes a source description carrying the CNAME of a source (RFC 3550 6.5.1), which every compound RTCP packet
        /// carries (RFC 3550 6.1). The chunk's items end with a null and are padded to 32 bits.
        /// </summary>
        /// <returns>Its length: <see cref="GetSourceDescriptionLength"/>.</returns>
        public static int WriteSourceDescription(Span<byte> packet, uint ssrc, string cname)
        {
            int length = GetSourceDescriptionLength(cname);

            packet.Slice(0, length).Clear();
            WriteHeader(packet, 1, PacketType.SourceDescription, length / 4 - 1, ssrc);
            packet[8] = SDESItemCNAME;
#if NET8_0_OR_GREATER
            // encodes the name in place without an array, when it fits whole, as a CNAME does
            int byteCount = Encoding.UTF8.GetByteCount(cname ?? "");
            if (byteCount <= 255)
            {
                packet[9] = (byte)byteCount;
                Encoding.UTF8.GetBytes((cname ?? "").AsSpan(), packet.Slice(10, byteCount));
                return length;
            }
#endif
            byte[] name = Encoding.UTF8.GetBytes(cname ?? "");
            int nameLength = Math.Min(name.Length, 255);
            packet[9] = (byte)nameLength;
            name.AsSpan(0, nameLength).CopyTo(packet.Slice(10));
            return length;
        }

        /// <summary>A source description carrying the CNAME of a source, in a new array.</summary>
        public static byte[] CreateSourceDescription(uint ssrc, string cname)
        {
            byte[] packet = new byte[GetSourceDescriptionLength(cname)];
            WriteSourceDescription(packet, ssrc, cname);
            return packet;
        }

        #endregion // Source descriptions

        #region Feedback and goodbye

        /// <summary>Writes a Picture Loss Indication (RFC 4585 6.3.1), which asks the sender of a source for a key frame.</summary>
        /// <returns><see cref="PictureLossIndicationLength"/>.</returns>
        public static int WritePictureLossIndication(Span<byte> packet, uint ssrc, uint mediaSSRC)
        {
            // the format goes in the field that holds a report's count, and there is no feedback control information
            WriteHeader(packet, PsfbFormatPictureLossIndication, PacketType.PayloadFeedback, PictureLossIndicationLength / 4 - 1, ssrc);
            BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(8), mediaSSRC);
            return PictureLossIndicationLength;
        }

        /// <summary>A Picture Loss Indication, in a new array.</summary>
        public static byte[] CreatePictureLossIndication(uint ssrc, uint mediaSSRC)
        {
            byte[] packet = new byte[PictureLossIndicationLength];
            WritePictureLossIndication(packet, ssrc, mediaSSRC);
            return packet;
        }

        /// <summary>Writes a goodbye (RFC 3550 6.6) for one source, saying it is leaving.</summary>
        /// <returns><see cref="GoodbyeLength"/>.</returns>
        public static int WriteGoodbye(Span<byte> packet, uint ssrc)
        {
            WriteHeader(packet, 1, PacketType.Goodbye, GoodbyeLength / 4 - 1, ssrc);
            return GoodbyeLength;
        }

        /// <summary>A goodbye for one source, in a new array.</summary>
        public static byte[] CreateGoodbye(uint ssrc)
        {
            byte[] packet = new byte[GoodbyeLength];
            WriteGoodbye(packet, ssrc);
            return packet;
        }

        #endregion // Feedback and goodbye
    }
}
