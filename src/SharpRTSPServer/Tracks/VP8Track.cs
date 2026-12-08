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
    /// VP8 video track.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every packet carries a payload descriptor with a 15 bit picture ID, and the first packet of
    /// a frame has the S bit and partition index 0, so a receiver knows where a frame starts. A
    /// frame is cut where the packet is full, not at its partitions: the format allows either, and
    /// the encoders that hand out a frame as one buffer do not say where the partitions are.
    /// </para>
    /// <para>
    /// VP8 has nothing out of band: a key frame says its own size, and a decoder can start on any
    /// key frame. MP4 has no way to hold VP8, so frames come from WebM, IVF, or an encoder.
    /// </para>
    /// <see href="https://datatracker.ietf.org/doc/html/rfc7741" />
    /// </remarks>
    public class VP8Track : TrackBase
    {
        /// <summary>
        /// VP8 Video Codec name.
        /// </summary>
        public override string Codec => "VP8";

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
        /// Payload type. VP8 uses a dynamic payload type, which by default we calculate as 96 + track ID.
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

        /// <summary>
        /// Always ready: VP8 has no configuration out of band, everything a decoder needs is in
        /// the header of a key frame.
        /// </summary>
        public override bool IsReady => true;

        // 15 bits, from a random start as RTP sequence numbers are, so that a receiver does not
        // take a restarted sender for the stream it was following.

        /// <summary>
        /// Ctor.
        /// </summary>
        /// <param name="clock">VP8 clock. Default value is 90000.</param>
        public VP8Track(int clock = DEFAULT_CLOCK)
        {
            VideoClock = clock;
        }

        public override StringBuilder BuildSDP(StringBuilder sdp)
        {
            sdp.Append($"m=video 0 RTP/{RtpProfile} {PayloadType}\r\n");
            sdp.Append($"a=control:trackID={ID}\r\n");
            sdp.Append($"a=rtpmap:{PayloadType} {Codec}/{VideoClock}\r\n");
            return sdp;
        }

        /// <summary>
        /// Whether a VP8 frame is a key frame: the P bit of its frame tag clear, and the start code
        /// after it. RFC 6386 9.1.
        /// </summary>
        internal static bool IsKeyFrame(ReadOnlySpan<byte> frame) =>
            frame.Length >= 10 && (frame[0] & 0x01) == 0 && frame[3] == 0x9D && frame[4] == 0x01 && frame[5] == 0x2A;

        /// <summary>
        /// Creates RTP packets.
        /// </summary>
        /// <param name="samples">
        /// One VP8 frame, as one sample or as its parts in order - its partitions, say. They are
        /// sent one after the other, as the frame they make together.
        /// </param>
        /// <param name="rtpTimestamp">RTP timestamp in the timescale of the track.</param>
        /// <param name="packets">Where to build them, and what holds them afterwards.</param>
        public override void CreateRtpPackets(List<ReadOnlyMemory<byte>> samples, uint rtpTimestamp, RtpPackets packets)
        {
            lock (Packetizing)
            {
                // of a payload descriptor of a 15 bit picture ID, S of the first packet's partition 0
                var packetizer = _packetizer ??= RTPPayloadFormats.CreatePacketizer(new RTPPayloadFormat(Codec, VideoClock));
                ReadOnlySpan<byte> frame = Joined(samples, packets).Span;
                packets.IsKeyFrame = packetizer.IsKeyFrame(frame);
                Packetized(packetizer.Packetize(frame, rtpTimestamp, WriterOf(packets)));
            }
        }

        private IRTPPacketizer _packetizer;
    }
}
