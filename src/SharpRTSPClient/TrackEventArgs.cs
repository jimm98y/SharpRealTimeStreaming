// SharpRTSPClient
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

namespace SharpRTSPClient
{
    /// <summary>
    /// Media that arrived on one track, with enough about the track to say which.
    /// </summary>
    /// <remarks>
    /// The video and audio events report the first track of each kind. This one reports every track,
    /// which is the only way a second track of a kind, or one that is neither sound nor pictures, can
    /// be told apart from the first.
    /// </remarks>
    public class TrackDataEventArgs : EventArgs
    {
        public TrackDataEventArgs(int trackIndex, TrackKind kind, string codec, SimpleDataEventArgs data)
        {
            Set(trackIndex, kind, codec, data);
        }

        // owned by the receiving thread and refilled for each frame
        internal TrackDataEventArgs()
        {
        }

        internal TrackDataEventArgs Set(int trackIndex, TrackKind kind, string codec, SimpleDataEventArgs data)
        {
            TrackIndex = trackIndex;
            Kind = kind;
            Codec = codec;
            Data = data;
            return this;
        }

        /// <summary>
        /// Where this track came in the description, which is what tells two of a kind apart.
        /// </summary>
        public int TrackIndex { get; private set; }

        /// <summary>
        /// What sort of media the track carries.
        /// </summary>
        public TrackKind Kind { get; private set; }

        /// <summary>
        /// The codec as the description named it.
        /// </summary>
        public string Codec { get; private set; }

        /// <summary>
        /// The frame itself, and when it was sent.
        /// </summary>
        public SimpleDataEventArgs Data { get; private set; }
    }

    /// <summary>
    /// An RTP packet as it arrived on one track, with enough about the track to say which.
    /// </summary>
    /// <remarks>
    /// The counterpart of <see cref="TrackDataEventArgs"/> for the raw packets: the video and audio
    /// events report the first track of each kind, and this one reports every track.
    /// </remarks>
    public class TrackRawRtpEventArgs : EventArgs
    {
        public TrackRawRtpEventArgs(int trackIndex, TrackKind kind, string codec, RawRtpDataEventArgs data)
        {
            Set(trackIndex, kind, codec, data);
        }

        // owned by the receiving thread and refilled for each packet
        internal TrackRawRtpEventArgs()
        {
        }

        internal TrackRawRtpEventArgs Set(int trackIndex, TrackKind kind, string codec, RawRtpDataEventArgs data)
        {
            TrackIndex = trackIndex;
            Kind = kind;
            Codec = codec;
            Data = data;
            return this;
        }

        /// <summary>
        /// Where this track came in the description, which is what tells two of a kind apart.
        /// </summary>
        public int TrackIndex { get; private set; }

        /// <summary>
        /// What sort of media the track carries.
        /// </summary>
        public TrackKind Kind { get; private set; }

        /// <summary>
        /// The codec as the description named it.
        /// </summary>
        public string Codec { get; private set; }

        /// <summary>
        /// The packet, decrypted where the stream is protected.
        /// </summary>
        public RawRtpDataEventArgs Data { get; private set; }
    }

    /// <summary>
    /// An RTCP packet as it arrived on one track, with enough about the track to say which.
    /// </summary>
    public class TrackRawRtcpEventArgs : EventArgs
    {
        public TrackRawRtcpEventArgs(int trackIndex, TrackKind kind, string codec, RawRtcpDataEventArgs data)
        {
            Set(trackIndex, kind, codec, data);
        }

        // owned by the receiving thread and refilled for each packet
        internal TrackRawRtcpEventArgs()
        {
        }

        internal TrackRawRtcpEventArgs Set(int trackIndex, TrackKind kind, string codec, RawRtcpDataEventArgs data)
        {
            TrackIndex = trackIndex;
            Kind = kind;
            Codec = codec;
            Data = data;
            return this;
        }

        /// <summary>
        /// Where this track came in the description, which is what tells two of a kind apart.
        /// </summary>
        public int TrackIndex { get; private set; }

        /// <summary>
        /// What sort of media the track carries.
        /// </summary>
        public TrackKind Kind { get; private set; }

        /// <summary>
        /// The codec as the description named it.
        /// </summary>
        public string Codec { get; private set; }

        /// <summary>
        /// The report, decrypted where the stream is protected.
        /// </summary>
        public RawRtcpDataEventArgs Data { get; private set; }
    }

    /// <summary>
    /// A track the stream offers, reported as the description is read.
    /// </summary>
    public class NewTrackEventArgs : EventArgs
    {
        public NewTrackEventArgs(int trackIndex, TrackKind kind, int payloadType, string codec,
            IStreamConfigurationData configuration)
            : this(trackIndex, kind, payloadType, codec, configuration, 0)
        {
        }

        public NewTrackEventArgs(int trackIndex, TrackKind kind, int payloadType, string codec,
            IStreamConfigurationData configuration, int clockRate)
        {
            TrackIndex = trackIndex;
            Kind = kind;
            PayloadType = payloadType;
            Codec = codec;
            StreamConfigurationData = configuration;
            ClockRate = clockRate;
        }

        public int TrackIndex { get; }

        public TrackKind Kind { get; }

        public int PayloadType { get; }

        public string Codec { get; }

        /// <summary>
        /// Whatever the description held for this track, or null where it held nothing this client
        /// knows how to read.
        /// </summary>
        public IStreamConfigurationData StreamConfigurationData { get; }

        /// <summary>
        /// How many ticks of <see cref="SimpleDataEventArgs.RtpTimestamp"/> make a second: the rtpmap's
        /// clock rate, or the one the payload type implies where it gave none. 0 where it is not known.
        /// </summary>
        public int ClockRate { get; }
    }
}
