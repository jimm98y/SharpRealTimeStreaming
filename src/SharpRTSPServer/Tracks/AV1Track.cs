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
using System.Collections.Generic;
using System.Text;
using SharpRTP;

namespace SharpRTSPServer
{
    /// <summary>
    /// AV1 video track.
    /// </summary>
    public class AV1Track : TrackBase
    {
        /// <summary>
        /// AV1 Video Codec name.
        /// </summary>
        public override string Codec => "AV1";

        /// <summary>
        /// Default video track clock rate.
        /// </summary>
        public const int DEFAULT_CLOCK = 90000;

        /// <summary>
        /// Track ID. Used to identify the track in the SDP.
        /// </summary>
        public override int ID { get; set; } = 0;

        /// <summary>
        /// What kind of media this track carries.
        /// </summary>
        public override TrackType Kind => TrackType.Video;

        /// <summary>
        /// Video clock rate. Default value is 90000.
        /// </summary>
        public int VideoClock { get; set; } = DEFAULT_CLOCK;

        private int _payloadType = -1;

        /// <summary>
        /// Payload type. AV1 uses a dynamic payload type, which by default we calculate as 96 + track ID.
        /// </summary>
        public override int PayloadType
        {
            get
            {
                if (_payloadType < 0)
                {
                    return RTSPServer.DYNAMIC_PAYLOAD_TYPE + ID;
                }
                else
                {
                    return _payloadType;
                }
            }
            set
            {
                _payloadType = value;
            }
        }

        public override bool IsReady => _obus != null;

        private List<byte[]> _obus;

        /// <summary>
        /// Ctor.
        /// </summary>
        /// <param name="clock">AV1 clock. Default value is 90000.</param>
        public AV1Track(int clock = DEFAULT_CLOCK)
        {
        }

        public void SetOBUs(List<byte[]> obus)
        {
            this._obus = obus;
        }

        public override StringBuilder BuildSDP(StringBuilder sdp)
        {
            sdp.Append($"m=video 0 RTP/{RtpProfile} {PayloadType}\r\n"); // TODO: AVPF is AVP + Feedback https://aomediacodec.github.io/av1-rtp-spec/v1.0.0.html
            sdp.Append($"a=control:trackID={ID}\r\n");
            sdp.Append($"a=rtpmap:{PayloadType} {Codec}/{VideoClock}\r\n");

            return sdp;
        }

        /// <summary>
        /// Creates RTP packets.
        /// </summary>
        /// <param name="samples">An array of AV1 OBUs.</param>
        /// <param name="rtpTimestamp">RTP timestamp in the timescale of the track.</param>
        /// <param name="packets">Where to build them, and what holds them afterwards.</param>
        public override void CreateRtpPackets(List<ReadOnlyMemory<byte>> samples, uint rtpTimestamp, RtpPackets packets)
        {
            lock (Packetizing)
            {
                // temporal delimiters and tile lists are not sent, and each OBU's size field is removed
                var packetizer = _packetizer ??= CreatePacketizer(new RTPPayloadFormat(Codec, VideoClock));
                ReadOnlySpan<byte> temporalUnit = TemporalUnit(samples, packets).Span;
                packets.IsKeyFrame = packetizer.IsKeyFrame(temporalUnit);
                Packetized(packetizer.Packetize(temporalUnit, rtpTimestamp, WriterOf(packets)));
            }
        }

        private IRTPPacketizer _packetizer;

        /// <summary>
        /// The samples, each an OBU, joined into a temporal unit in the low overhead bitstream format, in scratch memory
        /// rented from the packets: each OBU without a size field is given one, so it is known where each ends - the last
        /// one would not need it.
        /// </summary>
        /// <exception cref="ArgumentException">An OBU declares a size field but is too short to hold one.</exception>
        private static ReadOnlyMemory<byte> TemporalUnit(List<ReadOnlyMemory<byte>> samples, RtpPackets packets)
        {
            int length = 0, count = 0, last = 0;
            for (int i = 0; i < samples.Count; i++)
            {
                ReadOnlySpan<byte> obu = samples[i].Span;
                if (obu.IsEmpty)
                    continue;
                if ((obu[0] & OBU_HAS_SIZE_FIELD) != 0 && obu.Length <= HeaderLength(obu))
                    throw new ArgumentException($"OBU of {obu.Length} bytes declares a size field but is too short to hold one.", nameof(samples));
                length += obu.Length + MOST_SIZE_FIELD_BYTES;
                count++;
                last = i;
            }
            if (count <= 1)
                return count == 0 ? ReadOnlyMemory<byte>.Empty : samples[last];

            Memory<byte> unit = packets.RentScratch(length);
            Span<byte> span = unit.Span;
            int at = 0;
            for (int i = 0; i < samples.Count; i++)
            {
                ReadOnlySpan<byte> obu = samples[i].Span;
                if (obu.IsEmpty)
                    continue;
                int header = HeaderLength(obu);
                if ((obu[0] & OBU_HAS_SIZE_FIELD) != 0 || obu.Length < header)
                {
                    obu.CopyTo(span.Slice(at));
                    at += obu.Length;
                    continue;
                }
                obu.Slice(0, header).CopyTo(span.Slice(at));
                span[at] |= OBU_HAS_SIZE_FIELD;
                at += header;
                // leb128: seven bits per byte, least significant first, with the top bit set on every byte but the last
                uint size = (uint)(obu.Length - header);
                for (; size >= 0x80; size >>= 7)
                    span[at++] = (byte)(size | 0x80);
                span[at++] = (byte)size;
                obu.Slice(header).CopyTo(span.Slice(at));
                at += obu.Length - header;
            }
            return unit.Slice(0, at);
        }

        private const int OBU_HAS_SIZE_FIELD = 0x02;
        private const int OBU_HAS_EXTENSION = 0x04;
        // enough for a 32-bit size at seven bits per byte
        private const int MOST_SIZE_FIELD_BYTES = 5;

        // an OBU's header length: one byte, plus one for its extension
        private static int HeaderLength(ReadOnlySpan<byte> obu) => (obu[0] & OBU_HAS_EXTENSION) != 0 ? 2 : 1;

        public int ReadLeb128(Span<byte> source, int index, out int value)
        {
            int arrayIndex = index;
            int v = 0;
            int Leb128Bytes = 0;
            for (int i = 0; i < 8 && arrayIndex < source.Length; i++)
            {
                int leb128_byte = source[arrayIndex++];
                v = v | ((leb128_byte & 0x7f) << (i * 7));
                Leb128Bytes += 1;
                if ((leb128_byte & 0x80) == 0)
                {
                    break;
                }
            }
            value = v;
            return Leb128Bytes;
        }
    }
}
