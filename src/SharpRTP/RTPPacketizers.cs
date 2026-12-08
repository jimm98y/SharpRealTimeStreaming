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
    /// The packets of the encoded frames of a stream, of a payload format: one of <see cref="RTPPayloadFormats.CreatePacketizer"/>
    /// a stream, used of one thread at a time. Of no transport: it writes payloads, the caller the RTP header around them.
    /// </summary>
    public interface IRTPPacketizer
    {
        /// <summary>
        /// A frame's payloads, each written to the writer, of the RTP timestamp given or of others its payload format says;
        /// the last of the frame marked, as the format says.
        /// </summary>
        /// <returns>False where the writer did not send a packet of it.</returns>
        bool Packetize(ReadOnlySpan<byte> frame, uint timestamp, IRTPPayloadWriter writer);

        /// <summary>
        /// Whether a decoder given the frame, and nothing before it, could start on it: of video, a key frame, or the
        /// parameter sets or sequence header sent before one - H.264's IDR or SPS, H.265's and H.266's IRAP or parameter
        /// sets, AV1's sequence header, a key frame of VP8 or VP9, an I-VOP of MPEG-4 Visual; of audio and of images, every
        /// frame. Where a viewer joining is to start.
        /// </summary>
        bool IsKeyFrame(ReadOnlySpan<byte> frame);
    }

    /// <summary>
    /// A packetizer of NAL units - of H.264, H.265 and H.266, those of <see cref="RTPPayloadFormats.CreatePacketizer"/> - that
    /// takes an access unit's NAL units apart, as a demultiplexer or an encoder gives them, not joined in Annex B first: the
    /// same packets, of no copy of the access unit.
    /// </summary>
    public interface IRTPNalUnitPacketizer : IRTPPacketizer
    {
        /// <summary>
        /// An access unit's NAL units, in decoding order, each of no start code - one of 3 or 4 bytes is passed over -
        /// written to the writer as of <see cref="IRTPPacketizer.Packetize"/>; the last packet marked. The NAL units are
        /// the caller's again once it returns.
        /// </summary>
        /// <returns>False where the writer did not send a packet of it.</returns>
        bool Packetize(IReadOnlyList<ReadOnlyMemory<byte>> nalUnits, uint timestamp, IRTPPayloadWriter writer);

        /// <summary>Of <see cref="IRTPPacketizer.IsKeyFrame"/>, of an access unit's NAL units apart.</summary>
        bool IsKeyFrame(IReadOnlyList<ReadOnlyMemory<byte>> nalUnits);
    }

    /// <summary>Where a packetizer's payloads go: of each, a packet of the caller's RTP header, its next sequence number.</summary>
    public interface IRTPPayloadWriter
    {
        /// <summary>
        /// The largest payload a packet is to take: of the MTU, room for the IP, UDP and RTP headers, and of whatever else
        /// wraps a packet - header extensions, SRTP, RTX, FEC, the interleaved framing of RTSP.
        /// </summary>
        int MaxPayload { get; }

        /// <summary>Sends a payload, of its RTP timestamp and marker. False of none sent. The payload is the packetizer's again once it returns.</summary>
        bool Write(ReadOnlySpan<byte> payload, uint timestamp, bool marker);
    }

    /// <summary>
    /// A writer that takes a payload in two parts - the payload format's header, then the frame's data - and puts them
    /// together itself as it makes the packet: of a frame cut into packets, a copy of its data fewer than of
    /// <see cref="IRTPPayloadWriter.Write"/>. Packetizers use it where a writer has it.
    /// </summary>
    public interface IRTPPayloadPartsWriter : IRTPPayloadWriter
    {
        /// <summary>
        /// Sends a payload of its header and data, of its RTP timestamp and marker - of at most <see cref="IRTPPayloadWriter.MaxPayload"/>
        /// bytes together. False of none sent. Both are the packetizer's again once it returns.
        /// </summary>
        bool Write(ReadOnlySpan<byte> header, ReadOnlySpan<byte> data, uint timestamp, bool marker);
    }

    /// <summary>
    /// The encoded frames of the packets of a stream, of a payload format: one of <see cref="RTPPayloadFormats.CreateDepacketizer"/>
    /// a source, given its packets in order - reordered, of the retransmissions of those lost in their places - on one
    /// thread at a time.
    /// </summary>
    public interface IRTPDepacketizer
    {
        /// <summary>
        /// A packet, of its payload, sequence number, timestamp and marker: of each frame it makes whole,
        /// <see cref="IRTPFrameSink.Frame"/>; of one dropped, of a packet lost, <see cref="IRTPFrameSink.Lost"/>. The payload
        /// is the caller's again once it returns.
        /// </summary>
        void Depacketize(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker, IRTPFrameSink sink);
    }

    /// <summary>
    /// A depacketizer that reads the RTP header extensions of its payload format: given a packet's before the packet's
    /// <see cref="IRTPDepacketizer.Depacketize"/>. Of JPEG, the extension of ONVIF of an image's size - of one larger than
    /// 2040 pixels, of none in the JPEG header (ONVIF Streaming Specification, JPEG over RTP) - alone or after ONVIF's
    /// replay extension.
    /// </summary>
    public interface IRTPHeaderExtensionReader
    {
        /// <summary>
        /// A packet's header extension (RFC 3550 5.3.1): its 16 bits defined of the profile, and its data after its length.
        /// One not of the format is passed over; the data is the caller's again once it returns.
        /// </summary>
        void ReadHeaderExtension(ushort profile, ReadOnlySpan<byte> data);
    }

    /// <summary>Where a depacketizer's frames go.</summary>
    public interface IRTPFrameSink
    {
        /// <summary>A frame whole, of its bytes - the depacketizer's own again once it returns - and its RTP timestamp.</summary>
        void Frame(byte[] buffer, int offset, int count, uint timestamp);

        /// <summary>
        /// A frame dropped, of a packet lost - or, of VP8, VP9 and AV1, of no key frame or sequence header before it: of
        /// video, a key frame to be asked for.
        /// </summary>
        void Lost();
    }
}
