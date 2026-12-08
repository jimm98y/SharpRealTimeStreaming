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
    /// The access units of a track of NAL units sent - H.264 (<see cref="H264Packetizer"/>), H.265 (<see cref="H265Packetizer"/>)
    /// or H.266 (<see cref="H266Packetizer"/>): of Annex B, each NAL unit in a packet of its own, small ones together in one
    /// (STAP-A, AP) and large ones in fragments (FU-A, FU), the last packet marked. Packet mode 1 (non-interleaved), which
    /// every WebRTC endpoint takes; of H.265 and H.266, no DONL. Of one buffer reused: sending allocates nothing. Of its NAL
    /// units apart, the same packets as of them in Annex B. What a codec has of its own - its NAL unit header, and the
    /// headers of its aggregates and fragments - is of the codec's packetizer.
    /// </summary>
    internal abstract class NalUnitPacketizer : IRTPNalUnitPacketizer
    {
        private readonly int _header;
        private int _maxPayload;
        private byte[] _packet;
        // NAL units waiting to go together in one packet: of each, its index of a list of them, and where it is in it or in the access unit
        private int[] _pendingUnit = Array.Empty<int>(), _pendingStart = Array.Empty<int>(), _pendingLength = Array.Empty<int>();
        private int _pending, _pendingSize;

        /// <param name="header">The bytes of the codec's NAL unit header.</param>
        private protected NalUnitPacketizer(int header)
        {
            _header = header;
        }

        /// <summary>The type of a NAL unit, of its header.</summary>
        private protected abstract int Type(ReadOnlySpan<byte> nal);

        /// <summary>Whether a NAL unit, of no start code, is of a random access point or a parameter set sent before one: of its header alone.</summary>
        private protected abstract bool IsKeyNalUnit(ReadOnlySpan<byte> nal);

        /// <summary>
        /// Whether a NAL unit is a slice of a picture whose slices are all of one type: of a slice not of a random access
        /// point, none of the access unit after it is.
        /// </summary>
        private protected abstract bool IsSliceOfOneType(ReadOnlySpan<byte> nal);

        /// <summary>Where an aggregate's header begins of: the fields of its NAL units' headers folded by <see cref="AggregateOf"/>.</summary>
        private protected abstract int AggregateSeed { get; }

        /// <summary>The fields of an aggregate's NAL units' headers, of one more of them.</summary>
        private protected abstract int AggregateOf(int fields, ReadOnlySpan<byte> nal);

        /// <summary>An aggregate's header, of the fields of all its NAL units' headers, at the packet's start.</summary>
        private protected abstract void WriteAggregateHeader(Span<byte> packet, int fields);

        /// <summary>A fragment's payload header, of the NAL unit fragmented, at the packet's start.</summary>
        private protected abstract void WriteFragmentHeader(Span<byte> packet, ReadOnlySpan<byte> nal);

        /// <summary>Of the fragment header, the bit set on the last fragment of an access unit's last NAL unit, or 0 of none.</summary>
        private protected virtual int LastOfAccessUnit => 0;

        /// <summary>
        /// Sends an access unit of Annex B, of its start codes of 3 or 4 bytes, at its RTP timestamp, in payloads of the
        /// writer's size at most: of a NAL unit larger, fragments.
        /// </summary>
        /// <returns>False where the writer did not send a packet of it.</returns>
        public bool Packetize(ReadOnlySpan<byte> accessUnit, uint timestamp, IRTPPayloadWriter writer)
        {
            Begin(writer);
            bool sent = true;
            int start = AnnexB.NextStartCode(accessUnit, 0, out int code);
            if (start < 0 && accessUnit.Length > 0)
                (start, code) = (0, 0); // of no start code, one NAL unit
            while (start >= 0)
            {
                int next = AnnexB.NextStartCode(accessUnit, start + code, out int nextCode);
                int nalStart = start + code;
                sent &= Add(accessUnit, null, 0, nalStart, (next < 0 ? accessUnit.Length : next) - nalStart, next < 0, timestamp, writer);
                start = next;
                code = nextCode;
            }
            return sent;
        }

        /// <summary>
        /// Sends an access unit of its NAL units apart, each of no start code - or of one of 3 or 4 bytes, passed over - at
        /// its RTP timestamp: the packets of them in Annex B.
        /// </summary>
        /// <returns>False where the writer did not send a packet of it.</returns>
        public bool Packetize(IReadOnlyList<ReadOnlyMemory<byte>> nalUnits, uint timestamp, IRTPPayloadWriter writer)
        {
            if (nalUnits == null)
                throw new ArgumentNullException(nameof(nalUnits));
            Begin(writer);
            bool sent = true;
            int count = nalUnits.Count;
            for (int i = 0; i < count; i++)
            {
                var nal = nalUnits[i].Span;
                int code = AnnexB.StartCodeLength(nal);
                sent &= Add(default, nalUnits, i, code, nal.Length - code, i == count - 1, timestamp, writer);
            }
            return sent;
        }

        /// <summary>
        /// Whether an access unit of Annex B - or a NAL unit of no start code - has a NAL unit a decoder could start on: of
        /// a random access point, or a parameter set sent just before the picture it describes.
        /// </summary>
        public bool IsKeyFrame(ReadOnlySpan<byte> accessUnit)
        {
            int start = AnnexB.NextStartCode(accessUnit, 0, out int code);
            if (start < 0)
                (start, code) = (0, 0);
            while (start >= 0 && start < accessUnit.Length)
            {
                int next = AnnexB.NextStartCode(accessUnit, start + code, out int nextCode);
                var nal = accessUnit.Slice(start + code, (next < 0 ? accessUnit.Length : next) - start - code);
                if (IsKeyNalUnit(nal))
                    return true;
                // the parameter sets come before the first slice: of a slice not of a random access point, of a picture
                // of one type, none after it is
                if (IsSliceOfOneType(nal))
                    return false;
                start = next;
                code = nextCode;
            }
            return false;
        }

        /// <summary>Whether a NAL unit of the access unit's is of a random access point, or a parameter set sent before one.</summary>
        public bool IsKeyFrame(IReadOnlyList<ReadOnlyMemory<byte>> nalUnits)
        {
            if (nalUnits == null)
                throw new ArgumentNullException(nameof(nalUnits));
            for (int i = 0; i < nalUnits.Count; i++)
            {
                var nal = nalUnits[i].Span;
                if (IsKeyNalUnit(nal.Slice(AnnexB.StartCodeLength(nal))))
                    return true;
            }
            return false;
        }

        private void Begin(IRTPPayloadWriter writer)
        {
            _maxPayload = PacketBuffer.Ensure(ref _packet, writer);
            if (_pendingStart.Length < _maxPayload / 3 + 1)
            {
                // of an aggregate, each NAL unit at least a byte and its size of 2: no more of them than this
                _pendingUnit = new int[_maxPayload / 3 + 1];
                _pendingStart = new int[_maxPayload / 3 + 1];
                _pendingLength = new int[_maxPayload / 3 + 1];
            }
            _pending = 0;
        }

        // a NAL unit, of the access unit or of a list of them: waiting for others to go with it, or in fragments
        private bool Add(ReadOnlySpan<byte> accessUnit, IReadOnlyList<ReadOnlyMemory<byte>> units, int unit, int nalStart, int nalLength, bool last, uint timestamp, IRTPPayloadWriter writer)
        {
            bool sent = true;
            int header = _header;
            // of less than its header, no NAL unit: skipped
            if (nalLength >= header)
            {
                // an aggregate's header, then each NAL unit of its size of 2 bytes
                if (_pending > 0 && _pendingSize + 2 + nalLength > _maxPayload)
                    sent &= Flush(accessUnit, units, timestamp, writer, false);
                if (header + 2 + nalLength <= _maxPayload)
                {
                    if (_pending == 0)
                        _pendingSize = header;
                    _pendingUnit[_pending] = unit;
                    _pendingStart[_pending] = nalStart;
                    _pendingLength[_pending++] = nalLength;
                    _pendingSize += 2 + nalLength;
                    if (last)
                        sent &= Flush(accessUnit, units, timestamp, writer, true);
                }
                else
                {
                    sent &= Flush(accessUnit, units, timestamp, writer, false);
                    sent &= Fragment((units == null ? accessUnit : units[unit].Span).Slice(nalStart, nalLength), timestamp, writer, last);
                }
            }
            else if (last)
            {
                sent &= Flush(accessUnit, units, timestamp, writer, true);
            }
            return sent;
        }

        // a NAL unit waiting
        private ReadOnlySpan<byte> Pending(ReadOnlySpan<byte> accessUnit, IReadOnlyList<ReadOnlyMemory<byte>> units, int i) =>
            (units == null ? accessUnit : units[_pendingUnit[i]].Span).Slice(_pendingStart[i], _pendingLength[i]);

        // the NAL units waiting: one alone as it is, more in an aggregate
        private bool Flush(ReadOnlySpan<byte> accessUnit, IReadOnlyList<ReadOnlyMemory<byte>> units, uint timestamp, IRTPPayloadWriter writer, bool marker)
        {
            int count = _pending;
            _pending = 0;
            if (count == 0)
                return true;
            if (count == 1)
                return writer.Write(Pending(accessUnit, units, 0), timestamp, marker);

            var packet = _packet.AsSpan();
            int fields = AggregateSeed;
            for (int i = 0; i < count; i++)
                fields = AggregateOf(fields, Pending(accessUnit, units, i));
            WriteAggregateHeader(packet, fields);
            int length = _header;
            for (int i = 0; i < count; i++)
            {
                packet[length++] = (byte)(_pendingLength[i] >> 8);
                packet[length++] = (byte)_pendingLength[i];
                Pending(accessUnit, units, i).CopyTo(packet.Slice(length));
                length += _pendingLength[i];
            }
            return writer.Write(packet.Slice(0, length), timestamp, marker);
        }

        // a NAL unit larger than a packet: its header in the fragments' own, its type in each fragment's header
        private bool Fragment(ReadOnlySpan<byte> nal, uint timestamp, IRTPPayloadWriter writer, bool last)
        {
            int header = _header;
            int type = Type(nal);
            WriteFragmentHeader(_packet, nal);
            bool sent = true;
            for (int offset = header; offset < nal.Length;)
            {
                int size = Math.Min(_maxPayload - header - 1, nal.Length - offset);
                bool end = offset + size == nal.Length;
                _packet[header] = (byte)(type | (offset == header ? 0x80 : 0) | (end ? 0x40 : 0) | (last && end ? LastOfAccessUnit : 0));
                var data = nal.Slice(offset, size);
                offset += size;
                sent &= PacketBuffer.Write(writer, _packet, header + 1, data, timestamp, last && end);
            }
            return sent;
        }
    }

    /// <summary>
    /// The access units of the packets of a track of NAL units - H.264 (<see cref="H264Depacketizer"/>), H.265
    /// (<see cref="H265Depacketizer"/>) or H.266 (<see cref="H266Depacketizer"/>) - as Annex B of start codes of 4 bytes: of
    /// single NAL units, aggregates (STAP-A, AP) and fragments (FU-A, FU), of packets in order. One of a packet lost - a gap
    /// of sequence numbers, a marker missed - is dropped whole. What a codec has of its own - its NAL unit header, the types
    /// of its aggregates and fragments, and those it does not take - is of the codec's depacketizer.
    /// </summary>
    internal abstract class NalUnitDepacketizer : IFrameDepacketizer
    {
        private readonly int _header, _aggregate, _fragment;
        // of H.265 and H.266, the decoding order numbers of the payloads: DONL of a NAL unit, of an aggregate's first, of a fragmented one's first fragment; DOND of an aggregate's others
        private readonly bool _donl;
        private readonly AccessUnitBuffer _unit = new AccessUnitBuffer();

        /// <param name="header">The bytes of the codec's NAL unit header.</param>
        /// <param name="aggregate">The payload type of an aggregate: STAP-A, AP.</param>
        /// <param name="fragment">The payload type of a fragment: FU-A, FU.</param>
        /// <param name="donl">Whether the payloads have decoding order numbers: of <see cref="HasDonl"/>.</param>
        private protected NalUnitDepacketizer(int header, int aggregate, int fragment, bool donl)
        {
            _header = header;
            _aggregate = aggregate;
            _fragment = fragment;
            _donl = donl;
        }

        /// <summary>Of a format of H.265 or H.266, whether its payloads have decoding order numbers (RFC 7798 7.1, RFC 9328 7.1).</summary>
        internal static bool HasDonl(RTPPayloadFormat format) =>
            format.GetInt("sprop-max-don-diff", 0) > 0 || format.GetInt("sprop-depack-buf-nalus", 0) > 0;

        /// <summary>The type of a payload, of its header.</summary>
        private protected abstract int Type(ReadOnlySpan<byte> payload);

        /// <summary>Whether a payload of the type is not taken: of a mode not of this, or of a type of none.</summary>
        private protected abstract bool IsRefused(int type);

        /// <summary>The header of a NAL unit fragmented, of its first fragment's payload header and fragment header.</summary>
        private protected abstract void WriteNalUnitHeader(Span<byte> nalHeader, ReadOnlySpan<byte> payload, byte fu);

        /// <summary>The last access unit made whole, its first <see cref="Length"/> bytes; reused for the next.</summary>
        public byte[] Buffer => _unit.Buffer;

        /// <summary>The bytes of the access unit in <see cref="Buffer"/>.</summary>
        public int Length => _unit.Length;

        /// <summary>The access units dropped so far.</summary>
        public int Dropped => _unit.Dropped;

        /// <summary>A packet's payload, of its sequence number, timestamp and marker.</summary>
        public AccessUnitState Add(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker)
        {
            var state = _unit.Begin(sequenceNumber, timestamp, out _);
            int header = _header;
            if (payload.Length > header)
            {
                int type = Type(payload);
                if (type == _aggregate)
                {
                    // an aggregate: NAL units, each of its size in front of it
                    for (int i = header, unit = 0; i + 2 <= payload.Length; unit++)
                    {
                        if (_donl)
                            i += unit == 0 ? 2 : 1;
                        if (i + 2 > payload.Length)
                        {
                            _unit.Broken = true;
                            break;
                        }
                        int size = (payload[i] << 8) | payload[i + 1];
                        if (size == 0 || i + 2 + size > payload.Length)
                        {
                            _unit.Broken = true;
                            break;
                        }
                        Append(payload.Slice(i + 2, size), true);
                        i += 2 + size;
                    }
                }
                else if (type == _fragment)
                {
                    byte fu = payload[header];
                    int data = header + 1 + (_donl && (fu & 0x80) != 0 ? 2 : 0);
                    if (data > payload.Length)
                    {
                        _unit.Broken = true;
                        return _unit.End(state, marker);
                    }
                    if ((fu & 0x80) != 0)
                    {
                        Span<byte> nalHeader = stackalloc byte[2];
                        WriteNalUnitHeader(nalHeader, payload, fu);
                        Append(nalHeader.Slice(0, header), true);
                    }
                    Append(payload.Slice(data), false);
                }
                else if (IsRefused(type))
                {
                    _unit.Broken = true;
                }
                else if (_donl)
                {
                    // a NAL unit: its header, then DONL, then the rest of it
                    if (payload.Length < header + 2)
                    {
                        _unit.Broken = true;
                    }
                    else
                    {
                        Append(payload.Slice(0, header), true);
                        Append(payload.Slice(header + 2), false);
                    }
                }
                else
                {
                    Append(payload, true);
                }
            }
            return _unit.End(state, marker);
        }

        private void Append(ReadOnlySpan<byte> data, bool startCode)
        {
            var span = _unit.Reserve(data.Length + (startCode ? 4 : 0));
            if (startCode)
            {
                span[0] = span[1] = span[2] = 0;
                span[3] = 1;
                span = span.Slice(4);
            }
            data.CopyTo(span);
        }
    }

    /// <summary>The start codes of Annex B (H.264 B, H.265 B, H.266 B), of every codec of NAL units.</summary>
    public static class AnnexB
    {
        /// <summary>
        /// The NAL units of an access unit of Annex B - a frame of the H.264, H.265 or H.266 depacketizer - each behind its
        /// start code, added to <paramref name="nalUnits"/> as slices of the access unit: nothing copied.
        /// </summary>
        /// <remarks>
        /// Bytes before the first start code are of no NAL unit and left out; of no start code at all, the access unit is
        /// taken for one NAL unit. A start code of nothing after it is left out too.
        /// </remarks>
        /// <param name="accessUnit">The access unit.</param>
        /// <param name="nalUnits">Where its NAL units are added, in order.</param>
        public static void Split(ReadOnlyMemory<byte> accessUnit, ICollection<ReadOnlyMemory<byte>> nalUnits)
        {
            if (nalUnits == null)
                throw new ArgumentNullException(nameof(nalUnits));
            ReadOnlySpan<byte> span = accessUnit.Span;
            int start = NextStartCode(span, 0, out int length);
            if (start < 0)
            {
                if (span.Length > 0)
                    nalUnits.Add(accessUnit);
                return;
            }
            while (start >= 0)
            {
                int next = NextStartCode(span, start + length, out int nextLength);
                int end = next < 0 ? span.Length : next;
                if (end - start > length)
                    nalUnits.Add(accessUnit.Slice(start, end - start));
                start = next;
                length = nextLength;
            }
        }

        /// <summary>The length of a start code at the data's start: 3 or 4 bytes, or 0 of none.</summary>
        internal static int StartCodeLength(ReadOnlySpan<byte> data)
        {
            if (data.Length >= 3 && data[0] == 0 && data[1] == 0)
            {
                if (data[2] == 1)
                    return 3;
                if (data.Length >= 4 && data[2] == 0 && data[3] == 1)
                    return 4;
            }
            return 0;
        }

        /// <summary>The next start code at or after <paramref name="from"/>, of 3 bytes or 4, or -1.</summary>
        internal static int NextStartCode(ReadOnlySpan<byte> data, int from, out int length)
        {
            // the first 00 00 01, of a search of vectors; of a zero before it, at or after from, one of 4 bytes
            int at = from < data.Length ? data.Slice(from).IndexOf(StartCode) : -1;
            if (at < 0)
            {
                length = 0;
                return -1;
            }
            at += from;
            if (at > from && data[at - 1] == 0)
            {
                length = 4;
                return at - 1;
            }
            length = 3;
            return at;
        }

        private static ReadOnlySpan<byte> StartCode => new byte[] { 0, 0, 1 };
    }
}
