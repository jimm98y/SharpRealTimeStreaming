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
    /// The payload formats SharpRTP supports, keyed by encoding name in any case: for each, a packetizer and a
    /// depacketizer created from its <see cref="RTPPayloadFormat"/>, since they read the fmtp.
    /// <list type="bullet">
    /// <item>H264 (RFC 6184), H265 (RFC 7798) and H266 (RFC 9328): Annex B, in packetization mode 1 - single NAL units,
    /// STAP-A and AP, FU-A and FU; for H.265 and H.266, DONL is accepted on receive when sprop-max-don-diff or
    /// sprop-depack-buf-nalus is set.</item>
    /// <item>AV1 (the RTP payload format of AV1, v1.0): temporal units in the low overhead bitstream format.</item>
    /// <item>VP9 (RFC 9628) and VP8 (RFC 7741): frames, with a 15-bit picture ID.</item>
    /// <item>JPEG (RFC 2435): baseline JPEGs in 4:2:2 or 4:2:0 with the standard Huffman tables; on receive, their
    /// headers are rebuilt.</item>
    /// <item>MP4V-ES (RFC 6416): frames split into pieces, framed by the marker.</item>
    /// <item>vnd.onvif.metadata (ONVIF Streaming Specification): documents split into pieces, framed by the marker - as
    /// can be any application format without framing of its own, by registering this factory under its name.</item>
    /// <item>mpeg4-generic (RFC 3640): AAC access units, with the AU headers the fmtp describes; an ADTS header is
    /// stripped before sending; one per packet, or more with <see cref="RTPPacketizerOptions.FramesPerPacket"/>.</item>
    /// <item>AMR and AMR-WB (RFC 4867): frames in the storage format, octet-aligned or bandwidth-efficient.</item>
    /// <item>MP2T (RFC 2250): 188-byte transport packets, as many per packet as fit.</item>
    /// <item>opus, PCMU, PCMA, G722, G726-16, -24, -32 and -40, and AAL2-G726-16, -24, -32 and -40: one frame per packet,
    /// as it is - for AAL2-G726, codewords are packed from each octet's most significant bit (ITU-T I.366.2), not from its
    /// least significant bit as G726-* packs them (RFC 3551 4.5.4).</item>
    /// </list>
    /// Every audio packet is marked as the end of what it carries, as ffmpeg marks them. For video, a frame with a lost
    /// packet is dropped and reported (<see cref="IRTPFrameSink.Lost"/>), and for VP8, VP9 and AV1 so is every frame before
    /// the first key frame or sequence header; a frame larger than 16 MB is dropped. For audio, a lost packet only means
    /// its frames are missing; for AAC, an access unit sent in fragments is dropped and reported. A caller keeps its own
    /// table to add or replace formats, starting from these.
    /// </summary>
    public static class RTPPayloadFormats
    {
        private static readonly IReadOnlyDictionary<string, Func<RTPPayloadFormat, RTPPacketizerOptions, IRTPPacketizer>> _packetizers =
            new ReadOnlyDictionary<string, Func<RTPPayloadFormat, RTPPacketizerOptions, IRTPPacketizer>>(new Dictionary<string, Func<RTPPayloadFormat, RTPPacketizerOptions, IRTPPacketizer>>(StringComparer.OrdinalIgnoreCase)
            {
                ["H264"] = (format, options) => new H264Packetizer(),
                ["H265"] = (format, options) => new H265Packetizer(),
                ["H266"] = (format, options) => new H266Packetizer(),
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
                ["H264"] = format => new AccessUnits(new H264Depacketizer()),
                ["H265"] = format => new AccessUnits(new H265Depacketizer(NalUnitDepacketizer.HasDonl(format))),
                ["H266"] = format => new AccessUnits(new H266Depacketizer(NalUnitDepacketizer.HasDonl(format))),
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

        /// <summary>The packetizer factories, keyed by encoding name in any case: each takes a format and options, which may be null.</summary>
        public static IReadOnlyDictionary<string, Func<RTPPayloadFormat, RTPPacketizerOptions, IRTPPacketizer>> Packetizers => _packetizers;

        /// <summary>The depacketizer factories, keyed by encoding name in any case.</summary>
        public static IReadOnlyDictionary<string, Func<RTPPayloadFormat, IRTPDepacketizer>> Depacketizers => _depacketizers;

        /// <summary>Creates a packetizer for a stream of the format, with the options (the defaults if null); null if SharpRTP does not support the format.</summary>
        public static IRTPPacketizer CreatePacketizer(RTPPayloadFormat format, RTPPacketizerOptions options = null)
        {
            if (format == null)
                throw new ArgumentNullException(nameof(format));
            return _packetizers.TryGetValue(format.Name, out var create) ? create(format, options) : null;
        }

        /// <summary>Creates a depacketizer for a source of the format; null if SharpRTP does not support the format.</summary>
        public static IRTPDepacketizer CreateDepacketizer(RTPPayloadFormat format)
        {
            if (format == null)
                throw new ArgumentNullException(nameof(format));
            return _depacketizers.TryGetValue(format.Name, out var create) ? create(format) : null;
        }

        // one frame per packet, marked as the end of what it carries
        private sealed class FramePacketizer : IRTPPacketizer
        {
            internal static readonly FramePacketizer Instance = new FramePacketizer();

            public bool Packetize(ReadOnlySpan<byte> frame, uint timestamp, IRTPPayloadWriter writer) => writer.Write(frame, timestamp, true);

            public bool IsKeyFrame(ReadOnlySpan<byte> frame) => true;
        }

        // each packet is one frame: its payload is copied, because the sink is given a buffer - one per source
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

        // wraps a depacketizer of access units: reports each complete one and each dropped one - and, given a key frame test, drops each before the first key frame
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
                    // no key frame yet: there is nothing to decode this frame from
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

    /// <summary>Whether a decoder could start on a frame.</summary>
    internal delegate bool KeyFrameTest(ReadOnlySpan<byte> frame);

    /// <summary>A depacketizer of access units, exposing its buffer and its count of dropped units: used by <see cref="RTPPayloadFormats.AccessUnits"/>.</summary>
    internal interface IFrameDepacketizer
    {
        AccessUnitState Add(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker);

        /// <summary>The last completed frame, in its first <see cref="Length"/> bytes.</summary>
        byte[] Buffer { get; }

        int Length { get; }

        /// <summary>The frames dropped so far because of lost packets.</summary>
        int Dropped { get; }
    }

    /// <summary>What an access unit depacketizer did with a packet.</summary>
    internal enum AccessUnitState
    {
        /// <summary>The access unit is not yet complete.</summary>
        Incomplete,
        /// <summary>A complete access unit: in the depacketizer's Buffer, Length bytes long.</summary>
        Complete,
        /// <summary>An access unit dropped because one of its packets was lost.</summary>
        Lost,
    }

    /// <summary>
    /// The access unit a depacketizer assembles from packets in order: one per timestamp, complete at its marker; dropped
    /// on a gap in sequence numbers, or if the next timestamp arrives before the marker.
    /// </summary>
    internal sealed class AccessUnitBuffer
    {
        private bool _open, _started;
        private ushort _sequence;
        private uint _timestamp;

        /// <summary>The largest access unit accepted: the bytes of a larger one are not kept, and it is dropped.</summary>
        internal const int MaxLength = 16 * 1024 * 1024;

        internal byte[] Buffer = new byte[64 * 1024];
        internal int Length;
        /// <summary>Set when a packet was lost or not understood: the access unit is dropped at its marker.</summary>
        internal bool Broken;
        /// <summary>The access units dropped so far, including one dropped when the next began, which no packet's state reports.</summary>
        internal int Dropped;

        /// <summary>Called when a packet arrives: if it starts a new access unit, the buffer is emptied and <paramref name="begun"/> is true.</summary>
        /// <returns><see cref="AccessUnitState.Lost"/> if the last access unit's marker never came.</returns>
        internal AccessUnitState Begin(ushort sequenceNumber, uint timestamp, out bool begun)
        {
            var state = AccessUnitState.Incomplete;
            bool gap = _started && sequenceNumber != (ushort)(_sequence + 1);
            if (_open && timestamp != _timestamp)
            {
                // the next access unit began before the last one's marker: drop the last one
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

        /// <summary>Called once the packet's content is added: at its marker, the access unit is complete, or dropped.</summary>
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

        /// <summary>Reserves the next <paramref name="count"/> bytes of the access unit, to be written.</summary>
        internal Span<byte> Reserve(int count)
        {
            if (Length + count > MaxLength)
            {
                // an access unit larger than any real stream has: a lost marker in a stream whose timestamps don't change, or junk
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

    /// <summary>The buffer for a packetizer's packets, sized as the writer asks: grown when a writer asks for more, never allocated per frame.</summary>
    internal static class PacketBuffer
    {
        /// <summary>The smallest payload a packetizer accepts: with less, there is no room for a payload descriptor and data.</summary>
        internal const int MinPayload = 16;

        /// <summary>Returns the writer's largest payload, making sure the buffer is at least that large.</summary>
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
        /// Writes a payload made of a payload format's header, in the first bytes of the packet buffer, and data: a writer
        /// that accepts them separately gets them so, with no copy here; otherwise the data is copied after the header.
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
