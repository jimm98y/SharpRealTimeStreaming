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
    /// H264 video track.
    /// </summary>
    public class H264Track : TrackBase
    {
        /// <summary>
        /// H264 Video Codec name.
        /// </summary>
        public override string Codec => "H264";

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
        /// H264 Profile IDC. Default value is 77 (Main Profile).
        /// </summary>
        public int ProfileIdc { get; set; } = 77;

        /// <summary>
        /// H264 Profile IOP. Default value is 0.
        /// </summary>
        public int ProfileIop { get; set; } = 0; // bit 7 (msb) is 0 so constrainedFlag is false

        /// <summary>
        /// H264 Level. Default value is 42, meaning 4.2.
        /// </summary>
        public int Level { get; set; } = 42; // Level 4.2

        /// <summary>
        /// Video clock rate. Default value is 90000.
        /// </summary>
        public int VideoClock { get; set; } = DEFAULT_CLOCK;

        /// <summary>
        /// Sequence Parameter Set (SPS).
        /// </summary>
        public byte[] SPS { get; set; }

        /// <summary>
        /// Picture Parameter Set (PPS).
        /// </summary>
        public byte[] PPS { get; set; }

        /// <summary>
        /// Is the track ready?
        /// </summary>
        public override bool IsReady { get { return SPS != null && PPS != null; } }

        private int _payloadType = -1;

        /// <summary>
        /// Payload type. H264 uses a dynamic payload type, which by default we calculate as 96 + track ID.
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
        /// Ctor.
        /// </summary>
        /// <param name="profileIdc">H264 Profile IDC. Default value is 77.</param>
        /// <param name="profileIop">H264 Profile IOP. Default value is 0. See https://www.rfc-editor.org/rfc/rfc6184#page-41.</param>
        /// <param name="level">H264 Level. Default value is 42.</param>
        /// <param name="clock">H264 clock. Default value is 90000.</param>
        public H264Track(int profileIdc = 77, int profileIop = 0, int level = 42, int clock = DEFAULT_CLOCK)
        {
            this.ProfileIdc = profileIdc;
            this.ProfileIop = profileIop;
            this.Level = level;
            this.VideoClock = clock;
        }

        /// <summary>
        /// Ctor.
        /// </summary>
        /// <param name="sps">Sequence Parameter Set (SPS).</param>
        /// <param name="pps">Picture Parameter Set (PPS).</param>
        /// <param name="profileIdc">H264 Profile IDC. Default value is 77.</param>
        /// <param name="profileIop">H264 Profile IOP. Default value is 0. See https://www.rfc-editor.org/rfc/rfc6184#page-41.</param>
        /// <param name="level">H264 Level. Default value is 42.</param>
        /// <param name="clock">H264 clock. Default value is 90000.</param>
        public H264Track(byte[] sps, byte[] pps, int profileIdc = 77, int profileIop = 0, int level = 42, int clock = DEFAULT_CLOCK) : this(profileIdc, profileIop, level, clock)
        {
            SetParameterSets(sps, pps);
        }

        /// <summary>
        /// Feed in Raw SPS/PPS data - no 32 bit headers, no Annex-B (00 00 00 01).
        /// </summary>
        /// <param name="sps">Sequence Parameter Set (SPS).</param>
        /// <param name="pps">Picture Parameter Set (PPS).</param>
        public void SetParameterSets(byte[] sps, byte[] pps)
        {
            this.SPS = sps;
            this.PPS = pps;
        }

        /// <summary>
        /// Build the SDP for this track.
        /// </summary>
        /// <param name="sdp">SDP <see cref="StringBuilder"/>.</param>
        /// <returns><see cref="StringBuilder"/>.</returns>
        public override StringBuilder BuildSDP(StringBuilder sdp)
        {
            // Make the profile-level-id
            // Eg a string of profile-level-id=42A01E is
            // a Profile eg Constrained Baseline, Baseline, Extended, Main, High. This defines which features in H264 are used
            // a Level eg 1,2,3 or 4. This defines a max resoution for the video. 2=up to SD, 3=upto 1080p. Decoders can then reserve sufficient RAM for frame buffers
            string profileLevelIdStr = ProfileIdc.ToString("X2") + // convert to hex, padded to 2 characters
                                       ProfileIop.ToString("X2") +
                                       Level.ToString("X2");

            string spsStr = Convert.ToBase64String(SPS);
            string ppsStr = Convert.ToBase64String(PPS);

            sdp.Append($"m=video 0 RTP/{RtpProfile} {PayloadType}\r\n");
            sdp.Append($"a=control:trackID={ID}\r\n");
            sdp.Append($"a=rtpmap:{PayloadType} {Codec}/{VideoClock}\r\n");
            // packetization-mode=1, the non-interleaved mode (RFC 6184 6.3): of the STAP-A and FU-A packets the packetizer
            //  sends, which the mode of none given, 0 - a NAL unit a packet - does not allow
            sdp.Append($"a=fmtp:{PayloadType} packetization-mode=1; profile-level-id={profileLevelIdStr}; sprop-parameter-sets={spsStr},{ppsStr}\r\n");

            return sdp;
        }

        /// <summary>
        /// Creates RTP packets.
        /// </summary>
        /// <param name="samples">An array of H264 NALUs.</param>
        /// <param name="rtpTimestamp">RTP timestamp in the timescale of the track.</param>
        /// <param name="packets">Where to build them, and what holds them afterwards.</param>
        public override void CreateRtpPackets(List<ReadOnlyMemory<byte>> samples, uint rtpTimestamp, RtpPackets packets)
        {
            lock (Packetizing)
            {
                // of a NAL unit larger than a packet, fragments; of small ones together, an aggregate
                var packetizer = _packetizer ??= (IRTPNalUnitPacketizer)RTPPayloadFormats.CreatePacketizer(new RTPPayloadFormat(Codec, VideoClock));
                var units = NalUnits(samples);
                packets.IsKeyFrame = packetizer.IsKeyFrame(units);
                Packetized(packetizer.Packetize(units, rtpTimestamp, WriterOf(packets)));
            }
        }

        private IRTPNalUnitPacketizer _packetizer;

    }
}
