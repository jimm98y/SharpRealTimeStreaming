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
    /// A track for any payload format that has a packetizer in <see cref="RTSPServer.Packetizers"/> under its name: a codec
    /// with no track class of its own here, added to the server as <c>server.Packetizers["X-CODEC"] = (format, options) => new MyPacketizer()</c>
    /// - or one of SharpRTP's, using the format as given. Its SDP comes from the format alone: its rtpmap, and its fmtp if it has one.
    /// </summary>
    /// <remarks>
    /// The samples passed in one call are the pieces of one frame, joined and sent at the call's RTP timestamp. For video, the
    /// packetizer's <see cref="IRTPPacketizer.IsKeyFrame"/> decides whether a client can start on the frame; for audio and
    /// metadata, every frame is a starting point.
    /// </remarks>
    public class PayloadFormatTrack : TrackBase
    {
        private readonly TrackType _kind;
        private IRTPPacketizer _packetizer;

        /// <param name="kind">What kind of media the track carries, which sets its SDP media section: video, audio or application.</param>
        /// <param name="format">The payload format: its encoding name - which must name a packetizer in <see cref="RTSPServer.Packetizers"/> - its clock rate, its channels for audio, and its fmtp.</param>
        /// <param name="payloadType">The RTP payload type: 96 to 127 for a dynamic one.</param>
        public PayloadFormatTrack(TrackType kind, RTPPayloadFormat format, int payloadType = 96)
        {
            Format = format ?? throw new ArgumentNullException(nameof(format));
            if (string.IsNullOrEmpty(format.Name))
                throw new ArgumentException("The payload format has no encoding name", nameof(format));
            if (payloadType < 0 || payloadType > 127)
                throw new ArgumentOutOfRangeException(nameof(payloadType), payloadType, "An RTP payload type is of 0 to 127");
            _kind = kind;
            PayloadType = payloadType;
            ID = (int)kind;
        }

        /// <summary>The payload format the track sends, from which its packetizer is created.</summary>
        public RTPPayloadFormat Format { get; }

        /// <summary>The format's encoding name.</summary>
        public override string Codec => Format.Name;

        /// <summary>Track ID. Used to identify the track in the SDP: initially set from its kind - video 0, audio 1, metadata 2.</summary>
        public override int ID { get; set; }

        /// <summary>What kind of media this track carries.</summary>
        public override TrackType Kind => _kind;

        /// <summary>The RTP payload type.</summary>
        public override int PayloadType { get; set; }

        /// <summary>Always true: the format holds everything the SDP needs.</summary>
        public override bool IsReady => true;

        /// <summary>The track's media section: its rtpmap, and its fmtp if the format has one.</summary>
        /// <param name="sdp">SDP <see cref="StringBuilder"/>.</param>
        /// <returns><see cref="StringBuilder"/>.</returns>
        public override StringBuilder BuildSDP(StringBuilder sdp)
        {
            string media = _kind == TrackType.Video ? "video" : _kind == TrackType.Audio ? "audio" : "application";
            sdp.Append($"m={media} 0 RTP/{RtpProfile} {PayloadType}\r\n");
            sdp.Append($"a=control:trackID={ID}\r\n");
            string channels = _kind == TrackType.Audio && Format.Channels > 1 ? $"/{Format.Channels}" : "";
            sdp.Append($"a=rtpmap:{PayloadType} {Format.Name}/{Format.ClockRate}{channels}\r\n");
            if (!string.IsNullOrEmpty(Format.Fmtp))
                sdp.Append($"a=fmtp:{PayloadType} {Format.Fmtp}\r\n");
            return sdp;
        }

        /// <summary>Creates the RTP packets for a frame, using the packetizer for the track's format.</summary>
        /// <param name="samples">The pieces of one frame.</param>
        /// <param name="rtpTimestamp">RTP timestamp in the timescale of the track.</param>
        /// <param name="packets">Where to build them, and what holds them afterwards.</param>
        /// <exception cref="NotSupportedException">The format has no packetizer in <see cref="RTSPServer.Packetizers"/>.</exception>
        public override void CreateRtpPackets(List<ReadOnlyMemory<byte>> samples, uint rtpTimestamp, RtpPackets packets)
        {
            lock (Packetizing)
            {
                var packetizer = _packetizer ??= CreatePacketizer(Format);
                ReadOnlySpan<byte> frame = Joined(samples, packets).Span;
                if (_kind == TrackType.Video)
                    packets.IsKeyFrame = packetizer.IsKeyFrame(frame);
                Packetized(packetizer.Packetize(frame, rtpTimestamp, WriterOf(packets)));
            }
        }
    }
}
