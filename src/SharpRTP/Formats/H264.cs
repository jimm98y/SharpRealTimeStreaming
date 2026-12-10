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
    /// Sends the access units of an H.264 track (RFC 6184) in packetization mode 1: single NAL units, STAP-A and FU-A.
    /// Built on <see cref="NalUnitPacketizer"/>.
    /// </summary>
    internal sealed class H264Packetizer : NalUnitPacketizer
    {
        public H264Packetizer() : base(H264.HeaderLength) { }

        private protected override int Type(ReadOnlySpan<byte> nal) => H264.Type(nal);

        private protected override bool IsKeyNalUnit(ReadOnlySpan<byte> nal) => H264.IsKeyNalUnit(nal);

        private protected override bool IsSliceOfOneType(ReadOnlySpan<byte> nal) => H264.IsSlice(nal);

        // F set if any NAL unit has it, and the highest NRI among them (RFC 6184 5.7.1)
        private protected override int AggregateSeed => 0;

        private protected override int AggregateOf(int fields, ReadOnlySpan<byte> nal) =>
            ((fields | nal[0]) & 0x80) | Math.Max(fields & 0x60, nal[0] & 0x60);

        private protected override void WriteAggregateHeader(Span<byte> packet, int fields) =>
            packet[0] = (byte)(fields | H264.StapA);

        // F and NRI from the NAL unit, with type FU-A (RFC 6184 5.8)
        private protected override void WriteFragmentHeader(Span<byte> packet, ReadOnlySpan<byte> nal) =>
            packet[0] = (byte)((nal[0] & 0xE0) | H264.FuA);
    }

    /// <summary>
    /// Reassembles the access units from the packets of an H.264 track (RFC 6184): single NAL units, STAP-A and FU-A.
    /// Built on <see cref="NalUnitDepacketizer"/>; the interleaved mode (STAP-B, MTAP, FU-B) and undefined types are refused.
    /// </summary>
    internal sealed class H264Depacketizer : NalUnitDepacketizer
    {
        public H264Depacketizer() : base(H264.HeaderLength, H264.StapA, H264.FuA, false) { }

        private protected override int Type(ReadOnlySpan<byte> payload) => H264.Type(payload);

        // STAP-B 25, MTAP16 26, MTAP24 27, FU-B 29, and the undefined types 0, 30 and 31
        private protected override bool IsRefused(int type) => type == 25 || type == 26 || type == 27 || type == 29 || type == 0 || type >= 30;

        private protected override void WriteNalUnitHeader(Span<byte> nalHeader, ReadOnlySpan<byte> payload, byte fu) =>
            nalHeader[0] = (byte)((payload[0] & 0xE0) | (fu & 0x1F));
    }

    /// <summary>The H.264 NAL unit header (H.264 7.3.1): one byte of F, NRI, and a 5-bit type.</summary>
    internal static class H264
    {
        internal const int HeaderLength = 1;

        /// <summary>The payload type of an aggregate.</summary>
        internal const int StapA = 24;

        /// <summary>The payload type of a fragment.</summary>
        internal const int FuA = 28;

        /// <summary>The type of a NAL unit, or of a payload, from its header.</summary>
        internal static int Type(ReadOnlySpan<byte> nal) => nal[0] & 0x1F;

        /// <summary>Whether a NAL unit is an IDR (5) or an SPS (7).</summary>
        internal static bool IsKeyNalUnit(ReadOnlySpan<byte> nal)
        {
            if (nal.Length < HeaderLength)
                return false;
            int type = Type(nal);
            return type == 5 || type == 7;
        }

        /// <summary>Whether a NAL unit is a coded slice (H.264 7.4.1): types 1 to 5.</summary>
        internal static bool IsSlice(ReadOnlySpan<byte> nal)
        {
            if (nal.Length < HeaderLength)
                return false;
            int type = Type(nal);
            return type >= 1 && type <= 5;
        }
    }
}
