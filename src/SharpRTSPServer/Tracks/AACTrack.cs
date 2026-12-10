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
    /// <summary>How several AAC frames in one RTP packet are laid out.</summary>
    public enum AACFramesLayout
    {
        /// <summary>RFC 3640 3.2.1: one AU-headers-length, the AU header of each frame, then the frames.</summary>
        HeadersFirst,

        /// <summary>An AU-headers-length and an AU header before each frame: not part of RFC 3640, but read by SharpRTSP.</summary>
        HeaderBeforeEach,
    }

    /// <summary>
    /// AAC track.
    /// </summary>
    public class AACTrack : TrackBase
    {
        /// <summary>
        /// AAC Audio Codec name.
        /// </summary>
        public override string Codec => "mpeg4-generic";

        /// <summary>
        /// Track ID. Used to identify the track in the SDP.
        /// </summary>
        public override int ID { get; set; } = 1;

        /// <summary>
        /// What kind of media this track carries.
        /// </summary>
        public override TrackType Kind => TrackType.Audio;

        /// <summary>
        /// Sampling rate.
        /// </summary>
        public int SamplingRate { get; set; } = 44100;

        /// <summary>
        /// Number of channels. 1 for Mono, 2 for Stereo, ...
        /// </summary>
        public int Channels { get; set; } = 1;

        /// <summary>
        /// AAC configuration descriptor.
        /// </summary>
        public byte[] ConfigDescriptor { get; set; }

        /// <summary>
        /// Is the track ready?
        /// </summary>
        public override bool IsReady { get { return ConfigDescriptor != null && ConfigDescriptor.Length > 0; } }

        private int _payloadType = -1;

        /// <summary>
        /// Payload type. AAC uses a dynamic payload type, which by default we calculate as 96 + track ID.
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
        /// <param name="samplingRate">Audio sampling rate.</param>
        /// <param name="channels">Number of audio channels.</param>
        public AACTrack(int samplingRate, int channels)
        {
            this.SamplingRate = samplingRate;
            this.Channels = channels;
        }

        /// <summary>
        /// Ctor.
        /// </summary>
        /// <param name="configDescriptor">AAC configuration descriptor.</param>
        /// <param name="samplingRate">Audio sampling rate.</param>
        /// <param name="channels">Number of audio channels.</param>
        public AACTrack(byte[] configDescriptor, int samplingRate, int channels) : this(samplingRate, channels)
        {
            SetConfigDescriptor(configDescriptor);
        }

        /// <summary>
        /// Set the AAC configuration Descriptor.
        /// </summary>
        /// <param name="configDescriptor">AAC Configuration Descriptor.</param>
        public void SetConfigDescriptor(byte[] configDescriptor)
        {
            this.ConfigDescriptor = configDescriptor;
        }

        /// <summary>
        /// Build the SDP for this track.
        /// </summary>
        /// <param name="sdp">SDP <see cref="StringBuilder"/>.</param>
        /// <returns><see cref="StringBuilder"/>.</returns>
        public override StringBuilder BuildSDP(StringBuilder sdp)
        {
            sdp.Append($"m=audio 0 RTP/{RtpProfile} {PayloadType}\r\n"); // <---- Payload Type 0 means G711 ULAW, 96+ means dynamic payload type
            sdp.Append($"a=control:trackID={ID}\r\n");
            sdp.Append($"a=rtpmap:{PayloadType} {Codec}/{SamplingRate}/{Channels}\r\n");
            sdp.Append($"a=fmtp:{PayloadType} profile-level-id={GetAACProfileLevel(SamplingRate, Channels)}; " +
                $"config={Utilities.ToHexString(ConfigDescriptor)}; streamType=5; mode=AAC-hbr; objectType=64; sizeLength=13; indexLength=3; indexDeltaLength=3\r\n");

            return sdp;
        }

        /// <summary>
        /// The number of frames in each RTP packet (RFC 3640 3.2.1), 1 by default. When it is more, the frames fed in are held
        /// until there are that many, then sent as one packet with the first frame's timestamp: fewer packets for each client,
        /// but the earlier frames are delayed by the ones waited for - with two frames of 1024 samples at 44.1 kHz, by 23 ms.
        /// Over UDP, a packet's frames must fit within its MTU.
        /// </summary>
        public int FramesPerPacket { get; set; } = 1;

        /// <summary>How the frames in a packet are laid out when <see cref="FramesPerPacket"/> is more than 1.</summary>
        public AACFramesLayout FramesLayout { get; set; } = AACFramesLayout.HeadersFirst;

        // the frames held while FramesPerPacket is more than 1: copied, because the feeder's buffers belong to the feeder
        private byte[] _held = Array.Empty<byte>();
        private int _heldBytes;
        private uint _heldTimestamp;
        private readonly List<int> _heldLengths = new List<int>();
        private readonly List<ReadOnlyMemory<byte>> _heldFeed = new List<ReadOnlyMemory<byte>>();

        public override void FeedInRawSamples(uint rtpTimestamp, List<ReadOnlyMemory<byte>> samples)
        {
            if (FramesPerPacket <= 1)
            {
                base.FeedInRawSamples(rtpTimestamp, samples);
                return;
            }

            for (int i = 0; i < samples.Count; i++)
            {
                ReadOnlyMemory<byte> frame = samples[i];
                if (frame.Length == 0)
                    continue;
                if (_heldLengths.Count == 0)
                    _heldTimestamp = rtpTimestamp;
                if (_heldBytes + frame.Length > _held.Length)
                    Array.Resize(ref _held, Math.Max(2 * _held.Length, _heldBytes + frame.Length));
                frame.CopyTo(_held.AsMemory(_heldBytes));
                _heldBytes += frame.Length;
                _heldLengths.Add(frame.Length);
            }

            if (_heldLengths.Count < FramesPerPacket)
                return;

            _heldFeed.Clear();
            for (int i = 0, at = 0; i < _heldLengths.Count; at += _heldLengths[i++])
                _heldFeed.Add(_held.AsMemory(at, _heldLengths[i]));
            _heldLengths.Clear();
            _heldBytes = 0;
            base.FeedInRawSamples(_heldTimestamp, _heldFeed);
        }

        /// <summary>
        /// Creates RTP packets.
        /// </summary>
        /// <param name="samples">An array of AAC fragments. By default single fragment is expected.</param>
        /// <param name="rtpTimestamp">RTP timestamp in the timescale of the track.</param>
        /// <param name="packets">Where to build them, and what holds them afterwards.</param>
        public override void CreateRtpPackets(List<ReadOnlyMemory<byte>> samples, uint rtpTimestamp, RtpPackets packets)
        {
            for (int i = 0; i < samples.Count; i++)
                ThrowIfTooLongForAUHeader(samples[i].Length);

            lock (Packetizing)
            {
                var writer = WriterOf(packets);
                if (FramesPerPacket <= 1)
                {
                    // each frame in a packet of its own, with its AU header, or in fragments when it does not fit
                    var packetizer = _packetizer ??= CreatePacketizer(Format());
                    for (int i = 0; i < samples.Count; i++)
                        Packetized(packetizer.Packetize(samples[i].Span, rtpTimestamp, writer));
                    return;
                }

                // all the held frames in one packet, from a packetizer set to that many frames per packet; each frame's
                //  timestamp is 1024 samples after the previous one's
                bool each = FramesLayout == AACFramesLayout.HeaderBeforeEach;
                if (_together == null || _togetherCount != samples.Count || _togetherEach != each)
                {
                    _together = CreatePacketizer(Format(), new RTPPacketizerOptions { FramesPerPacket = samples.Count, HeaderBeforeEachFrame = each });
                    (_togetherCount, _togetherEach) = (samples.Count, each);
                }
                bool sent = true;
                for (int i = 0; i < samples.Count; i++)
                    sent &= _together.Packetize(samples[i].Span, rtpTimestamp + (uint)(i * SAMPLES_PER_FRAME), writer);
                if (!sent)
                    _together = null; // discard any frames it may still hold
                Packetized(sent);
            }
        }

        private const int SAMPLES_PER_FRAME = 1024;
        private IRTPPacketizer _packetizer, _together;
        private int _togetherCount;
        private bool _togetherEach;

        // AU headers as the SDP declares them: 13 bits of size, 3 of index
        private RTPPayloadFormat Format() => new RTPPayloadFormat("mpeg4-generic", SamplingRate, Channels,
            "streamType=5;mode=AAC-hbr;sizeLength=13;indexLength=3;indexDeltaLength=3");

        /// <summary>
        /// Largest AAC frame that fits the AU-size field, which is sizeLength = 13 bits wide.
        /// </summary>
        internal const int MAX_FRAME_LENGTH = (1 << 13) - 1;

        private static void ThrowIfTooLongForAUHeader(int frameLength)
        {
            if (frameLength > MAX_FRAME_LENGTH)
            {
                // silently truncating the AU-size here would produce a corrupt, undecodable stream
                throw new ArgumentOutOfRangeException(nameof(frameLength), frameLength,
                    $"An AAC frame must not be longer than {MAX_FRAME_LENGTH} bytes to fit the 13 bit AU-size field.");
            }
        }

        private static int GetAACLevel(int samplingFrequency, int channelConfiguration)
        {
            if (samplingFrequency <= 24000)
            {
                if (channelConfiguration <= 2)
                    return 1; // AAC Profile, Level 1
            }
            else if (samplingFrequency <= 48000)
            {
                if (channelConfiguration <= 2)
                    return 2; // Level 2
                else if (channelConfiguration <= 5)
                    return 4; // Level 4
            }
            else if (samplingFrequency <= 96000)
            {
                if (channelConfiguration <= 5)
                    return 5; // Level 5
            }

            return 5;
        }

        private static int GetAACHELevel(int samplingFrequency, int channelConfiguration, bool sbr)
        {
            if (samplingFrequency <= 48000)
            {
                if (channelConfiguration <= 2)
                    return sbr ? 3 : 2; // Level 2/3
                else if (channelConfiguration <= 5)
                    return 4; // Level 4
            }
            else if (samplingFrequency <= 96000)
            {
                if (channelConfiguration <= 5)
                    return 5; // Level 5
            }

            return 5;
        }

        private static int GetAACHQLevel(int samplingFrequency, int channelConfiguration)
        {
            if (samplingFrequency <= 22050)
            {
                if (channelConfiguration <= 2)
                    return 1; // Level 1/5
            }
            else if (samplingFrequency <= 48000)
            {
                if (channelConfiguration <= 2)
                    return 2; // Level 2/6
                else if (channelConfiguration <= 5)
                    return 3; // Level 3/4/7/8
            }

            return 8;
        }

        private static int GetAACProfileLevel(int samplingFrequency, int channelConfiguration, int profile = 2, bool sbr = false)
        {
            switch (profile)
            {
                case 2: // AAC_LC
                    return GetAACLevel(samplingFrequency, channelConfiguration) - 1 + 0x28;

                case 5: // AAC_SBR
                    return GetAACHELevel(samplingFrequency, channelConfiguration, sbr) - 2 + 0x2C;

                case 29: // AAC_PS
                    return GetAACHELevel(samplingFrequency, channelConfiguration, sbr) - 2 + 0x30;

                case 8: // AAC_CELP
                    return GetAACHQLevel(samplingFrequency, channelConfiguration) - 1 + 0x0E;

                default:
                    return 1;
            }
        }
    }
}
