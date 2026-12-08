// SharpRTSPServer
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
using SharpRTP;

namespace SharpRTSPServer
{
    /// <summary>
    /// The payloads of a SharpRTP packetizer made into the RTP packets of a frame: each rented of the frame's
    /// <see cref="RtpPackets"/>, its header written - version, marker, payload type and timestamp; the sequence number
    /// and SSRC are written just before it is sent - and the payload copied in after it.
    /// </summary>
    /// <remarks>
    /// Of the payload in parts - a payload format's header, then the frame's data - each is copied straight into the
    /// packet: the data of a frame cut into packets is copied once, from the caller's sample to the packet.
    /// </remarks>
    internal sealed class RtpPacketsWriter : IRTPPayloadPartsWriter
    {
        private const int RTP_HEADER_LENGTH = 12;

        /// <summary>The frame's packets, of the call that packetizes it.</summary>
        internal RtpPackets Packets;

        /// <summary>The track's payload type.</summary>
        internal int PayloadType;

        /// <summary>The track's payload MTU: of a packet, the payload's most bytes.</summary>
        public int MaxPayload { get; internal set; }

        public bool Write(ReadOnlySpan<byte> payload, uint timestamp, bool marker) =>
            Write(payload, ReadOnlySpan<byte>.Empty, timestamp, marker);

        public bool Write(ReadOnlySpan<byte> header, ReadOnlySpan<byte> data, uint timestamp, bool marker)
        {
            Span<byte> packet = Packets.Rent(RTP_HEADER_LENGTH + header.Length + data.Length).Span;
            RTPPacketUtil.WriteHeader(packet, RTPPacketUtil.RTP_VERSION, false, false, 0, marker, PayloadType);
            RTPPacketUtil.WriteTS(packet, timestamp);
            header.CopyTo(packet.Slice(RTP_HEADER_LENGTH));
            data.CopyTo(packet.Slice(RTP_HEADER_LENGTH + header.Length));
            return true;
        }
    }
}
