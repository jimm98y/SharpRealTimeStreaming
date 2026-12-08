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
    /// MPEG-4 Part 2 video, the elementary stream carried as it stands.
    /// </summary>
    /// <remarks>
    /// <para>
    /// There is no payload header at all: the bitstream is cut at whatever the packets will hold and
    /// sent. What tells a receiver where a frame ends is the marker bit on the last packet of it,
    /// and what tells it how to start decoding is the configuration in the SDP - the headers that
    /// open the stream, which a receiver joining later would otherwise never see.
    /// </para>
    /// <para>
    /// Cuts are made on a whole number of bytes and preferably at the start of a header, which the
    /// specification asks for where it can be had. It is not something a receiver depends on: it is
    /// there so that losing one packet costs the part of the frame it held rather than the sense of
    /// everything after it.
    /// </para>
    /// <see href="https://datatracker.ietf.org/doc/html/rfc6416#section-6" />
    /// </remarks>
    public class MP4VTrack : TrackBase
    {
        public override string Codec => "MP4V-ES";

        /// <summary>
        /// Track ID. Used to identify the track in the SDP.
        /// </summary>
        public override int ID { get; set; } = 0;

        /// <summary>
        /// What kind of media this track carries.
        /// </summary>
        public override TrackType Kind => TrackType.Video;

        /// <summary>
        /// Clock rate. 90 kHz, as video is.
        /// </summary>
        public int ClockRate { get; } = 90000;

        /// <summary>
        /// Payload type. MPEG-4 video has no static one, so it takes a dynamic number.
        /// </summary>
        public override int PayloadType { get; set; } = 96;

        /// <summary>
        /// The profile and level a receiver needs to be able to decode, as the SDP reports it.
        /// </summary>
        /// <remarks>
        /// 1 is Simple Profile Level 1. It is announced rather than worked out, because it says what
        /// a decoder must be capable of and only the encoder knows.
        /// </remarks>
        public int ProfileLevelId { get; set; } = 1;

        /// <summary>
        /// The headers that open the stream, which the SDP carries so that a receiver can decode
        /// without having been there at the start.
        /// </summary>
        /// <remarks>
        /// The visual object sequence, visual object and video object layer headers, exactly as they
        /// appear in the bitstream. Without them a decoder has nothing to say how large the picture
        /// is or how it is coded, and the first frames are wasted.
        /// </remarks>
        public byte[] ConfigurationHeaders { get; set; }

        /// <summary>
        /// Is the track ready? Not until the headers a receiver needs are known.
        /// </summary>
        public override bool IsReady => ConfigurationHeaders != null && ConfigurationHeaders.Length > 0;

        public MP4VTrack(byte[] configurationHeaders = null)
        {
            ConfigurationHeaders = configurationHeaders;
        }

        /// <summary>
        /// Build the SDP for this track.
        /// </summary>
        public override StringBuilder BuildSDP(StringBuilder sdp)
        {
            if (!IsReady)
            {
                throw new InvalidOperationException(
                    $"{nameof(MP4VTrack)} has no configuration headers, so a receiver would have nothing to decode with. " +
                    $"Set {nameof(ConfigurationHeaders)} to the visual object sequence, visual object and video object layer headers.");
            }

            sdp.Append($"m=video 0 RTP/{RtpProfile} {PayloadType}\r\n");
            sdp.Append($"a=control:trackID={ID}\r\n");
            sdp.Append($"a=rtpmap:{PayloadType} {Codec}/{ClockRate}\r\n");
            sdp.Append($"a=fmtp:{PayloadType} profile-level-id={ProfileLevelId};config={AsHex(ConfigurationHeaders)}\r\n");

            return sdp;
        }

        private static string AsHex(byte[] bytes)
        {
            var hex = new StringBuilder(bytes.Length * 2);

            foreach (byte b in bytes)
            {
                hex.Append(b.ToString("X2"));
            }

            return hex.ToString();
        }

        /// <summary>
        /// Creates RTP packets.
        /// </summary>
        /// <param name="samples">Video frames, each cut into as many packets as it needs.</param>
        /// <param name="rtpTimestamp">RTP timestamp in the timescale of the track.</param>
        /// <param name="packets">Where to build them, and what holds them afterwards.</param>
        public override void CreateRtpPackets(List<ReadOnlyMemory<byte>> samples, uint rtpTimestamp, RtpPackets packets)
        {
            lock (Packetizing)
            {
                // of a frame larger than a packet, cut where a start code begins, where there is one
                var packetizer = _packetizer ??= RTPPayloadFormats.CreatePacketizer(new RTPPayloadFormat(Codec, ClockRate));
                ReadOnlySpan<byte> frame = Joined(samples, packets).Span;
                packets.IsKeyFrame = packetizer.IsKeyFrame(frame);
                Packetized(packetizer.Packetize(frame, rtpTimestamp, WriterOf(packets)));
            }
        }

        private IRTPPacketizer _packetizer;
    }
}
