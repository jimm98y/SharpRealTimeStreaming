// SharpRTP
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

namespace SharpRTP
{
    /// <summary>
    /// Sends the access units of an H.265 track (RFC 7798): single NAL units, AP and FU, without DONL. Built on
    /// <see cref="NalUnitPacketizer"/>.
    /// </summary>
    internal sealed class H265Packetizer : NalUnitPacketizer
    {
        public H265Packetizer() : base(H265.HeaderLength) { }

        private protected override int Type(ReadOnlySpan<byte> nal) => H265.Type(nal);

        private protected override bool IsKeyNalUnit(ReadOnlySpan<byte> nal) => H265.IsKeyNalUnit(nal);

        private protected override bool IsSliceOfOneType(ReadOnlySpan<byte> nal) => H265.IsSlice(nal);

        // F set if any NAL unit has it, the lowest layer and temporal id among them (RFC 7798 4.4.2): F at bit 16, the layer at 8, the temporal id at 0
        private protected override int AggregateSeed => (63 << 8) | 7;

        private protected override int AggregateOf(int fields, ReadOnlySpan<byte> nal)
        {
            int layer = Math.Min((fields >> 8) & 0x3F, ((nal[0] & 1) << 5) | (nal[1] >> 3));
            int tid = Math.Min(fields & 7, nal[1] & 7);
            return (fields & 0x800000) | ((nal[0] & 0x80) << 16) | (layer << 8) | tid;
        }

        private protected override void WriteAggregateHeader(Span<byte> packet, int fields)
        {
            int layer = (fields >> 8) & 0x3F;
            packet[0] = (byte)(((fields >> 16) & 0x80) | (H265.Ap << 1) | (layer >> 5));
            packet[1] = (byte)(((layer & 0x1F) << 3) | (fields & 7));
        }

        // F, the layer and temporal id from the NAL unit, with type FU (RFC 7798 4.4.3)
        private protected override void WriteFragmentHeader(Span<byte> packet, ReadOnlySpan<byte> nal)
        {
            packet[0] = (byte)((nal[0] & 0x81) | (H265.Fu << 1));
            packet[1] = nal[1];
        }
    }

    /// <summary>
    /// Reassembles the access units from the packets of an H.265 track (RFC 7798): single NAL units, AP and FU, with or
    /// without DONL. Built on <see cref="NalUnitDepacketizer"/>; PACI is refused.
    /// </summary>
    internal sealed class H265Depacketizer : NalUnitDepacketizer
    {
        /// <param name="donl">Whether the payloads carry decoding order numbers (RFC 7798 4.4): true for a format with sprop-max-don-diff or sprop-depack-buf-nalus above 0, as <see cref="NalUnitDepacketizer.HasDonl"/> tells. The payloads are assumed to arrive in decoding order.</param>
        public H265Depacketizer(bool donl = false) : base(H265.HeaderLength, H265.Ap, H265.Fu, donl) { }

        private protected override int Type(ReadOnlySpan<byte> payload) => H265.Type(payload);

        // PACI
        private protected override bool IsRefused(int type) => type == 50;

        private protected override void WriteNalUnitHeader(Span<byte> nalHeader, ReadOnlySpan<byte> payload, byte fu)
        {
            nalHeader[0] = (byte)((payload[0] & 0x81) | ((fu & 0x3F) << 1));
            nalHeader[1] = payload[1];
        }
    }

    /// <summary>The H.265 NAL unit header (H.265 7.3.1.2): two bytes of F, a 6-bit type, the layer id and the temporal id.</summary>
    internal static class H265
    {
        internal const int HeaderLength = 2;

        /// <summary>The payload type of an aggregate.</summary>
        internal const int Ap = 48;

        /// <summary>The payload type of a fragment.</summary>
        internal const int Fu = 49;

        /// <summary>The type of a NAL unit, or of a payload, from its header.</summary>
        internal static int Type(ReadOnlySpan<byte> nal) => (nal[0] >> 1) & 0x3F;

        /// <summary>Whether a NAL unit is an IRAP (16 to 23) or a VPS, SPS or PPS (32 to 34).</summary>
        internal static bool IsKeyNalUnit(ReadOnlySpan<byte> nal)
        {
            if (nal.Length < HeaderLength)
                return false;
            int type = Type(nal);
            return (type >= 16 && type <= 23) || (type >= 32 && type <= 34);
        }

        /// <summary>Whether a NAL unit is a coded slice (H.265 7.4.2.2): types 0 to 31.</summary>
        internal static bool IsSlice(ReadOnlySpan<byte> nal) => nal.Length >= HeaderLength && Type(nal) <= 31;
    }
}
