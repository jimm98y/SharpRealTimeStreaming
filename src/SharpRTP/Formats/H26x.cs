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
    /// <summary>The codecs of NAL units: of the size of the NAL unit header, and where its type is.</summary>
    internal enum H26xCodec
    {
        H264,
        H265,
        H266,
    }

    /// <summary>
    /// The access units of a track of H.264 (RFC 6184), H.265 (RFC 7798) or H.266 (RFC 9328) sent: of Annex B, each NAL unit
    /// in a packet of its own, small ones together in one (STAP-A, AP) and large ones in fragments (FU-A, FU), the last
    /// packet marked. Packet mode 1 (non-interleaved), which every WebRTC endpoint takes; of H.265 and H.266, no DONL. Of
    /// one buffer reused: sending allocates nothing. Of its NAL units apart, the same packets as of them in Annex B.
    /// </summary>
    internal sealed class H26xPacketizer : IRTPNalUnitPacketizer
    {
        private readonly H26xCodec _codec;
        private readonly int _header;
        private int _maxPayload;
        private byte[] _packet;
        // NAL units waiting to go together in one packet: of each, its index of a list of them, and where it is in it or in the access unit
        private int[] _pendingUnit = Array.Empty<int>(), _pendingStart = Array.Empty<int>(), _pendingLength = Array.Empty<int>();
        private int _pending, _pendingSize;

        public H26xPacketizer(H26xCodec codec)
        {
            _codec = codec;
            _header = H26x.HeaderLength(codec);
        }

        /// <summary>
        /// Sends an access unit of Annex B, of its start codes of 3 or 4 bytes, at its RTP timestamp, in payloads of the
        /// writer's size at most: of a NAL unit larger, fragments.
        /// </summary>
        /// <returns>False where the writer did not send a packet of it.</returns>
        public bool Packetize(ReadOnlySpan<byte> accessUnit, uint timestamp, IRTPPayloadWriter writer)
        {
            Begin(writer);
            bool sent = true;
            int start = H26x.NextStartCode(accessUnit, 0, out int code);
            if (start < 0 && accessUnit.Length > 0)
                (start, code) = (0, 0); // of no start code, one NAL unit
            while (start >= 0)
            {
                int next = H26x.NextStartCode(accessUnit, start + code, out int nextCode);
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
                int code = H26x.StartCodeLength(nal);
                sent &= Add(default, nalUnits, i, code, nal.Length - code, i == count - 1, timestamp, writer);
            }
            return sent;
        }

        /// <summary>Whether the access unit has a NAL unit of a random access point, or a parameter set sent before one.</summary>
        public bool IsKeyFrame(ReadOnlySpan<byte> accessUnit) => H26x.IsKeyFrame(_codec, accessUnit);

        /// <summary>Whether a NAL unit of the access unit's is of a random access point, or a parameter set sent before one.</summary>
        public bool IsKeyFrame(IReadOnlyList<ReadOnlyMemory<byte>> nalUnits)
        {
            if (nalUnits == null)
                throw new ArgumentNullException(nameof(nalUnits));
            for (int i = 0; i < nalUnits.Count; i++)
            {
                var nal = nalUnits[i].Span;
                if (H26x.IsKeyNalUnit(_codec, nal.Slice(H26x.StartCodeLength(nal))))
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
            int length;
            if (_codec == H26xCodec.H266)
            {
                // F of any, the lowest layer and temporal id of them all, of type 28 (RFC 9328 4.3.2)
                int f = 0, layer = 63, tid = 7;
                for (int i = 0; i < count; i++)
                {
                    var nal = Pending(accessUnit, units, i);
                    f |= nal[0] & 0x80;
                    layer = Math.Min(layer, nal[0] & 0x3F);
                    tid = Math.Min(tid, nal[1] & 7);
                }
                packet[0] = (byte)(f | layer);
                packet[1] = (byte)((28 << 3) | tid);
                length = 2;
            }
            else if (_codec == H26xCodec.H265)
            {
                // F of any, the lowest layer and temporal id of them all, of type 48 (RFC 7798 4.4.2)
                int f = 0, layer = 63, tid = 7;
                for (int i = 0; i < count; i++)
                {
                    var nal = Pending(accessUnit, units, i);
                    f |= nal[0] & 0x80;
                    layer = Math.Min(layer, ((nal[0] & 1) << 5) | (nal[1] >> 3));
                    tid = Math.Min(tid, nal[1] & 7);
                }
                packet[0] = (byte)(f | (48 << 1) | (layer >> 5));
                packet[1] = (byte)(((layer & 0x1F) << 3) | tid);
                length = 2;
            }
            else
            {
                // F of any, the highest NRI of them, of type 24 (RFC 6184 5.7.1)
                int f = 0, nri = 0;
                for (int i = 0; i < count; i++)
                {
                    byte nal = Pending(accessUnit, units, i)[0];
                    f |= nal & 0x80;
                    nri = Math.Max(nri, nal & 0x60);
                }
                packet[0] = (byte)(f | nri | 24);
                length = 1;
            }
            for (int i = 0; i < count; i++)
            {
                packet[length++] = (byte)(_pendingLength[i] >> 8);
                packet[length++] = (byte)_pendingLength[i];
                Pending(accessUnit, units, i).CopyTo(packet.Slice(length));
                length += _pendingLength[i];
            }
            return writer.Write(packet.Slice(0, length), timestamp, marker);
        }

        // a NAL unit larger than a packet: its header in the fragments' own, its type in each fragment's header (RFC 6184 5.8,
        // RFC 7798 4.4.3, RFC 9328 4.3.3); of H.266, P on the last fragment of the access unit's last NAL unit
        private bool Fragment(ReadOnlySpan<byte> nal, uint timestamp, IRTPPayloadWriter writer, bool last)
        {
            var packet = _packet.AsSpan();
            int header = _header;
            int type = H26x.Type(_codec, nal);
            if (_codec == H26xCodec.H266)
            {
                packet[0] = nal[0];
                packet[1] = (byte)((29 << 3) | (nal[1] & 7));
            }
            else if (_codec == H26xCodec.H265)
            {
                packet[0] = (byte)((nal[0] & 0x81) | (49 << 1));
                packet[1] = nal[1];
            }
            else
            {
                packet[0] = (byte)((nal[0] & 0xE0) | 28);
            }
            bool sent = true;
            for (int offset = header; offset < nal.Length;)
            {
                int size = Math.Min(_maxPayload - header - 1, nal.Length - offset);
                bool end = offset + size == nal.Length;
                packet[header] = (byte)(type | (offset == header ? 0x80 : 0) | (end ? 0x40 : 0) | (_codec == H26xCodec.H266 && last && end ? 0x20 : 0));
                var data = nal.Slice(offset, size);
                offset += size;
                sent &= PacketBuffer.Write(writer, _packet, header + 1, data, timestamp, last && end);
            }
            return sent;
        }
    }

    /// <summary>
    /// The access units of the packets of a track of H.264 (RFC 6184), H.265 (RFC 7798) or H.266 (RFC 9328), as Annex B of
    /// start codes of 4 bytes: of single NAL units, aggregates (STAP-A, AP) and fragments (FU-A, FU), of packets in order.
    /// One of a packet lost - a gap of sequence numbers, a marker missed - is dropped whole.
    /// </summary>
    internal sealed class H26xDepacketizer : IFrameDepacketizer
    {
        private readonly H26xCodec _codec;
        private readonly int _header;
        // of H.265 and H.266, the decoding order numbers of the payloads: DONL of a NAL unit, of an aggregate's first, of a fragmented one's first fragment; DOND of an aggregate's others
        private readonly bool _donl;
        private readonly AccessUnitBuffer _unit = new AccessUnitBuffer();

        /// <param name="codec">The codec.</param>
        /// <param name="donl">Of H.265 and H.266, the payloads of decoding order numbers (RFC 7798 4.4, RFC 9328 4.3): of a format of sprop-max-don-diff or sprop-depack-buf-nalus above 0, <see cref="HasDonl"/>. Taken as in decoding order, as they come.</param>
        public H26xDepacketizer(H26xCodec codec, bool donl = false)
        {
            _codec = codec;
            _header = H26x.HeaderLength(codec);
            _donl = codec != H26xCodec.H264 && donl;
        }

        /// <summary>Of a format of H.265 or H.266, whether its payloads have decoding order numbers (RFC 7798 7.1, RFC 9328 7.1).</summary>
        internal static bool HasDonl(RTPPayloadFormat format) =>
            format.GetInt("sprop-max-don-diff", 0) > 0 || format.GetInt("sprop-depack-buf-nalus", 0) > 0;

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
                int type = H26x.Type(_codec, payload);
                if (type == H26x.Aggregate(_codec))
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
                else if (type == H26x.Fragment(_codec))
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
                        if (_codec == H26xCodec.H266)
                        {
                            nalHeader[0] = payload[0];
                            nalHeader[1] = (byte)(((fu & 0x1F) << 3) | (payload[1] & 7));
                        }
                        else if (_codec == H26xCodec.H265)
                        {
                            nalHeader[0] = (byte)((payload[0] & 0x81) | ((fu & 0x3F) << 1));
                            nalHeader[1] = payload[1];
                        }
                        else
                        {
                            nalHeader[0] = (byte)((payload[0] & 0xE0) | (fu & 0x1F));
                        }
                        Append(nalHeader.Slice(0, header), true);
                    }
                    Append(payload.Slice(data), false);
                }
                else if (_codec == H26xCodec.H264 ? type == 25 || type == 26 || type == 27 || type == 29 || type == 0 || type >= 30 : _codec == H26xCodec.H265 && type == 50)
                {
                    // of H.264's interleaved mode (STAP-B, MTAP, FU-B) or a type of none, or of H.265's PACI: not taken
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

    internal static class H26x
    {
        internal static int HeaderLength(H26xCodec codec) => codec == H26xCodec.H264 ? 1 : 2;

        /// <summary>The type of a NAL unit, or of a payload, of its header.</summary>
        internal static int Type(H26xCodec codec, ReadOnlySpan<byte> nal) => codec switch
        {
            H26xCodec.H264 => nal[0] & 0x1F,
            H26xCodec.H265 => (nal[0] >> 1) & 0x3F,
            _ => nal[1] >> 3,
        };

        /// <summary>
        /// Whether an access unit of Annex B - or a NAL unit of no start code - has a NAL unit a decoder could start on: of
        /// H.264, an IDR (5) or an SPS (7); of H.265, an IRAP (16 to 23) or a VPS, SPS or PPS (32 to 34); of H.266, an IRAP
        /// (7 to 10) or a parameter set (12 to 16) - the parameter sets sent just before the picture they describe.
        /// </summary>
        internal static bool IsKeyFrame(H26xCodec codec, ReadOnlySpan<byte> accessUnit)
        {
            int start = NextStartCode(accessUnit, 0, out int code);
            if (start < 0)
                (start, code) = (0, 0);
            while (start >= 0 && start < accessUnit.Length)
            {
                int next = NextStartCode(accessUnit, start + code, out int nextCode);
                var nal = accessUnit.Slice(start + code, (next < 0 ? accessUnit.Length : next) - start - code);
                if (IsKeyNalUnit(codec, nal))
                    return true;
                // of H.264 and H.265, the parameter sets before the first slice, and every slice of a picture of one type:
                // of a slice not of a random access point, none after it is (of H.266, a picture's types may be mixed)
                if (codec != H26xCodec.H266 && nal.Length >= HeaderLength(codec) && IsSlice(codec, Type(codec, nal)))
                    return false;
                start = next;
                code = nextCode;
            }
            return false;
        }

        /// <summary>Whether a NAL unit, of no start code, is of a random access point or a parameter set sent before one: of its header alone.</summary>
        internal static bool IsKeyNalUnit(H26xCodec codec, ReadOnlySpan<byte> nal)
        {
            if (nal.Length < HeaderLength(codec))
                return false;
            int type = Type(codec, nal);
            return codec switch
            {
                H26xCodec.H264 => type == 5 || type == 7,
                H26xCodec.H265 => (type >= 16 && type <= 23) || (type >= 32 && type <= 34),
                _ => (type >= 7 && type <= 10) || (type >= 12 && type <= 16),
            };
        }

        // a NAL unit of a coded slice (H.264 7.4.1, H.265 7.4.2.2)
        private static bool IsSlice(H26xCodec codec, int type) =>
            codec == H26xCodec.H264 ? type >= 1 && type <= 5 : type >= 0 && type <= 31;

        /// <summary>The payload type of an aggregate: STAP-A, AP.</summary>
        internal static int Aggregate(H26xCodec codec) => codec switch { H26xCodec.H264 => 24, H26xCodec.H265 => 48, _ => 28 };

        /// <summary>The payload type of a fragment: FU-A, FU.</summary>
        internal static int Fragment(H26xCodec codec) => codec switch { H26xCodec.H264 => 28, H26xCodec.H265 => 49, _ => 29 };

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
