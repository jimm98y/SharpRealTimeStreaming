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
    /// H265 video track.
    /// </summary>
    public class H265Track : TrackBase
    {
        /// <summary>
        /// H265 Video Codec name.
        /// </summary>
        public override string Codec => "H265";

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

        /// <summary>
        /// Video Parameter Set (VPS).
        /// </summary>
        public byte[] VPS { get; set; }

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
        /// <summary>
        /// Is the track ready?
        /// </summary>
        /// <remarks>
        /// The VPS is optional. RFC 7798 makes all three sprop parameters optional, and some cameras
        /// (HikVision among them) only ever send SPS and PPS - the client already accepts such a
        /// stream, so the server must be able to serve one too.
        /// </remarks>
        public override bool IsReady { get { return SPS != null && PPS != null; } }

        private int _payloadType = -1;

        /// <summary>
        /// Payload type. H265 uses a dynamic payload type, which by default we calculate as 96 + track ID.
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
        /// <param name="clock">H265 clock. Default value is 90000.</param>
        public H265Track(int clock = DEFAULT_CLOCK)
        {
            this.VideoClock = clock;
        }

        /// <summary>
        /// Ctor.
        /// </summary>
        /// <param name="vps">Video Parameter Set (VPS).</param>
        /// <param name="sps">Sequence Parameter Set (SPS).</param>
        /// <param name="pps">Picture Parameter Set (PPS).</param>
        /// <param name="clock">H265 clock. Default value is 90000.</param>
        public H265Track(byte[] vps, byte[] sps, byte[] pps, int clock = DEFAULT_CLOCK) : this(clock)
        {
            SetParameterSets(vps, sps, pps);
        }

        /// <summary>
        /// Feed in Raw VPS/SPS/PPS data - no 32 bit headers, no Annex-B (00 00 00 01).
        /// </summary>
        /// <param name="vps">Video Parameter Set (VPS).</param>
        /// <param name="sps">Sequence Parameter Set (SPS).</param>
        /// <param name="pps">Picture Parameter Set (PPS).</param>
        public void SetParameterSets(byte[] vps, byte[] sps, byte[] pps)
        {
            this.VPS = vps;
            this.SPS = sps;
            this.PPS = pps;
        }

        public override StringBuilder BuildSDP(StringBuilder sdp)
        {
            // Each parameter set is optional, so only advertise the ones we actually have.
            string vps = VPS != null && VPS.Length > 0 ? "; sprop-vps=" + Convert.ToBase64String(VPS) : "";
            string sps = SPS != null && SPS.Length > 0 ? "; sprop-sps=" + Convert.ToBase64String(SPS) : "";
            string pps = PPS != null && PPS.Length > 0 ? "; sprop-pps=" + Convert.ToBase64String(PPS) : "";

            sdp.Append($"m=video 0 RTP/{RtpProfile} {PayloadType}\r\n");
            sdp.Append($"a=control:trackID={ID}\r\n");
            sdp.Append($"a=rtpmap:{PayloadType} {Codec}/{VideoClock}\r\n");

            string parameterSets = (vps + sps + pps).TrimStart(';');
            sdp.Append($"a=fmtp:{PayloadType}{parameterSets}\r\n");

            return sdp;
        }

        /// <summary>
        /// Creates RTP packets.
        /// </summary>
        /// <param name="samples">An array of H265 NALUs.</param>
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
