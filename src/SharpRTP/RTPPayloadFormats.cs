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
using System.Collections.ObjectModel;

namespace SharpRTP
{
    /// <summary>
    /// The payload formats of SharpRTP, of their encoding names of any case: of each a packetizer and a depacketizer made of
    /// its <see cref="RTPPayloadFormat"/>, for it reads the fmtp.
    /// <list type="bullet">
    /// <item>H264 (RFC 6184), H265 (RFC 7798) and H266 (RFC 9328): Annex B, in packet mode 1 - single NAL units, STAP-A and
    /// AP, FU-A and FU; of H.265 and H.266, DONL received of sprop-max-don-diff or sprop-depack-buf-nalus.</item>
    /// <item>AV1 (the RTP payload format of AV1, v1.0): temporal units of the low overhead bitstream format.</item>
    /// <item>VP9 (RFC 9628) and VP8 (RFC 7741): frames, of a picture ID of 15 bits.</item>
    /// <item>JPEG (RFC 2435): baseline JPEGs of 4:2:2 or 4:2:0 and the standard Huffman tables; received, of their
    /// headers made anew.</item>
    /// <item>MP4V-ES (RFC 6416): frames in pieces, framed of the marker.</item>
    /// <item>vnd.onvif.metadata (ONVIF Streaming Specification): documents in pieces, framed of the marker - as is any
    /// format of an application of no framing of its own, of its factory taken for its name.</item>
    /// <item>mpeg4-generic (RFC 3640): access units of AAC, of the AU headers of the fmtp; of an ADTS header, sent of it;
    /// one a packet, or more of <see cref="RTPPacketizerOptions.FramesPerPacket"/>.</item>
    /// <item>AMR and AMR-WB (RFC 4867): frames of the storage format, octet-aligned or bandwidth-efficient.</item>
    /// <item>MP2T (RFC 2250): transport packets of 188 bytes, as many in a packet as fit.</item>
    /// <item>opus, PCMU, PCMA, G722, G726-16, -24, -32 and -40, and AAL2-G726-16, -24, -32 and -40: a frame a packet, as it
    /// is - of AAL2-G726, its codewords packed from each octet's most significant bit (ITU-T I.366.2), not its least as
    /// G726-* packs them (RFC 3551 4.5.4).</item>
    /// </list>
    /// Every packet of audio is marked, each the end of what it carries, as ffmpeg marks them. Of video, a frame of a
    /// packet lost is dropped and told of (<see cref="IRTPFrameSink.Lost"/>), and of VP8, VP9 and AV1 so is each before the
    /// first key frame or sequence header; a frame larger than 16 MB is dropped. Of audio, a packet lost is no more than
    /// its frames missing, of AAC an access unit of fragments dropped and told of. A caller keeps its own table to add or
    /// replace formats: these are where it starts.
    /// </summary>
    public static class RTPPayloadFormats
    {
        private static readonly IReadOnlyDictionary<string, Func<RTPPayloadFormat, RTPPacketizerOptions, IRTPPacketizer>> _packetizers =
            new ReadOnlyDictionary<string, Func<RTPPayloadFormat, RTPPacketizerOptions, IRTPPacketizer>>(new Dictionary<string, Func<RTPPayloadFormat, RTPPacketizerOptions, IRTPPacketizer>>(StringComparer.OrdinalIgnoreCase)
            {
                ["H264"] = (format, options) => new H26xPacketizer(H26xCodec.H264),
                ["H265"] = (format, options) => new H26xPacketizer(H26xCodec.H265),
                ["H266"] = (format, options) => new H26xPacketizer(H26xCodec.H266),
                ["AV1"] = (format, options) => new Av1Packetizer(),
                ["VP9"] = (format, options) => new Vp9Packetizer(),
                ["VP8"] = (format, options) => new Vp8Packetizer(),
                ["JPEG"] = (format, options) => new JpegPacketizer(),
                ["MP4V-ES"] = (format, options) => MarkerFramedPacketizer.Mpeg4Visual,
                ["vnd.onvif.metadata"] = (format, options) => MarkerFramedPacketizer.Instance,
                ["mpeg4-generic"] = (format, options) => new AacPacketizer(format, options),
                ["AMR"] = (format, options) => new AmrPacketizer(format),
                ["AMR-WB"] = (format, options) => new AmrPacketizer(format),
                ["MP2T"] = (format, options) => TransportStreamPacketizer.Instance,
                ["opus"] = (format, options) => FramePacketizer.Instance,
                ["PCMU"] = (format, options) => FramePacketizer.Instance,
                ["PCMA"] = (format, options) => FramePacketizer.Instance,
                ["G722"] = (format, options) => FramePacketizer.Instance,
                ["G726-16"] = (format, options) => FramePacketizer.Instance,
                ["G726-24"] = (format, options) => FramePacketizer.Instance,
                ["G726-32"] = (format, options) => FramePacketizer.Instance,
                ["G726-40"] = (format, options) => FramePacketizer.Instance,
                ["AAL2-G726-16"] = (format, options) => FramePacketizer.Instance,
                ["AAL2-G726-24"] = (format, options) => FramePacketizer.Instance,
                ["AAL2-G726-32"] = (format, options) => FramePacketizer.Instance,
                ["AAL2-G726-40"] = (format, options) => FramePacketizer.Instance,
            });

        private static readonly IReadOnlyDictionary<string, Func<RTPPayloadFormat, IRTPDepacketizer>> _depacketizers =
            new ReadOnlyDictionary<string, Func<RTPPayloadFormat, IRTPDepacketizer>>(new Dictionary<string, Func<RTPPayloadFormat, IRTPDepacketizer>>(StringComparer.OrdinalIgnoreCase)
            {
                ["H264"] = format => new AccessUnits(new H26xDepacketizer(H26xCodec.H264)),
                ["H265"] = format => new AccessUnits(new H26xDepacketizer(H26xCodec.H265, H26xDepacketizer.HasDonl(format))),
                ["H266"] = format => new AccessUnits(new H26xDepacketizer(H26xCodec.H266, H26xDepacketizer.HasDonl(format))),
                ["AV1"] = format => new AccessUnits(new Av1Depacketizer(), Av1.IsKeyFrame),
                ["VP9"] = format => new AccessUnits(new Vp9Depacketizer(), Vp9.IsKeyFrame),
                ["VP8"] = format => new AccessUnits(new Vp8Depacketizer(), Vp8.IsKeyFrame),
                ["JPEG"] = format => new AccessUnits(new JpegDepacketizer()),
                ["MP4V-ES"] = format => new AccessUnits(new MarkerFramedDepacketizer()),
                ["vnd.onvif.metadata"] = format => new AccessUnits(new MarkerFramedDepacketizer()),
                ["mpeg4-generic"] = format => new AacDepacketizer(format),
                ["AMR"] = format => new AmrDepacketizer(format),
                ["AMR-WB"] = format => new AmrDepacketizer(format),
                ["MP2T"] = format => new FramePacket(),
                ["opus"] = format => new FramePacket(),
                ["PCMU"] = format => new FramePacket(),
                ["PCMA"] = format => new FramePacket(),
                ["G722"] = format => new FramePacket(),
                ["G726-16"] = format => new FramePacket(),
                ["G726-24"] = format => new FramePacket(),
                ["G726-32"] = format => new FramePacket(),
                ["G726-40"] = format => new FramePacket(),
                ["AAL2-G726-16"] = format => new FramePacket(),
                ["AAL2-G726-24"] = format => new FramePacket(),
                ["AAL2-G726-32"] = format => new FramePacket(),
                ["AAL2-G726-40"] = format => new FramePacket(),
            });

        /// <summary>The packetizers' factories, of their encoding names of any case: of a format and options, of none null.</summary>
        public static IReadOnlyDictionary<string, Func<RTPPayloadFormat, RTPPacketizerOptions, IRTPPacketizer>> Packetizers => _packetizers;

        /// <summary>The depacketizers' factories, of their encoding names of any case.</summary>
        public static IReadOnlyDictionary<string, Func<RTPPayloadFormat, IRTPDepacketizer>> Depacketizers => _depacketizers;

        /// <summary>A packetizer of a stream of the format, of the options - of none, the defaults; of a format SharpRTP has none of, null.</summary>
        public static IRTPPacketizer CreatePacketizer(RTPPayloadFormat format, RTPPacketizerOptions options = null)
        {
            if (format == null)
                throw new ArgumentNullException(nameof(format));
            return _packetizers.TryGetValue(format.Name, out var create) ? create(format, options) : null;
        }

        /// <summary>A depacketizer of a source of the format; of a format SharpRTP has none of, null.</summary>
        public static IRTPDepacketizer CreateDepacketizer(RTPPayloadFormat format)
        {
            if (format == null)
                throw new ArgumentNullException(nameof(format));
            return _depacketizers.TryGetValue(format.Name, out var create) ? create(format) : null;
        }

        // a frame a packet, marked: the end of what it carries
        private sealed class FramePacketizer : IRTPPacketizer
        {
            internal static readonly FramePacketizer Instance = new FramePacketizer();

            public bool Packetize(ReadOnlySpan<byte> frame, uint timestamp, IRTPPayloadWriter writer) => writer.Write(frame, timestamp, true);

            public bool IsKeyFrame(ReadOnlySpan<byte> frame) => true;
        }

        // a packet a frame: its payload, copied, for the sink is given a buffer - of one of each source
        private sealed class FramePacket : IRTPDepacketizer
        {
            private byte[] _buffer = new byte[1500];

            public void Depacketize(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker, IRTPFrameSink sink)
            {
                if (payload.IsEmpty)
                    return;
                if (payload.Length > _buffer.Length)
                    _buffer = new byte[Math.Max(payload.Length, _buffer.Length * 2)];
                payload.CopyTo(_buffer);
                sink.Frame(_buffer, 0, payload.Length, timestamp);
            }
        }

        // of a depacketizer of access units: each whole, and each dropped - of a test of key frames, each before the first
        internal sealed class AccessUnits : IRTPDepacketizer, IRTPHeaderExtensionReader
        {
            private readonly IFrameDepacketizer _depacketizer;
            private readonly KeyFrameTest _keyFrame;
            private bool _keyed;

            internal AccessUnits(IFrameDepacketizer depacketizer, KeyFrameTest keyFrame = null)
            {
                _depacketizer = depacketizer;
                _keyFrame = keyFrame;
                _keyed = keyFrame == null;
            }

            internal IFrameDepacketizer Inner => _depacketizer;

            public void Depacketize(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker, IRTPFrameSink sink)
            {
                int dropped = _depacketizer.Dropped;
                var state = _depacketizer.Add(payload, sequenceNumber, timestamp, marker);
                bool lost = _depacketizer.Dropped != dropped;
                if (state == AccessUnitState.Complete && !_keyed && !(_keyed = _keyFrame(_depacketizer.Buffer.AsSpan(0, _depacketizer.Length))))
                {
                    // of no key frame yet: a frame of nothing to decode it of
                    state = AccessUnitState.Lost;
                    lost = true;
                }
                if (lost)
                    sink.Lost();
                if (state == AccessUnitState.Complete)
                    sink.Frame(_depacketizer.Buffer, 0, _depacketizer.Length, timestamp);
            }

            public void ReadHeaderExtension(ushort profile, ReadOnlySpan<byte> data) => (_depacketizer as IRTPHeaderExtensionReader)?.ReadHeaderExtension(profile, data);
        }
    }

    /// <summary>Whether a frame is one a decoder could start on.</summary>
    internal delegate bool KeyFrameTest(ReadOnlySpan<byte> frame);

    /// <summary>A depacketizer of access units, of its buffer and its count of those dropped: of <see cref="RTPPayloadFormats.AccessUnits"/>.</summary>
    internal interface IFrameDepacketizer
    {
        AccessUnitState Add(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker);

        /// <summary>The last frame made whole, its first <see cref="Length"/> bytes.</summary>
        byte[] Buffer { get; }

        int Length { get; }

        /// <summary>The frames dropped so far, of packets lost.</summary>
        int Dropped { get; }
    }

    /// <summary>What a depacketizer of access units made of a packet.</summary>
    internal enum AccessUnitState
    {
        /// <summary>Of an access unit not yet whole.</summary>
        Incomplete,
        /// <summary>An access unit whole: in the depacketizer's Buffer, of its Length bytes.</summary>
        Complete,
        /// <summary>An access unit dropped, a packet of it lost.</summary>
        Lost,
    }

    /// <summary>
    /// The access unit a depacketizer puts together, of packets in order: one of a timestamp each, whole of its marker; of a
    /// gap of sequence numbers, or of the next timestamp before the marker, dropped.
    /// </summary>
    internal sealed class AccessUnitBuffer
    {
        private bool _open, _started;
        private ushort _sequence;
        private uint _timestamp;

        /// <summary>The largest access unit taken: of one larger, its bytes are not kept, and it is dropped.</summary>
        internal const int MaxLength = 16 * 1024 * 1024;

        internal byte[] Buffer = new byte[64 * 1024];
        internal int Length;
        /// <summary>Of a packet lost or one not understood: the access unit to be dropped at its marker.</summary>
        internal bool Broken;
        /// <summary>The access units dropped so far: of one dropped as the next began too, which no state of a packet says.</summary>
        internal int Dropped;

        /// <summary>A packet come: of a new access unit, the buffer emptied, <paramref name="begun"/>.</summary>
        /// <returns><see cref="AccessUnitState.Lost"/> where the last access unit's marker never came.</returns>
        internal AccessUnitState Begin(ushort sequenceNumber, uint timestamp, out bool begun)
        {
            var state = AccessUnitState.Incomplete;
            bool gap = _started && sequenceNumber != (ushort)(_sequence + 1);
            if (_open && timestamp != _timestamp)
            {
                // the next access unit before the last one's marker: the last one dropped
                state = AccessUnitState.Lost;
                _open = false;
                Dropped++;
            }
            begun = !_open;
            if (begun)
            {
                Length = 0;
                Broken = false;
                _open = true;
            }
            Broken |= gap;
            _started = true;
            _sequence = sequenceNumber;
            _timestamp = timestamp;
            return state;
        }

        /// <summary>The packet's content added: of its marker, the access unit whole, or dropped.</summary>
        internal AccessUnitState End(AccessUnitState state, bool marker)
        {
            if (!marker)
                return state;
            _open = false;
            if (Broken || Length == 0)
            {
                Dropped++;
                return AccessUnitState.Lost;
            }
            return AccessUnitState.Complete;
        }

        /// <summary>The next <paramref name="count"/> bytes of the access unit, to be written.</summary>
        internal Span<byte> Reserve(int count)
        {
            if (Length + count > MaxLength)
            {
                // of an access unit larger than any of a stream: of a marker lost of a stream of no timestamps, of junk
                Broken = true;
                Length = 0;
            }
            if (Length + count > Buffer.Length)
                Array.Resize(ref Buffer, Math.Max(Length + count, Buffer.Length * 2));
            var span = Buffer.AsSpan(Length, count);
            Length += count;
            return span;
        }

        internal void Append(ReadOnlySpan<byte> data) => data.CopyTo(Reserve(data.Length));
    }

    /// <summary>The buffer of a packetizer's packets, of the size the writer asks for: grown of a larger, never per frame.</summary>
    internal static class PacketBuffer
    {
        /// <summary>The smallest payload a packetizer takes: of less, no room for a payload descriptor and data.</summary>
        internal const int MinPayload = 16;

        /// <summary>The writer's largest payload, the buffer of at least its size.</summary>
        internal static int Ensure(ref byte[] buffer, IRTPPayloadWriter writer)
        {
            if (writer == null)
                throw new ArgumentNullException(nameof(writer));
            int maxPayload = writer.MaxPayload;
            if (maxPayload < MinPayload)
                throw new ArgumentException($"A writer's largest payload of {maxPayload} bytes: at least {MinPayload}", nameof(writer));
            if (buffer == null || buffer.Length < maxPayload)
                buffer = new byte[maxPayload];
            return maxPayload;
        }

        /// <summary>
        /// A payload of a payload format's header, its first bytes of the packet buffer, and data: of a writer that takes
        /// them apart, given so, of no copy here; of another, the data copied after the header.
        /// </summary>
        internal static bool Write(IRTPPayloadWriter writer, byte[] packet, int header, ReadOnlySpan<byte> data, uint timestamp, bool marker)
        {
            if (writer is IRTPPayloadPartsWriter parts)
                return parts.Write(packet.AsSpan(0, header), data, timestamp, marker);
            data.CopyTo(packet.AsSpan(header));
            return writer.Write(packet.AsSpan(0, header + data.Length), timestamp, marker);
        }
    }
}
