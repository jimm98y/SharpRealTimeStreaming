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
    /// Sends the frames of a payload format with no header of its own, framed by the marker bit - MPEG-4 Visual
    /// (MP4V-ES, RFC 6416), ONVIF metadata: each frame is split into packet-sized pieces, the last one marked.
    /// </summary>
    internal sealed class MarkerFramedPacketizer : IRTPPacketizer
    {
        /// <summary>For documents such as metadata: a decoder could start on each one.</summary>
        internal static readonly MarkerFramedPacketizer Instance = new MarkerFramedPacketizer(false);

        /// <summary>For MPEG-4 Visual: a key frame is one with an I-VOP.</summary>
        internal static readonly MarkerFramedPacketizer Mpeg4Visual = new MarkerFramedPacketizer(true);

        private readonly bool _mpeg4Visual;

        private MarkerFramedPacketizer(bool mpeg4Visual) => _mpeg4Visual = mpeg4Visual;

        private static ReadOnlySpan<byte> StartCode => new byte[] { 0, 0, 1 };

        /// <summary>
        /// For MPEG-4 Visual, whether the frame's first VOP (ISO 14496-2 6.2.5) is an I-VOP; true if it has none (headers
        /// only). For other formats, true.
        /// </summary>
        public bool IsKeyFrame(ReadOnlySpan<byte> frame)
        {
            if (!_mpeg4Visual)
                return true;
            for (int i = 0; i + 4 < frame.Length; i++)
            {
                // a VOP's start code, then the 2-bit vop_coding_type: 0 means an I-VOP
                if (frame[i] == 0 && frame[i + 1] == 0 && frame[i + 2] == 1 && frame[i + 3] == 0xB6)
                    return (frame[i + 4] >> 6) == 0;
            }
            return true;
        }

        public bool Packetize(ReadOnlySpan<byte> frame, uint timestamp, IRTPPayloadWriter writer)
        {
            if (writer == null)
                throw new ArgumentNullException(nameof(writer));
            int maxPayload = writer.MaxPayload;
            if (maxPayload < PacketBuffer.MinPayload)
                throw new ArgumentException($"A writer's largest payload of {maxPayload} bytes: at least {PacketBuffer.MinPayload}", nameof(writer));
            bool sent = true;
            for (int offset = 0; offset < frame.Length;)
            {
                int size = Math.Min(maxPayload, frame.Length - offset);
                if (_mpeg4Visual && size < frame.Length - offset)
                {
                    // for MPEG-4 Visual, if there is a start code in the packet's second half, end the packet before it:
                    //  the next one then begins at a header (RFC 6416 5.1), so losing a packet does not make the next unreadable
                    int half = maxPayload / 2;
                    int at = frame.Slice(offset + half, maxPayload - half).LastIndexOf(StartCode);
                    if (at > 0)
                        size = half + at;
                }
                sent &= writer.Write(frame.Slice(offset, size), timestamp, offset + size == frame.Length);
                offset += size;
            }
            return sent;
        }
    }

    /// <summary>
    /// Reassembles frames from the packets of a payload format framed by the marker bit: each frame is the payloads of
    /// one timestamp up to the marker. A frame with a lost packet - a gap in sequence numbers, a missed marker - is
    /// dropped whole.
    /// </summary>
    internal sealed class MarkerFramedDepacketizer : IFrameDepacketizer
    {
        private readonly AccessUnitBuffer _unit = new AccessUnitBuffer();

        public byte[] Buffer => _unit.Buffer;

        public int Length => _unit.Length;

        public int Dropped => _unit.Dropped;

        public AccessUnitState Add(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker)
        {
            var state = _unit.Begin(sequenceNumber, timestamp, out _);
            _unit.Append(payload);
            return _unit.End(state, marker);
        }
    }

    /// <summary>
    /// Sends the packets of an MPEG-2 transport stream (RFC 2250 2): as many of its 188-byte packets in each payload as
    /// fit, without a marker. The data given is assumed to be whole transport packets.
    /// </summary>
    internal sealed class TransportStreamPacketizer : IRTPPacketizer
    {
        internal const int PacketSize = 188;

        internal static readonly TransportStreamPacketizer Instance = new TransportStreamPacketizer();

        /// <summary>True: in a transport stream, the packets themselves signal where its programs can be started.</summary>
        public bool IsKeyFrame(ReadOnlySpan<byte> packets) => true;

        public bool Packetize(ReadOnlySpan<byte> packets, uint timestamp, IRTPPayloadWriter writer)
        {
            if (writer == null)
                throw new ArgumentNullException(nameof(writer));
            int size = writer.MaxPayload / PacketSize * PacketSize;
            if (size == 0)
                throw new ArgumentException($"A writer's largest payload of {writer.MaxPayload} bytes: at least {PacketSize}", nameof(writer));
            bool sent = true;
            for (int offset = 0; offset < packets.Length; offset += size)
                sent &= writer.Write(packets.Slice(offset, Math.Min(size, packets.Length - offset)), timestamp, false);
            return sent;
        }
    }
}
