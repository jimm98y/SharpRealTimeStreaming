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
    /// The frames of a track of VP8 sent (RFC 7741): each packet of a payload descriptor of X and a picture ID of 15 bits,
    /// S and a partition index of 0 on a frame's first packet - the frame split of the size of a packet, not of its
    /// partitions. The last packet is marked. Of one buffer reused: sending allocates nothing.
    /// </summary>
    internal sealed class Vp8Packetizer : IRTPPacketizer
    {
        private const int DescriptorLength = 4;

        private int _maxPayload;
        private byte[] _packet;
        private int _pictureId = new Random().Next(0x8000);

        /// <summary>Sends a frame at its RTP timestamp.</summary>
        /// <returns>False where the writer did not send a packet of it.</returns>
        public bool Packetize(ReadOnlySpan<byte> frame, uint timestamp, IRTPPayloadWriter writer)
        {
            _maxPayload = PacketBuffer.Ensure(ref _packet, writer);
            if (frame.IsEmpty)
                return true;
            _pictureId = (_pictureId + 1) & 0x7FFF;
            bool sent = true;
            for (int offset = 0; offset < frame.Length;)
            {
                // X, S of the first, PID 0; I; M and the picture ID of 15 bits
                _packet[0] = (byte)(0x80 | (offset == 0 ? 0x10 : 0));
                _packet[1] = 0x80;
                _packet[2] = (byte)(0x80 | (_pictureId >> 8));
                _packet[3] = (byte)_pictureId;
                int size = Math.Min(_maxPayload - DescriptorLength, frame.Length - offset);
                bool end = offset + size == frame.Length;
                var data = frame.Slice(offset, size);
                offset += size;
                sent &= PacketBuffer.Write(writer, _packet, DescriptorLength, data, timestamp, end);
            }
            return sent;
        }

        public bool IsKeyFrame(ReadOnlySpan<byte> frame) => Vp8.IsKeyFrame(frame);
    }

    /// <summary>
    /// The frames of the packets of a track of VP8 (RFC 7741): each the payloads of its packets, of their payload
    /// descriptors, from S of partition 0 to the marker. One of a packet lost - a gap of sequence numbers, a marker missed,
    /// a first packet not the start of partition 0 - is dropped whole.
    /// </summary>
    internal sealed class Vp8Depacketizer : IFrameDepacketizer
    {
        private readonly AccessUnitBuffer _unit = new AccessUnitBuffer();
        private bool _begun;

        /// <summary>The last frame made whole, its first <see cref="Length"/> bytes; reused for the next.</summary>
        public byte[] Buffer => _unit.Buffer;

        /// <summary>The bytes of the frame in <see cref="Buffer"/>.</summary>
        public int Length => _unit.Length;

        /// <summary>The frames dropped so far.</summary>
        public int Dropped => _unit.Dropped;

        /// <summary>A packet's payload, of its sequence number, timestamp and marker.</summary>
        public AccessUnitState Add(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker)
        {
            var state = _unit.Begin(sequenceNumber, timestamp, out bool begun);
            if (begun)
                _begun = false;
            int header = Vp8.DescriptorLength(payload);
            if (header < 0)
            {
                _unit.Broken = true;
            }
            else
            {
                // S of partition 0: the frame's start - of a gap before it, packets of the frame before it lost, not of this
                if ((payload[0] & 0x1F) == 0x10)
                {
                    _begun = true;
                    if (begun)
                        _unit.Broken = false;
                }
                else if (!_begun)
                    _unit.Broken = true; // of a frame whose start was lost
                _unit.Append(payload.Slice(header));
            }
            return _unit.End(state, marker);
        }
    }

    internal static class Vp8
    {
        /// <summary>Whether a frame is a key frame (RFC 6386 9.1): of its frame tag's P of 0, then the start code 9D 01 2A.</summary>
        internal static bool IsKeyFrame(ReadOnlySpan<byte> frame) =>
            frame.Length >= 10 && (frame[0] & 0x01) == 0 && frame[3] == 0x9D && frame[4] == 0x01 && frame[5] == 0x2A;

        /// <summary>The length of a payload descriptor (RFC 7741 4.2), or -1 of one cut short.</summary>
        internal static int DescriptorLength(ReadOnlySpan<byte> payload)
        {
            if (payload.Length < 1)
                return -1;
            if ((payload[0] & 0x80) == 0)
                return 1;
            if (payload.Length < 2)
                return -1;
            byte extension = payload[1];
            int n = 2;
            if ((extension & 0x80) != 0) // I: a picture ID of 7 bits, or of 15 of M
            {
                if (n >= payload.Length)
                    return -1;
                n += (payload[n] & 0x80) != 0 ? 2 : 1;
            }
            if ((extension & 0x40) != 0) // L: TL0PICIDX
                n++;
            if ((extension & 0x30) != 0) // T or K: TID, Y and KEYIDX
                n++;
            return n <= payload.Length ? n : -1;
        }
    }
}
