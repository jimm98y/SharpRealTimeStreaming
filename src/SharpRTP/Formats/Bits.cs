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
    /// <summary>Reads bits from a span, most significant first; past its end, it reads zeros and <see cref="Ok"/> becomes false.</summary>
    internal ref struct BitReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _bit;

        public BitReader(ReadOnlySpan<byte> data, int bit = 0)
        {
            _data = data;
            _bit = bit;
        }

        public bool Ok => _bit <= _data.Length * 8;

        /// <summary>The bits read so far, counted from the start of the span.</summary>
        public int Position => _bit;

        public int Read(int count)
        {
            // from each byte, as many of its bits as are wanted
            int value = 0;
            while (count > 0)
            {
                int at = _bit >> 3, offset = _bit & 7;
                int take = Math.Min(count, 8 - offset);
                int bits = at < _data.Length ? _data[at] : 0;
                value = (value << take) | ((bits >> (8 - offset - take)) & ((1 << take) - 1));
                _bit += take;
                count -= take;
            }
            return value;
        }

        public void Skip(int count) => _bit += count;
    }

    /// <summary>Writes bits to a span, most significant first, clearing each byte when it starts writing to it.</summary>
    internal ref struct BitWriter
    {
        private readonly Span<byte> _data;
        private int _bit;

        public BitWriter(Span<byte> data)
        {
            _data = data;
            _bit = 0;
        }

        /// <summary>The bits written so far.</summary>
        public int Position => _bit;

        /// <summary>The bytes written to so far, including a partly written last byte.</summary>
        public int Bytes => (_bit + 7) >> 3;

        public void Write(int value, int count)
        {
            // to each byte, as many of the bits as it has room for
            while (count > 0)
            {
                int at = _bit >> 3, offset = _bit & 7;
                int take = Math.Min(count, 8 - offset);
                if (offset == 0)
                    _data[at] = 0;
                _data[at] |= (byte)(((value >> (count - take)) & ((1 << take) - 1)) << (8 - offset - take));
                _bit += take;
                count -= take;
            }
        }

        /// <summary>Writes the first <paramref name="count"/> bits of a span.</summary>
        public void Write(ReadOnlySpan<byte> bits, int count)
        {
            if ((_bit & 7) == 0 && (count & 7) == 0)
            {
                bits.Slice(0, count >> 3).CopyTo(_data.Slice(_bit >> 3));
                _bit += count;
                return;
            }
            var reader = new BitReader(bits);
            for (; count >= 8; count -= 8)
                Write(reader.Read(8), 8);
            Write(reader.Read(count), count);
        }
    }
}
