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
    /// Splits the encoded frames of a stream into packet payloads for a payload format: create one per stream with
    /// <see cref="RTPPayloadFormats.CreatePacketizer"/> and use it from one thread at a time. It does no transport: it
    /// writes payloads, and the caller wraps them in the RTP header.
    /// </summary>
    public interface IRTPPacketizer
    {
        /// <summary>
        /// Writes a frame's payloads to the writer, each with the RTP timestamp given or with others its payload format
        /// specifies; the frame's last payload is marked as the format specifies.
        /// </summary>
        /// <returns>False if the writer failed to send any of its packets.</returns>
        bool Packetize(ReadOnlySpan<byte> frame, uint timestamp, IRTPPayloadWriter writer);

        /// <summary>
        /// Whether a decoder given the frame, and nothing before it, could start on it: for video, a key frame, or the
        /// parameter sets or sequence header sent before one - H.264's IDR or SPS, H.265's and H.266's IRAP or parameter
        /// sets, AV1's sequence header, a VP8 or VP9 key frame, an MPEG-4 Visual I-VOP; for audio and images, every frame.
        /// This is where a joining viewer should start.
        /// </summary>
        bool IsKeyFrame(ReadOnlySpan<byte> frame);
    }

    /// <summary>
    /// A NAL unit packetizer - those that <see cref="RTPPayloadFormats.CreatePacketizer"/> returns for H.264, H.265 and
    /// H.266 - that accepts an access unit as separate NAL units, as a demultiplexer or an encoder produces them, instead
    /// of joined in Annex B first: the same packets, without copying the access unit.
    /// </summary>
    public interface IRTPNalUnitPacketizer : IRTPPacketizer
    {
        /// <summary>
        /// Writes an access unit's NAL units, in decoding order, each without a start code - a 3- or 4-byte one is
        /// skipped - to the writer as <see cref="IRTPPacketizer.Packetize"/> does; the last packet is marked. The caller
        /// gets the NAL units back once it returns.
        /// </summary>
        /// <returns>False if the writer failed to send any of its packets.</returns>
        bool Packetize(IReadOnlyList<ReadOnlyMemory<byte>> nalUnits, uint timestamp, IRTPPayloadWriter writer);

        /// <summary><see cref="IRTPPacketizer.IsKeyFrame"/> for an access unit given as separate NAL units.</summary>
        bool IsKeyFrame(IReadOnlyList<ReadOnlyMemory<byte>> nalUnits);
    }

    /// <summary>Where a packetizer's payloads go: each becomes a packet with the caller's RTP header and its next sequence number.</summary>
    public interface IRTPPayloadWriter
    {
        /// <summary>
        /// The largest payload a packet should carry: the MTU minus room for the IP, UDP and RTP headers, and for whatever
        /// else wraps a packet - header extensions, SRTP, RTX, FEC, RTSP's interleaved framing.
        /// </summary>
        int MaxPayload { get; }

        /// <summary>Sends a payload with its RTP timestamp and marker. False if it was not sent. The packetizer gets the payload back once it returns.</summary>
        bool Write(ReadOnlySpan<byte> payload, uint timestamp, bool marker);
    }

    /// <summary>
    /// A writer that accepts a payload in two parts - the payload format's header, then the frame's data - and joins
    /// them itself while building the packet: for a frame split into packets, this saves one copy of its data compared
    /// with <see cref="IRTPPayloadWriter.Write"/>. Packetizers use it when a writer implements it.
    /// </summary>
    public interface IRTPPayloadPartsWriter : IRTPPayloadWriter
    {
        /// <summary>
        /// Sends a payload made of a header and data, with its RTP timestamp and marker - at most <see cref="IRTPPayloadWriter.MaxPayload"/>
        /// bytes together. False if it was not sent. The packetizer gets both back once it returns.
        /// </summary>
        bool Write(ReadOnlySpan<byte> header, ReadOnlySpan<byte> data, uint timestamp, bool marker);
    }

    /// <summary>
    /// Reassembles the encoded frames of a stream from its packets for a payload format: create one per source with
    /// <see cref="RTPPayloadFormats.CreateDepacketizer"/>, and give it the packets in order - reordered, with
    /// retransmissions of lost packets in their places - from one thread at a time.
    /// </summary>
    public interface IRTPDepacketizer
    {
        /// <summary>
        /// Takes a packet's payload, sequence number, timestamp and marker: calls <see cref="IRTPFrameSink.Frame"/> for each
        /// frame it completes, and <see cref="IRTPFrameSink.Lost"/> for each frame dropped because a packet was lost. The
        /// caller gets the payload back once it returns.
        /// </summary>
        void Depacketize(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker, IRTPFrameSink sink);
    }

    /// <summary>
    /// A depacketizer that reads the RTP header extensions of its payload format: each packet's extension is given to it
    /// before <see cref="IRTPDepacketizer.Depacketize"/> is called for that packet. For JPEG, ONVIF's extension with an
    /// image's size - for images larger than 2040 pixels, which have no size in the JPEG header (ONVIF Streaming
    /// Specification, JPEG over RTP) - on its own or after ONVIF's replay extension.
    /// </summary>
    public interface IRTPHeaderExtensionReader
    {
        /// <summary>
        /// Reads a packet's header extension (RFC 3550 5.3.1): its 16 profile-defined bits, and its data after the length.
        /// An extension not used by the format is skipped; the caller gets the data back once it returns.
        /// </summary>
        void ReadHeaderExtension(ushort profile, ReadOnlySpan<byte> data);
    }

    /// <summary>Where a depacketizer's frames go.</summary>
    public interface IRTPFrameSink
    {
        /// <summary>A complete frame, with its bytes - which the depacketizer reuses once this returns - and its RTP timestamp.</summary>
        void Frame(byte[] buffer, int offset, int count, uint timestamp);

        /// <summary>
        /// A frame was dropped because a packet was lost - or, for VP8, VP9 and AV1, because no key frame or sequence
        /// header came before it: for video, a key frame should be requested.
        /// </summary>
        void Lost();
    }
}
