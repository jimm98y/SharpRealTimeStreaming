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
    /// A track of any payload format of a packetizer of <see cref="RTSPServer.Packetizers"/>, of its name: a codec of no track
    /// of its own here, added to the server as <c>server.Packetizers["X-CODEC"] = (format, options) => new MyPacketizer()</c>
    /// - or one of SharpRTP's, of its format as given. Its SDP is of the format alone: its rtpmap, and its fmtp where it has one.
    /// </summary>
    /// <remarks>
    /// The samples of a call are the pieces of one frame, sent joined at the call's RTP timestamp. Of video, the frame is one
    /// to start on of the packetizer's <see cref="IRTPPacketizer.IsKeyFrame"/>; of audio and metadata, every frame is.
    /// </remarks>
    public class PayloadFormatTrack : TrackBase
    {
        private readonly TrackType _kind;
        private IRTPPacketizer _packetizer;

        /// <param name="kind">What kind of media the track carries: of its SDP's media section, video, audio or application.</param>
        /// <param name="format">The payload format: its encoding name - of a packetizer of <see cref="RTSPServer.Packetizers"/> - its clock rate, of audio its channels, and its fmtp.</param>
        /// <param name="payloadType">The RTP payload type: of a dynamic one, 96 to 127.</param>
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

        /// <summary>The payload format the track sends, of which its packetizer is made.</summary>
        public RTPPayloadFormat Format { get; }

        /// <summary>The format's encoding name.</summary>
        public override string Codec => Format.Name;

        /// <summary>Track ID. Used to identify the track in the SDP: at first, of its kind - video 0, audio 1, metadata 2.</summary>
        public override int ID { get; set; }

        /// <summary>What kind of media this track carries.</summary>
        public override TrackType Kind => _kind;

        /// <summary>The RTP payload type.</summary>
        public override int PayloadType { get; set; }

        /// <summary>Always: the format says all the SDP says.</summary>
        public override bool IsReady => true;

        /// <summary>The track's media section: its rtpmap, and its fmtp where the format has one.</summary>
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

        /// <summary>Creates the RTP packets of a frame, of the packetizer of its format.</summary>
        /// <param name="samples">The pieces of one frame.</param>
        /// <param name="rtpTimestamp">RTP timestamp in the timescale of the track.</param>
        /// <param name="packets">Where to build them, and what holds them afterwards.</param>
        /// <exception cref="NotSupportedException">Of a format of no packetizer of <see cref="RTSPServer.Packetizers"/>.</exception>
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
