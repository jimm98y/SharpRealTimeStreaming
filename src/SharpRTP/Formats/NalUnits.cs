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
    /// Sends the access units of a NAL unit track - H.264 (<see cref="H264Packetizer"/>), H.265 (<see cref="H265Packetizer"/>)
    /// or H.266 (<see cref="H266Packetizer"/>) - given in Annex B: each NAL unit in a packet of its own, small ones together
    /// in one (STAP-A, AP) and large ones in fragments (FU-A, FU), the last packet marked. Packetization mode 1
    /// (non-interleaved), which every WebRTC endpoint supports; for H.265 and H.266, no DONL. One buffer is reused, so
    /// sending allocates nothing. An access unit given as separate NAL units produces the same packets as in Annex B.
    /// What is specific to a codec - its NAL unit header, and the headers of its aggregates and fragments - is left to the
    /// codec's packetizer.
    /// </summary>
    internal abstract class NalUnitPacketizer : IRTPNalUnitPacketizer
    {
        private readonly int _header;
        private int _maxPayload;
        private byte[] _packet;
        // NAL units waiting to go together in one packet: for each, its index in the list of NAL units, and its position in that unit or in the access unit
        private int[] _pendingUnit = Array.Empty<int>(), _pendingStart = Array.Empty<int>(), _pendingLength = Array.Empty<int>();
        private int _pending, _pendingSize;

        /// <param name="header">The length in bytes of the codec's NAL unit header.</param>
        private protected NalUnitPacketizer(int header)
        {
            _header = header;
        }

        /// <summary>The type of a NAL unit, from its header.</summary>
        private protected abstract int Type(ReadOnlySpan<byte> nal);

        /// <summary>Whether a NAL unit, without a start code, is a random access point or a parameter set sent before one, judged from its header alone.</summary>
        private protected abstract bool IsKeyNalUnit(ReadOnlySpan<byte> nal);

        /// <summary>
        /// Whether a NAL unit is a slice of a picture whose slices all have one type: if a slice is not a random access
        /// point, nothing after it in the access unit is either.
        /// </summary>
        private protected abstract bool IsSliceOfOneType(ReadOnlySpan<byte> nal);

        /// <summary>The starting value of an aggregate's header fields, which <see cref="AggregateOf"/> folds its NAL units' headers into.</summary>
        private protected abstract int AggregateSeed { get; }

        /// <summary>The aggregate's header fields, updated with one more NAL unit's header.</summary>
        private protected abstract int AggregateOf(int fields, ReadOnlySpan<byte> nal);

        /// <summary>Writes an aggregate's header, from the folded fields of all its NAL units' headers, at the packet's start.</summary>
        private protected abstract void WriteAggregateHeader(Span<byte> packet, int fields);

        /// <summary>Writes a fragment's payload header, from the fragmented NAL unit, at the packet's start.</summary>
        private protected abstract void WriteFragmentHeader(Span<byte> packet, ReadOnlySpan<byte> nal);

        /// <summary>The bit in the fragment header set on the last fragment of an access unit's last NAL unit, or 0 if there is none.</summary>
        private protected virtual int LastOfAccessUnit => 0;

        /// <summary>
        /// Sends an access unit in Annex B, with 3- or 4-byte start codes, at its RTP timestamp, in payloads no larger than
        /// the writer allows: a larger NAL unit is sent in fragments.
        /// </summary>
        /// <returns>False if the writer failed to send any of its packets.</returns>
        public bool Packetize(ReadOnlySpan<byte> accessUnit, uint timestamp, IRTPPayloadWriter writer)
        {
            Begin(writer);
            bool sent = true;
            int start = AnnexB.NextStartCode(accessUnit, 0, out int code);
            if (start < 0 && accessUnit.Length > 0)
                (start, code) = (0, 0); // without a start code, the whole access unit is one NAL unit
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
        /// Sends an access unit given as separate NAL units, each without a start code - or with a 3- or 4-byte one, which
        /// is skipped - at its RTP timestamp: the same packets as for the access unit in Annex B.
        /// </summary>
        /// <returns>False if the writer failed to send any of its packets.</returns>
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
        /// Whether an access unit in Annex B - or a NAL unit without a start code - has a NAL unit a decoder could start
        /// on: a random access point, or a parameter set sent just before the picture it describes.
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
                // the parameter sets come before the first slice: if a slice of a picture with one slice type is not a
                // random access point, nothing after it is
                if (IsSliceOfOneType(nal))
                    return false;
                start = next;
                code = nextCode;
            }
            return false;
        }

        /// <summary>Whether any of the access unit's NAL units is a random access point, or a parameter set sent before one.</summary>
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
                // in an aggregate, each NAL unit takes at least one byte plus a 2-byte size, so there can be no more than this
                _pendingUnit = new int[_maxPayload / 3 + 1];
                _pendingStart = new int[_maxPayload / 3 + 1];
                _pendingLength = new int[_maxPayload / 3 + 1];
            }
            _pending = 0;
        }

        // adds a NAL unit, from the access unit or from a list: it waits for others to join it, or is sent in fragments
        private bool Add(ReadOnlySpan<byte> accessUnit, IReadOnlyList<ReadOnlyMemory<byte>> units, int unit, int nalStart, int nalLength, bool last, uint timestamp, IRTPPayloadWriter writer)
        {
            bool sent = true;
            int header = _header;
            // shorter than its header, it is not a NAL unit: skipped
            if (nalLength >= header)
            {
                // an aggregate's header, then each NAL unit preceded by its 2-byte size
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

        // sends the waiting NAL units: a single one as it is, more in an aggregate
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

        // a NAL unit larger than a packet: its header goes into the fragments' payload header, its type into each fragment header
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
    /// Reassembles the access units from the packets of a NAL unit track - H.264 (<see cref="H264Depacketizer"/>), H.265
    /// (<see cref="H265Depacketizer"/>) or H.266 (<see cref="H266Depacketizer"/>) - as Annex B with 4-byte start codes, from
    /// single NAL units, aggregates (STAP-A, AP) and fragments (FU-A, FU), with packets in order. An access unit with a lost
    /// packet - a gap in sequence numbers, a missed marker - is dropped whole. What is specific to a codec - its NAL unit
    /// header, the types of its aggregates and fragments, and the types it refuses - is left to the codec's depacketizer.
    /// </summary>
    internal abstract class NalUnitDepacketizer : IFrameDepacketizer
    {
        private readonly int _header, _aggregate, _fragment;
        // for H.265 and H.266, whether payloads carry decoding order numbers: DONL in a single NAL unit, an aggregate's first unit and a fragmented unit's first fragment; DOND for an aggregate's other units
        private readonly bool _donl;
        private readonly AccessUnitBuffer _unit = new AccessUnitBuffer();

        /// <param name="header">The length in bytes of the codec's NAL unit header.</param>
        /// <param name="aggregate">The payload type of an aggregate: STAP-A, AP.</param>
        /// <param name="fragment">The payload type of a fragment: FU-A, FU.</param>
        /// <param name="donl">Whether the payloads have decoding order numbers, as <see cref="HasDonl"/> tells.</param>
        private protected NalUnitDepacketizer(int header, int aggregate, int fragment, bool donl)
        {
            _header = header;
            _aggregate = aggregate;
            _fragment = fragment;
            _donl = donl;
        }

        /// <summary>For an H.265 or H.266 format, whether its payloads have decoding order numbers (RFC 7798 7.1, RFC 9328 7.1).</summary>
        internal static bool HasDonl(RTPPayloadFormat format) =>
            format.GetInt("sprop-max-don-diff", 0) > 0 || format.GetInt("sprop-depack-buf-nalus", 0) > 0;

        /// <summary>The type of a payload, from its header.</summary>
        private protected abstract int Type(ReadOnlySpan<byte> payload);

        /// <summary>Whether a payload of this type is refused: it belongs to an unsupported mode, or the type is undefined.</summary>
        private protected abstract bool IsRefused(int type);

        /// <summary>Writes the header of a fragmented NAL unit, from its first fragment's payload header and fragment header.</summary>
        private protected abstract void WriteNalUnitHeader(Span<byte> nalHeader, ReadOnlySpan<byte> payload, byte fu);

        /// <summary>The last completed access unit, in its first <see cref="Length"/> bytes; reused for the next.</summary>
        public byte[] Buffer => _unit.Buffer;

        /// <summary>The length in bytes of the access unit in <see cref="Buffer"/>.</summary>
        public int Length => _unit.Length;

        /// <summary>The access units dropped so far.</summary>
        public int Dropped => _unit.Dropped;

        /// <summary>Adds a packet's payload, with its sequence number, timestamp and marker.</summary>
        public AccessUnitState Add(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker)
        {
            var state = _unit.Begin(sequenceNumber, timestamp, out _);
            int header = _header;
            if (payload.Length > header)
            {
                int type = Type(payload);
                if (type == _aggregate)
                {
                    // an aggregate: NAL units, each preceded by its size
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

    /// <summary>Annex B start codes (H.264 B, H.265 B, H.266 B), shared by every NAL unit codec.</summary>
    public static class AnnexB
    {
        /// <summary>
        /// Splits an access unit in Annex B - a frame from the H.264, H.265 or H.266 depacketizer - into its NAL units, each
        /// with its start code, and adds them to <paramref name="nalUnits"/> as slices of the access unit: nothing is copied.
        /// </summary>
        /// <remarks>
        /// Bytes before the first start code belong to no NAL unit and are left out; if there is no start code at all, the
        /// access unit is taken as one NAL unit. A start code with nothing after it is left out too.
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

        /// <summary>The length of a start code at the start of the data: 3 or 4 bytes, or 0 if there is none.</summary>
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

        /// <summary>The position of the next start code, 3 or 4 bytes long, at or after <paramref name="from"/>, or -1.</summary>
        internal static int NextStartCode(ReadOnlySpan<byte> data, int from, out int length)
        {
            // the first 00 00 01, found by a vectorized search; with a zero before it, at or after from, a 4-byte one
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
