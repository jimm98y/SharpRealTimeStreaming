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
    /// The fields of the AU headers of a format of mpeg4-generic (RFC 3640 4.1), of its fmtp: of none of sizeLength,
    /// those of mode AAC-hbr - 13 bits of size, 3 of index - or of AAC-lbr - 6 and 2.
    /// </summary>
    internal readonly struct AuHeaderFields
    {
        public readonly int SizeLength, IndexLength, IndexDeltaLength, CtsDeltaLength, DtsDeltaLength, StreamStateIndication, AuxiliaryDataSizeLength;
        public readonly bool RandomAccessIndication;
        /// <summary>The duration of an access unit in the clock of RTP timestamps: of AAC, 1024 samples, of constantDuration another.</summary>
        public readonly int Duration;
        /// <summary>Of a format of no AU headers, the size of every access unit.</summary>
        public readonly int ConstantSize;

        public AuHeaderFields(RTPPayloadFormat format)
        {
            bool lbr = format.Parameters.TryGetValue("mode", out var mode) && string.Equals(mode, "AAC-lbr", StringComparison.OrdinalIgnoreCase);
            bool aac = lbr || string.Equals(mode, "AAC-hbr", StringComparison.OrdinalIgnoreCase);
            SizeLength = format.GetInt("sizeLength", aac ? (lbr ? 6 : 13) : 0);
            IndexLength = format.GetInt("indexLength", aac ? (lbr ? 2 : 3) : 0);
            IndexDeltaLength = format.GetInt("indexDeltaLength", aac ? (lbr ? 2 : 3) : 0);
            CtsDeltaLength = format.GetInt("CTSDeltaLength", 0);
            DtsDeltaLength = format.GetInt("DTSDeltaLength", 0);
            RandomAccessIndication = format.GetInt("randomAccessIndication", 0) != 0;
            StreamStateIndication = format.GetInt("streamStateIndication", 0);
            AuxiliaryDataSizeLength = format.GetInt("auxiliaryDataSizeLength", 0);
            Duration = format.GetInt("constantDuration", 1024);
            ConstantSize = format.GetInt("constantSize", 0);
            _firstBits = SizeLength + IndexLength + (CtsDeltaLength > 0 ? 1 : 0) + (DtsDeltaLength > 0 ? 1 : 0) + (RandomAccessIndication ? 1 : 0) + StreamStateIndication;
            // of the CTS and DTS, their flags of 0 alone: no delta written (RFC 3640 3.2.1.1)
            _otherBits = SizeLength + IndexDeltaLength + (CtsDeltaLength > 0 ? 1 : 0) + (DtsDeltaLength > 0 ? 1 : 0) + (RandomAccessIndication ? 1 : 0) + StreamStateIndication;
            bool plain = SizeLength > 0 && IndexLength == IndexDeltaLength && CtsDeltaLength == 0 && DtsDeltaLength == 0 && !RandomAccessIndication && StreamStateIndication == 0;
            _alignedBytes = plain && (_firstBits & 7) == 0 && _firstBits >= 8 && _firstBits <= 32 ? _firstBits >> 3 : 0;
        }

        /// <summary>Whether the packets have an AU header section.</summary>
        public bool HasHeaders => SizeLength + IndexLength + IndexDeltaLength + CtsDeltaLength + DtsDeltaLength + StreamStateIndication > 0 || RandomAccessIndication;

        /// <summary>The bits of an AU header, the first of a packet's or another's.</summary>
        public int HeaderBits(bool first) => first ? _firstBits : _otherBits;

        /// <summary>
        /// Of AU headers of a size and an index alone, the index's bits the same of the first and the others, of 1 to 4
        /// bytes - AAC-hbr's of 2 - their bytes; of others, 0.
        /// </summary>
        public int AlignedHeaderBytes => _alignedBytes;

        private readonly int _firstBits, _otherBits, _alignedBytes;


    }

    /// <summary>
    /// The access units of a stream of mpeg4-generic sent (RFC 3640), of AAC, of the AU header section of the format's
    /// fmtp - of each its size, and an index of 0 or a delta of 0, the units of a packet consecutive - every packet marked.
    /// An access unit a packet; of <see cref="RTPPacketizerOptions.FramesPerPacket"/> more, those given held until as
    /// many, each packet of as many as fit, of the timestamp of its first - of
    /// <see cref="RTPPacketizerOptions.HeaderBeforeEachFrame"/>, each of a header section of its own. One larger than a
    /// packet in fragments, each of the access unit's whole size, the last marked. An access unit of an ADTS header, sent
    /// of it.
    /// </summary>
    internal sealed class AacPacketizer : IRTPPacketizer
    {
        private readonly AuHeaderFields _fields;
        private readonly int _framesPerPacket;
        private readonly bool _headerBeforeEach;
        private byte[] _packet;
        // of FramesPerPacket of more than 1, the access units held: their bytes, of each its length and timestamp
        private byte[] _held = Array.Empty<byte>();
        private readonly int[] _heldLength;
        private readonly uint[] _heldTimestamp;
        private int _heldCount, _heldBytes;

        public AacPacketizer(RTPPayloadFormat format, RTPPacketizerOptions options = null)
        {
            _fields = new AuHeaderFields(format);
            if (_fields.SizeLength <= 0 && _fields.ConstantSize <= 0)
                throw new NotSupportedException($"Of mpeg4-generic of no sizeLength and no constantSize, the access units cannot be told apart: {format}");
            if (_fields.SizeLength > 31)
                throw new NotSupportedException($"Of a sizeLength of more than 31 bits: {format}");
            _framesPerPacket = Math.Max(1, options?.FramesPerPacket ?? 1);
            _headerBeforeEach = options?.HeaderBeforeEachFrame ?? false;
            if (_framesPerPacket > 1 && !_fields.HasHeaders)
                throw new NotSupportedException($"Of mpeg4-generic of no AU headers, more than one access unit a packet: {format}");
            _heldLength = new int[_framesPerPacket];
            _heldTimestamp = new uint[_framesPerPacket];
        }

        public bool Packetize(ReadOnlySpan<byte> frame, uint timestamp, IRTPPayloadWriter writer)
        {
            int maxPayload = PacketBuffer.Ensure(ref _packet, writer);
            frame = Aac.WithoutAdts(frame);
            if (frame.IsEmpty)
                return true;
            if (_fields.SizeLength > 0 && frame.Length >= 1 << _fields.SizeLength)
                return false; // larger than its size field
            if (_framesPerPacket == 1)
                return Send(frame, timestamp, writer, maxPayload);

            if (_heldBytes + frame.Length > _held.Length)
                Array.Resize(ref _held, Math.Max(_held.Length * 2, _heldBytes + frame.Length));
            frame.CopyTo(_held.AsSpan(_heldBytes));
            _heldBytes += frame.Length;
            _heldLength[_heldCount] = frame.Length;
            _heldTimestamp[_heldCount++] = timestamp;
            if (_heldCount < _framesPerPacket)
                return true;

            bool sent = true;
            for (int first = 0, offset = 0; first < _heldCount;)
            {
                // as many as fit, the first at least
                int count = 0, length = 0, size = 0;
                while (first + count < _heldCount)
                {
                    int more = Size(count + 1, length + _heldLength[first + count]);
                    if (count > 0 && more > maxPayload)
                        break;
                    length += _heldLength[first + count++];
                    size = more;
                }
                if (size > maxPayload)
                    sent &= Send(_held.AsSpan(offset, length), _heldTimestamp[first], writer, maxPayload); // one, in fragments
                else
                    sent &= writer.Write(Aggregate(first, count, offset), _heldTimestamp[first], true);
                first += count;
                offset += length;
            }
            _heldCount = 0;
            _heldBytes = 0;
            return sent;
        }

        public bool IsKeyFrame(ReadOnlySpan<byte> frame) => true;

        // an access unit alone: in a packet, or in fragments
        private bool Send(ReadOnlySpan<byte> frame, uint timestamp, IRTPPayloadWriter writer, int maxPayload)
        {
            int header = _fields.HasHeaders ? Header(_packet, frame.Length) : 0;
            if (header >= maxPayload)
                return false;
            bool sent = true;
            for (int offset = 0; offset < frame.Length;)
            {
                int size = Math.Min(maxPayload - header, frame.Length - offset);
                var data = frame.Slice(offset, size);
                offset += size;
                sent &= PacketBuffer.Write(writer, _packet, header, data, timestamp, offset == frame.Length);
            }
            return sent;
        }

        // the payload of the count access units of a packet, of those bytes
        private int Size(int count, int length) => _headerBeforeEach
            ? count * (2 + ((_fields.HeaderBits(true) + 7) >> 3)) + length
            : 2 + ((_fields.HeaderBits(true) + (count - 1) * _fields.HeaderBits(false) + 7) >> 3) + length;

        // the held access units of a packet, from the first, at their offset
        private ReadOnlySpan<byte> Aggregate(int first, int count, int offset)
        {
            int at = 0;
            if (_headerBeforeEach)
            {
                for (int i = first; i < first + count; i++)
                {
                    at += Header(_packet.AsSpan(at), _heldLength[i]);
                    _held.AsSpan(offset, _heldLength[i]).CopyTo(_packet.AsSpan(at));
                    at += _heldLength[i];
                    offset += _heldLength[i];
                }
                return _packet.AsSpan(0, at);
            }
            // the AU-headers-length in bits, then the AU headers: each its size, the first an index of 0, the others a delta of 0
            int bits = _fields.HeaderBits(true) + (count - 1) * _fields.HeaderBits(false);
            var section = new BitWriter(_packet.AsSpan(2));
            int length = 0;
            for (int i = 0; i < count; i++)
            {
                section.Write(_heldLength[first + i], _fields.SizeLength);
                section.Write(0, _fields.HeaderBits(i == 0) - _fields.SizeLength);
                length += _heldLength[first + i];
            }
            _packet[0] = (byte)(bits >> 8);
            _packet[1] = (byte)bits;
            at = 2 + section.Bytes;
            _held.AsSpan(offset, length).CopyTo(_packet.AsSpan(at));
            return _packet.AsSpan(0, at + length);
        }

        // an AU header section of one access unit: the AU-headers-length in bits, the AU header - its size, the index of 0,
        // the rest of 0 bits; its bytes
        private int Header(Span<byte> packet, int length)
        {
            int bits = _fields.HeaderBits(true);
            var section = new BitWriter(packet.Slice(2));
            section.Write(length, _fields.SizeLength);
            section.Write(0, bits - _fields.SizeLength);
            packet[0] = (byte)(bits >> 8);
            packet[1] = (byte)bits;
            return 2 + section.Bytes;
        }
    }

    /// <summary>
    /// The access units of the packets of a stream of mpeg4-generic (RFC 3640), of the AU header section of the format's
    /// fmtp: each of a packet, of its timestamp of the packet's and its index; one in fragments, of the packets up to the
    /// marker - of a packet lost, dropped. Access units are taken as in order: of an index delta, their timestamps alone
    /// are of it. A payload of more header sections than one, each before its access units - not of RFC 3640, of
    /// <see cref="RTPPacketizerOptions.HeaderBeforeEachFrame"/> - is read too, the units of each after those before.
    /// </summary>
    internal sealed class AacDepacketizer : IRTPDepacketizer
    {
        private readonly AuHeaderFields _fields;
        private byte[] _buffer = new byte[2048];
        private int[] _sizes = new int[16], _indices = new int[16];
        // an access unit in fragments: its size, the bytes of it come, its timestamp; of none, -1
        private int _fragmentSize = -1, _fragmentLength;
        private uint _fragmentTimestamp;
        private ushort _sequence;
        private bool _started;
        // whether the last packet ended its access units: of none, or of a fragment's middle, a fragment of the next is not its start
        private bool _ended = true;

        public AacDepacketizer(RTPPayloadFormat format) => _fields = new AuHeaderFields(format);

        public void Depacketize(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker, IRTPFrameSink sink)
        {
            bool gap = _started && sequenceNumber != (ushort)(_sequence + 1);
            bool ended = _ended && !gap;
            _started = true;
            _sequence = sequenceNumber;
            _ended = marker;
            if (_fragmentSize >= 0 && (gap || timestamp != _fragmentTimestamp))
            {
                // of the fragments of an access unit, one lost
                _fragmentSize = -1;
                sink.Lost();
            }

            if (!_fields.HasHeaders)
            {
                // of no AU headers, access units of the constant size, or the payload one
                var units = payload.Slice(Math.Min(Auxiliary(payload, 0), payload.Length));
                int size = _fields.ConstantSize > 0 ? _fields.ConstantSize : units.Length;
                for (int i = 0, n = 0; size > 0 && i + size <= units.Length; i += size, n++)
                {
                    Ensure(size);
                    units.Slice(i, size).CopyTo(_buffer);
                    sink.Frame(_buffer, 0, size, unchecked(timestamp + (uint)(n * _fields.Duration)));
                }
                return;
            }

            // each header section, then its access units: of RFC 3640, one
            int before = 0; // the access units of the sections before, of the timestamps of those after
            for (int at = 0; ;)
            {
                if (payload.Length - at < 2)
                    return;
                int bits = (payload[at] << 8) | payload[at + 1];
                int bytes = (bits + 7) >> 3;
                if (bits == 0 || at + 2 + bytes > payload.Length)
                    return;
                int count = Headers(payload.Slice(at + 2, bytes), bits);
                at = Auxiliary(payload, at + 2 + bytes);
                if (at > payload.Length || count == 0)
                    return;
                var data = payload.Slice(at);

                if (at == 2 + bytes && count == 1 && (_fragmentSize >= 0 || _sizes[0] > data.Length))
                {
                    Fragment(data, timestamp, marker, ended, sink);
                    return;
                }

                int offset = 0;
                for (int i = 0; i < count; i++)
                {
                    int size = _sizes[i];
                    if (offset + size > data.Length)
                        return;
                    Ensure(size);
                    data.Slice(offset, size).CopyTo(_buffer);
                    offset += size;
                    sink.Frame(_buffer, 0, size, unchecked(timestamp + (uint)((before + _indices[i] - _indices[0]) * _fields.Duration)));
                }
                before += _indices[count - 1] - _indices[0] + 1;
                at += offset;
            }
        }

        // the AU headers of a section of its bits: of each its size and index, their count
        private int Headers(ReadOnlySpan<byte> headers, int bits)
        {
            int aligned = _fields.AlignedHeaderBytes;
            if (aligned > 0)
                return AlignedHeaders(headers, bits, aligned);
            var section = new BitReader(headers);
            int count = 0, index = 0;
            while (section.Position < bits)
            {
                bool first = count == 0;
                if (bits - section.Position < _fields.SizeLength + (first ? _fields.IndexLength : _fields.IndexDeltaLength))
                    break;
                int size = _fields.SizeLength > 0 ? section.Read(_fields.SizeLength) : _fields.ConstantSize;
                index = first ? section.Read(_fields.IndexLength) : index + section.Read(_fields.IndexDeltaLength) + 1;
                if (_fields.CtsDeltaLength > 0 && section.Read(1) != 0)
                    section.Skip(_fields.CtsDeltaLength);
                if (_fields.DtsDeltaLength > 0 && section.Read(1) != 0)
                    section.Skip(_fields.DtsDeltaLength);
                if (_fields.RandomAccessIndication)
                    section.Skip(1);
                section.Skip(_fields.StreamStateIndication);
                if (count == _sizes.Length)
                {
                    Array.Resize(ref _sizes, count * 2);
                    Array.Resize(ref _indices, count * 2);
                }
                _sizes[count] = size;
                _indices[count++] = index;
            }
            return count;
        }

        // AU headers of whole bytes, of a size and an index alone: each read of its bytes, as Headers reads them of its bits
        private int AlignedHeaders(ReadOnlySpan<byte> headers, int bits, int bytes)
        {
            int count = bits / (bytes * 8);
            if (count > _sizes.Length)
            {
                Array.Resize(ref _sizes, Math.Max(count, _sizes.Length * 2));
                Array.Resize(ref _indices, _sizes.Length);
            }
            int indexBits = _fields.IndexLength, index = 0;
            uint indexMask = (1u << indexBits) - 1;
            for (int i = 0, at = 0; i < count; i++, at += bytes)
            {
                uint header = 0;
                for (int k = 0; k < bytes; k++)
                    header = (header << 8) | headers[at + k];
                int field = (int)(header & indexMask);
                _sizes[i] = (int)(header >> indexBits);
                index = i == 0 ? field : index + field + 1;
                _indices[i] = index;
            }
            return count;
        }

        // past the auxiliary section at the offset, of one in the format
        private int Auxiliary(ReadOnlySpan<byte> payload, int at)
        {
            if (_fields.AuxiliaryDataSizeLength <= 0 || at + 2 > payload.Length)
                return at;
            var auxiliary = new BitReader(payload.Slice(at));
            int size = auxiliary.Read(_fields.AuxiliaryDataSizeLength);
            return at + ((_fields.AuxiliaryDataSizeLength + size + 7) >> 3);
        }

        // a fragment of an access unit: its first of no fragments before it, a later of the same size
        private void Fragment(ReadOnlySpan<byte> data, uint timestamp, bool marker, bool ended, IRTPFrameSink sink)
        {
            if (_fragmentSize < 0)
            {
                if (!ended)
                    return; // a fragment of an access unit whose start was lost
                _fragmentSize = _sizes[0];
                _fragmentLength = 0;
                _fragmentTimestamp = timestamp;
            }
            else if (_sizes[0] != _fragmentSize)
            {
                _fragmentSize = -1;
                sink.Lost();
                return;
            }
            int take = Math.Min(data.Length, _fragmentSize - _fragmentLength);
            Ensure(_fragmentSize);
            data.Slice(0, take).CopyTo(_buffer.AsSpan(_fragmentLength));
            _fragmentLength += take;
            if (_fragmentLength == _fragmentSize)
            {
                _fragmentSize = -1;
                sink.Frame(_buffer, 0, _fragmentLength, timestamp);
            }
            else if (marker)
            {
                // the last fragment, of the access unit not whole
                _fragmentSize = -1;
                sink.Lost();
            }
        }

        private void Ensure(int size)
        {
            if (size > _buffer.Length)
                _buffer = new byte[Math.Max(size, _buffer.Length * 2)];
        }
    }

    internal static class Aac
    {
        /// <summary>Of an access unit of an ADTS header (ISO 14496-3 1.A.2.2), of one raw data block, the access unit after it.</summary>
        internal static ReadOnlySpan<byte> WithoutAdts(ReadOnlySpan<byte> frame)
        {
            if (frame.Length < 7 || frame[0] != 0xFF || (frame[1] & 0xF6) != 0xF0)
                return frame;
            int length = ((frame[3] & 0x03) << 11) | (frame[4] << 3) | (frame[5] >> 5);
            int header = (frame[1] & 0x01) != 0 ? 7 : 9; // of protection_absent clear, a CRC of 2 bytes
            return length == frame.Length && header <= length ? frame.Slice(header) : frame;
        }
    }
}
