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
    /// The AU header fields of an mpeg4-generic format (RFC 3640 4.1), read from its fmtp. When sizeLength is not
    /// given, the defaults of mode AAC-hbr (13 bits of size, 3 of index) or AAC-lbr (6 and 2) apply.
    /// </summary>
    internal readonly struct AuHeaderFields
    {
        public readonly int SizeLength, IndexLength, IndexDeltaLength, CtsDeltaLength, DtsDeltaLength, StreamStateIndication, AuxiliaryDataSizeLength;
        public readonly bool RandomAccessIndication;
        /// <summary>The duration of an access unit in RTP timestamp units: 1024 samples for AAC, or the constantDuration if set.</summary>
        public readonly int Duration;
        /// <summary>For a format without AU headers, the size of every access unit.</summary>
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
            // for CTS and DTS, only their flags, set to 0: no delta is written (RFC 3640 3.2.1.1)
            _otherBits = SizeLength + IndexDeltaLength + (CtsDeltaLength > 0 ? 1 : 0) + (DtsDeltaLength > 0 ? 1 : 0) + (RandomAccessIndication ? 1 : 0) + StreamStateIndication;
            bool plain = SizeLength > 0 && IndexLength == IndexDeltaLength && CtsDeltaLength == 0 && DtsDeltaLength == 0 && !RandomAccessIndication && StreamStateIndication == 0;
            _alignedBytes = plain && (_firstBits & 7) == 0 && _firstBits >= 8 && _firstBits <= 32 ? _firstBits >> 3 : 0;
        }

        /// <summary>Whether the packets have an AU header section.</summary>
        public bool HasHeaders => SizeLength + IndexLength + IndexDeltaLength + CtsDeltaLength + DtsDeltaLength + StreamStateIndication > 0 || RandomAccessIndication;

        /// <summary>The number of bits in an AU header: the first one in a packet, or a later one.</summary>
        public int HeaderBits(bool first) => first ? _firstBits : _otherBits;

        /// <summary>
        /// For AU headers holding only a size and an index, with the same index width in the first and later headers,
        /// and 1 to 4 bytes long (2 for AAC-hbr), the length of a header in bytes; otherwise 0.
        /// </summary>
        public int AlignedHeaderBytes => _alignedBytes;

        private readonly int _firstBits, _otherBits, _alignedBytes;


    }

    /// <summary>
    /// Sends the access units of an mpeg4-generic stream (RFC 3640), such as AAC, with the AU header section described
    /// by the format's fmtp. Each header holds the unit's size and an index of 0 or an index delta of 0, so the units in
    /// a packet are consecutive; every packet is marked. One access unit goes in each packet; with a larger
    /// <see cref="RTPPacketizerOptions.FramesPerPacket"/>, the units are held until that many have arrived, and each
    /// packet then carries as many as fit, with the timestamp of its first unit. With
    /// <see cref="RTPPacketizerOptions.HeaderBeforeEachFrame"/>, each unit has its own header section. A unit larger
    /// than a packet is sent in fragments, each carrying the access unit's whole size, the last one marked. An access
    /// unit with an ADTS header is sent without it.
    /// </summary>
    internal sealed class AacPacketizer : IRTPPacketizer
    {
        private readonly AuHeaderFields _fields;
        private readonly int _framesPerPacket;
        private readonly bool _headerBeforeEach;
        private byte[] _packet;
        // with FramesPerPacket above 1, the held access units: their bytes, and the length and timestamp of each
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
                // as many as fit, and at least the first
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
                    sent &= Send(_held.AsSpan(offset, length), _heldTimestamp[first], writer, maxPayload); // a single unit, in fragments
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

        // sends a single access unit: in one packet, or in fragments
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

        // the payload size of a packet carrying count access units of length bytes in total
        private int Size(int count, int length) => _headerBeforeEach
            ? count * (2 + ((_fields.HeaderBits(true) + 7) >> 3)) + length
            : 2 + ((_fields.HeaderBits(true) + (count - 1) * _fields.HeaderBits(false) + 7) >> 3) + length;

        // builds a packet of the held access units starting at first, whose bytes start at offset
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
            // the AU-headers-length in bits, then the AU headers: each holds its size, the first an index of 0, the others a delta of 0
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

        // writes an AU header section for one access unit: the AU-headers-length in bits, then the AU header - its size,
        // an index of 0 and the remaining bits 0; returns its length in bytes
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
    /// Reassembles the access units from the packets of an mpeg4-generic stream (RFC 3640), using the AU header section
    /// described by the format's fmtp. Each unit in a packet gets a timestamp from the packet's timestamp and its index;
    /// a unit sent in fragments is assembled from the packets up to the marker, and dropped if a packet is lost. Access
    /// units are assumed to arrive in order: an index delta affects only their timestamps. A payload with more than one
    /// header section, each before its own access units - not part of RFC 3640, but what
    /// <see cref="RTPPacketizerOptions.HeaderBeforeEachFrame"/> writes - is read too, each section's units following
    /// those of the sections before it.
    /// </summary>
    internal sealed class AacDepacketizer : IRTPDepacketizer
    {
        private readonly AuHeaderFields _fields;
        private byte[] _buffer = new byte[2048];
        private int[] _sizes = new int[16], _indices = new int[16];
        // an access unit in fragments: its size, the bytes received so far, its timestamp; -1 when there is none
        private int _fragmentSize = -1, _fragmentLength;
        private uint _fragmentTimestamp;
        private ushort _sequence;
        private bool _started;
        // whether the last packet ended its access units: if it ended mid-fragment, a fragment in the next packet is not a unit's start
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
                // a fragment of the access unit was lost
                _fragmentSize = -1;
                sink.Lost();
            }

            if (!_fields.HasHeaders)
            {
                // without AU headers, the access units have the constant size, or the whole payload is one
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

            // each header section, followed by its access units; RFC 3640 has only one
            int before = 0; // the access units in earlier sections, which offset the timestamps of later ones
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

        // reads the AU headers of a section of the given bits: the size and index of each; returns their count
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

        // AU headers of whole bytes holding only a size and an index: each read byte by byte, as Headers reads them bit by bit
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

        // skips the auxiliary section at the offset, if the format has one
        private int Auxiliary(ReadOnlySpan<byte> payload, int at)
        {
            if (_fields.AuxiliaryDataSizeLength <= 0 || at + 2 > payload.Length)
                return at;
            var auxiliary = new BitReader(payload.Slice(at));
            int size = auxiliary.Read(_fields.AuxiliaryDataSizeLength);
            return at + ((_fields.AuxiliaryDataSizeLength + size + 7) >> 3);
        }

        // a fragment of an access unit: the first starts it if no fragments came before; a later one must carry the same size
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
                // the last fragment, but the access unit is incomplete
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
        /// <summary>For an access unit with an ADTS header (ISO 14496-3 1.A.2.2) and one raw data block, the access unit without the header.</summary>
        internal static ReadOnlySpan<byte> WithoutAdts(ReadOnlySpan<byte> frame)
        {
            if (frame.Length < 7 || frame[0] != 0xFF || (frame[1] & 0xF6) != 0xF0)
                return frame;
            int length = ((frame[3] & 0x03) << 11) | (frame[4] << 3) | (frame[5] >> 5);
            int header = (frame[1] & 0x01) != 0 ? 7 : 9; // with protection_absent clear, a 2-byte CRC follows
            return length == frame.Length && header <= length ? frame.Slice(header) : frame;
        }
    }
}
