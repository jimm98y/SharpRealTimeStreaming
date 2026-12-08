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
    /// The frames of a stream of AMR or AMR-WB sent (RFC 4867), of the storage format (RFC 4867 5.3) - each frame a header
    /// byte of its type and quality, then its speech bytes - one or more of them: as many in a packet as fit, of no mode
    /// request, octet-aligned or bandwidth-efficient as the fmtp says; each packet of the timestamp of its first frame, and
    /// marked. No interleaving, no CRC.
    /// </summary>
    internal sealed class AmrPacketizer : IRTPPacketizer
    {
        private readonly bool _wideband, _octetAligned;
        private byte[] _packet;

        public AmrPacketizer(RTPPayloadFormat format)
        {
            _wideband = Amr.IsWideband(format);
            _octetAligned = Amr.Check(format);
        }

        public bool Packetize(ReadOnlySpan<byte> frames, uint timestamp, IRTPPayloadWriter writer)
        {
            int maxPayload = PacketBuffer.Ensure(ref _packet, writer);
            bool sent = true;
            for (int at = 0; at < frames.Length;)
            {
                // the frames of the next packet: as many as fit
                int count = 0, bits = _octetAligned ? 8 : 4, end = at;
                while (end < frames.Length)
                {
                    int type = (frames[end] >> 3) & 0x0F;
                    int speech = Amr.SpeechBits(_wideband, type);
                    if (speech < 0 || end + 1 + ((speech + 7) >> 3) > frames.Length)
                        return false; // a frame of no type, or one cut short
                    int more = _octetAligned ? 8 + ((speech + 7) >> 3) * 8 : 6 + speech;
                    if (count > 0 && (bits + more + 7) >> 3 > maxPayload)
                        break;
                    bits += more;
                    count++;
                    end += 1 + ((speech + 7) >> 3);
                }
                if ((bits + 7) >> 3 > maxPayload)
                    return false;

                var packet = new BitWriter(_packet);
                packet.Write(15, 4); // CMR: no mode request
                if (_octetAligned)
                    packet.Write(0, 4); // of 4 bits reserved
                for (int i = 0, frame = at; i < count; i++)
                {
                    // F, FT, Q, of 2 bits reserved octet-aligned
                    int type = (frames[frame] >> 3) & 0x0F;
                    packet.Write(i + 1 < count ? 1 : 0, 1);
                    packet.Write(type, 4);
                    packet.Write((frames[frame] >> 2) & 1, 1);
                    if (_octetAligned)
                        packet.Write(0, 2);
                    frame += 1 + ((Amr.SpeechBits(_wideband, type) + 7) >> 3);
                }
                for (int i = 0, frame = at; i < count; i++)
                {
                    int speech = Amr.SpeechBits(_wideband, (frames[frame] >> 3) & 0x0F);
                    int bytes = (speech + 7) >> 3;
                    packet.Write(frames.Slice(frame + 1, bytes), _octetAligned ? bytes * 8 : speech);
                    frame += 1 + bytes;
                }
                sent &= writer.Write(_packet.AsSpan(0, packet.Bytes), timestamp, true);
                timestamp = unchecked(timestamp + (uint)(count * Amr.FrameDuration(_wideband)));
                at = end;
            }
            return sent;
        }

        public bool IsKeyFrame(ReadOnlySpan<byte> frames) => true;
    }

    /// <summary>
    /// The frames of the packets of a stream of AMR or AMR-WB (RFC 4867), octet-aligned or bandwidth-efficient as the fmtp
    /// says: each of the storage format, of its header byte, of the packet's timestamp and its place in it. No
    /// interleaving, no CRC.
    /// </summary>
    internal sealed class AmrDepacketizer : IRTPDepacketizer
    {
        private readonly bool _wideband, _octetAligned;
        private readonly byte[] _frame = new byte[64];
        private int[] _types = new int[16];

        public AmrDepacketizer(RTPPayloadFormat format)
        {
            _wideband = Amr.IsWideband(format);
            _octetAligned = Amr.Check(format);
        }

        public void Depacketize(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker, IRTPFrameSink sink)
        {
            if (_octetAligned)
            {
                Octets(payload, timestamp, sink);
                return;
            }
            var bits = new BitReader(payload);
            bits.Skip(_octetAligned ? 8 : 4); // CMR
            int count = 0;
            for (bool more = true; more && bits.Ok;)
            {
                more = bits.Read(1) != 0;
                int type = bits.Read(4);
                int quality = bits.Read(1);
                if (_octetAligned)
                    bits.Skip(2);
                if (!bits.Ok || Amr.SpeechBits(_wideband, type) < 0)
                    return; // a table of contents cut short, or of a frame of no type
                if (count == _types.Length)
                    Array.Resize(ref _types, count * 2);
                _types[count++] = (type << 3) | (quality << 2);
            }
            for (int i = 0; i < count; i++)
            {
                int speech = Amr.SpeechBits(_wideband, _types[i] >> 3);
                int bytes = (speech + 7) >> 3;
                _frame[0] = (byte)_types[i];
                var frame = new BitWriter(_frame.AsSpan(1));
                for (int left = speech; left > 0; left -= 8)
                    frame.Write(bits.Read(Math.Min(8, left)), Math.Min(8, left));
                if (_octetAligned)
                    bits.Skip(bytes * 8 - speech);
                if (!bits.Ok)
                    return; // the speech of a frame cut short
                if (bytes * 8 > speech)
                    _frame[bytes] &= (byte)(0xFF << (bytes * 8 - speech)); // the padding of 0 bits
                sink.Frame(_frame, 0, 1 + bytes, unchecked(timestamp + (uint)(i * Amr.FrameDuration(_wideband))));
            }
        }

        // octet-aligned (RFC 4867 4.4): the CMR, the table of contents a byte each, then each frame of whole bytes - copied as they are
        private void Octets(ReadOnlySpan<byte> payload, uint timestamp, IRTPFrameSink sink)
        {
            int count = 0;
            for (int at = 1; ; at++)
            {
                if (at >= payload.Length || Amr.SpeechBits(_wideband, (payload[at] >> 3) & 0x0F) < 0)
                    return; // a table of contents cut short, or of a frame of no type
                count++;
                if ((payload[at] & 0x80) == 0)
                    break;
            }
            int speechAt = 1 + count;
            for (int i = 0; i < count; i++)
            {
                byte toc = payload[1 + i];
                int speech = Amr.SpeechBits(_wideband, (toc >> 3) & 0x0F);
                int bytes = (speech + 7) >> 3;
                if (speechAt + bytes > payload.Length)
                    return; // the speech of a frame cut short
                _frame[0] = (byte)(toc & 0x7C);
                payload.Slice(speechAt, bytes).CopyTo(_frame.AsSpan(1));
                speechAt += bytes;
                if (bytes * 8 > speech)
                    _frame[bytes] &= (byte)(0xFF << (bytes * 8 - speech)); // the padding of 0 bits
                sink.Frame(_frame, 0, 1 + bytes, unchecked(timestamp + (uint)(i * Amr.FrameDuration(_wideband))));
            }
        }
    }

    internal static class Amr
    {
        // the bits of speech of each frame type (3GPP TS 26.101, 26.201): of a type of none, -1; of NO_DATA and SPEECH_LOST, 0
        private static readonly int[] Narrowband = { 95, 103, 118, 134, 148, 159, 204, 244, 39, -1, -1, -1, -1, -1, -1, 0 };
        private static readonly int[] Wideband = { 132, 177, 253, 285, 317, 365, 397, 461, 477, 40, -1, -1, -1, -1, 0, 0 };

        internal static bool IsWideband(RTPPayloadFormat format) => string.Equals(format.Name, "AMR-WB", StringComparison.OrdinalIgnoreCase);

        internal static int SpeechBits(bool wideband, int type) => (wideband ? Wideband : Narrowband)[type & 0x0F];

        /// <summary>A frame's samples, of 20 ms: of AMR at 8 kHz, of AMR-WB at 16 kHz.</summary>
        internal static int FrameDuration(bool wideband) => wideband ? 320 : 160;

        /// <summary>Whether octet-aligned; of interleaving, CRCs, robust sorting or more channels than one, an exception.</summary>
        internal static bool Check(RTPPayloadFormat format)
        {
            if (format.GetInt("interleaving", 0) > 0 || format.GetInt("crc", 0) != 0 || format.GetInt("robust-sorting", 0) != 0 || format.Channels > 1)
                throw new NotSupportedException($"Of AMR, interleaving, CRCs, robust sorting and channels more than one are not taken: {format}");
            return format.GetInt("octet-align", 0) == 1;
        }
    }
}
