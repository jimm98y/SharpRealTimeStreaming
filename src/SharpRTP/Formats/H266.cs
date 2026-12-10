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
    /// Sends the access units of an H.266 track (RFC 9328): single NAL units, AP and FU, without DONL; P is set on the last
    /// fragment of an access unit's last NAL unit. Built on <see cref="NalUnitPacketizer"/>.
    /// </summary>
    internal sealed class H266Packetizer : NalUnitPacketizer
    {
        public H266Packetizer() : base(H266.HeaderLength) { }

        private protected override int Type(ReadOnlySpan<byte> nal) => H266.Type(nal);

        private protected override bool IsKeyNalUnit(ReadOnlySpan<byte> nal) => H266.IsKeyNalUnit(nal);

        // in H.266, a picture's slices may have mixed types: a random access slice may follow one that is not
        private protected override bool IsSliceOfOneType(ReadOnlySpan<byte> nal) => false;

        // F set if any NAL unit has it, the lowest layer and temporal id among them (RFC 9328 4.3.2): F at bit 16, the layer at 8, the temporal id at 0
        private protected override int AggregateSeed => (63 << 8) | 7;

        private protected override int AggregateOf(int fields, ReadOnlySpan<byte> nal)
        {
            int layer = Math.Min((fields >> 8) & 0x3F, nal[0] & 0x3F);
            int tid = Math.Min(fields & 7, nal[1] & 7);
            return (fields & 0x800000) | ((nal[0] & 0x80) << 16) | (layer << 8) | tid;
        }

        private protected override void WriteAggregateHeader(Span<byte> packet, int fields)
        {
            packet[0] = (byte)(((fields >> 16) & 0x80) | ((fields >> 8) & 0x3F));
            packet[1] = (byte)((H266.Ap << 3) | (fields & 7));
        }

        // F, Z and the layer from the NAL unit, then type FU and the NAL unit's temporal id (RFC 9328 4.3.3)
        private protected override void WriteFragmentHeader(Span<byte> packet, ReadOnlySpan<byte> nal)
        {
            packet[0] = nal[0];
            packet[1] = (byte)((H266.Fu << 3) | (nal[1] & 7));
        }

        // P
        private protected override int LastOfAccessUnit => 0x20;
    }

    /// <summary>
    /// Reassembles the access units from the packets of an H.266 track (RFC 9328): single NAL units, AP and FU, with or
    /// without DONL. Built on <see cref="NalUnitDepacketizer"/>.
    /// </summary>
    internal sealed class H266Depacketizer : NalUnitDepacketizer
    {
        /// <param name="donl">Whether the payloads carry decoding order numbers (RFC 9328 4.3): true for a format with sprop-max-don-diff or sprop-depack-buf-nalus above 0, as <see cref="NalUnitDepacketizer.HasDonl"/> tells. The payloads are assumed to arrive in decoding order.</param>
        public H266Depacketizer(bool donl = false) : base(H266.HeaderLength, H266.Ap, H266.Fu, donl) { }

        private protected override int Type(ReadOnlySpan<byte> payload) => H266.Type(payload);

        private protected override bool IsRefused(int type) => false;

        private protected override void WriteNalUnitHeader(Span<byte> nalHeader, ReadOnlySpan<byte> payload, byte fu)
        {
            nalHeader[0] = payload[0];
            nalHeader[1] = (byte)(((fu & 0x1F) << 3) | (payload[1] & 7));
        }
    }

    /// <summary>The H.266 NAL unit header (H.266 7.3.1.2): two bytes of F, Z, the layer id, a 5-bit type and the temporal id.</summary>
    internal static class H266
    {
        internal const int HeaderLength = 2;

        /// <summary>The payload type of an aggregate.</summary>
        internal const int Ap = 28;

        /// <summary>The payload type of a fragment.</summary>
        internal const int Fu = 29;

        /// <summary>The type of a NAL unit, or of a payload, from its header.</summary>
        internal static int Type(ReadOnlySpan<byte> nal) => nal[1] >> 3;

        /// <summary>Whether a NAL unit is an IRAP (7 to 10) or a parameter set (12 to 16).</summary>
        internal static bool IsKeyNalUnit(ReadOnlySpan<byte> nal)
        {
            if (nal.Length < HeaderLength)
                return false;
            int type = Type(nal);
            return (type >= 7 && type <= 10) || (type >= 12 && type <= 16);
        }
    }
}
