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
using System.Collections.Generic;

namespace SharpRTP
{
    /// <summary>
    /// The temporal units of a track of AV1 sent (the RTP payload format of AV1, v1.0): of the low overhead bitstream
    /// format, each OBU of its size field, as an encoder makes them. Of <see cref="ObuPacketizer"/>: temporal delimiters,
    /// tile lists and padding are not sent; the first packet of a temporal unit of a sequence header has N.
    /// </summary>
    internal sealed class Av1Packetizer : ObuPacketizer
    {
        public override bool IsKeyFrame(ReadOnlySpan<byte> temporalUnit) => Av1.IsKeyFrame(temporalUnit);

        private protected override bool NextObu(ReadOnlySpan<byte> temporalUnit, ref int offset, out int type, out int start, out int payload) =>
            Av1.NextObu(temporalUnit, ref offset, out type, out start, out payload);

        private protected override bool IsSent(int type) => type != Av1.TemporalDelimiter && type != Av1.TileList && type != Av1.Padding;

        private protected override bool StartsSequence(int type) => type == Av1.SequenceHeader;

        // of obu_has_size_field cleared
        private protected override int ElementHeader(ReadOnlySpan<byte> obu, Span<byte> header)
        {
            if (obu.Length == 0)
                return 0;
            int headerLength = Av1.HeaderLength(obu[0]);
            if (obu.Length < headerLength)
                return 0;
            obu.Slice(0, headerLength).CopyTo(header);
            header[0] = (byte)(obu[0] & ~Av1.HasSizeField);
            return headerLength;
        }
    }

    /// <summary>
    /// The temporal units of the packets of a track of AV1 (the RTP payload format of AV1, v1.0), of the low overhead
    /// bitstream format a decoder takes: a temporal delimiter first, then each OBU of its size field. Of <see cref="ObuDepacketizer"/>.
    /// </summary>
    internal sealed class Av1Depacketizer : ObuDepacketizer
    {
        private protected override bool IsTemporalDelimiter(byte first) => Av1.Type(first) == Av1.TemporalDelimiter;

        // its header, of a size field, and its size of 0
        private protected override ReadOnlySpan<byte> TemporalDelimiter => new byte[] { Av1.TemporalDelimiter << 3 | Av1.HasSizeField, 0 };

        private protected override int HeaderLength(byte first) => Av1.HeaderLength(first);

        private protected override bool HasSizeField(byte first) => (first & Av1.HasSizeField) != 0;

        private protected override byte WithSizeField(byte first) => (byte)(first | Av1.HasSizeField);
    }

    /// <summary>
    /// The OBUs of AV1 (AV1 5.3): of a header of a forbidden bit, the type of 4 bits, obu_extension_flag, obu_has_size_field
    /// and a reserved bit, then of the extension a byte of temporal and spatial ids; of the size field, its payload's size of leb128.
    /// </summary>
    public static class Av1
    {
        /// <summary>
        /// The OBUs of a temporal unit of the low overhead bitstream format - a frame of the AV1 depacketizer - each of its
        /// header and size field, added to <paramref name="obus"/> as slices of the temporal unit: nothing copied. An OBU
        /// of no size field is taken to run to the end.
        /// </summary>
        /// <param name="temporalUnit">The temporal unit.</param>
        /// <param name="obus">Where its OBUs are added, in order.</param>
        /// <param name="temporalDelimiter">Whether its temporal delimiter is added too: of false, it is left out.</param>
        public static void Split(ReadOnlyMemory<byte> temporalUnit, ICollection<ReadOnlyMemory<byte>> obus, bool temporalDelimiter = false)
        {
            if (obus == null)
                throw new ArgumentNullException(nameof(obus));
            ReadOnlySpan<byte> span = temporalUnit.Span;
            for (int offset = 0; NextObu(span, ref offset, out int type, out int start, out _);)
            {
                if (temporalDelimiter || type != TemporalDelimiter)
                    obus.Add(temporalUnit.Slice(start, offset - start));
            }
        }

        internal const int SequenceHeader = 1;
        internal const int TemporalDelimiter = 2;
        internal const int TileList = 8;
        internal const int Padding = 15;

        /// <summary>obu_has_size_field, of the header's first byte.</summary>
        internal const int HasSizeField = 0x02;

        /// <summary>The type of an OBU, of the first byte of its header.</summary>
        internal static int Type(byte first) => (first >> 3) & 0x0F;

        /// <summary>The bytes of an OBU's header, of its first byte: of obu_extension_flag, 2.</summary>
        internal static int HeaderLength(byte first) => (first & 0x04) != 0 ? 2 : 1;

        /// <summary>Whether a temporal unit of the low overhead bitstream format has a sequence header: one a decoder could start on.</summary>
        internal static bool IsKeyFrame(ReadOnlySpan<byte> temporalUnit)
        {
            for (int offset = 0; NextObu(temporalUnit, ref offset, out int type, out _, out _);)
            {
                if (type == SequenceHeader)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The OBU at <paramref name="offset"/> of the low overhead bitstream format: its type, where it starts and where
        /// its payload does; the offset moved past it. Of an OBU of no size field, the rest of the data.
        /// </summary>
        internal static bool NextObu(ReadOnlySpan<byte> data, ref int offset, out int type, out int start, out int payload)
        {
            type = 0;
            start = payload = offset;
            if (offset >= data.Length)
                return false;
            byte header = data[offset];
            type = Type(header);
            int i = offset + HeaderLength(header);
            if (i > data.Length)
            {
                offset = data.Length;
                payload = data.Length;
                return true;
            }
            if ((header & HasSizeField) != 0)
            {
                if (!Leb128.Read(data, ref i, out int size) || size > data.Length - i)
                    size = data.Length - Math.Min(i, data.Length);
                payload = i;
                offset = Math.Min(i + size, data.Length);
            }
            else
            {
                payload = i;
                offset = data.Length;
            }
            return true;
        }
    }
}
