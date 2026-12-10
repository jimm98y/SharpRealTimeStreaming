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
    /// Sends the temporal units of an OBU track (the RTP payload format of AV1, v1.0, <see cref="Av1Packetizer"/>): each
    /// OBU as an OBU element without a size field, as many in a packet as fit, larger ones in fragments; each packet has an
    /// aggregation header, with Z and Y marking a fragmented element and N set on the first packet of a coded video
    /// sequence; the last packet is marked. What is specific to a codec - its OBUs' framing and header, which OBUs are
    /// sent, and which start a sequence - is left to the codec's packetizer. One buffer is reused, so sending allocates nothing.
    /// </summary>
    internal abstract class ObuPacketizer : IRTPPacketizer
    {
        private int _maxPayload;
        private byte[] _packet;
        private int _length;
        // for the temporal unit being sent: whether it starts a coded video sequence, and whether none of its packets was sent yet
        private bool _sequenceStart, _first;

        /// <summary>
        /// Reads the OBU at <paramref name="offset"/> in the codec's temporal unit: its type, where it starts and where its
        /// payload starts, and moves the offset past it. False at the end.
        /// </summary>
        private protected abstract bool NextObu(ReadOnlySpan<byte> temporalUnit, ref int offset, out int type, out int start, out int payload);

        /// <summary>Whether an OBU of the type is sent; those a receiver does not need (temporal delimiters, padding) are not.</summary>
        private protected abstract bool IsSent(int type);

        /// <summary>Whether an OBU of the type starts a coded video sequence, which sets N on the temporal unit's first packet.</summary>
        private protected abstract bool StartsSequence(int type);

        /// <summary>Writes an OBU element's header from the OBU's, without a size field. Returns its length, or 0 if the OBU has no complete header.</summary>
        private protected abstract int ElementHeader(ReadOnlySpan<byte> obu, Span<byte> header);

        /// <summary>Whether a decoder could start on the temporal unit.</summary>
        public abstract bool IsKeyFrame(ReadOnlySpan<byte> temporalUnit);

        /// <summary>Sends a temporal unit, its OBUs in the codec's low overhead bitstream format, at its RTP timestamp.</summary>
        /// <returns>False if the writer failed to send any of its packets.</returns>
        public bool Packetize(ReadOnlySpan<byte> temporalUnit, uint timestamp, IRTPPayloadWriter writer)
        {
            _maxPayload = PacketBuffer.Ensure(ref _packet, writer);
            bool sent = true;
            _sequenceStart = false;
            for (int i = 0; NextObu(temporalUnit, ref i, out int type, out _, out _);)
                _sequenceStart |= StartsSequence(type);

            // the OBUs to send: the last one's packet gets the marker
            int last = -1;
            for (int i = 0; NextObu(temporalUnit, ref i, out int type, out int start, out _);)
                if (IsSent(type))
                    last = start;

            _first = true;
            Begin();
            Span<byte> header = stackalloc byte[4];
            for (int i = 0; NextObu(temporalUnit, ref i, out int type, out int start, out int payload);)
            {
                if (!IsSent(type))
                    continue;
                // the OBU element: its header, without a size field, then its payload
                int headerLength = ElementHeader(temporalUnit.Slice(start, i - start), header);
                if (headerLength == 0)
                    continue; // no complete header: not an OBU
                var data = temporalUnit.Slice(payload, i - payload);
                sent &= Element(header.Slice(0, headerLength), data, timestamp, writer);
                if (start == last)
                    sent &= Flush(timestamp, writer, true, false);
            }
            return sent;
        }

        // starts a new packet: its aggregation header, with N only on the temporal unit's first, Z and Y yet to be set
        private void Begin()
        {
            _packet[0] = (byte)(_first && _sequenceStart ? 0x08 : 0);
            _length = 1;
        }

        // adds an OBU element, its header and its payload: to the packet as it is, or in fragments where it does not fit
        private bool Element(ReadOnlySpan<byte> header, ReadOnlySpan<byte> data, uint timestamp, IRTPPayloadWriter writer)
        {
            bool sent = true;
            int size = header.Length + data.Length;
            int offset = 0; // the bytes of the element sent so far
            while (offset < size)
            {
                int room = _maxPayload - _length;
                int rest = size - offset;
                int count = Leb128.Size(rest) + rest <= room ? rest : room - Leb128.Size(room);
                if (count > 0 && Leb128.Size(count) + count > room)
                    count--;
                if (count <= 0)
                {
                    // no room left here: move on to the next packet
                    sent &= Flush(timestamp, writer, false, false);
                    Begin();
                    continue;
                }
                _length += Leb128.Write(_packet.AsSpan(_length), count);
                // the header's remaining bytes first, then the data's
                int fromHeader = Math.Max(0, Math.Min(count, header.Length - offset));
                if (fromHeader > 0)
                    header.Slice(offset, fromHeader).CopyTo(_packet.AsSpan(_length));
                if (count > fromHeader)
                    data.Slice(offset + fromHeader - header.Length, count - fromHeader).CopyTo(_packet.AsSpan(_length + fromHeader));
                _length += count;
                offset += count;
                if (offset < size)
                {
                    // Y: the element continues in the next packet, which has Z set
                    sent &= Flush(timestamp, writer, false, true);
                    Begin();
                    _packet[0] |= 0x80;
                }
            }
            return sent;
        }

        private bool Flush(uint timestamp, IRTPPayloadWriter writer, bool marker, bool fragmented)
        {
            if (_length <= 1)
                return true;
            if (fragmented)
                _packet[0] |= 0x40;
            _first = false;
            bool sent = writer.Write(_packet.AsSpan(0, _length), timestamp, marker);
            _length = 1;
            return sent;
        }
    }

    /// <summary>
    /// Reassembles the temporal units from the packets of an OBU track (the RTP payload format of AV1, v1.0, <see cref="Av1Depacketizer"/>),
    /// in the low overhead bitstream format a decoder accepts: a temporal delimiter first, then each OBU with its size field
    /// after its header. A temporal unit with a lost packet - a gap in sequence numbers, a missed marker, a fragment without
    /// its start - is dropped whole. What is specific to a codec - its OBU header, its size field flag and its temporal
    /// delimiter - is left to the codec's depacketizer.
    /// </summary>
    internal abstract class ObuDepacketizer : IFrameDepacketizer
    {
        private readonly AccessUnitBuffer _unit = new AccessUnitBuffer();
        // an OBU element in fragments, assembled in the temporal unit itself: where it starts, or -1 if no fragment is pending;
        // and whether the temporal delimiter before it was written because of it
        private int _elementAt = -1;
        private bool _elementDelimited;

        /// <summary>Whether an OBU, judged from the first byte of its header, is a temporal delimiter: these are not sent in the RTP payload, so this class writes them.</summary>
        private protected abstract bool IsTemporalDelimiter(byte first);

        /// <summary>The complete temporal delimiter a temporal unit starts with: its header and its size field.</summary>
        private protected abstract ReadOnlySpan<byte> TemporalDelimiter { get; }

        /// <summary>The length in bytes of an OBU's header, from its first byte.</summary>
        private protected abstract int HeaderLength(byte first);

        /// <summary>Whether an OBU, judged from the first byte of its header, has a size field after it.</summary>
        private protected abstract bool HasSizeField(byte first);

        /// <summary>The first byte of an OBU's header, with the size field flag set.</summary>
        private protected abstract byte WithSizeField(byte first);

        /// <summary>The last completed temporal unit, in its first <see cref="Length"/> bytes; reused for the next.</summary>
        public byte[] Buffer => _unit.Buffer;

        /// <summary>The length in bytes of the temporal unit in <see cref="Buffer"/>.</summary>
        public int Length => _unit.Length;

        /// <summary>The temporal units, or frames, dropped so far.</summary>
        public int Dropped => _unit.Dropped;

        /// <summary>Adds a packet's payload, with its sequence number, timestamp and marker.</summary>
        public AccessUnitState Add(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker)
        {
            var state = _unit.Begin(sequenceNumber, timestamp, out bool begun);
            if (begun)
                _elementAt = -1;
            if (payload.Length > 1)
            {
                byte aggregation = payload[0];
                bool z = (aggregation & 0x80) != 0, y = (aggregation & 0x40) != 0;
                int w = (aggregation >> 4) & 3;
                if (!z && _elementAt >= 0)
                {
                    // the end of a fragmented element was lost
                    _unit.Broken = true;
                    _elementAt = -1;
                }
                for (int i = 1, element = 0; i < payload.Length; element++)
                {
                    int size;
                    if (w != 0 && element == w - 1)
                    {
                        size = payload.Length - i;
                    }
                    else if (!Leb128.Read(payload, ref i, out size) || size > payload.Length - i)
                    {
                        _unit.Broken = true;
                        _elementAt = -1;
                        break;
                    }
                    var data = payload.Slice(i, size);
                    i += size;
                    bool continued = z && element == 0;
                    bool goesOn = y && i == payload.Length;
                    if (continued && _elementAt < 0)
                    {
                        // a fragment whose start is missing: dropped
                        _unit.Broken = true;
                        continue;
                    }
                    if (continued || goesOn)
                    {
                        if (!continued)
                        {
                            // an element's first fragment: if it is the temporal unit's first element, the temporal delimiter goes before it
                            _elementDelimited = _unit.Length == 0;
                            if (_elementDelimited)
                                Delimiter();
                            _elementAt = _unit.Length;
                        }
                        _unit.Append(data);
                        if (goesOn)
                            continue;
                        int at = _elementAt;
                        _elementAt = -1;
                        Close(at);
                        continue;
                    }
                    Append(data);
                }
            }
            if (marker && _elementAt >= 0)
            {
                // the last packet, but a fragmented element was still to continue
                _unit.Broken = true;
                _elementAt = -1;
            }
            return _unit.End(state, marker);
        }

        // appends a complete OBU element with its size field, after a temporal delimiter at the temporal unit's start
        private void Append(ReadOnlySpan<byte> element)
        {
            if (element.Length == 0)
                return;
            if (IsTemporalDelimiter(element[0]))
                return;
            if (_unit.Length == 0)
                Delimiter();
            if (HasSizeField(element[0]))
            {
                // it already has a size field
                _unit.Append(element);
                return;
            }
            int headerLength = HeaderLength(element[0]);
            if (element.Length < headerLength)
            {
                _unit.Broken = true;
                return;
            }
            int payload = element.Length - headerLength;
            var span = _unit.Reserve(headerLength + Leb128.Size(payload) + payload);
            element.Slice(0, headerLength).CopyTo(span);
            span[0] = WithSizeField(element[0]);
            int size = Leb128.Write(span.Slice(headerLength), payload);
            element.Slice(headerLength).CopyTo(span.Slice(headerLength + size));
        }

        private void Delimiter() => TemporalDelimiter.CopyTo(_unit.Reserve(TemporalDelimiter.Length));

        // completes an OBU element assembled from fragments in the temporal unit, starting at at: as in Append, its size field
        // is inserted after its header, and its payload moved along to make room
        private void Close(int at)
        {
            if (_unit.Broken || at > _unit.Length)
                return; // dropped anyway
            int length = _unit.Length - at;
            if (length == 0)
                return;
            byte first = _unit.Buffer[at];
            if (IsTemporalDelimiter(first))
            {
                _unit.Length = _elementDelimited ? at - TemporalDelimiter.Length : at;
                return;
            }
            if (HasSizeField(first))
                return; // it already has a size field
            int headerLength = HeaderLength(first);
            if (length < headerLength)
            {
                _unit.Broken = true;
                return;
            }
            int payload = length - headerLength;
            int size = Leb128.Size(payload);
            _unit.Reserve(size);
            if (_unit.Broken)
                return;
            var buffer = _unit.Buffer.AsSpan();
            buffer.Slice(at + headerLength, payload).CopyTo(buffer.Slice(at + headerLength + size));
            buffer[at] = WithSizeField(first);
            Leb128.Write(buffer.Slice(at + headerLength), payload);
        }
    }

    /// <summary>Unsigned leb128 integers (AV1 4.10.5): seven bits per byte, least significant first.</summary>
    internal static class Leb128
    {
        /// <summary>Reads a value of at most 8 bytes at the offset and moves the offset past it. False if there is no complete value.</summary>
        internal static bool Read(ReadOnlySpan<byte> data, ref int offset, out int value)
        {
            long v = 0;
            for (int i = 0; i < 8 && offset < data.Length; i++)
            {
                byte b = data[offset++];
                v |= (long)(b & 0x7F) << (i * 7);
                if ((b & 0x80) == 0)
                {
                    value = v > int.MaxValue ? int.MaxValue : (int)v;
                    return true;
                }
            }
            value = 0;
            return false;
        }

        /// <summary>The number of bytes a value takes when written.</summary>
        internal static int Size(int value)
        {
            int size = 1;
            while ((value >>= 7) != 0)
                size++;
            return size;
        }

        /// <summary>Writes a value at the start of the span in as few bytes as possible; returns their count.</summary>
        internal static int Write(Span<byte> span, int value)
        {
            int i = 0;
            do
            {
                byte b = (byte)(value & 0x7F);
                value >>= 7;
                span[i++] = value != 0 ? (byte)(b | 0x80) : b;
            }
            while (value != 0);
            return i;
        }
    }
}
