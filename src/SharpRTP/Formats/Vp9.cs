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
    /// The frames of a track of VP9 sent (RFC 9628), of one spatial layer, in non-flexible mode: each packet of a
    /// payload descriptor of a picture ID of 15 bits, B on a frame's first packet, E on its last, P on a frame not a key
    /// frame; a key frame's first of the scalability structure, of its size. The last packet is marked. A superframe goes
    /// as it is, one frame. Of one buffer reused: sending allocates nothing.
    /// </summary>
    internal sealed class Vp9Packetizer : IRTPPacketizer
    {
        private int _maxPayload;
        private byte[] _packet;
        private int _pictureId = new Random().Next(0x8000);

        /// <summary>Sends a frame, or a superframe, at its RTP timestamp.</summary>
        /// <returns>False where the writer did not send a packet of it.</returns>
        public bool Packetize(ReadOnlySpan<byte> frame, uint timestamp, IRTPPayloadWriter writer)
        {
            _maxPayload = PacketBuffer.Ensure(ref _packet, writer);
            if (frame.IsEmpty)
                return true;
            bool key = Vp9.TryReadKeyFrame(frame, out int width, out int height);
            _pictureId = (_pictureId + 1) & 0x7FFF;
            bool sent = true;
            for (int offset = 0; offset < frame.Length;)
            {
                bool first = offset == 0;
                bool scalability = first && key && width > 0;
                // I, P, B, then the picture ID of 15 bits (M); of a key frame's first, V and the scalability structure
                int length = 3;
                _packet[0] = (byte)(0x80 | (key ? 0 : 0x40) | (first ? 0x08 : 0) | (scalability ? 0x02 : 0));
                _packet[1] = (byte)(0x80 | (_pictureId >> 8));
                _packet[2] = (byte)_pictureId;
                if (scalability)
                {
                    // N_S of one spatial layer, Y: its size; no G
                    _packet[length++] = 0x10;
                    _packet[length++] = (byte)(width >> 8);
                    _packet[length++] = (byte)width;
                    _packet[length++] = (byte)(height >> 8);
                    _packet[length++] = (byte)height;
                }
                int size = Math.Min(_maxPayload - length, frame.Length - offset);
                bool end = offset + size == frame.Length;
                if (end)
                    _packet[0] |= 0x04;
                var data = frame.Slice(offset, size);
                offset += size;
                sent &= PacketBuffer.Write(writer, _packet, length, data, timestamp, end);
            }
            return sent;
        }

        public bool IsKeyFrame(ReadOnlySpan<byte> frame) => Vp9.IsKeyFrame(frame);
    }

    /// <summary>
    /// The frames of the packets of a track of VP9 (RFC 9628), of one spatial layer: each the payloads of its packets, of
    /// their payload descriptors, from B to the marker. One of a packet lost - a gap of sequence numbers, a marker missed,
    /// a first packet of no B - is dropped whole.
    /// </summary>
    internal sealed class Vp9Depacketizer : IFrameDepacketizer
    {
        private readonly AccessUnitBuffer _unit = new AccessUnitBuffer();
        private bool _begun;

        /// <summary>The last frame made whole, its first <see cref="Length"/> bytes; reused for the next.</summary>
        public byte[] Buffer => _unit.Buffer;

        /// <summary>The bytes of the frame in <see cref="Buffer"/>.</summary>
        public int Length => _unit.Length;

        /// <summary>The temporal units, or frames, dropped so far.</summary>
        public int Dropped => _unit.Dropped;

        /// <summary>A packet's payload, of its sequence number, timestamp and marker.</summary>
        public AccessUnitState Add(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker)
        {
            var state = _unit.Begin(sequenceNumber, timestamp, out bool begun);
            if (begun)
                _begun = false;
            int header = Vp9.DescriptorLength(payload);
            if (header < 0)
            {
                _unit.Broken = true;
            }
            else
            {
                // B of a picture's first packet: its start - of a gap before it, packets of the picture before it lost, not of this
                bool b = (payload[0] & 0x08) != 0;
                if (b && begun)
                {
                    _begun = true;
                    _unit.Broken = false;
                }
                else if (b)
                {
                    _begun = true;
                }
                else if (!_begun)
                    _unit.Broken = true; // of a frame whose start was lost
                _unit.Append(payload.Slice(header));
            }
            return _unit.End(state, marker);
        }
    }

    internal static class Vp9
    {
        /// <summary>The length of a payload descriptor (RFC 9628 4.2), or -1 of one cut short.</summary>
        internal static int DescriptorLength(ReadOnlySpan<byte> payload)
        {
            if (payload.Length < 1)
                return -1;
            byte first = payload[0];
            bool i = (first & 0x80) != 0, p = (first & 0x40) != 0, l = (first & 0x20) != 0, f = (first & 0x10) != 0, v = (first & 0x02) != 0;
            int n = 1;
            if (i)
            {
                if (n >= payload.Length)
                    return -1;
                n += (payload[n] & 0x80) != 0 ? 2 : 1;
            }
            if (l)
                n += f ? 1 : 2; // the layer indices, of TL0PICIDX in non-flexible mode
            if (f && p)
            {
                // P_DIFF, of N: up to 3
                for (int k = 0; k < 3; k++)
                {
                    if (n >= payload.Length)
                        return -1;
                    if ((payload[n++] & 0x01) == 0)
                        break;
                }
            }
            if (v)
            {
                if (n >= payload.Length)
                    return -1;
                byte ss = payload[n++];
                int spatial = (ss >> 5) + 1;
                if ((ss & 0x10) != 0)
                    n += spatial * 4;
                if ((ss & 0x08) != 0)
                {
                    if (n >= payload.Length)
                        return -1;
                    int pictures = payload[n++];
                    for (int k = 0; k < pictures; k++)
                    {
                        if (n >= payload.Length)
                            return -1;
                        n += 1 + ((payload[n] >> 2) & 3);
                    }
                }
            }
            return n <= payload.Length ? n : -1;
        }

        /// <summary>Whether a frame - of a superframe, its first, of the lowest spatial layer - is a key frame (VP9 6.2).</summary>
        internal static bool IsKeyFrame(ReadOnlySpan<byte> frame) => TryReadKeyFrame(frame, out _, out _);

        /// <summary>Whether a frame - of a superframe, its first - is a key frame (VP9 6.2), and of one, its size.</summary>
        internal static bool TryReadKeyFrame(ReadOnlySpan<byte> frame, out int width, out int height)
        {
            width = height = 0;
            var bits = new BitReader(frame);
            if (bits.Read(2) != 2)
                return false;
            int profile = bits.Read(1) | (bits.Read(1) << 1);
            if (profile == 3)
                bits.Read(1);
            if (bits.Read(1) != 0) // show_existing_frame
                return false;
            if (bits.Read(1) != 0) // frame_type: not KEY_FRAME
                return false;
            bits.Read(2); // show_frame, error_resilient_mode
            if (bits.Read(24) != 0x498342)
                return false;
            // color_config
            if (profile >= 2)
                bits.Read(1);
            if (bits.Read(3) != 7) // not CS_RGB
            {
                bits.Read(1);
                if (profile == 1 || profile == 3)
                    bits.Read(3);
            }
            else if (profile == 1 || profile == 3)
            {
                bits.Read(1);
            }
            int w = bits.Read(16) + 1, h = bits.Read(16) + 1;
            if (!bits.Ok)
                return true;
            (width, height) = (w, h);
            return true;
        }

    }
}
