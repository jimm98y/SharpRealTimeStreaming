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

using Microsoft.Extensions.Logging;
using Rtsp;
using Rtsp.Messages;
using Rtsp.Onvif;
using Rtsp.Rtp;
using Rtsp.Sdp;
using SharpRTCP;
using SharpRTP;
using SharpSRTP.SRTP;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SharpRTSPClient
{
    public enum RTPTransport
    {
        UDP,
        TCP,
        MULTICAST
    }

    /// <summary>
    /// RTSP client.
    /// </summary>
    public class RTSPClient : IDisposable
    {
        /// <summary>
        /// Source of the SSRCs this client reports under.
        /// </summary>
        /// <remarks>
        /// A shared <see cref="Random"/> used to serve for this. It is not safe to use from several
        /// threads - two clients constructed at once can leave its state such that it returns zero
        /// for ever after - and these values go on the wire, where the less they say about the
        /// process that made them the better.
        /// </remarks>
        private static readonly System.Security.Cryptography.RandomNumberGenerator _rng =
            System.Security.Cryptography.RandomNumberGenerator.Create();

        /// <summary>
        /// A random SSRC, from the whole of the range RTP allows.
        /// </summary>
        /// <remarks>
        /// The whole range rather than a few thousand values, because what an SSRC has to do is not
        /// collide with the other sources in the session - and the narrow bands these used to be
        /// drawn from made that likelier for no gain.
        /// </remarks>
        private static uint NextSsrc()
        {
            byte[] raw = new byte[sizeof(uint)];
            _rng.GetBytes(raw);
            uint ssrc = BitConverter.ToUInt32(raw, 0);

            // zero still means "none" wherever this value is compared
            return ssrc == 0 ? 1u : ssrc;
        }

        private readonly ILogger _logger;
        private readonly ILoggerFactory _loggerFactory;

        // NewVideoStream, NewAudioStream, ReceivedVideoData and ReceivedAudioData used to live
        // here. Each reported the first track of its kind, from when a stream was one video and one
        // audio - so a stream offering two qualities or two languages raised them for one of the
        // pair and silently never mentioned the other. NewTrack and ReceivedData report every
        // track and say which.

        /// <summary>
        /// Media from any track of the stream, whatever kind it is and however many there are.
        /// </summary>
        /// <remarks>
        /// <para>
        /// It reports every track and says which one it is, so a second audio track, or the data describing
        /// what is in the picture, reaches whoever asked for it.
        /// </para>
        /// <para>
        /// The arguments belong to the receiving thread and are refilled for the next packet: they and the data they hold
        /// are valid only during the call. Copy anything you need to keep.
        /// </para>
        /// </remarks>
        public event EventHandler<TrackDataEventArgs> ReceivedData;

        /// <summary>
        /// Raised once per track the stream offers, as the description is read.
        /// </summary>
        public event EventHandler<NewTrackEventArgs> NewTrack;

        /// <summary>
        /// Accepts the first track of each kind and no more, which is what this client does when
        /// nothing else is asked for.
        /// </summary>
        /// <remarks>
        /// Handy to compose with: <c>AcceptTrack = t =&gt; RTSPClient.FirstOfEachKind(t) &amp;&amp;
        /// t.Kind != TrackKind.Application;</c>
        /// </remarks>
        public static readonly Func<TrackOffer, bool> FirstOfEachKind = offer => offer.AcceptedOfThisKind == 0;

        /// <summary>
        /// Decides which of the tracks a description offers this client sets up.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Asked once per track, in the order the tracks are set up, and only for tracks this client
        /// could actually play. Return false and the track is passed over: no transport is bound for
        /// it, no SETUP is sent, and the server never sends it. There is no undoing that later in
        /// the session, so this is a question about the description rather than about the media.
        /// </para>
        /// <para>
        /// <see cref="FirstOfEachKind"/> when nothing is set, which is the first video track, the
        /// first audio track and the first metadata track. Some others:
        /// </para>
        /// <code>
        /// client.AcceptTrack = _ =&gt; true;                                  // everything on offer
        /// client.AcceptTrack = t =&gt; t.Kind == TrackKind.Video;              // pictures only
        /// client.AcceptTrack = t =&gt; t.Codec == "H265";                      // the H265 one
        /// client.AcceptTrack = t =&gt; t.AcceptedSoFar &lt; 2;                // the first two, whatever they are
        /// </code>
        /// <para>
        /// It runs on the RTSP receive thread while the description is being read, so a predicate
        /// that blocks holds the handshake up. One that throws is logged and the track passed over -
        /// a filter that cannot decide must not be a way to pull a track in by accident.
        /// </para>
        /// <para>
        /// This replaced ReceiveAllTracks and a MediaRequest of VIDEO_ONLY, AUDIO_ONLY or
        /// VIDEO_AND_AUDIO. Between them those said which kinds and how many of each and nothing
        /// else; the metadata tracks were reachable only by turning every other extra track on too.
        /// </para>
        /// </remarks>
        public Func<TrackOffer, bool> AcceptTrack { get; set; }

        /// <summary>
        /// Default value of <see cref="MaxTracks"/>.
        /// </summary>
        public const int DEFAULT_MAX_TRACKS = 16;

        /// <summary>
        /// The most tracks this client will take from one description.
        /// </summary>
        /// <remarks>
        /// The description comes from the server, and every track taken from it costs a pair of UDP
        /// ports or a pair of interleaved channels. Without a bound, a server - or anything able to
        /// rewrite an unencrypted DESCRIBE on its way here - could name enough of them to use up the
        /// whole of <see cref="SetRtpPortRange"/>, and in TCP mode to run the interleaved channel
        /// number past the single byte that carries it, where it wraps and two tracks collide.
        /// <para>
        /// Sixteen is far more than any real stream offers. Raise it for one that genuinely carries
        /// more, together with the port range.
        /// </para>
        /// </remarks>
        public int MaxTracks { get; set; } = DEFAULT_MAX_TRACKS;

        /// <summary>
        /// Whether another track can be taken on at all, whatever the filter says.
        /// </summary>
        /// <remarks>
        /// <see cref="MaxTracks"/> is a bound on what a description can make this client spend, not
        /// a preference - so it is checked before the filter is asked, and a filter that says yes to
        /// everything still cannot take more than this.
        /// </remarks>
        private bool CanTakeAnotherTrack(string what)
        {
            int count;
            lock (_tracksLock)
            {
                count = _tracks.Count;
            }

            if (MaxTracks <= 0 || count < MaxTracks)
            {
                return true;
            }

            if (count == MaxTracks)
            {
                _logger.LogWarning(
                    "Ignoring the {what} stream and anything after it: this description offers more than the {max} tracks this client will set up",
                    what, MaxTracks);
            }

            return false;
        }

        /// <summary>
        /// Offers one track to <see cref="AcceptTrack"/>.
        /// </summary>
        /// <param name="candidate">
        /// The track being offered. It is already on the list - the description has to be read into
        /// something before there is anything to decide about - so it is left out of the counts
        /// below, which are about the tracks accepted before it.
        /// </param>
        /// <param name="codec">The codec the description named, or empty where it named none.</param>
        /// <param name="payloadType">The RTP payload type.</param>
        /// <param name="descriptionIndex">Which media section of the description this is.</param>
        private bool IsWanted(ClientTrack candidate, string codec, int payloadType, int descriptionIndex)
        {
            Func<TrackOffer, bool> filter = AcceptTrack ?? FirstOfEachKind;

            TrackKind kind = candidate.Kind;
            int acceptedSoFar = 0;
            int acceptedOfThisKind = 0;

            lock (_tracksLock)
            {
                foreach (ClientTrack accepted in _tracks)
                {
                    if (ReferenceEquals(accepted, candidate))
                    {
                        continue;
                    }

                    acceptedSoFar++;

                    if (accepted.Kind == kind)
                    {
                        acceptedOfThisKind++;
                    }
                }
            }

            var offer = new TrackOffer(descriptionIndex, kind, codec ?? string.Empty, payloadType,
                acceptedSoFar, acceptedOfThisKind);

            bool wanted;

            try
            {
                wanted = filter(offer);
            }
            catch (Exception ex)
            {
                // A filter that cannot decide must not be a way to pull a track in by accident, so
                // this refuses rather than defaulting to yes.
                _logger.LogError(ex, "An AcceptTrack filter threw for {offer}, passing the track over", offer);
                return false;
            }

            if (!wanted)
            {
                _logger.LogDebug("Passing over {offer}, the filter did not want it", offer);
            }

            return wanted;
        }

        /// <summary>
        /// Which media section of the description this media is, for the offer.
        /// </summary>
        private static int SectionIndexOf(SdpFile sdp, Media media)
        {
            for (int i = 0; i < sdp.Medias.Count; i++)
            {
                if (ReferenceEquals(sdp.Medias[i], media))
                {
                    return i;
                }
            }

            return -1;
        }
        public event EventHandler<StoppedEventArgs> Stopped;

        public bool ProcessRTCP { get; set; } = true; // answer RTCP

        /// <summary>
        /// Every RTP packet that arrives, on whichever track, before it is parsed into frames.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Reports every track and says which one - so a second track of the same kind, or one that is neither
        /// audio nor video, can be told apart from the first. There used to be a pair of these
        /// per kind, reporting only the first video track and the first audio track.
        /// </para>
        /// <para>
        /// The arguments belong to the receiving thread and are refilled for the next packet: they and the data they hold
        /// are valid only during the call. Copy anything you need to keep.
        /// </para>
        /// </remarks>
        public event EventHandler<TrackRawRtpEventArgs> ReceivedRawRTP;

        /// <summary>
        /// Every RTCP packet that arrives, on whichever track.
        /// </summary>
        /// <remarks>
        /// The counterpart of <see cref="ReceivedRawRTP"/> for the reports.
        /// </remarks>
        public event EventHandler<TrackRawRtcpEventArgs> ReceivedRawRTCP;

        /// <summary>
        /// Default value of <see cref="ReceiverReportInterval"/>.
        /// </summary>
        public static readonly TimeSpan DEFAULT_RECEIVER_REPORT_INTERVAL = TimeSpan.FromSeconds(5);

        /// <summary>
        /// How long to leave between the receiver reports this client sends back.
        /// <see cref="DEFAULT_RECEIVER_REPORT_INTERVAL"/> by default.
        /// </summary>
        /// <remarks>
        /// One used to go back for every sender report that arrived, so a server that reported often
        /// - one per frame, in the case of this project's own server until recently - was answered
        /// just as often. Set it to zero to go back to answering every one.
        /// </remarks>
        public TimeSpan ReceiverReportInterval { get; set; } = DEFAULT_RECEIVER_REPORT_INTERVAL;
        // ReceivedRawVideoRTCP and ReceivedRawAudioRTCP were here; ReceivedRawRTCP replaces them.

        /// <summary>
        /// Whether a track's RTP is assembled into frames and raised as <see cref="ReceivedData"/>.
        /// Setting it also sets <see cref="ProcessVideoRTP"/> and <see cref="ProcessAudioRTP"/>; for the other tracks, only this setting applies.
        /// </summary>
        public bool ProcessRTP
        {
            get => _processRTP;
            set { _processRTP = value; ProcessVideoRTP = value; ProcessAudioRTP = value; }
        }
        private bool _processRTP = true;

        /// <summary>
        /// Whether the video tracks' RTP is assembled into frames. A client that forwards the video RTP unchanged through
        /// <see cref="ReceivedRawRTP"/> and decodes only the audio frames should process only the audio: assembling the
        /// video frames would be wasted work.
        /// </summary>
        public bool ProcessVideoRTP { get; set; } = true;

        /// <summary>
        /// Whether the audio tracks' RTP is assembled into frames.
        /// </summary>
        public bool ProcessAudioRTP { get; set; } = true;
        // ReceivedRawVideoRTP and ReceivedRawAudioRTP were here; ReceivedRawRTP replaces them.

        public bool AutoPlay { get; set; } = true;

        /// <summary>
        /// Default value of <see cref="RtpPortRangeStart"/>.
        /// </summary>
        /// <remarks>
        /// Deliberately above the range SharpRTSPServer allocates from, so a client and a server
        /// sharing a machine do not compete for the same ports.
        /// </remarks>
        public const int DEFAULT_RTP_PORT_RANGE_START = 51000;

        /// <summary>
        /// Default value of <see cref="RtpPortRangeEnd"/>. 500 pairs.
        /// </summary>
        public const int DEFAULT_RTP_PORT_RANGE_END = 52000;

        /// <summary>
        /// First port of the range the UDP transports are allocated from.
        /// Change it with <see cref="SetRtpPortRange"/>.
        /// </summary>
        public int RtpPortRangeStart { get; private set; } = DEFAULT_RTP_PORT_RANGE_START;

        /// <summary>
        /// One past the last port of the range the UDP transports are allocated from.
        /// Change it with <see cref="SetRtpPortRange"/>.
        /// </summary>
        public int RtpPortRangeEnd { get; private set; } = DEFAULT_RTP_PORT_RANGE_END;

        /// <summary>
        /// Sets the range of local ports the video and audio UDP transports are allocated from. Each
        /// takes one consecutive RTP/RTCP pair, so a connection takes two pairs.
        /// </summary>
        /// <param name="firstPort">First port of the range, inclusive.</param>
        /// <param name="lastPort">Last port of the range, exclusive.</param>
        /// <remarks>
        /// Set this before <see cref="Connect(string, RTPTransport, string, string, bool, RemoteCertificateValidationCallback, bool)"/>.
        /// Keep it clear of the range an RTSP server on the same machine uses - they would otherwise
        /// take ports from each other.
        /// </remarks>
        public void SetRtpPortRange(int firstPort, int lastPort)
        {
            if (firstPort < IPEndPoint.MinPort || firstPort > IPEndPoint.MaxPort)
                throw new ArgumentOutOfRangeException(nameof(firstPort), firstPort, "The first port is not a port number.");

            if (lastPort < IPEndPoint.MinPort || lastPort > IPEndPoint.MaxPort)
                throw new ArgumentOutOfRangeException(nameof(lastPort), lastPort, "The last port is not a port number.");

            // the video and audio transports take a pair each, so the range has to hold two
            if (lastPort - firstPort < 4)
                throw new ArgumentOutOfRangeException(nameof(lastPort), lastPort, "The port range has to hold at least two RTP/RTCP pairs.");

            RtpPortRangeStart = firstPort;
            RtpPortRangeEnd = lastPort;
        }

        /// <summary>
        /// Takes an RTP/RTCP port pair, looking from <paramref name="firstPort"/> before falling back
        /// to the whole range.
        /// </summary>
        /// <remarks>
        /// UDPSocket always restarts its scan at the port it is handed, so allocating the audio
        /// transport from the start of the range makes it fail a bind on the pair the video
        /// transport just took. That failure is caught and retried, but it is a first-chance
        /// SocketException ("Only one usage of each socket address ... is normally permitted") in
        /// the debugger of anyone using the library.
        /// </remarks>
        private UDPSocket AllocateUdpPairAfter(int firstPort)
        {
            if (firstPort > RtpPortRangeStart && firstPort + 2 <= RtpPortRangeEnd)
            {
                try
                {
                    return new UDPSocket(firstPort, RtpPortRangeEnd);
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is SocketException)
                {
                    // nothing free above there - sweep the whole range instead
                }
            }

            return new UDPSocket(RtpPortRangeStart, RtpPortRangeEnd);
        }

        public enum RtspStatus { WaitingToConnect, Connecting, ConnectFailed, Connected };

        private IRtspTransport _rtspSocket; // RTSP connection
        private volatile RtspStatus _rtspSocketStatus = RtspStatus.WaitingToConnect;
        
        // this wraps around the RTSP tcpSocket stream
        private RtspListener _rtspClient;
        private RTPTransport _rtpTransport = RTPTransport.UDP; // Mode, either RTP over UDP or RTP over TCP using the RTSP socket

        /// <summary>
        /// The tracks of the stream being received, in the order the description offered them.
        /// </summary>
        /// <remarks>
        /// There used to be two of everything here instead - a video transport and an audio one, a
        /// video payload type and an audio one - and a stream offering anything else, or two of a
        /// kind, had nowhere to put it.
        /// </remarks>
        private readonly List<ClientTrack> _tracks = new List<ClientTrack>();

        private readonly object _tracksLock = new object();

        /// <summary>
        /// The tracks, as a copy safe to walk while the session is being torn down.
        /// </summary>
        internal ClientTrack[] Tracks
        {
            get { lock (_tracksLock) { return _tracks.ToArray(); } }
        }

        /// <summary>
        /// The track at this place in the description, or null if there is none.
        /// </summary>
        internal ClientTrack TrackAt(int trackIndex)
        {
            lock (_tracksLock)
            {
                return trackIndex >= 0 && trackIndex < _tracks.Count ? _tracks[trackIndex] : null;
            }
        }

        /// <summary>
        /// How many tracks of the description this client has set up.
        /// </summary>
        /// <remarks>
        /// However many <see cref="AcceptTrack"/> let through, which is the first of each kind
        /// unless something else was asked for. The index of each is what <see cref="NewTrack"/>
        /// and <see cref="ReceivedData"/> report, and what <see cref="SendRTCP(int, byte[])"/>
        /// takes.
        /// </remarks>
        public int TrackCount
        {
            get { lock (_tracksLock) { return _tracks.Count; } }
        }

        // TrackOf and EnsureTrack were here: "the first track of this kind", which is a question
        // with no answer once a stream can carry two of one. Everything works from a track or its
        // index now - see TrackAt.

        /// <summary>
        /// Takes back a track that was added and then turned out not to be wanted.
        /// </summary>
        /// <remarks>
        /// Only ever the one just added, which is why the indices stay right: the track's index is
        /// the count of the tracks before it, so removing the last one hands the same index to
        /// whichever track is accepted next.
        /// </remarks>
        private void DropTrack(ClientTrack track)
        {
            lock (_tracksLock)
            {
                if (_tracks.Count > 0 && ReferenceEquals(_tracks[_tracks.Count - 1], track))
                {
                    _tracks.RemoveAt(_tracks.Count - 1);
                }
            }
        }

        internal ClientTrack AddTrack(TrackKind kind)
        {
            lock (_tracksLock)
            {
                var made = new ClientTrack { Kind = kind, Index = _tracks.Count };
                _tracks.Add(made);
                return made;
            }
        }

        private Uri _uri = null;                  // RTSP URI (username & password will be stripped out)
        private string _session = "";             // RTSP Session
        private Authentication _authentication;
        private string _lastNonce;
        private NetworkCredential _credentials = new NetworkCredential();
        private RemoteCertificateValidationCallback _userCertificateSelectionCallback = null;
        private bool _autoReconnect = false;

        /// <summary>
        /// If true, the client must send an "onvif-replay" header on every play request.
        /// </summary>
        private bool _playbackSession = false;

        // Used with RTSP keepalive
        private bool _serverSupportsGetParameter = false;
        private System.Timers.Timer _keepaliveTimer = null;

        private bool _disposedValue;

        /// <summary>The next pair of interleaved channels to give a track, when media rides the RTSP connection.</summary>
        private int _nextInterleavedChannel;

        /// <summary>The last pair of UDP ports handed out, so the next track takes the ones after them.</summary>
        private UDPSocket _lastUdpPair;

        // setup messages still to send. Filled and drained on the RTSP receive thread, but cleared
        // from whichever thread tears the session down, so every access is guarded.
        private readonly Queue<RtspRequestSetup> _setupMessages = new Queue<RtspRequestSetup>();
        private readonly object _setupMessagesLock = new object();

        /// <summary>
        /// Called when the Setup command are completed, so we can start the right Play message (with or without playback informations)
        /// </summary>
        public event EventHandler SetupMessageCompleted;
        
        /// <summary>
        /// The SSRC this client reports under on a track.
        /// </summary>
        /// <param name="trackIndex">
        /// Which track, as <see cref="NewTrackEventArgs.TrackIndex"/> reports it.
        /// </param>
        /// <remarks>
        /// Drawn at random when the track is set up. This used to be a VideoSSRC and an AudioSSRC -
        /// one apiece for the first track of each kind, which left every track after those two with
        /// an SSRC nothing could read or set.
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">There is no track with that index.</exception>
        public uint GetSsrc(int trackIndex)
        {
            return SsrcOf(RequireTrack(trackIndex));
        }

        /// <summary>
        /// Sets the SSRC this client reports under on a track.
        /// </summary>
        /// <remarks>
        /// Rarely wanted: an SSRC only has to not collide with the other sources in the session, and
        /// the one drawn when the track was set up does that. Set it before playing, since it is
        /// what the reports already sent were attributed to.
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">There is no track with that index.</exception>
        public void SetSsrc(int trackIndex, uint ssrc)
        {
            RequireTrack(trackIndex).Ssrc = ssrc;
        }

        /// <summary>
        /// The track at this index, or a complaint naming the index that was not there.
        /// </summary>
        private ClientTrack RequireTrack(int trackIndex)
        {
            ClientTrack track = TrackAt(trackIndex);

            if (track == null)
            {
                throw new ArgumentOutOfRangeException(nameof(trackIndex), trackIndex,
                    "This client has set up no track with that index.");
            }

            return track;
        }
        
        // The SRTP contexts used to be public, as VideoContext and AudioContext - the keys of the
        // first video track and the first audio track, from when a stream was one of each. Two of
        // however many tracks a stream carries is an arbitrary pair to hand out, and a
        // SrtpSessionContext is live crypto state rather than a value: protecting a packet with one
        // out of band advances the roll over counter and the replay state, and the far end then
        // cannot read what follows. What a caller actually wanted was to send RTCP on a track,
        // which SendRTCP does with the context kept inside.

        static RTSPClient()
        {
            try
            {
                RtspUtils.RegisterUri();
            }
            catch (Exception ex)
            {
                // Process wide and done once, before any client exists, so there is no instance
                // logger to report it to. Registration failing because another instance got there
                // first is the ordinary case and not worth a line anywhere.
                System.Diagnostics.Debug.WriteLine("Could not register the RTSP URI schemes: " + ex.Message);
            }
        }

        /// <summary>
        /// The depacketizers this client uses to read tracks, keyed by encoding name (case-insensitive); each is created
        /// from the payload format of the track it reads. Initially SharpRTP's, from <see cref="RTPPayloadFormats.Depacketizers"/>.
        /// Setting an entry adds a codec or replaces the one with that name; removing one means this client does not play
        /// that codec. An added codec is accepted in a video, audio or application section alike, with its encoding name
        /// in capitals, and its frames are reported whole by <see cref="ReceivedData"/>. It is read when the session's
        /// description is read, so change it before <c>Connect</c>.
        /// </summary>
        public IDictionary<string, Func<RTPPayloadFormat, IRTPDepacketizer>> Depacketizers { get; } = CreateDepacketizers();

        private static IDictionary<string, Func<RTPPayloadFormat, IRTPDepacketizer>> CreateDepacketizers()
        {
            var depacketizers = new Dictionary<string, Func<RTPPayloadFormat, IRTPDepacketizer>>(StringComparer.OrdinalIgnoreCase);
            foreach (var codec in RTPPayloadFormats.Depacketizers)
                depacketizers[codec.Key] = codec.Value;
            return depacketizers;
        }

        /// <summary>
        /// The static payload types of RFC 3551 (section 6), with their encoding names, clock rates and channel counts:
        /// for a section with no rtpmap, this gives the codec from its payload type.
        /// </summary>
        private static readonly IReadOnlyDictionary<int, (string Name, int ClockRate, int Channels)> StaticPayloadTypes = new Dictionary<int, (string, int, int)>
        {
            [0] = ("PCMU", 8000, 1),
            [3] = ("GSM", 8000, 1),
            [4] = ("G723", 8000, 1),
            [5] = ("DVI4", 8000, 1),
            [6] = ("DVI4", 16000, 1),
            [7] = ("LPC", 8000, 1),
            [8] = ("PCMA", 8000, 1),
            [9] = ("G722", 8000, 1),
            [10] = ("L16", 44100, 2),
            [11] = ("L16", 44100, 1),
            [12] = ("QCELP", 8000, 1),
            [13] = ("CN", 8000, 1),
            [14] = ("MPA", 90000, 1),
            [15] = ("G728", 8000, 1),
            [16] = ("DVI4", 11025, 1),
            [17] = ("DVI4", 22050, 1),
            [18] = ("G729", 8000, 1),
            [25] = ("CELB", 90000, 1),
            [26] = ("JPEG", 90000, 1),
            [28] = ("NV", 90000, 1),
            [31] = ("H261", 90000, 1),
            [32] = ("MPV", 90000, 1),
            [33] = ("MP2T", 90000, 1),
            [34] = ("H263", 90000, 1),
        };

        /// <summary>
        /// Default ctor.
        /// </summary>
        public RTSPClient()
        {
            // Writes to this client's own Logger, read for each message, so assigning Logger later works.
            _loggerFactory = new CustomLoggerFactory(() => Logger);
            _logger = _loggerFactory.CreateLogger<RTSPClient>();
        }

        /// <summary>
        /// Ctor.
        /// </summary>
        /// <param name="loggerFactory">Logger factory <see cref="ILoggerFactory"/>.</param>
        public RTSPClient(ILoggerFactory loggerFactory)
        {
            _logger = loggerFactory.CreateLogger<RTSPClient>();
            _loggerFactory = loggerFactory;
        }

        /// <summary>
        /// Where this client says what it is doing and what it could not do.
        /// </summary>
        /// <remarks>
        /// <para>
        /// This client's own, not the process's. It used to be a static class, so two clients in one
        /// program wrote to the same place and switching trace on for a noisy one switched it on for
        /// all of them. Assign <see cref="NullLog.Instance"/> for a client that should say
        /// nothing, or an <see cref="ILog"/> of your own to send it somewhere.
        /// </para>
        /// <para>
        /// Ignored when an <see cref="ILoggerFactory"/> was passed to the constructor: that is the
        /// host saying where its logging goes, and this would be a second answer to the same
        /// question. Can be assigned at any time, including while the client is connected.
        /// </para>
        /// </remarks>
        public ILog Logger { get; set; } = new DefaultLog();

        /// <summary>
        /// Connects to the specified RTSP server.
        /// </summary>
        /// <param name="url">URL to connect to.</param>
        /// <param name="rtpTransport">Type of the RTP transport <see cref="RTPTransport"/>.</param>
        /// <param name="username">User name.</param>
        /// <param name="password">Password.</param>
        /// <param name="playbackSession">Playback session.</param>
        /// <param name="userCertificateSelectionCallback">Callback for user certificate selection.</param>
        /// <param name="autoReconnect">
        /// When the connection to a session that was playing is lost, connect again. With media over
        /// UDP or multicast the session carries on, if the server still has it; otherwise it is set
        /// up again and the tracks are announced again. It tries once per loss; if that fails,
        /// <see cref="Stopped"/> says why.
        /// </param>
        /// <remarks>
        /// Which of the offered tracks are set up is <see cref="AcceptTrack"/>, set before this is
        /// called. It used to be a mediaRequest parameter here, which could say only which kinds.
        /// </remarks>
        public void Connect(
            string url,
            RTPTransport rtpTransport,
            string username = null,
            string password = null,
            bool playbackSession = false,
            RemoteCertificateValidationCallback userCertificateSelectionCallback = null,
            bool autoReconnect = false)
        {
            if (string.IsNullOrEmpty(url)) 
                throw new ArgumentNullException(nameof(url));

            Connect(new Uri(url), rtpTransport, username, password, playbackSession, userCertificateSelectionCallback, autoReconnect);
        }

        /// <summary>
        /// Connects to the specified RTSP server.
        /// </summary>
        /// <param name="uri">The URI of the RTSP server.</param>
        /// <param name="rtpTransport">Type of the RTP transport <see cref="RTPTransport"/>.</param>
        /// <param name="username">User name.</param>
        /// <param name="password">Password.</param>
        /// <param name="playbackSession">Playback session.</param>
        /// <param name="userCertificateSelectionCallback">Callback for user certificate selection.</param>
        /// <param name="autoReconnect">
        /// When the connection to a session that was playing is lost, connect again. With media over
        /// UDP or multicast the session carries on, if the server still has it; otherwise it is set
        /// up again and the tracks are announced again. It tries once per loss; if that fails,
        /// <see cref="Stopped"/> says why.
        /// </param>
        public void Connect(
            Uri uri,
            RTPTransport rtpTransport,
            string username = null,
            string password = null,
            bool playbackSession = false,
            RemoteCertificateValidationCallback userCertificateSelectionCallback = null,
            bool autoReconnect = false)
        {
            if (uri == null) 
                throw new ArgumentNullException(nameof(uri));

            // Use URI to extract username and password and to make a new URL without the username and password
            var (strippedUri, credentials) = ExtractCredentials(uri, username, password);

            Connect(strippedUri, rtpTransport, credentials, playbackSession, userCertificateSelectionCallback, autoReconnect);
        }

        /// <summary>
        /// Connects to the specified RTSP server.
        /// </summary>
        /// <param name="uri">The URI of the RTSP server.</param>
        /// <param name="rtpTransport">Type of the RTP transport <see cref="RTPTransport"/>.</param>
        /// <param name="credentials">Network credentials.</param>
        /// <param name="playbackSession">Playback session.</param>
        /// <param name="userCertificateSelectionCallback">Callback for user certificate selection.</param>
        /// <param name="autoReconnect">
        /// When the connection to a session that was playing is lost, connect again. With media over
        /// UDP or multicast the session carries on, if the server still has it; otherwise it is set
        /// up again and the tracks are announced again. It tries once per loss; if that fails,
        /// <see cref="Stopped"/> says why.
        /// </param>
        public void Connect(
            Uri uri,
            RTPTransport rtpTransport,
            NetworkCredential credentials = null,
            bool playbackSession = false,
            RemoteCertificateValidationCallback userCertificateSelectionCallback = null,
            bool autoReconnect = false)
        {
            _stopRequested = false;
            Open(uri, rtpTransport, credentials, playbackSession, userCertificateSelectionCallback, autoReconnect);
        }

        private void Open(
            Uri uri,
            RTPTransport rtpTransport,
            NetworkCredential credentials,
            bool playbackSession,
            RemoteCertificateValidationCallback userCertificateSelectionCallback,
            bool autoReconnect)
        {
            if (_rtspClient != null)
                throw new InvalidOperationException("You must first call Stop() before re-connecting!");

            _logger.LogDebug("Connecting to {url} ", uri);

            this._uri = uri;
            // Check the RTP Transport
            // If the RTP transport is TCP then we interleave the RTP packets in the RTSP stream
            // If the RTP transport is UDP, we initialise two UDP sockets (one for video, one for RTCP status messages)
            // If the RTP transport is MULTICAST, we have to wait for the SETUP message to get the Multicast Address from the RTSP server
            this._rtpTransport = rtpTransport;
            this._credentials = credentials ?? new NetworkCredential();
            this._playbackSession = playbackSession;
            this._userCertificateSelectionCallback = userCertificateSelectionCallback;
            this._autoReconnect = autoReconnect;

            // start from a clean handshake, whatever happened to any previous attempt
            lock (_setupMessagesLock)
            {
                _setupMessages.Clear();
            }

            StoppedReason? failed = OpenConnection();
            if (failed != null)
            {
                Stopped?.Invoke(this, new StoppedEventArgs(failed.Value));
                return;
            }

            StartWatchdog();

            // Transports are made when the description says how many tracks there are, rather than
            // two of them here on the assumption that a stream is one video and one audio.
            _nextInterleavedChannel = 0;
            _lastUdpPair = null;

            /*
            if (rtpTransport == RTPTransport.MULTICAST)
            {
                // Nothing to do. Will open Multicast UDP sockets after the SETUP command
            }
            */

            // Send OPTIONS
            // In the Received Message handler we will send DESCRIBE, SETUP and PLAY
            RtspRequest optionsMessage = new RtspRequestOptions
            {
                RtspUri = _uri
            };

            SendRequest(_rtspClient, optionsMessage);
        }

        /// <summary>
        /// Makes the RTSP connection and starts a listener on it for the server's messages.
        /// </summary>
        /// <returns>Null when connected; otherwise why not, for the caller to report.</returns>
        private StoppedReason? OpenConnection()
        {
            // Connect to a RTSP Server. The RTSP session is a TCP connection
            _rtspSocketStatus = RtspStatus.Connecting;

            TcpClient connection;
            try
            {
                _rtspSocket = CreateRtspTransport(out connection);
            }
            catch (Exception ex)
            {
                _rtspSocketStatus = RtspStatus.ConnectFailed;
                _logger.LogWarning("Error - did not connect");
                return ex is TimeoutException ? StoppedReason.ConnectTimeout : StoppedReason.ConnectionFailed;
            }

            if (!_rtspSocket.Connected)
            {
                _rtspSocketStatus = RtspStatus.ConnectFailed;
                _logger.LogWarning("Error - did not connect");
                return StoppedReason.ConnectionFailed;
            }

            // Connect a RTSP Listener to the RTSP Socket (or other Stream) to send RTSP messages and listen for RTSP replies
            try
            {
                // Never SharpRTSP's own reconnect: the watchdog notices the connection is gone and,
                // with auto reconnect, makes it again - see Resume and ConnectAgain
                _rtspClient = new RtspListener(_rtspSocket, _loggerFactory.CreateLogger<RtspListener>())
                {
                    AutoReconnect = false,
                    // messages are handled on the receiving thread and used only during their event: none is kept afterwards
                    ReuseDataMessages = true,
                };
            }
            catch (IOException ex) when (IsSocketTimeout(ex))
            {
                // an rtsps handshake that did not finish within ConnectTimeout
                _rtspSocket.Close();
                _rtspSocket = null;
                _rtspSocketStatus = RtspStatus.ConnectFailed;
                _logger.LogWarning("Error - the TLS handshake timed out");
                return StoppedReason.ConnectTimeout;
            }

            AfterConnected(connection);
            _rtspSocketStatus = RtspStatus.Connected;

            _rtspClient.MessageReceived += RtspMessageReceived;
            _rtspClient.Start(); // start listening for messages from the server (messages fire the MessageReceived event)
            return null;
        }

        /// <summary>
        /// Takes the credentials out of the URI's user info, if it has any, and returns the URI stripped
        /// of them. Falls back to the supplied user name and password when the URI carries none.
        /// </summary>
        /// <param name="uri">The URI to read from.</param>
        /// <param name="username">User name to use when the URI carries no user info.</param>
        /// <param name="password">Password to use when the URI carries no user info.</param>
        /// <returns>The URI without the user info, and the credentials to authenticate with.</returns>
        internal static (Uri Uri, NetworkCredential Credentials) ExtractCredentials(Uri uri, string username, string password)
        {
            if (uri.UserInfo.Length == 0)
            {
                return (uri, new NetworkCredential(username, password));
            }

            // The user info is percent encoded in the URI, and the password may itself contain a ':',
            // so it has to be split on the first separator only and then unescaped.
            int separator = uri.UserInfo.IndexOf(':');
            string uriUserName = separator < 0 ? uri.UserInfo : uri.UserInfo.Substring(0, separator);
            string uriPassword = separator < 0 ? string.Empty : uri.UserInfo.Substring(separator + 1);

            Uri uriWithoutCredentials = new Uri(uri.GetComponents(UriComponents.AbsoluteUri & ~UriComponents.UserInfo, UriFormat.UriEscaped));

            return (uriWithoutCredentials, new NetworkCredential(
                Uri.UnescapeDataString(uriUserName),
                Uri.UnescapeDataString(uriPassword)));
        }

        /// <summary>
        /// Disposes a transport that has already been stopped.
        /// </summary>
        /// <remarks>
        /// Stop is what frees the UDP ports, so this is not about leaking those - it is the rest of
        /// what the transport holds, and the contract it declares by being IDisposable.
        /// </remarks>
        private void ReleaseTransport(IRtpTransport transport)
        {
            if (transport is IDisposable disposable)
            {
                try
                {
                    disposable.Dispose();
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Error disposing an RTP transport");
                }
            }
        }

        /// <summary>
        /// Attempt to reconnect when a connection to the server is lost.
        /// </summary>
        /// <exception cref="InvalidOperationException">Reconnect can only be called after calling Connect.</exception>
        public void TryReconnect()
        {
            if (_uri == null)
                throw new InvalidOperationException("You must first call Connect() before re-connecting!");

            Connect(_uri, _rtpTransport, _credentials, _playbackSession, _userCertificateSelectionCallback, _autoReconnect);
        }

        /// <summary>
        /// Returns true if this connection failed, or if it connected but is no longer connected.
        /// </summary>
        /// <returns></returns>
        public bool StreamingFinished() 
        {
            switch(_rtspSocketStatus)
            {
                case RtspStatus.ConnectFailed:
                    return true;
                case RtspStatus.Connected:
                    return !(_rtspSocket?.Connected ?? false);
                default:
                    return false;
            }
        }

        /// <summary>
        /// Returns the current RTSP status.
        /// </summary>
        /// <returns>The current RTSP status.</returns>
        public RtspStatus GetRtspStatus()
        {
            return _rtspSocketStatus;
        }

        /// <summary>
        /// Pause.
        /// </summary>
        /// <exception cref="InvalidOperationException"></exception>
        public void Pause()
        {
            if (_rtspSocket == null || _uri == null)
            {
                throw new InvalidOperationException("Not connected");
            }
            RtspRequest pause_message = new RtspRequestPause
            {
                RtspUri = _uri,
                Session = _session
            };
            pause_message.AddAuthorization(_authentication, _uri, _rtspSocket.NextCommandIndex());
            // no media is due from here on, however long the reply takes
            _mediaExpected = false;
            SendRequest(_rtspClient, pause_message);
        }

        /// <summary>
        /// Start playing.
        /// </summary>
        /// <exception cref="InvalidOperationException"></exception>
        public void Play()
        {
            // Need for old sony camera SNC-CS20
            SendPlay(playMessage => playMessage.Headers.Add("range", "npt=0.000-"));
        }

        /// <summary>
        /// Generate a Play request from required time
        /// </summary>
        /// <param name="seekTime">The playback time to start from</param>
        /// <param name="speed">Speed information (1.0 means normal speed, -1.0 backward speed), other values &gt;1.0 and &lt;-1.0 allow a different speed</param>
        /// <exception cref="InvalidOperationException"></exception>
        public void Play(DateTime seekTime, double speed = 1.0)
        {
            SendPlay(playMessage => playMessage.AddPlayback(seekTime, speed));
        }

        /// <summary>
        /// Generate a Play request with a time range
        /// </summary>
        /// <param name="seekTimeFrom">Starting time for playback</param>
        /// <param name="seekTimeTo">Ending time for playback</param>
        /// <param name="speed">Speed information (1.0 means normal speed, -1.0 backward speed), other values &gt;1.0 and &lt;-1.0 allow a different speed</param>
        /// <exception cref="InvalidOperationException"></exception>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        public void Play(DateTime seekTimeFrom, DateTime seekTimeTo, double speed = 1.0)
        {
            if (seekTimeFrom > seekTimeTo) { throw new ArgumentOutOfRangeException(nameof(seekTimeFrom), "Starting seek cannot be major than ending seek."); }
            SendPlay(playMessage => playMessage.AddPlayback(seekTimeFrom, seekTimeTo, speed));
        }

        /// <summary>
        /// Sends a PLAY for the session, authorized and, in a playback session, with the ONVIF
        /// headers - everything every overload needs, so none of them can leave a part out.
        /// </summary>
        /// <param name="addRange">Adds the overload's own range to the request.</param>
        /// <exception cref="InvalidOperationException"></exception>
        private void SendPlay(Action<RtspRequestPlay> addRange)
        {
            if (_rtspSocket == null || _uri == null)
            {
                throw new InvalidOperationException("Not connected");
            }
            var playMessage = new RtspRequestPlay
            {
                RtspUri = _uri,
                Session = _session
            };
            playMessage.AddAuthorization(_authentication, _uri, _rtspSocket.NextCommandIndex());
            addRange(playMessage);
            if (_playbackSession)
            {
                playMessage.AddRequireOnvifRequest();
                playMessage.AddRateControlOnvifRequest(false);
            }
            SendRequest(_rtspClient, playMessage);
        }

        /// <summary>
        /// Stop playing.
        /// </summary>
        public void Stop()
        {
            _stopRequested = true;
            StopClient();
        }

        private void StopClient()
        {
            // Only when there is a session to tear down. Stopping during the handshake - refusing a
            // stream that came without the key it needs, say - used to send a TEARDOWN naming no
            // session at all, which the server can only answer with "session not found".
            if (!string.IsNullOrEmpty(_session))
            {
                // Send TEARDOWN
                RtspRequest teardown_message = new RtspRequestTeardown
                {
                    RtspUri = _uri,
                    Session = _session
                };
                teardown_message.AddAuthorization(_authentication, _uri, _rtspSocket?.NextCommandIndex() ?? 0);
                SendRequest(_rtspClient, teardown_message);
            }

            TeardownClient();
        }

        private void TeardownClient()
        {
            // one teardown at a time: the watchdog may tear down from its timer thread while Stop() or
            // the listener does on theirs, and the second finds the transports already released.
            // Nothing done under the lock waits for another thread or calls the caller's code: the
            // transports and the listener only close their sockets, the timers do not wait for their
            // callbacks, and the locks taken inside are not held across any call. Keep it that way, or
            // a thread waiting here while another waits on it deadlocks; raise Stopped afterwards, not inside.
            lock (_teardownLock)
            {
                // before the connection is closed below, which the watchdog would otherwise report as lost
                StopWatchdog();

                _rtspSocketStatus = RtspStatus.WaitingToConnect;

                // a reconnect gets a new stream, so the SSRC we learned no longer applies
                foreach (ClientTrack track in Tracks)
                {
                    track.Rtcp.Reset();
                }

                // Drop any SETUP messages left over from an interrupted handshake. A reconnect builds a
                // fresh set from the new DESCRIBE, and sending a stale one first would use the old URI.
                lock (_setupMessagesLock)
                {
                    _setupMessages.Clear();
                }

                // Stop the keepalive timer
                var keepaliveTimer = _keepaliveTimer;
                if (keepaliveTimer != null)
                {
                    keepaliveTimer.Elapsed -= SendKeepAlive;
                    keepaliveTimer.Dispose();
                    _keepaliveTimer = null;
                }

                // clear up any UDP sockets
                foreach (ClientTrack track in Tracks)
                {
                    IRtpTransport transport = track.Transport;

                    if (transport == null)
                    {
                        continue;
                    }

                    transport.Stop();
                    transport.DataReceived -= track.OnData;
                    transport.ControlReceived -= track.OnControl;
                    ReleaseTransport(transport);
                    track.Transport = null;
                }

                lock (_tracksLock)
                {
                    _tracks.Clear();
                }

                _lastUdpPair = null;
                _nextInterleavedChannel = 0;

                // Drop the RTSP session
                var rtspClient = _rtspClient;
                if (rtspClient != null)
                {
                    rtspClient.MessageReceived -= RtspMessageReceived;
                    rtspClient.Stop();
                    _rtspClient = null;
                }

                _rtspSocket = null; // closed by rtspClient.Stop()

                // A digest names the nonce of the connection it was made for, which the server has
                // forgotten by the next one and may refuse without calling it stale. Connecting again
                // authenticates from scratch.
                _authentication = null;
            }
        }

        /// <summary>
        /// Creates a transport for a track's media to arrive on, using whichever transport type was requested.
        /// </summary>
        /// <remarks>
        /// One per track, because two tracks arriving on one pair of ports or one pair of interleaved
        /// channels could not be told apart.
        /// </remarks>
        private IRtpTransport CreateTransport()
        {
            switch (_rtpTransport)
            {
                case RTPTransport.TCP:
                    return new RtpTcpTransport(_rtspClient)
                    {
                        DataChannel = _nextInterleavedChannel++,
                        ControlChannel = _nextInterleavedChannel++,
                    };

                case RTPTransport.UDP:
                    // the range holds one RTP/RTCP pair per transport, see SetRtpPortRange
                    UDPSocket pair = _lastUdpPair == null
                        ? new UDPSocket(RtpPortRangeStart, RtpPortRangeEnd)
                        : AllocateUdpPairAfter(_lastUdpPair.ControlPort + 1);

                    _lastUdpPair = pair;
                    return pair;

                default:
                    // multicast: the sockets are opened once the reply says which group to join
                    return null;
            }
        }

        /// <summary>
        /// Sends RTCP on one track, protecting it first where the stream is encrypted.
        /// </summary>
        /// <param name="trackIndex">
        /// Which track, as <see cref="NewTrackEventArgs.TrackIndex"/> reports it.
        /// </param>
        /// <param name="rtcp">RTCP message bytes, unprotected.</param>
        /// <remarks>
        /// This is what the SRTP context was wanted for, and it keeps the context inside: the keys
        /// and the roll over counter belong to the session, and protecting a packet with them
        /// elsewhere leaves the far end unable to read what follows.
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">There is no track with that index.</exception>
        public void SendRTCP(int trackIndex, byte[] rtcp)
        {
            SendRTCP(RequireTrack(trackIndex), rtcp);
        }

        // SendVideoRTCP and SendAudioRTCP were here, sending on the first track of each kind.
        // SendRTCP takes the track index instead, so every track can be sent to.

        private void SendRTCP(ClientTrack track, byte[] rtcp)
        {
            if (track == null)
            {
                return;
            }

            if (track.Context != null)
            {
                rtcp = ProtectRtcp(track.Context, rtcp);
            }

            track.Transport?.WriteToControlPort(rtcp);
        }

        /// <summary>
        /// Wraps an RTCP packet as SRTCP.
        /// </summary>
        internal static byte[] ProtectRtcp(SrtpSessionContext context, byte[] rtcp)
        {
            byte[] rtcpBuffer = new byte[context.EncodeRtcpContext.CalculateRequiredSrtcpPayloadLength(rtcp.Length)];

            // the packet has to be copied into the (larger) output buffer first - ProtectRtcp works in place
            Buffer.BlockCopy(rtcp, 0, rtcpBuffer, 0, rtcp.Length);

            int ret = context.EncodeRtcpContext.ProtectRtcp(rtcpBuffer, rtcp.Length, out int len);
            if (ret != 0)
            {
                throw new InvalidOperationException($"Failed to protect the RTCP packet, SRTP returned {ret}.");
            }

            byte[] protectedRtcp = new byte[len];
            Buffer.BlockCopy(rtcpBuffer, 0, protectedRtcp, 0, len);
            return protectedRtcp;
        }

        /// <summary>
        /// An empty receiver report, for a channel that has had nothing to report on.
        /// </summary>
        public byte[] BuildRtcpReceiverReport(uint ssrc) => BuildRtcpReceiverReport(ssrc, 0, null);

        /// <summary>
        /// A receiver report saying how the media has actually been arriving.
        /// </summary>
        /// <remarks>
        /// <para>
        /// This used to be an empty report - the right shape, the right length, and a report count of
        /// nothing, so it named no source and said nothing about any of them. A sender receiving one
        /// learns that somebody is listening and not one thing more: not what share of its packets
        /// went missing, not how unevenly they are turning up, not how long the round trip is. All of
        /// which is what a sender would change its behaviour on.
        /// </para>
        /// <para>
        /// It carries one report block, about the source this channel is receiving from, as RFC 3550
        /// section 6.4.2 lays it out.
        /// </para>
        /// </remarks>
        internal byte[] BuildRtcpReceiverReport(uint ssrc, uint aboutSsrc, ChannelState channel)
        {
            Span<byte> report = stackalloc byte[RTCPUtilities.GetReceiverReportLength(1)];
            return report.Slice(0, WriteRtcpReceiverReport(report, ssrc, aboutSsrc, channel, new ReceiverReport())).ToArray();
        }

        /// <summary>Writes the receiver report of <see cref="BuildRtcpReceiverReport(uint, uint, ChannelState)"/> into <paramref name="packet"/> and returns its length.</summary>
        internal int WriteRtcpReceiverReport(Span<byte> packet, uint ssrc, uint aboutSsrc, ChannelState channel, ReceiverReport receiverReport)
        {
            receiverReport.SSRC = ssrc;
            receiverReport.Reports.Clear();
            ReportBlock block = channel?.Reception.TakeReport() ?? new ReportBlock();

            // Nothing has arrived to report on, so there is nothing to say about anyone. The report
            // still goes, because it is also what says this receiver is still here.
            if (block.HasData && aboutSsrc != 0)
            {
                block.SSRC = aboutSsrc;
                receiverReport.Reports.Add(block);
            }

            return RTCPUtilities.WriteReceiverReport(packet, receiverReport);
        }

        // used for reports parsed without a track, as the tests do
        private readonly RtcpReuse _rtcpReuse = new RtcpReuse();

        /// <summary>
        /// Media arriving on one track.
        /// </summary>
        /// <remarks>
        /// One of these, not one per kind. The two it replaced were the same forty lines twice over,
        /// differing in which four fields they read and which two events they raised - which is why a
        /// stream with a third track had nowhere to go.
        /// </remarks>
        private void RtpDataReceived(ClientTrack track, RtspDataEventArgs e)
        {
            MediaReceived();

            // Inside the using, not before it: returning here handed the payload back to nobody,
            // when every other path in this method takes ownership of it.
            using (var data = e.Data)
            {
                if (data.Data.IsEmpty)
                    return;

                var rtpData = data.Data;

                if (track.Context != null)
                {
                    byte[] decoded = rtpData.ToArray();
                    if (track.Context.DecodeRtpContext.UnprotectRtp(decoded, decoded.Length, out var len) == 0)
                    {
                        // The decrypted bytes are already in this array - Take().ToArray() walked
                        // them through an iterator into a second copy of themselves, for every
                        // packet of a protected stream.
                        rtpData = decoded.AsMemory(0, len);
                    }
                    else
                    {
                        _logger.LogError("Unprotect RTP failed");
                        return;
                    }
                }

                var rtpPacket = new RtpPacket(rtpData.Span);

                if (rtpPacket.PayloadType != track.PayloadType)
                {
                    // Check the payload type in the RTP packet matches the Payload Type value from the SDP
                    _logger.LogDebug("Ignoring RTP with payload type {payloadType} on the {kind} track",
                        rtpPacket.PayloadType, track.Kind);
                    return;
                }

                // remember who is actually sending us media, so we can ignore RTCP BYE from anyone else
                track.Rtcp.LearnRemoteSSRC(rtpPacket.Ssrc);

                // and what arrived, so the report sent back says something
                track.Rtcp.Reception.RecordPacket((ushort)rtpPacket.SequenceNumber, rtpPacket.Timestamp, track.Rtcp.ClockRate);

                EventHandler<TrackRawRtpEventArgs> anyTrackListener = ReceivedRawRTP;

                // Built only where something will read it. It was made for every packet of every
                // stream whether or not anyone had subscribed.
                if (anyTrackListener != null)
                {
                    var raw = (track.RtpReuse.Raw ??= new RawRtpDataEventArgs()).Set(
                        rtpData,
                        rtpPacket.CsrcCount,
                        rtpPacket.ExtensionHeaderId,
                        rtpPacket.HasPadding,
                        rtpPacket.IsMarker,
                        rtpPacket.IsWellFormed,
                        rtpPacket.PayloadSize,
                        rtpPacket.PayloadType,
                        rtpPacket.SequenceNumber,
                        rtpPacket.Ssrc,
                        rtpPacket.Timestamp,
                        rtpPacket.Version,
                        CalculatePayloadStart(rtpPacket));

                    anyTrackListener(this,
                        (track.RtpReuse.TrackRaw ??= new TrackRawRtpEventArgs()).Set(track.Index, track.Kind, track.Codec, raw));
                }

                if (!(track.Kind == TrackKind.Video ? ProcessVideoRTP : track.Kind == TrackKind.Audio ? ProcessAudioRTP : _processRTP))
                {
                    return;
                }

                if (track.Depacketizer == null)
                {
                    _logger.LogWarning("No parser for the {kind} RTP payload {payloadType}", track.Kind, track.PayloadType);
                    return;
                }

                if (!rtpPacket.IsWellFormed)
                {
                    _logger.LogDebug("Ignoring a malformed RTP packet on the {kind} track", track.Kind);
                    return;
                }

                // A header extension: ONVIF's replay extension (ONVIF Streaming 6.3) gives when the frames from here on
                // were captured; for others, the payload format reads what it needs - for JPEG, ONVIF's image size extension.
                ReadOnlySpan<byte> extension = rtpPacket.Extension;
                if (extension.Length >= 4)
                {
                    DateTime clock = RtpPacketOnvifUtils.ProcessRTPTimestampExtension(extension, out _);
                    if (clock != DateTime.MinValue)
                        track.Frames.Clock = clock;
                    (track.Depacketizer as IRTPHeaderExtensionReader)?.ReadHeaderExtension((ushort)((extension[0] << 8) | extension[1]), extension.Slice(4));
                }

                // Raises ReceivedData for each frame this completes, before it returns. A frame with a lost packet is dropped,
                // as is a VP8, VP9 or AV1 picture before the stream's first key frame: a decoder cannot use them.
                track.Depacketizer.Depacketize(rtpPacket.Payload, (ushort)rtpPacket.SequenceNumber, rtpPacket.Timestamp, rtpPacket.IsMarker, track.Frames);
            }
        }

        /// <summary>
        /// A track's frame is complete: raises <see cref="ReceivedData"/> with its units, its RTP timestamp, and when it was
        /// captured - from the sender's reports where there are any, otherwise from ONVIF's replay extension.
        /// </summary>
        internal void FrameReceived(ClientTrack track, List<ReadOnlyMemory<byte>> units, uint rtpTimestamp, DateTime clock)
        {
            bool synced = track.Rtcp.TryMapToSenderClock(rtpTimestamp, out DateTime senderTime);

            var simple = (track.RtpReuse.Simple ??= new SimpleDataEventArgs()).Set(
                units,
                synced ? senderTime : clock,
                rtpTimestamp,
                synced);

            ReceivedData?.Invoke(this, (track.RtpReuse.TrackData ??= new TrackDataEventArgs()).Set(track.Index, track.Kind, track.Codec, simple));
        }

        /// <summary>A track's frame was dropped because a packet was lost - or because it came before the first VP8, VP9 or AV1 key frame.</summary>
        internal void FrameLost(ClientTrack track)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("A frame of the {kind} track was dropped, of a packet lost", track.Kind);
        }

        /// <summary>
        /// Sets up a track's depacketizer from <see cref="Depacketizers"/> for its codec, and where its frames go. For a codec
        /// with no entry, or a format the depacketizer cannot read, neither is set, and the track is not one this client can play.
        /// </summary>
        private void UseDepacketizer(ClientTrack track, string codec, int clockRate, int channels, string formatParameters)
        {
            track.Depacketizer = null;
            track.Frames = null;
            if (string.IsNullOrEmpty(codec))
                return;
            try
            {
                if (Depacketizers.TryGetValue(codec, out var create))
                    track.Depacketizer = create(new RTPPayloadFormat(codec, clockRate, channels, formatParameters));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "The {codec} stream cannot be read of its format parameters: {formatParameters}", codec, formatParameters);
            }

            if (track.Depacketizer == null)
                return;

            string name = codec.ToUpperInvariant();
            FrameUnits units = name switch
            {
                "H264" => FrameUnits.NalUnits,
                "H265" => FrameUnits.NalUnits,
                "H266" => FrameUnits.NalUnits,
                "AV1" => FrameUnits.Obus,
                "AAL2-G726-16" or "AAL2-G726-24" or "AAL2-G726-32" or "AAL2-G726-40" => FrameUnits.Aal2G726,
                _ => FrameUnits.Whole,
            };
            // for AAL2-G726, the bits per codeword from its rate: 16 kbit/s at 8000 codewords a second is 2
            int bitsPerCodeword = units == FrameUnits.Aal2G726 ? int.Parse(name.Substring("AAL2-G726-".Length), CultureInfo.InvariantCulture) / 8 : 0;
            track.Frames = new TrackFrames(this, track, units, bitsPerCodeword);
        }

        /// <summary>
        /// Reads an AudioSpecificConfig in hex (ISO 14496-3 1.6.2.1), as given in an fmtp's config: its object type, sampling
        /// frequency index, the explicit sampling frequency when the index is 15, and channel configuration. Returns zeros
        /// when there is none or it cannot be read.
        /// </summary>
        private static (int ObjectType, int FrequencyIndex, int SamplingFrequency, int ChannelConfiguration) ReadAudioSpecificConfig(string config)
        {
            byte[] bytes;
            try
            {
                bytes = string.IsNullOrEmpty(config) ? Array.Empty<byte>() : Utilities.FromHexString(config);
            }
            catch (Exception ex) when (ex is FormatException || ex is ArgumentException)
            {
                return default;
            }

            int bit = 0;
            int Read(int count)
            {
                int value = 0;
                for (int i = 0; i < count; i++, bit++)
                    value = (value << 1) | (bit >> 3 < bytes.Length ? (bytes[bit >> 3] >> (7 - (bit & 7))) & 1 : 0);
                return value;
            }

            int objectType = Read(5);
            if (objectType == 31)
                objectType = 32 + Read(6);
            int frequencyIndex = Read(4);
            int samplingFrequency = frequencyIndex == 15 ? Read(24) : 0;
            return (objectType, frequencyIndex, samplingFrequency, Read(4));
        }

        private static int CalculatePayloadStart(RtpPacket rtpPacket)
        {
            // Note: e.PayloadSize includes also extensions and is incorrect for RTP forwarding,
            //  we have to calculate the correct size using 12 + e.CsrcCount * 4
            return 12 + rtpPacket.CsrcCount * 4;
        }

        /// <summary>
        /// Reports arriving on one track.
        /// </summary>
        private void RtcpControlDataReceived(ClientTrack track, object sender, RtspDataEventArgs e)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Received RTCP on the {kind} track", track.Kind);

            using (var data = e.Data)
            {
                if (data.Data.IsEmpty)
                    return;

                var rtcpData = data.Data;

                if (track.Context != null)
                {
                    byte[] decoded = rtcpData.ToArray();
                    if (track.Context.DecodeRtcpContext.UnprotectRtcp(decoded, decoded.Length, out var len) == 0)
                    {
                        rtcpData = decoded.AsMemory(0, len);
                    }
                    else
                    {
                        _logger.LogError("Unprotect RTCP failed");
                        return;
                    }
                }

                EventHandler<TrackRawRtcpEventArgs> rtcpListener = ReceivedRawRTCP;
                if (rtcpListener != null)
                {
                    var raw = (track.RtcpReuse.Raw ??= new RawRtcpDataEventArgs()).Set(rtcpData);
                    rtcpListener(this, (track.RtcpReuse.TrackRaw ??= new TrackRawRtcpEventArgs()).Set(track.Index, track.Kind, track.Codec, raw));
                }

                if (!ProcessRTCP)
                    return;

                // the replies are already protected and live in the thread's buffer: send them before the next report is parsed
                var reports = ParseRTCPAndGenerateResponse(rtcpData, SsrcOf(track), track.Rtcp, track.Context, track.RtcpReuse);
                for (int i = 0; i < reports.Count; i++)
                {
                    ((IRtpTransport)sender).WriteToControlPort(reports[i].Span);
                }
            }
        }

        /// <summary>
        /// The SSRC this client reports under on a track, drawn the first time it is asked for.
        /// </summary>
        /// <remarks>
        /// One per track, because two tracks reporting under one SSRC cannot be told apart by
        /// whatever is reading the reports.
        /// </remarks>
        private uint SsrcOf(ClientTrack track)
        {
            if (track.Ssrc == 0)
            {
                track.Ssrc = NextSsrc();
            }

            return track.Ssrc;
        }

        /// <summary>
        /// Reads the reports in an RTCP packet and returns the receiver reports due in answer: they are written into the
        /// receiving thread's own buffer, as SRTCP when <paramref name="context"/> is given, and stay valid until the next
        /// call with the same reuse.
        /// </summary>
        internal IReadOnlyList<ReadOnlyMemory<byte>> ParseRTCPAndGenerateResponse(Memory<byte> data, uint ssrc, ChannelState channel, SrtpSessionContext context = null, RtcpReuse reuse = null)
        {
            reuse ??= _rtcpReuse;
            var reports = reuse.Replies;
            reports.Clear();
            byte[] replyBuffer = reuse.Buffer;
            int replyOffset = 0;

            // RTCP Packet
            // - Version, Padding and Receiver Report Count
            // - Packet Type
            // - Length
            // - SSRC
            // - payload

            // Everything below is parsed straight off the wire, so every read has to be bounds checked -
            // on UDP transport these datagrams can come from anyone who can reach the port.

            // There can be multiple RTCP packets transmitted together. Loop over each one
            int packetIndex = 0;
            var span = data.Span;

            while (packetIndex + RTCPUtilities.HeaderLength <= data.Length)
            {
                //int rtcpVersion = (span[packetIndex + 0] >> 6);
                //int rtcpPadding = (span[packetIndex + 0] >> 5) & 0x01;
                //int rtcpReceptionReportCount = (span[packetIndex + 0] & 0x1F);
                byte rtcpPacketType = span[packetIndex + 1]; // Values from 200 to 207
                int rtcpLength = (int)(span[packetIndex + 2] << 8) + (int)(span[packetIndex + 3]); // number of 32 bit words
                int rtcpPacketLength = (rtcpLength + 1) * 4;

                // a packet in a compound RTCP packet must not claim to run past the end of the datagram
                if (rtcpPacketLength < RTCPUtilities.HeaderLength || packetIndex + rtcpPacketLength > data.Length)
                {
                    _logger.LogWarning("Discarding malformed RTCP packet of declared length {rtcpPacketLength} at offset {packetIndex} of {length}",
                        rtcpPacketLength, packetIndex, data.Length);
                    break;
                }

                uint rtcpSsrc = (uint)(span[packetIndex + 4] << 24) + (uint)(span[packetIndex + 5] << 16)
                    + (uint)(span[packetIndex + 6] << 8) + span[packetIndex + 7];

                // 200 = SR = Sender Report
                // 201 = RR = Receiver Report
                // 202 = SDES = Source Description
                // 203 = Bye = Goodbye
                // 204 = APP = Application Specific Method
                // 207 = XR = Extended Reports

                // only when debug logging is on: the arguments are boxed into an array on each call
                if (_logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug("RTCP Data. PacketType={rtcpPacketType} SSRC={ssrc}", rtcpPacketType, rtcpSsrc);

                if (rtcpPacketType == 200)
                {
                    // We have received a Sender Report
                    // Use it to convert the RTP timestamp into the UTC time

                    // all 28 bytes of it, including its packet count (RFC 3550 6.4.1)
                    SenderReport senderReport = reuse.SenderReport;
                    if (!RTCPUtilities.TryReadSenderReport(span.Slice(packetIndex, rtcpPacketLength), senderReport))
                    {
                        _logger.LogWarning("Discarding truncated RTCP Sender Report of length {rtcpPacketLength}", rtcpPacketLength);
                    }
                    else
                    {
                        uint rtpTimestamp = senderReport.RTPTimestamp;
                        uint senderPacketCount = senderReport.PacketCount;
                        var time = senderReport.NTPTime;

                        // What makes the two streams of a session comparable: this pairs a wall clock
                        // time with the RTP timestamp of that same instant on this stream.
                        // A sender that has sent nothing yet has no stream to pair it with.
                        if (!channel.RecordSenderReport(time, rtpTimestamp, senderPacketCount) && _logger.IsEnabled(LogLevel.Debug))
                        {
                            _logger.LogDebug("Sender report of no packets sent yet, its RTP timestamp {rtpTimestamp} not used", rtpTimestamp);
                        }

                        // The middle of the timestamp is what a report echoes back, and the moment it
                        // arrived is what says how long the answer waited here. Between them the
                        // sender can work out the round trip, which it has no other way of knowing.
                        channel.Reception.RecordSenderReportArrival(senderReport.CompactNTP);

                        if (_logger.IsEnabled(LogLevel.Debug))
                            _logger.LogDebug("RTCP time (UTC) for RTP timestamp {timestamp} is {time}", rtpTimestamp, time);

                        // Send a Receiver Report, if one is due. Answering every sender report meant
                        // reporting at whatever rate the far end chose, which for a server that
                        // reports per frame is a report per frame back.
                        // Each is written after the previous one in the buffer, leaving the room SRTCP adds.
                        if (replyBuffer.Length - replyOffset < 256)
                        {
                            _logger.LogWarning("Too many RTCP Sender Reports in one packet to answer them all");
                        }
                        else if (channel.ClaimReceiverReportSlot(ReceiverReportInterval))
                        {
                            Span<byte> reply = replyBuffer.AsSpan(replyOffset);
                            int length = WriteRtcpReceiverReport(reply, ssrc, rtcpSsrc, channel, reuse.ReceiverReport);
                            bool protectedOk = true;
                            if (context != null)
                            {
#if NET8_0_OR_GREATER
                                protectedOk = context.EncodeRtcpContext.ProtectRtcp(reply, length, out length) == 0;
#else
                                // here it works in place only at an array's start, so protect a copy
                                byte[] srtcp = ProtectRtcp(context, reply.Slice(0, length).ToArray());
                                srtcp.CopyTo(reply);
                                length = srtcp.Length;
#endif
                            }
                            if (!protectedOk)
                            {
                                _logger.LogError("Failed to protect the RTCP Receiver Report");
                            }
                            else
                            {
                                reports.Add(replyBuffer.AsMemory(replyOffset, length));
                                replyOffset += length;
                            }
                        }
                    }
                }
                else if (rtcpPacketType == 203)
                {
                    // We have received a BYE message.
                    // Only honour it from the source we are actually receiving media from, otherwise a single
                    // spoofed UDP datagram from anywhere would be enough to tear the session down.
                    uint? remoteSsrc = channel.RemoteSSRC;

                    if (remoteSsrc.HasValue && remoteSsrc.Value != rtcpSsrc)
                    {
                        _logger.LogWarning("Ignoring RTCP BYE for unknown SSRC {rtcpSsrc}, streaming from SSRC {remoteSsrc}", rtcpSsrc, remoteSsrc.Value);
                    }
                    else
                    {
                        _logger.LogDebug("RTCP BYE message received");

                        Stopped?.Invoke(this, new StoppedEventArgs(StoppedReason.RtcpBye));
                        TeardownClient();
                        break;
                    }
                }

                packetIndex += rtcpPacketLength;
            }

            return reports;
        }

        /// <summary>
        /// Whether a challenge says the password was right and only the nonce had expired.
        /// </summary>
        private static bool IsStale(string challenge)
        {
            var stale = System.Text.RegularExpressions.Regex.Match(
                challenge ?? string.Empty, "stale\\s*=\\s*\"?(true)\"?",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return stale.Success;
        }

        /// <summary>
        /// The nonce a challenge carries, used to tell a fresh challenge from the same one repeated.
        /// </summary>
        private static string NonceOf(string challenge)
        {
            var nonce = System.Text.RegularExpressions.Regex.Match(challenge ?? string.Empty, "nonce=\"([^\"]+)\"");
            return nonce.Success ? nonce.Groups[1].Value : null;
        }

        private void RtspMessageReceived(object sender, RtspChunkEventArgs e)
        {
            // This runs on the listener's receive thread. Anything that escapes here is an unhandled
            // exception on a background thread, which takes the whole process down, so the dialog is
            // wrapped and turned into a Stopped event the caller can react to.
            try
            {
                HandleRtspResponse(e);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error handling the RTSP response, stopping");
                TeardownClient();
                Stopped?.Invoke(this, new StoppedEventArgs(StoppedReason.ProtocolError));
            }
        }

        private void HandleRtspResponse(RtspChunkEventArgs e)
        {
            if (!(e.Message is RtspResponse message))
                return;

            ResponseReceived(message);

            // The answer to whether the server still has the session, asked on a new connection. A
            // challenge is handled the usual way below: the request is sent again with credentials.
            if (message.ReturnCode != 401 && TakeResumeProbe(message.OriginalRequest))
            {
                ResumeAnswered(message);
                return;
            }

            // RTSP Messages are OPTIONS, DESCRIBE, SETUP, PLAY etc
            _logger.LogDebug("Received RTSP response to message {originalRequest}", message.OriginalRequest);

            // If message has a 401 - Unauthorized Error, then we re-send the message with Authorization
            // using the most recently received 'realm' and 'nonce'
            if (!message.IsOk)
            {
                _logger.LogDebug("Got Error in RTSP Reply {returnCode} {returnMessage}", message.ReturnCode, message.ReturnMessage);

                if (message.ReturnCode == 404)
                {
                    _logger.LogError("Fail to find resource stopping here");
                    StopClient();
                    Stopped?.Invoke(this, new StoppedEventArgs(StoppedReason.NotFound));
                    return;
                }

                if (message.ReturnCode == 401 && message.OriginalRequest?.Headers.ContainsKey(RtspHeaderNames.Authorization) == true)
                {
                    // A nonce does not last forever. A server that rotates its own says so with
                    // stale, meaning the password was right and only the nonce was old, and the
                    // answer is to redo the digest against the new one. Treating that as a wrong
                    // password ended sessions that were perfectly entitled to carry on - a keepalive
                    // an hour into a stream would stop the client for good.
                    if (message.Headers.TryGetValue(RtspHeaderNames.WWWAuthenticate, out string staleChallenge)
                        && IsStale(staleChallenge)
                        && NonceOf(staleChallenge) != _lastNonce)
                    {
                        _logger.LogDebug("The nonce went stale, authenticating again");

                        _lastNonce = NonceOf(staleChallenge);
                        _authentication = Authentication.Create(_credentials, staleChallenge);

                        if (message.OriginalRequest?.Clone() is RtspRequest staleRetry)
                        {
                            staleRetry.AddAuthorization(_authentication, _uri, _rtspSocket?.NextCommandIndex() ?? 0);
                            ResendResumeProbe(message.OriginalRequest, staleRetry);
                            SendRequest(_rtspClient, staleRetry);
                            return;
                        }
                    }

                    _logger.LogError("Fail to authenticate stopping here");
                    StopClient();
                    Stopped?.Invoke(this, new StoppedEventArgs(StoppedReason.Unauthorized));
                    return;
                }

                // Check if the Reply has an Authenticate header.
                // Only a 401 carrying a challenge is worth resending - retrying on any other error would put
                // the client into an endless request loop against a server that keeps rejecting us.
                if (message.ReturnCode == 401 && message.Headers.TryGetValue(RtspHeaderNames.WWWAuthenticate, out string value))
                {
                    // Process the WWW-Authenticate header
                    // EG:   Basic realm="AProxy"
                    // EG:   Digest realm="AXIS_WS_ACCC8E3A0A8F", nonce="000057c3Y810622bff50b36005eb5efeae118626a161bf", stale=FALSE
                    // EG:   Digest realm="IP Camera(21388)", nonce="534407f373af1bdff561b7b4da295354", stale="FALSE"
                    string wwwAuthenticate = value ?? string.Empty;
                    _lastNonce = NonceOf(wwwAuthenticate);
                    _authentication = Authentication.Create(_credentials, wwwAuthenticate);
                    _logger.LogDebug("WWW Authorize parsed for {authentication}", _authentication);

                    if (message.OriginalRequest?.Clone() is RtspRequest resendMessage)
                    {
                        resendMessage.AddAuthorization(_authentication, _uri, _rtspSocket?.NextCommandIndex() ?? 0);
                        ResendResumeProbe(message.OriginalRequest, resendMessage);
                        SendRequest(_rtspClient, resendMessage);
                        return;
                    }
                }

                _logger.LogError("Stopping, the server replied {returnCode} {returnMessage}", message.ReturnCode, message.ReturnMessage);
                StopClient();
                Stopped?.Invoke(this, new StoppedEventArgs(StoppedReason.ServerError));
                return;
            }

            // If we get a reply to OPTIONS then start the Keepalive Timer and send DESCRIBE
            if (message.OriginalRequest is RtspRequestOptions)
            {
                // Check the capabilities returned by OPTIONS
                // The Public: header contains the list of commands the RTSP server supports
                // Eg. DESCRIBE, SETUP, TEARDOWN, PLAY, PAUSE, OPTIONS, ANNOUNCE, RECORD, GET_PARAMETER
                var supportedCommand = RTSPHeaderUtils.ParsePublicHeader(message);
                _serverSupportsGetParameter = supportedCommand.Contains("GET_PARAMETER", StringComparer.OrdinalIgnoreCase);

                if (_keepaliveTimer == null)
                {
                    // Start a Timer to send an Keepalive RTSP command every 20 seconds
                    _keepaliveTimer = new System.Timers.Timer();
                    _keepaliveTimer.Elapsed += SendKeepAlive;
                    _keepaliveTimer.Interval = 20 * 1000;
                    _keepaliveTimer.Enabled = true;

                    // Send DESCRIBE
                    RtspRequest describeMessage = new RtspRequestDescribe
                    {
                        RtspUri = _uri,
                        Headers = { { "Accept", "application/sdp" } },
                    };
                    describeMessage.AddAuthorization(_authentication, _uri, _rtspSocket.NextCommandIndex());
                    SendRequest(_rtspClient, describeMessage);
                }
                else
                {
                    // If the Keepalive Timer was not null, the OPTIONS reply may have come from a Keepalive
                    // So no need to generate a DESCRIBE message
                    // do nothing
                }
            }

            // If we get a reply to DESCRIBE (which was our second command), then process SDP and send the SETUP
            if (message.OriginalRequest is RtspRequestDescribe)
            {
                HandleDescribeResponse(message);
            }

            // If we get a reply to SETUP (which was our third command), then we
            // (i) check if the Interleaved Channel numbers have been modified by the camera (eg Panasonic cameras)
            // (ii) check if we have any more SETUP commands to send out (eg if we are doing SETUP for Video and Audio)
            // (iii) send a PLAY command if all the SETUP command have been sent
            if (message.OriginalRequest is RtspRequestSetup)
            {
                _logger.LogDebug("Got reply from Setup. Session is {session}", message.Session);

                _session = message.Session ?? ""; // Session value used with Play, Pause, Teardown and and additional Setups
                if (_keepaliveTimer != null && message.Timeout > 0 && message.Timeout > _keepaliveTimer.Interval / 1000)
                {
                    _keepaliveTimer.Interval = message.Timeout * 1000 / 2;
                }

                // Which track this reply is about, found by the URL it was set up with. It used to be
                // a choice between the video one and the audio one, which is a stream with one of
                // each and nothing else.
                ClientTrack setupTrack = null;

                foreach (ClientTrack candidate in Tracks)
                {
                    if (message.OriginalRequest.RtspUri == candidate.ControlUri)
                    {
                        setupTrack = candidate;
                        break;
                    }
                }

                if (setupTrack == null)
                {
                    _logger.LogWarning("Ignoring a SETUP reply for {uri}, which is not a track we asked for",
                        message.OriginalRequest.RtspUri);
                }

                // Check the Transport header
                var transportString = message.Headers[RtspHeaderNames.Transport];
                if (transportString != null)
                {
                    RtspTransport transport = RtspTransport.Parse(transportString);

                    // Check if Transport header includes Multicast
                    if (transport.IsMulticast)
                    {
                        string multicastAddress = transport.Destination;
                        var videoDataChannel = transport.Port?.First;
                        var videoRtcpChannel = transport.Port?.Second;

                        if (!string.IsNullOrEmpty(multicastAddress)
                            && videoDataChannel.HasValue
                            && videoRtcpChannel.HasValue
                            && setupTrack != null)
                        {
                            // Create the Pair of UDP Sockets in Multicast mode
                            setupTrack.Transport = new MulticastUDPSocket(
                                multicastAddress, videoDataChannel.Value,
                                multicastAddress, videoRtcpChannel.Value);
                        }
                    }

                    // check if the requested Interleaved channels have been modified by the camera
                    // in the SETUP Reply (Panasonic have a camera that does this)
                    if (transport.LowerTransport == RtspTransport.LowerTransportType.TCP
                        && setupTrack?.Transport is RtpTcpTransport tcpTransport)
                    {
                        tcpTransport.DataChannel = transport.Interleaved?.First ?? tcpTransport.DataChannel;
                        tcpTransport.ControlChannel = transport.Interleaved?.Second ?? tcpTransport.ControlChannel;
                    }

                    if (setupTrack?.Transport != null)
                    {
                        // Kept on the track so the same delegate can be taken off again when the
                        // session ends.
                        ClientTrack bound = setupTrack;

                        bound.OnData = (s2, e2) => RtpDataReceived(bound, e2);
                        bound.OnControl = (s2, e2) => RtcpControlDataReceived(bound, s2, e2);

                        bound.Transport.DataReceived += bound.OnData;
                        bound.Transport.ControlReceived += bound.OnControl;
                        bound.Transport.Start();
                    }
                }

                // Check if we have another SETUP command to send, then remove it from the list
                RtspRequestSetup nextSetup = null;
                lock (_setupMessagesLock)
                {
                    if (_setupMessages.Count > 0)
                    {
                        nextSetup = _setupMessages.Dequeue();
                    }
                }

                if (nextSetup != null)
                {
                    // send the next SETUP message, after adding in the 'session'
                    nextSetup.Session = _session;
                    SendRequest(_rtspClient, nextSetup);
                }
                else
                {
                    // use the event for setup completed, so the main program can call the Play command with or without the playback request.
                    SetupMessageCompleted?.Invoke(this, EventArgs.Empty);

                    if (AutoPlay)
                    {
                        Play();
                    }
                }
            }

            // If we get a reply to PLAY (which was our fourth command), then we should have video being received
            if (message.OriginalRequest is RtspRequestPlay)
            {
                _logger.LogDebug("Got reply from Play {command} ", message.Command);
            }
        }

        private void HandleDescribeResponse(RtspResponse message)
        {
            if (message.Data.IsEmpty)
            {
                _logger.LogWarning("Invalid SDP");
                return;
            }

            // Examine the SDP
            string sdpText = Encoding.UTF8.GetString(message.Data.Span.ToArray());

            // Redacted, because an SDP describing a protected stream carries the SRTP master key in
            // its crypto attribute - so logging it verbatim wrote the key that protects the media
            // into the log, where it long outlives the session and is readable by anyone who can
            // read the log. The samples run at Debug.
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("SDP:\n{sdp}", RedactKeys(sdpText));
            }

            SdpFile sdpData;
            using(var ms = new MemoryStream(message.Data.Span.ToArray()))
            using (StreamReader sdpStream = new StreamReader(ms))
            {
                sdpData = SdpFile.ReadLoose(sdpStream);
            }

            // For old sony cameras, we need to use the control uri from the sdp
            var customControlUri = sdpData.Attributs.FirstOrDefault(x => x.Key == "control");
            if (customControlUri != null && !string.Equals(customControlUri.Value, "*"))
            {
                var sessionControlUri = new Uri(_uri, customControlUri.Value);

                // the SDP is server supplied, so it must not be able to aim us at a different host
                if (IsSameOrigin(_uri, sessionControlUri))
                {
                    _uri = sessionControlUri;
                }
                else
                {
                    _logger.LogWarning("Ignoring the session control URI {controlUri} from the SDP, it points away from {uri}", sessionControlUri, _uri);
                }
            }

            // Process each 'Media' Attribute in the SDP (each sub-stream)
            //  to look for first supported video substream
            {
                foreach (Media media in sdpData.Medias.Where(m => m.MediaType == Media.MediaTypes.video))
                {
                    if (!IsUsablePayloadType(media.PayloadType, "video"))
                    {
                        continue;
                    }

                    // search the attributes for control, rtpmap and fmtp
                    // holds SPS and PPS in base64 (h264 video)
                    if (!CanTakeAnotherTrack("video"))
                    {
                        break;
                    }

                    ClientTrack videoTrack = AddTrack(TrackKind.Video);

                    AttributFmtp fmtp = media.Attributs.FirstOrDefault(x => x.Key == "fmtp") as AttributFmtp;
                    AttributRtpMap rtpmap = media.Attributs.FirstOrDefault(x => x.Key == "rtpmap") as AttributRtpMap;
                    videoTrack.ControlUri = GetControlUri(media);

                    int fmtpPayloadNumber = -1;
                    if (fmtp != null)
                    {
                        fmtpPayloadNumber = fmtp.PayloadNumber;
                    }

                    // Some cameras are a mess with the payload type - an H.265 stream described as H.264 [some
                    // Bosch] - so the codec is taken from the rtpmap for the fmtp's payload type; for a static payload
                    // type with no rtpmap, from RFC 3551. Its depacketizer is the entry in Depacketizers with that name.
                    string payloadName = string.Empty;
                    int clockRate = DEFAULT_VIDEO_CLOCK_RATE;
                    string formatParameters = null;
                    if (rtpmap != null && ((fmtpPayloadNumber > -1 && rtpmap.PayloadNumber == fmtpPayloadNumber) || fmtpPayloadNumber == -1) && rtpmap.EncodingName != null)
                    {
                        payloadName = rtpmap.EncodingName.ToUpperInvariant();
                        clockRate = ClockRateOf(rtpmap, DEFAULT_VIDEO_CLOCK_RATE);
                        // for H.265 and H.266 with a sprop-max-don-diff, each NAL unit's DONL is read
                        formatParameters = fmtp?.FormatParameter;
                    }
                    else if (StaticPayloadTypes.TryGetValue(media.PayloadType, out var known))
                    {
                        payloadName = known.Name;
                        clockRate = known.ClockRate;
                    }
                    videoTrack.PayloadType = media.PayloadType;
                    UseDepacketizer(videoTrack, payloadName, clockRate, 1, formatParameters);

                    IStreamConfigurationData streamConfigurationData = null;

                    try
                    {
                        // Every codec below reports a configuration even without an fmtp: the RFCs
                        // say what to assume for a parameter that is not given, and the parameter
                        // sets, where there are any, can still arrive in the stream itself.
                        if (payloadName == "H264")
                        {
                            var configuration = H264StreamConfigurationData.Parse(fmtp?.FormatParameter);

                            if (fmtp?.FormatParameter != null)
                            {
                                // sprop-parameter-sets holds the SPS and PPS in base64
                                var param = H264Parameters.Parse(fmtp.FormatParameter);
                                var spsPps = param.SpropParameterSets;
                                if (spsPps.Count >= 2)
                                {
                                    configuration.SPS = spsPps[0];
                                    configuration.PPS = spsPps[1];
                                }
                            }

                            streamConfigurationData = configuration;
                        }
                        else if (payloadName == "H265")
                        {
                            var configuration = H265StreamConfigurationData.Parse(fmtp?.FormatParameter);

                            if (fmtp?.FormatParameter != null)
                            {
                                // The RFC makes the VPS, SPS and PPS OPTIONAL so they may not be present, in which case they stay null
                                var param = H265Parameters.Parse(fmtp.FormatParameter);
                                var vpsSpsPps = param.SpropParameterSets;
                                if (vpsSpsPps.Count >= 3)
                                {
                                    configuration.VPS = vpsSpsPps[0];
                                    configuration.SPS = vpsSpsPps[1];
                                    configuration.PPS = vpsSpsPps[2];
                                }
                                else if (vpsSpsPps.Count >= 2)
                                {
                                    // some implementations only send SPS and PPS, e.g. some HikVision cameras
                                    configuration.SPS = vpsSpsPps[0];
                                    configuration.PPS = vpsSpsPps[1];
                                }
                            }

                            streamConfigurationData = configuration;
                        }
                        else if (payloadName == "H266")
                        {
                            var configuration = H266StreamConfigurationData.Parse(fmtp?.FormatParameter);

                            if (fmtp?.FormatParameter != null)
                            {
                                // The RFC makes the DCI, VPS, SPS and PPS OPTIONAL so they may not be present, in which case they stay null
                                var param = H266Parameters.Parse(fmtp.FormatParameter);
                                var vpsSpsPps = param.SpropParameterSets;
                                if (vpsSpsPps.Count >= 5)
                                {
                                    configuration.DCI = vpsSpsPps[0];
                                    configuration.VPS = vpsSpsPps[1];
                                    configuration.SPS = vpsSpsPps[2];
                                    configuration.PPS = vpsSpsPps[3];
                                    configuration.SEI = vpsSpsPps[4];
                                }
                            }

                            streamConfigurationData = configuration;
                        }
                        else if (payloadName == "AV1")
                        {
                            streamConfigurationData = AV1StreamConfigurationData.Parse(fmtp?.FormatParameter);
                        }
                        else if (payloadName == "VP8")
                        {
                            streamConfigurationData = VP8StreamConfigurationData.Parse(fmtp?.FormatParameter);
                        }
                        else if (payloadName == "VP9")
                        {
                            streamConfigurationData = VP9StreamConfigurationData.Parse(fmtp?.FormatParameter);
                        }

                        }
                        catch (Exception ex)
                        {
                            // A stream whose fmtp is missing altogether plays perfectly well, because the
                            // parameter sets arrive in the stream itself - so one that is present and
                            // malformed has no business being worse than that. It used to take the whole
                            // session down as a bare protocol error, naming nothing.
                            _logger.LogWarning(ex,
                                "Ignoring the format parameters of the video stream, they could not be read: {formatParameter}",
                                fmtp?.FormatParameter);

                            // Only the fmtp as it was written: the codec's own configuration would claim
                            // defaults for what the SDP did give.
                            streamConfigurationData = fmtp?.FormatParameter != null
                                ? new UnparsedStreamConfigurationData(fmtp.FormatParameter)
                                : null;
                        }

                    // Kept because a sender report is useless without it: it says when a given RTP
                    // timestamp happened, and turning the gap to another timestamp into a span of
                    // time needs to know how fast this stream's clock runs.
                    videoTrack.Rtcp.ClockRate = ClockRateOf(rtpmap, DEFAULT_VIDEO_CLOCK_RATE);

                    // Send the SETUP RTSP command if we have a matching Payload Decoder
                    if (videoTrack.Depacketizer == null)
                    {
                        // Nothing here can read it, so it is not a track this client has - it is not
                        // offered, and it does not count against the tracks that were.
                        DropTrack(videoTrack);
                        continue;
                    }

                    {
                        // Whether this client wants the track at all. Asked here rather than
                        // earlier because this is the first point at which the codec is known, and
                        // before anything is bound for it: a track passed over costs no transport,
                        // no SETUP, and nothing on the wire.
                        if (!IsWanted(videoTrack, payloadName, media.PayloadType, SectionIndexOf(sdpData, media)))
                        {
                            DropTrack(videoTrack);
                            continue;
                        }

                        // Made here rather than when the track was, because this is the first point at
                        // which the track is known to be one this client can play. Built up front, a
                        // description offering many sections of a codec nothing here reads bound a pair
                        // of UDP ports for every one of them - and never gave them back until the
                        // session ended.
                        videoTrack.Transport = videoTrack.Transport ?? CreateTransport();

                        RtspTransport transport = CalculateTransport(videoTrack.Transport);

                        // Generate SETUP messages
                        if (transport != null)
                        {
                            RtspRequestSetup setupMessage = new RtspRequestSetup()
                            {
                                RtspUri = videoTrack.ControlUri
                            };
                            setupMessage.AddTransport(transport);
                            setupMessage.AddAuthorization(_authentication, _uri, _rtspSocket.NextCommandIndex());
                            if (_playbackSession) { setupMessage.AddRequireOnvifRequest(); }

                            // Add SETUP message to list of messages to send
                            lock (_setupMessagesLock)
                            {
                                _setupMessages.Enqueue(setupMessage);
                            }

                            videoTrack.Context = PrepareSrtpContext(media);
                            if (!HasTheKeyItNeeds(media, videoTrack.Context, "video"))
                            {
                                return;
                            }

                            videoTrack.Codec = payloadName;
                            videoTrack.Configuration = streamConfigurationData;

                            NewTrack?.Invoke(this, new NewTrackEventArgs(videoTrack.Index, TrackKind.Video,
                                media.PayloadType, payloadName, streamConfigurationData, videoTrack.Rtcp.ClockRate));
                        }

                    }
                }
            }

            {
                foreach (Media media in sdpData.Medias.Where(m => m.MediaType == Media.MediaTypes.audio))
                {
                    if (!IsUsablePayloadType(media.PayloadType, "audio"))
                    {
                        continue;
                    }

                    // search the attributes for control, rtpmap and fmtp
                    if (!CanTakeAnotherTrack("audio"))
                    {
                        break;
                    }

                    ClientTrack audioTrack = AddTrack(TrackKind.Audio);

                    AttributFmtp fmtp = media.Attributs.FirstOrDefault(x => x.Key == "fmtp") as AttributFmtp;
                    AttributRtpMap rtpmap = media.Attributs.FirstOrDefault(x => x.Key == "rtpmap") as AttributRtpMap;

                    audioTrack.ControlUri = GetControlUri(media);
                    audioTrack.PayloadType = media.PayloadType;
                    audioTrack.Rtcp.ClockRate = ClockRateOf(rtpmap, DEFAULT_AUDIO_CLOCK_RATE);

                    IStreamConfigurationData streamConfigurationData = null;

                    // A static payload type's codec comes from RFC 3551, whatever an rtpmap says; a dynamic
                    // one's comes from the rtpmap. Its depacketizer is the entry in Depacketizers with that name.
                    int clockRate = audioTrack.Rtcp.ClockRate;
                    int channels = 1;
                    if (media.PayloadType < 96)
                    {
                        if (StaticPayloadTypes.TryGetValue(media.PayloadType, out var known))
                        {
                            audioTrack.Codec = known.Name;
                            // G.722 has a clock rate of 8000 even though it samples at 16 kHz (RFC 3551 4.5.2)
                            clockRate = audioTrack.Rtcp.ClockRate = known.ClockRate;
                            channels = known.Channels;
                        }
                        else
                        {
                            audioTrack.Codec = "";
                        }
                    }
                    else
                    {
                        audioTrack.Codec = rtpmap?.EncodingName?.ToUpperInvariant() ?? string.Empty;
                        channels = int.TryParse(rtpmap?.EncodingParameters, out int count) && count > 0 ? count : 1;
                    }

                    if (audioTrack.Codec == "MPEG4-GENERIC")
                    {
                        // AAC with AU headers in either of these modes; any other mode gets no depacketizer
                        // Example fmtp is "96 profile-level-id=1;mode=AAC-hbr;sizelength=13;indexlength=3;indexdeltalength=3;config=1490"
                        string mode = fmtp?["mode"]?.ToLowerInvariant();
                        if (mode == "aac-hbr" || mode == "aac-lbr")
                            UseDepacketizer(audioTrack, audioTrack.Codec, clockRate, channels, fmtp.FormatParameter);
                        else
                            UseDepacketizer(audioTrack, "", 0, 1, null);
                    }
                    else
                    {
                        UseDepacketizer(audioTrack, audioTrack.Codec, clockRate, channels, fmtp?.FormatParameter);
                    }

                    if (audioTrack.Codec == "OPUS" && audioTrack.Depacketizer != null)
                    {
                        try
                        {
                            // Even without an fmtp: whether it is stereo has a default too.
                            streamConfigurationData = OpusStreamConfigurationData.Parse(fmtp?.FormatParameter);
                        }
                        catch (FormatException ex)
                        {
                            // As for the video: a malformed fmtp is no reason not to play the stream.
                            _logger.LogWarning(ex,
                                "Ignoring the format parameters of the audio stream, they could not be read: {formatParameter}",
                                fmtp?.FormatParameter);
                            streamConfigurationData = new UnparsedStreamConfigurationData(fmtp?.FormatParameter);
                        }
                    }
                    else if (audioTrack.Codec.StartsWith("AAL2-G726-", StringComparison.Ordinal) && audioTrack.Depacketizer != null)
                    {
                        // G.726 ADPCM with its codewords packed from each octet's most significant bit (ITU-T
                        // I.366.2): repacked the way G726-* packs them and reported as G726-*, so that a caller
                        // reads the same layout whichever one the server sends.
                        audioTrack.Codec = audioTrack.Codec.Substring("AAL2-".Length);
                    }
                    else if (audioTrack.Codec == "MPEG4-GENERIC" && audioTrack.Depacketizer != null)
                    {
                        audioTrack.Codec = "AAC";
                        // The config gives the index, and the frequency itself only when the index is 15: for
                        // other indices it is derived here rather than handing callers a meaningless value.
                        var config = ReadAudioSpecificConfig(fmtp?["config"]);
                        int samplingFrequency = config.SamplingFrequency > 0
                            ? config.SamplingFrequency
                            : AACStreamConfigurationData.GetSamplingFrequency(config.FrequencyIndex);

                        streamConfigurationData = new AACStreamConfigurationData()
                        {
                            Fmtp = fmtp?.FormatParameter,
                            ObjectType = config.ObjectType,
                            FrequencyIndex = config.FrequencyIndex,
                            SamplingFrequency = samplingFrequency,
                            ChannelConfiguration = config.ChannelConfiguration
                        };
                    }

                    // Send the SETUP RTSP command if we have a matching Payload Decoder
                    if (audioTrack.Depacketizer == null)
                    {
                        // Nothing here can read it, so it is not a track this client has - it is not
                        // offered, and it does not count against the tracks that were.
                        DropTrack(audioTrack);
                        continue;
                    }

                    {
                        // Whether this client wants the track at all. Asked here rather than
                        // earlier because this is the first point at which the codec is known, and
                        // before anything is bound for it: a track passed over costs no transport,
                        // no SETUP, and nothing on the wire.
                        if (!IsWanted(audioTrack, audioTrack.Codec, media.PayloadType, SectionIndexOf(sdpData, media)))
                        {
                            DropTrack(audioTrack);
                            continue;
                        }

                        // Made here rather than when the track was, because this is the first point at
                        // which the track is known to be one this client can play. Built up front, a
                        // description offering many sections of a codec nothing here reads bound a pair
                        // of UDP ports for every one of them - and never gave them back until the
                        // session ended.
                        audioTrack.Transport = audioTrack.Transport ?? CreateTransport();

                        RtspTransport transport = CalculateTransport(audioTrack.Transport);

                        // Generate SETUP messages
                        if (transport != null)
                        {
                            RtspRequestSetup setupMessage = new RtspRequestSetup()
                            {
                                RtspUri = audioTrack.ControlUri,
                            };
                            setupMessage.AddTransport(transport);
                            setupMessage.AddAuthorization(_authentication, _uri, _rtspSocket.NextCommandIndex());
                            if (_playbackSession)
                            {
                                setupMessage.AddRequireOnvifRequest();
                                setupMessage.AddRateControlOnvifRequest(false);
                            }
                            // Add SETUP message to list of messages to send
                            lock (_setupMessagesLock)
                            {
                                _setupMessages.Enqueue(setupMessage);
                            }

                            audioTrack.Context = PrepareSrtpContext(media);
                            if (!HasTheKeyItNeeds(media, audioTrack.Context, "audio"))
                            {
                                return;
                            }


                            audioTrack.Configuration = streamConfigurationData;

                            NewTrack?.Invoke(this, new NewTrackEventArgs(audioTrack.Index, TrackKind.Audio,
                                media.PayloadType, audioTrack.Codec, streamConfigurationData, audioTrack.Rtcp.ClockRate));
                        }

                    }
                }
            }

            // Everything that is neither sound nor pictures: metadata, and anything else a stream
            // chooses to describe as an application section. Offered like any other track, where it
            // used to be reachable only by turning every extra track of every kind on at once.
            {
                foreach (Media media in sdpData.Medias.Where(m => m.MediaType == Media.MediaTypes.application))
                {
                    if (!IsUsablePayloadType(media.PayloadType, "application"))
                    {
                        continue;
                    }

                    if (!CanTakeAnotherTrack("application"))
                    {
                        break;
                    }

                    ClientTrack track = AddTrack(TrackKind.Application);
                    track.ControlUri = GetControlUri(media);
                    track.PayloadType = media.PayloadType;

                    AttributRtpMap rtpmap = media.Attributs.FirstOrDefault(x => x.Key == "rtpmap") as AttributRtpMap;
                    track.Codec = rtpmap?.EncodingName ?? "";
                    track.Rtcp.ClockRate = ClockRateOf(rtpmap, DEFAULT_VIDEO_CLOCK_RATE);

                    // Nothing here reads what is inside a document, so the packets are put back
                    // together and handed over as they are. What says where one ends is the marker
                    // bit, since this kind of payload has no framing of its own.
                    // A codec in Depacketizers uses its depacketizer; any other has its packets put back together and
                    // handed over as they are - as ONVIF metadata, framed by the marker bit, as SharpRTP frames them.
                    if (track.Codec.Length > 0 && Depacketizers.ContainsKey(track.Codec))
                        UseDepacketizer(track, track.Codec.ToUpperInvariant(), track.Rtcp.ClockRate, 1, (media.Attributs.FirstOrDefault(x => x.Key == "fmtp") as AttributFmtp)?.FormatParameter);
                    else
                        UseDepacketizer(track, "vnd.onvif.metadata", track.Rtcp.ClockRate, 1, null);

                    // Whether this client wants the track at all, before anything is bound for it.
                    if (!IsWanted(track, track.Codec, media.PayloadType, SectionIndexOf(sdpData, media)))
                    {
                        DropTrack(track);
                        continue;
                    }

                    // Made here rather than when the track was, because this is the first point at
                    // which the track is known to be one this client can play. Built up front, a
                    // description offering many sections of a codec nothing here reads bound a pair
                    // of UDP ports for every one of them - and never gave them back until the
                    // session ended.
                    track.Transport = track.Transport ?? CreateTransport();

                    RtspTransport transport = CalculateTransport(track.Transport);

                    if (transport == null)
                    {
                        continue;
                    }

                    var setupMessage = new RtspRequestSetup { RtspUri = track.ControlUri };
                    setupMessage.AddTransport(transport);
                    setupMessage.AddAuthorization(_authentication, _uri, _rtspSocket.NextCommandIndex());
                    if (_playbackSession) { setupMessage.AddRequireOnvifRequest(); }

                    lock (_setupMessagesLock)
                    {
                        _setupMessages.Enqueue(setupMessage);
                    }

                    track.Context = PrepareSrtpContext(media);
                    if (!HasTheKeyItNeeds(media, track.Context, "application"))
                    {
                        return;
                    }

                    NewTrack?.Invoke(this, new NewTrackEventArgs(track.Index, TrackKind.Application,
                        media.PayloadType, track.Codec, null, track.Rtcp.ClockRate));
                }
            }

            RtspRequestSetup firstSetup = null;
            lock (_setupMessagesLock)
            {
                if (_setupMessages.Count > 0)
                {
                    firstSetup = _setupMessages.Dequeue();
                }
            }

            if (firstSetup == null)
            {
                // The SDP described nothing we can play, so there is no session to set up.
                _logger.LogError("Unable to set up a media stream, the SDP has no supported media");
                TeardownClient();
                Stopped?.Invoke(this, new StoppedEventArgs(StoppedReason.UnsupportedMedia));
                return;
            }

            // Send the FIRST SETUP message and remove it from the list of Setup Messages
            SendRequest(_rtspClient, firstSetup);
        }

        /// <summary>
        /// An SDP with the key material in its crypto attributes taken out, for logging.
        /// </summary>
        /// <remarks>
        /// RFC 4568 puts the SRTP master key and salt in "a=crypto" as "inline:" followed by base64.
        /// Everything else in the line - the tag, the suite, the lifetime, the MKI - says what is
        /// being done rather than with what, and is worth keeping in a log.
        /// </remarks>
        internal static string RedactKeys(string sdp)
        {
            if (string.IsNullOrEmpty(sdp) || sdp.IndexOf("inline:", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return sdp;
            }

            // Up to the next character that ends the key: a separator within the parameter, or
            // whitespace ending it. The rest of the line is left as it is.
            return System.Text.RegularExpressions.Regex.Replace(
                sdp,
                "inline:[^|;\\s]+",
                "inline:<redacted>",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        /// <summary>
        /// Whether a media section says its RTP is encrypted.
        /// </summary>
        internal static bool RequiresSrtp(Media media)
        {
            return media?.RtpType != null
                && (media.RtpType.EndsWith("/SAVP") || media.RtpType.EndsWith("/SAVPF"));
        }

        public virtual SrtpSessionContext PrepareSrtpContext(Media media)
        {
            if (RequiresSrtp(media))
            {
                var crypto = media.Attributs.FirstOrDefault(x => x.Key == "crypto");
                if (crypto != null)
                {
                    byte[] MKI = null;
                    byte[] masterKeySalt = null;

                    string[] cryptoParts = crypto.Value.Split(' ');
                    if (cryptoParts.Length == 3)
                    {
                        string cryptoSuite = cryptoParts[1];

                        if (cryptoParts[2].StartsWith("inline:"))
                        {
                            string[] inlineParts = cryptoParts[2].Substring(7).Split('|');

                            // the SDP comes from the server, so it cannot be assumed to be well formed
                            try
                            {
                                masterKeySalt = Convert.FromBase64String(inlineParts[0]);
                            }
                            catch (FormatException ex)
                            {
                                _logger.LogError(ex, "Invalid base64 master key/salt in the SDP crypto attribute");
                                return null;
                            }

                            if (inlineParts.Length > 1)
                            {
                                if (inlineParts.Length > 2)
                                {
                                    string lifetime = inlineParts[1];
                                    MKI = ParseMKI(inlineParts[2]);
                                }
                                else if (inlineParts[1].Contains(':'))
                                {
                                    MKI = ParseMKI(inlineParts[1]);
                                }
                            }

                            try
                            {
                                SrtpKeys keys = SrtpProtocol.CreateMasterKeys(cryptoSuite, MKI, masterKeySalt);
                                return SrtpProtocol.CreateSrtpSessionContext(keys);
                            }
                            catch (Exception ex)
                            {
                                // A key of the wrong length, or a suite we do not implement. Both used
                                // to travel up to the catch-all and reach the caller as a bare protocol
                                // error, with nothing pointing at the crypto attribute that caused it.
                                _logger.LogError(ex,
                                    "Cannot use the SDP crypto attribute: suite {cryptoSuite}, {keyLength} byte key",
                                    cryptoSuite, masterKeySalt.Length);
                                return null;
                            }
                        }
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// Largest MKI we are prepared to accept from an SDP, in bytes. RFC 4568 puts the limit at 128.
        /// </summary>
        private const int MAX_MKI_LENGTH = 128;

        /// <summary>
        /// Checks that a stream describing itself as encrypted came with a key we can use, and stops
        /// the client if it did not.
        /// </summary>
        /// <remarks>
        /// Without this the context stays null, and a null context means the receive path never
        /// attempts to decrypt - so the client played a stream that was supposed to be encrypted as
        /// though it were plain RTP, and said nothing. Anyone able to alter the SDP could arrange
        /// that by deleting one line of it.
        /// </remarks>
        private bool HasTheKeyItNeeds(Media media, SrtpSessionContext context, string what)
        {
            if (!RequiresSrtp(media) || context != null)
            {
                return true;
            }

            _logger.LogError(
                "The {what} stream is {rtpType} but the SDP gave no usable key for it, so it will not be played",
                what, media.RtpType);

            StopClient();
            Stopped?.Invoke(this, new StoppedEventArgs(StoppedReason.EncryptionUnavailable));
            return false;
        }

        /// <summary>
        /// The clock rate of a stream whose rtpmap did not give one. 90 kHz is what every video
        /// payload RFC 3551 defines uses.
        /// </summary>
        private const int DEFAULT_VIDEO_CLOCK_RATE = 90000;

        /// <summary>
        /// The clock rate of an audio stream whose rtpmap did not give one. Only the static payload
        /// types come without an rtpmap, and those are all 8 kHz.
        /// </summary>
        private const int DEFAULT_AUDIO_CLOCK_RATE = 8000;

        /// <summary>
        /// The clock rate an rtpmap declares, falling back to the one the payload type implies.
        /// </summary>
        private int ClockRateOf(AttributRtpMap rtpmap, int fallback)
        {
            if (rtpmap?.ClockRate != null && int.TryParse(rtpmap.ClockRate, out int clockRate) && clockRate > 0)
            {
                return clockRate;
            }

            _logger.LogDebug("No usable clock rate in the rtpmap, assuming {fallback}", fallback);
            return fallback;
        }

        /// <summary>
        /// Whether a payload number from the SDP is one that can ever turn up in an RTP packet.
        /// </summary>
        /// <remarks>
        /// The field in an RTP header is seven bits wide, so anything above 127 can be advertised but
        /// never received. Taken at face value it produced a session that set up, played, reported
        /// nothing, and quietly discarded every packet that arrived for not matching.
        /// </remarks>
        private bool IsUsablePayloadType(int payloadType, string what)
        {
            const int maxPayloadType = 127;

            if (payloadType >= 0 && payloadType <= maxPayloadType)
            {
                return true;
            }

            _logger.LogWarning(
                "Ignoring the {what} stream, its payload type {payloadType} is outside the 0 to {maxPayloadType} an RTP packet can carry",
                what, payloadType, maxPayloadType);
            return false;
        }

        /// <summary>
        /// Parses the "&lt;mki&gt;:&lt;length&gt;" part of an SDP crypto attribute.
        /// The value comes straight from the server, so every field is validated before it is used.
        /// </summary>
        internal byte[] ParseMKI(string sdpMki)
        {
            string[] mkiParts = sdpMki.Split(':');
            if (mkiParts.Length != 2)
            {
                return null;
            }

            if (!int.TryParse(mkiParts[0], out int mki) || mki < 0)
            {
                _logger.LogWarning("Ignoring SDP crypto MKI with an invalid value {mki}", mkiParts[0]);
                return null;
            }

            if (!int.TryParse(mkiParts[1], out int mkiLength) || mkiLength <= 0 || mkiLength > MAX_MKI_LENGTH)
            {
                _logger.LogWarning("Ignoring SDP crypto MKI with an invalid length {mkiLength}", mkiParts[1]);
                return null;
            }

            byte[] mkiValue = new BigInteger(mki).ToByteArray();
            if (mkiValue.Length > mkiLength)
            {
                _logger.LogWarning("Ignoring SDP crypto MKI {mki} which does not fit into the declared length {mkiLength}", mki, mkiLength);
                return null;
            }

            byte[] MKI = new byte[mkiLength];
            Buffer.BlockCopy(mkiValue, 0, MKI, 0, mkiValue.Length);
            return MKI;
        }

        private Uri GetControlUri(Media media)
        {
            Uri controlUri = null;
            var attrib = media.Attributs.FirstOrDefault(a => a.Key == "control");
            if (attrib != null)
            {
                string sdpControl = attrib.Value;

                if (sdpControl.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase) ||
                    sdpControl.StartsWith("rtsps://", StringComparison.OrdinalIgnoreCase) ||
                    sdpControl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    sdpControl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    )
                {
                    // the "track" or "stream id"
                    string control = sdpControl; //absolute path
                    controlUri = new Uri(control);
                }
                else
                {
                    // add trailing / if necessary
                    var baseUriWithTrailingSlash = _uri.ToString().EndsWith("/") ? _uri : new Uri($"{_uri}/");
                    // relative path
                    controlUri = new Uri(baseUriWithTrailingSlash, sdpControl);
                }
            }

            if (controlUri != null && !IsSameOrigin(_uri, controlUri))
            {
                _logger.LogWarning("Ignoring the control URI {controlUri} from the SDP, it points away from {uri}", controlUri, _uri);
                return null;
            }

            return controlUri;
        }

        /// <summary>
        /// Checks that a URI taken from the SDP still points at the server we connected to.
        /// </summary>
        /// <remarks>
        /// The SDP is supplied by the server, and the URIs in it are used to build authenticated
        /// requests. An absolute URI naming a different host would send the digest response - computed
        /// over that URI - somewhere we never meant to talk to.
        /// </remarks>
        internal static bool IsSameOrigin(Uri expected, Uri actual)
        {
            if (expected == null || actual == null)
            {
                return false;
            }

            return string.Equals(expected.Scheme, actual.Scheme, StringComparison.OrdinalIgnoreCase)
                && string.Equals(expected.Host, actual.Host, StringComparison.OrdinalIgnoreCase)
                && expected.Port == actual.Port;
        }

        private RtspTransport CalculateTransport(IRtpTransport transport)
        {
            switch(_rtpTransport)
            {
                // Server interleaves the RTP packets over the RTSP connection
                // Example for TCP mode (RTP over RTSP)   Transport: RTP/AVP/TCP;interleaved=0-1
                case RTPTransport.TCP:
                    return new RtspTransport()
                    {
                        LowerTransport = RtspTransport.LowerTransportType.TCP,
                        // Eg Channel 0 for RTP video data. Channel 1 for RTCP status reports
                        Interleaved = (transport as RtpTcpTransport)?.Channels ?? throw new InvalidOperationException("TCP transport asked and no tcp channel allocated"),
                    };
                case RTPTransport.UDP:
                    return new RtspTransport()
                    {
                        LowerTransport = RtspTransport.LowerTransportType.UDP,
                        IsMulticast = false,
                        ClientPort = (transport as UDPSocket)?.Ports ?? throw new InvalidOperationException("UDP transport asked and no udp port allocated"),
                    };
                // Server sends the RTP packets to a Pair of UDP ports (one for data, one for rtcp control messages)
                // using Multicast Address and Ports that are in the reply to the SETUP message
                // Example for MULTICAST mode     Transport: RTP/AVP;multicast
                case RTPTransport.MULTICAST:
                    return new RtspTransport()
                    {
                        LowerTransport = RtspTransport.LowerTransportType.UDP,
                        IsMulticast = true,
                        ClientPort = new PortCouple(5000, 5001)
                    };
                default:
                    return null;
            }
        }

        /// <summary>
        /// A keepalive for the session: GET_PARAMETER, or OPTIONS where the server has not offered it.
        /// </summary>
        private RtspRequest NewKeepAlive(Uri uri)
        {
            if (_serverSupportsGetParameter)
            {
                return new RtspRequestGetParameter
                {
                    RtspUri = uri,
                    Session = _session
                };
            }

            return new RtspRequestOptions
            {
                RtspUri = uri,
                Session = _session
            };
        }

        private void SendKeepAlive(object sender, System.Timers.ElapsedEventArgs e)
        {
            // Send Keepalive message
            // The ONVIF Standard uses SET_PARAMETER as "an optional method to keep an RTSP session alive"
            // RFC 2326 (RTSP Standard) says "GET_PARAMETER with no entity body may be used to test client or server liveness("ping")"

            // This code uses GET_PARAMETER (unless OPTIONS report it is not supported, and then it sends OPTIONS as a keepalive)

            try
            {
                // The timer can fire while the session is being torn down, so take one copy of everything
                // this needs and give up quietly if the teardown got there first.
                var rtspSocket = _rtspSocket;
                var rtspClient = _rtspClient;
                var uri = _uri;

                if (rtspSocket == null || rtspClient == null || uri == null)
                {
                    return;
                }

                RtspRequest keepAliveMessage = NewKeepAlive(uri);
                keepAliveMessage.AddAuthorization(_authentication, uri, rtspSocket.NextCommandIndex());
                SendRequest(rtspClient, keepAliveMessage);
            }
            catch (Exception ex)
            {
                // this runs on a timer thread, an escaping exception would take the process down
                _logger.LogWarning(ex, "Failed to send the RTSP keepalive");
            }
        }

        #region Timeouts

        // Connection, response and media timeouts, and noticing the RTSP connection has gone.
        // Every timeout is off by default, which is how the client always behaved: a server that
        // never answered left it waiting for good. When one expires the session is torn down and
        // Stopped says which it was, so the caller can decide whether to reconnect.

        /// <summary>
        /// How long <see cref="Connect(Uri, RTPTransport, System.Net.NetworkCredential, bool, System.Net.Security.RemoteCertificateValidationCallback, bool)"/>
        /// waits for the TCP connection, and for rtsps the TLS handshake as well.
        /// <see cref="Timeout.InfiniteTimeSpan"/> (the default) leaves it to the operating system.
        /// </summary>
        /// <remarks>
        /// Applies to rtsp:// and rtsps://, including the connection auto reconnect makes. RTSP
        /// tunnelled over http(s) connects inside SharpRTSP and is not covered. On expiry
        /// <see cref="Stopped"/> reports <see cref="StoppedReason.ConnectTimeout"/>.
        /// </remarks>
        public TimeSpan ConnectTimeout { get; set; } = Timeout.InfiniteTimeSpan;

        /// <summary>
        /// How long any request - OPTIONS, DESCRIBE, SETUP, PLAY, PAUSE, keepalives - may go
        /// unanswered. <see cref="Timeout.InfiniteTimeSpan"/> (the default) waits for ever.
        /// </summary>
        /// <remarks>
        /// Also used as the socket's send timeout, so a write to a server that stopped reading
        /// cannot block for ever either - for an rtsp:// or rtsps:// connection, but not for RTSP tunnelled
        /// over http(s), whose connections SharpRTSP makes. On expiry <see cref="Stopped"/> reports
        /// <see cref="StoppedReason.ResponseTimeout"/>.
        /// </remarks>
        public TimeSpan ResponseTimeout { get; set; } = Timeout.InfiniteTimeSpan;

        /// <summary>
        /// How long the client may go without an RTP packet while playing.
        /// <see cref="Timeout.InfiniteTimeSpan"/> (the default) waits for ever.
        /// </summary>
        /// <remarks>
        /// Counted from the reply to PLAY and suspended by <see cref="Pause"/>, so a paused
        /// playback session does not time out. On expiry <see cref="Stopped"/> reports
        /// <see cref="StoppedReason.ReceiveTimeout"/>.
        /// </remarks>
        public TimeSpan ReceiveTimeout { get; set; } = Timeout.InfiniteTimeSpan;

        private static readonly TimeSpan WatchdogPeriod = TimeSpan.FromMilliseconds(250);

        // the watched clients and each one's session, all served by one timer: with a timer per client, the 1000
        //  clients of a server with 1000 streams fired together and fought over the timer queue's lock
        private static readonly ConcurrentDictionary<RTSPClient, int> s_watched = new ConcurrentDictionary<RTSPClient, int>();
        // the watched clients, as an array the timer walks: rebuilt when one is added or removed, rather than allocating an
        //  enumerator over the dictionary on every tick, four a second whatever the clients are doing
        private static readonly object s_watchedSync = new object();
        private static RTSPClient[] s_watchedClients = Array.Empty<RTSPClient>();

        private static void Watch(RTSPClient client, int session)
        {
            lock (s_watchedSync)
            {
                bool added = !s_watched.ContainsKey(client);
                s_watched[client] = session;
                if (added)
                    Volatile.Write(ref s_watchedClients, WatchedClients());
            }
        }

        private static void Unwatch(RTSPClient client)
        {
            lock (s_watchedSync)
            {
                if (s_watched.TryRemove(client, out _))
                    Volatile.Write(ref s_watchedClients, WatchedClients());
            }
        }

        private static RTSPClient[] WatchedClients()
        {
            var keys = s_watched.Keys;
            var clients = new RTSPClient[keys.Count];
            keys.CopyTo(clients, 0);
            return clients;
        }
        // while a client's check is queued and has not run yet, no other is queued: when the pool fell behind, every 250 ms
        //  added another check per client, 4000 a second for 1000 clients, and the pool's queue grew without end
        private int _checkQueued;
        private static readonly WaitCallback s_check = client =>
        {
            Volatile.Write(ref ((RTSPClient)client)._checkQueued, 0);
            if (s_watched.TryGetValue((RTSPClient)client, out int session))
                ((RTSPClient)client).Watchdog(session);
        };
        private static readonly Timer s_watchdogs = new Timer(_ =>
        {
            foreach (var client in Volatile.Read(ref s_watchedClients))
            {
                if (Interlocked.Exchange(ref client._checkQueued, 1) == 0)
#if NET
                    ThreadPool.UnsafeQueueUserWorkItem(client._checkItem ??= new CheckItem(client), false);
#else
                    ThreadPool.UnsafeQueueUserWorkItem(s_check, client);
#endif
            }
        }, null, WatchdogPeriod, WatchdogPeriod);
#if NET
        // the client's check is queued as a single work item of its own: with a callback and its state, an item was allocated
        //  for each check, 4000 a second for 1000 clients
        private sealed class CheckItem : IThreadPoolWorkItem
        {
            private readonly RTSPClient _client;
            public CheckItem(RTSPClient client) => _client = client;
            public void Execute() => s_check(_client);
        }
        private CheckItem _checkItem;
#endif

        /// <summary>Requests still waiting for their reply, and when each was sent.</summary>
        /// <remarks>
        /// By reference: SharpRTSP hands back the very instance that was sent as the reply's
        /// OriginalRequest, and a message's own equality is no business of ours.
        /// </remarks>
        private readonly ConcurrentDictionary<RtspRequest, long> _pendingRequests =
            new ConcurrentDictionary<RtspRequest, long>(ReferenceComparer.Instance);

        private long _lastMediaTimestamp;
        private volatile bool _mediaExpected;

        /// <summary>Whether this connection's session got as far as playing, which auto reconnect checks.</summary>
        private volatile bool _played;

        /// <summary>
        /// Set by <see cref="Stop"/> and cleared by Connect: a reconnect started by the watchdog must not
        /// undo a stop the caller asked for while the connection was being torn down or remade.
        /// </summary>
        private volatile bool _stopRequested;

        /// <summary>
        /// The session the watchdog watches: it gets a new number each time the watchdog starts and
        /// again when it stops, so a check from a session that has ended does nothing.
        /// </summary>
        private int _watchdogSession;

        /// <summary>
        /// Taken by a teardown and by the watchdog's check, which may tear down from its timer
        /// thread while <see cref="Stop"/> or the listener does so on theirs: one runs at a time,
        /// and the second finds the tracks' transports already released.
        /// </summary>
        private readonly object _teardownLock = new object();

        private static bool IsSet(TimeSpan timeout) => timeout > TimeSpan.Zero;

        private static TimeSpan Elapsed(long since, long now) =>
            TimeSpan.FromSeconds((double)(now - since) / Stopwatch.Frequency);

        /// <summary>
        /// Makes the RTSP connection, within <see cref="ConnectTimeout"/> when one is set.
        /// </summary>
        /// <param name="connection">
        /// The TCP connection made here, so its handshake timeout can be lifted once the listener
        /// is up; null when SharpRTSP made the connection itself.
        /// </param>
        /// <exception cref="TimeoutException">No connection within <see cref="ConnectTimeout"/>.</exception>
        private IRtspTransport CreateRtspTransport(out TcpClient connection)
        {
            connection = null;

            // RTSP tunnelled over http(s) makes connections of its own, two of them, inside SharpRTSP
            bool overTcp = _uri.Scheme == "rtsp" || _uri.Scheme == "rtsps";
            if (!overTcp)
            {
                return RtspUtils.CreateRtspTransportFromUrl(_uri, _credentials, _userCertificateSelectionCallback);
            }

            TcpClient tcp = ConnectWithin(_uri.Host, _uri.Port, ConnectTimeout);

            // For rtsps the TLS handshake runs synchronously when the listener first asks for the
            // stream, and a synchronous read honours this. Lifted again once the listener is up.
            if (IsSet(ConnectTimeout))
            {
                tcp.ReceiveTimeout = (int)ConnectTimeout.TotalMilliseconds;
            }

            connection = tcp;
            return _uri.Scheme == "rtsps"
                ? new RtspTcpTlsTransport(tcp, _userCertificateSelectionCallback)
                : new RtspTcpTransport(tcp);
        }

        /// <summary>
        /// Makes a TCP connection to a host within a time limit, or taking as long as it needs when
        /// none is set: the name is resolved, then each address is tried in turn - IPv4 and IPv6
        /// alike - with the time remaining, as <c>new TcpClient(host, port)</c> tries them. A
        /// <see cref="TcpClient"/> made without an address family is IPv4 only on .NET Framework,
        /// which the netstandard2.0 and net481 builds run on, so a camera with only an IPv6
        /// address would not be reached there.
        /// </summary>
        /// <exception cref="TimeoutException">No connection within <paramref name="timeout"/>.</exception>
        /// <exception cref="SocketException">The name did not resolve, or every address refused.</exception>
        private static TcpClient ConnectWithin(string host, int port, TimeSpan timeout)
        {
            bool bounded = IsSet(timeout);
            long deadline = bounded ? Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency) : 0;
            TimeSpan Remaining() => bounded ? Elapsed(Stopwatch.GetTimestamp(), deadline) : Timeout.InfiniteTimeSpan;
            bool Expired() => bounded && Remaining() <= TimeSpan.Zero;

            Task<IPAddress[]> resolving = Dns.GetHostAddressesAsync(host);
            if (!WaitFor(resolving, Remaining()))
                throw new TimeoutException($"Could not resolve {host} within {timeout}.");
            IPAddress[] addresses = resolving.GetAwaiter().GetResult();

            Exception refused = null;
            foreach (IPAddress address in addresses)
            {
                TimeSpan remaining = Remaining();
                if (bounded && remaining <= TimeSpan.Zero)
                    break;

                var tcp = new TcpClient(address.AddressFamily);
                try
                {
                    Task connecting = tcp.ConnectAsync(address, port);
                    if (!WaitFor(connecting, remaining))
                    {
                        tcp.Close();
                        break;
                    }

                    connecting.GetAwaiter().GetResult();
                    return tcp;
                }
                catch (SocketException ex)
                {
                    // this address refused, or is unreachable: the next may not be
                    tcp.Close();
                    refused = ex;
                }
            }

            if (Expired() || refused == null)
                throw new TimeoutException($"No connection to {host}:{port} within {timeout}.");
            throw refused;
        }

        /// <summary>
        /// Whether a task completed - successfully or not - within a time limit. One that did not is
        /// left to finish on its own, with its exception observed so it is not reported as unobserved later.
        /// </summary>
        private static bool WaitFor(Task task, TimeSpan timeout)
        {
            try
            {
                if (task.Wait(timeout))
                    return true;
            }
            catch (AggregateException)
            {
                // completed, faulted: the caller gets the exception from the task itself
                return true;
            }

            task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return false;
        }

        /// <summary>
        /// Whether an exception is a socket read or write that ran out of time.
        /// </summary>
        private static bool IsSocketTimeout(Exception ex)
        {
            for (Exception e = ex; e != null; e = e.InnerException)
            {
                if (e is SocketException se && se.SocketErrorCode == SocketError.TimedOut)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Removes the timeouts that were meant only for connecting.
        /// </summary>
        private void AfterConnected(TcpClient connection)
        {
            if (connection == null)
                return;

            connection.ReceiveTimeout = 0;

            if (IsSet(ResponseTimeout))
            {
                connection.SendTimeout = (int)ResponseTimeout.TotalMilliseconds;
            }
        }

        /// <summary>
        /// Sends a request, noting when it went so the watchdog can tell if it is never answered.
        /// </summary>
        private void SendRequest(RtspListener listener, RtspRequest request)
        {
            if (listener == null)
                return;

            if (IsSet(ResponseTimeout))
            {
                _pendingRequests[request] = Stopwatch.GetTimestamp();
            }

            bool sent;
            try
            {
                sent = listener.SendMessage(request);
            }
            catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException || ex is ArgumentException)
            {
                // The connection went as the request was written - SharpRTSP refuses a closed stream
                // with an ArgumentException - or the write ran out of time. The caller should not have
                // to catch this, least of all in Stop(): the request is left pending, for the response
                // timeout or the watchdog's lost-connection check to report.
                _logger.LogWarning(ex, "Could not send {method}", request.RequestTyped);
                return;
            }

            // not sent - the connection is closed, and the listener does not reconnect - so not
            // waiting for a reply either: the closed connection is what the watchdog reports
            if (!sent)
            {
                _pendingRequests.TryRemove(request, out _);
            }
        }

        /// <summary>
        /// A reply arrived: whatever it answers is no longer waiting.
        /// </summary>
        private void ResponseReceived(RtspResponse response)
        {
            if (response.OriginalRequest != null)
            {
                _pendingRequests.TryRemove(response.OriginalRequest, out _);
            }

            if (!response.IsOk)
                return;

            if (response.OriginalRequest is RtspRequestPlay)
            {
                // the media clock starts at the reply, not at the first packet, so a PLAY that is
                // answered but never followed by media still times out
                Interlocked.Exchange(ref _lastMediaTimestamp, Stopwatch.GetTimestamp());
                _mediaExpected = true;
                _played = true;
            }
            else if (response.OriginalRequest is RtspRequestPause)
            {
                _mediaExpected = false;
            }
        }

        private void MediaReceived()
        {
            Interlocked.Exchange(ref _lastMediaTimestamp, Stopwatch.GetTimestamp());
        }

        /// <param name="carryOn">
        /// True for a session carried on over a new connection, which is as far along as it was -
        /// still playing, or still paused - so the time without a connection does not count against its media.
        /// </param>
        private void StartWatchdog(bool carryOn = false)
        {
            lock (_teardownLock)
            {
                _pendingRequests.Clear();
                if (carryOn)
                {
                    Interlocked.Exchange(ref _lastMediaTimestamp, Stopwatch.GetTimestamp());
                }
                else
                {
                    _mediaExpected = false;
                }

                // whether this connection played, which auto reconnect needs before making another:
                // a carried-on session counts once the server says it still has it, so a server that
                // drops every connection before answering is not reconnected to for ever
                _played = false;
                int session = ++_watchdogSession;
                Watch(this, session);
            }
        }

        /// <summary>
        /// Stops the watchdog, and retires its session: a check already running for it finds the
        /// session gone and does nothing. First thing in a teardown, so closing the connection on
        /// purpose is not mistaken for losing it.
        /// </summary>
        private void StopWatchdog()
        {
            lock (_teardownLock)
            {
                _watchdogSession++;
                Unwatch(this);
                _pendingRequests.Clear();
                _resumeProbe = null;
            }
        }

        private void Watchdog(int session)
        {
            // a timer thread: anything escaping here would take the process down
            try
            {
                // Torn down under the lock a teardown takes, and only while the session it watches is
                // the current one: one torn down meanwhile - by Stop(), or by the listener on an error,
                // on threads of their own - is not torn down again, and a check still running from
                // before is not either. The timeouts are checked without it: when nothing has timed
                // out, as on nearly every check, the lock is not taken at all.
                if (Volatile.Read(ref _watchdogSession) != session)
                    return;
                StoppedReason? reason = CheckTimeouts();
                if (reason == null)
                    return;

                bool reconnect, resume;
                lock (_teardownLock)
                {
                    if (_watchdogSession != session)
                        return;

                    // Only a session that got as far as playing: a server that drops the connection
                    // during the handshake would only drop the next one too, for ever.
                    reconnect = reason == StoppedReason.ConnectionLost && _autoReconnect && _played;

                    // Media that did not come over the connection may still be coming: the tracks
                    // are kept, and only the connection is made again
                    resume = reconnect && _rtpTransport != RTPTransport.TCP && !string.IsNullOrEmpty(_session);
                    if (resume)
                    {
                        CloseConnection();
                    }
                    else
                    {
                        TeardownClient();
                    }
                }

                if (resume)
                {
                    Resume();
                    return;
                }

                if (reconnect)
                {
                    ConnectAgain();
                    return;
                }

                Stopped?.Invoke(this, new StoppedEventArgs(reason.Value));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error in the RTSP watchdog");
            }
        }

        /// <summary>
        /// Releases the lost connection and nothing else: the tracks, their transports and the
        /// keepalive timer stay for the session to carry on with.
        /// </summary>
        private void CloseConnection()
        {
            lock (_teardownLock)
            {
                StopWatchdog();

                var rtspClient = _rtspClient;
                if (rtspClient != null)
                {
                    rtspClient.MessageReceived -= RtspMessageReceived;
                    rtspClient.Stop();
                    _rtspClient = null;
                }

                _rtspSocket = null; // closed by rtspClient.Stop()
                _rtspSocketStatus = RtspStatus.WaitingToConnect;

                // the next connection authenticates from scratch, as after StopClient: the probe
                // that asks whether the session survived goes out bare and is answered with a
                // challenge for the new connection
                _authentication = null;
            }
        }

        /// <summary>
        /// Auto reconnect, the first way: a new connection, on which the server is asked whether it
        /// still has the session - RTSP sessions are not bound to a connection, and the media came
        /// over UDP. If the server confirms it, the session carries on as it was; if it refuses, the
        /// session is set up again.
        /// </summary>
        /// <remarks>
        /// Many servers drop the session along with the connection; the answer tells which.
        /// </remarks>
        private void Resume()
        {
            // stopped since the connection was closed: it stays stopped
            if (_stopRequested)
            {
                TeardownClient();
                return;
            }

            _logger.LogInformation("The RTSP connection was lost, connecting again to carry on with session {session}", _session);
            StoppedReason? failed = OpenConnection();
            if (failed != null)
            {
                TeardownClient();
                Stopped?.Invoke(this, new StoppedEventArgs(failed.Value));
                return;
            }

            // stopped while connecting, when there was nothing to stop yet
            if (_stopRequested)
            {
                StopClient();
                return;
            }

            StartWatchdog(carryOn: true);

            var rtspSocket = _rtspSocket;
            var rtspClient = _rtspClient;
            if (rtspSocket == null || rtspClient == null)
                return; // stopped meanwhile

            RtspRequest probe = NewKeepAlive(_uri);
            probe.AddAuthorization(_authentication, _uri, rtspSocket.NextCommandIndex());
            _resumeProbe = probe;
            SendRequest(rtspClient, probe);
        }

        /// <summary>The request asking whether the server still has the session, until it is answered.</summary>
        private volatile RtspRequest _resumeProbe;

        /// <summary>Whether a request is the one asking after the session; if so, it is no longer awaited.</summary>
        private bool TakeResumeProbe(RtspRequest request)
        {
            return request != null && Interlocked.CompareExchange(ref _resumeProbe, null, request) == request;
        }

        /// <summary>The request asking after the session was sent again with credentials: await the new one instead.</summary>
        private void ResendResumeProbe(RtspRequest original, RtspRequest again)
        {
            Interlocked.CompareExchange(ref _resumeProbe, again, original);
        }

        private void ResumeAnswered(RtspResponse response)
        {
            if (response.IsOk)
            {
                _logger.LogInformation("Session {session} carries on over the new connection", _session);
                _played = true;
                return;
            }

            _logger.LogInformation("The server no longer has session {session} ({returnCode} {returnMessage}), setting it up anew",
                _session, response.ReturnCode, response.ReturnMessage);
            TeardownClient();
            ConnectAgain();
        }

        /// <summary>
        /// Auto reconnect, the second way: the session is set up again on a new connection, made the
        /// same way as the first - used when the media came over the connection and was lost with it,
        /// or when the server no longer has the session. It tries once per lost connection; if that
        /// fails, <see cref="Stopped"/> says why, as for any connect.
        /// </summary>
        /// <remarks>
        /// Not SharpRTSP's own reconnect, which remade only the socket - IPv4 only on .NET Framework,
        /// without the timeouts - and went on with the session whatever had become of it.
        /// </remarks>
        private void ConnectAgain()
        {
            // stopped since the connection was torn down: it stays stopped
            if (_stopRequested)
                return;

            _logger.LogInformation("The RTSP connection was lost, connecting again");
            Open(_uri, _rtpTransport, _credentials, _playbackSession, _userCertificateSelectionCallback, _autoReconnect);

            // stopped while connecting, when there was nothing to stop yet
            if (_stopRequested)
            {
                StopClient();
            }
        }

        private StoppedReason? CheckTimeouts()
        {
            IRtspTransport socket = _rtspSocket;
            if (socket == null)
                return null;

            if (!socket.Connected)
            {
                _logger.LogWarning("The RTSP connection was closed");
                return StoppedReason.ConnectionLost;
            }

            long now = Stopwatch.GetTimestamp();

            TimeSpan responseTimeout = ResponseTimeout;
            if (IsSet(responseTimeout))
            {
                foreach (KeyValuePair<RtspRequest, long> pending in _pendingRequests)
                {
                    if (Elapsed(pending.Value, now) > responseTimeout)
                    {
                        _logger.LogWarning("No reply to {method} within {timeout}", pending.Key.RequestTyped, responseTimeout);
                        return StoppedReason.ResponseTimeout;
                    }
                }
            }

            TimeSpan receiveTimeout = ReceiveTimeout;
            if (IsSet(receiveTimeout) && _mediaExpected
                && Elapsed(Interlocked.Read(ref _lastMediaTimestamp), now) > receiveTimeout)
            {
                _logger.LogWarning("No media received within {timeout}", receiveTimeout);
                return StoppedReason.ReceiveTimeout;
            }

            return null;
        }

        private sealed class ReferenceComparer : IEqualityComparer<RtspRequest>
        {
            public static readonly ReferenceComparer Instance = new ReferenceComparer();

            public bool Equals(RtspRequest x, RtspRequest y) => ReferenceEquals(x, y);

            public int GetHashCode(RtspRequest obj) => RuntimeHelpers.GetHashCode(obj);
        }

        #endregion

        #region IDisposable

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposedValue)
            {
                if (disposing)
                {
                    _stopRequested = true;
                    StopClient();
                }

                _disposedValue = true;
            }
        }

        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        #endregion // IDisposable
    }

    public interface IStreamConfigurationData
    {
        /// <summary>
        /// The fmtp's format parameters as the SDP wrote them, without the "a=fmtp:&lt;payload type&gt; "
        /// in front; null where the SDP has no fmtp for the stream.
        /// </summary>
        /// <remarks>
        /// For what the parsed properties do not cover. Where the fmtp could not be read the stream
        /// has an <see cref="UnparsedStreamConfigurationData"/>, which carries this and nothing else.
        /// </remarks>
        string Fmtp { get; }
    }

    public enum StoppedReason
    {
        Unknown,
        ConnectionFailed,
        Unauthorized,
        RtcpBye,
        NotFound,

        /// <summary>
        /// The server rejected a request with an error we cannot recover from.
        /// </summary>
        ServerError,

        /// <summary>
        /// The server's SDP did not describe any media this client can play.
        /// </summary>
        UnsupportedMedia,

        /// <summary>
        /// The RTSP dialog failed unexpectedly. The exception is written to the log.
        /// </summary>
        ProtocolError,

        /// <summary>
        /// The server described the media as encrypted but did not provide a key this client can
        /// use, so it stopped rather than carry on and accept the media unencrypted.
        /// </summary>
        EncryptionUnavailable,

        /// <summary>
        /// No connection within <see cref="RTSPClient.ConnectTimeout"/>.
        /// </summary>
        ConnectTimeout,

        /// <summary>
        /// A request went unanswered for longer than <see cref="RTSPClient.ResponseTimeout"/>.
        /// </summary>
        ResponseTimeout,

        /// <summary>
        /// No media arrived for longer than <see cref="RTSPClient.ReceiveTimeout"/> while playing.
        /// </summary>
        ReceiveTimeout,

        /// <summary>
        /// The server closed the RTSP connection, or it broke.
        /// </summary>
        ConnectionLost,
    }

    public class StoppedEventArgs : EventArgs
    {
        public StoppedEventArgs(StoppedReason reason)
        {
            this.Reason = reason;
        }

        public StoppedReason Reason { get; private set; }
    }

    public class SimpleDataEventArgs : EventArgs
    {
        public SimpleDataEventArgs(IEnumerable<ReadOnlyMemory<byte>> data, DateTime timestamp, uint rtpTimestamp)
            : this(data, timestamp, rtpTimestamp, false)
        {
        }

        public SimpleDataEventArgs(IEnumerable<ReadOnlyMemory<byte>> data, DateTime timestamp, uint rtpTimestamp, bool hasSenderSync)
        {
            Set(data, timestamp, rtpTimestamp, hasSenderSync);
        }

        // owned by the receiving thread and refilled for each frame
        internal SimpleDataEventArgs()
        {
        }

        internal SimpleDataEventArgs Set(IEnumerable<ReadOnlyMemory<byte>> data, DateTime timestamp, uint rtpTimestamp, bool hasSenderSync)
        {
            Data = data;
            Timestamp = timestamp;
            RtpTimestamp = rtpTimestamp;
            HasSenderSync = hasSenderSync;
            return this;
        }

        /// <summary>
        /// Whether <see cref="Timestamp"/> is this frame's time on the sender's clock, and so
        /// comparable with the other stream of the same session.
        /// </summary>
        /// <remarks>
        /// <para>
        /// False until a sender report has arrived for this stream, which is what pairs its RTP
        /// clock with a wall clock. Until then the two streams cannot be lined up at all: each runs
        /// at its own rate from a starting point the sender picked at random, so their RTP
        /// timestamps say nothing about one another. A sender that never reports is never
        /// synchronisable, and this stays false for the life of the session.
        /// </para>
        /// <para>
        /// The sender's clock need not agree with this machine's, or with real time. Both streams
        /// are timed by the one clock at the far end, which is all that lining them up against
        /// each other requires.
        /// </para>
        /// </remarks>
        public bool HasSenderSync { get; private set; }

        public DateTime Timestamp { get; private set; }
        public uint RtpTimestamp { get; private set; }
        public IEnumerable<ReadOnlyMemory<byte>> Data { get; private set; }

        public override string ToString()
        {
            return $"{Timestamp}: Data {Data.Count()}";
        }
    }

    public class RawRtpDataEventArgs : EventArgs
    {
        public ReadOnlyMemory<byte> Data { get; private set; }
        public int CsrcCount { get; private set; }
        public int? ExtensionHeaderId { get; private set; }
        public bool HasPadding { get; private set; }
        public bool IsMarker { get; private set; }
        public bool IsWellFormed { get; private set; }
        public int PayloadSize { get; private set; }
        public int PayloadType { get; private set; }
        public int SequenceNumber { get; private set; }
        public uint Ssrc { get; private set; }
        public uint Timestamp { get; private set; }
        public int Version { get; private set; }
        public int PayloadStart { get; private set; }

        // owned by the receiving thread and refilled for each packet
        internal RawRtpDataEventArgs()
        {
        }

        public RawRtpDataEventArgs(
            ReadOnlyMemory<byte> data,
            int csrcCount,
            int? extensionHeaderId, 
            bool hasPadding, 
            bool isMarker, 
            bool isWellFormed, 
            int payloadSize, 
            int payloadType,
            int sequenceNumber, 
            uint ssrc, 
            uint timestamp,
            int version,
            int payloadStart)
        {
            Set(data, csrcCount, extensionHeaderId, hasPadding, isMarker, isWellFormed, payloadSize, payloadType, sequenceNumber, ssrc, timestamp, version, payloadStart);
        }

        internal RawRtpDataEventArgs Set(ReadOnlyMemory<byte> data, int csrcCount, int? extensionHeaderId, bool hasPadding, bool isMarker, bool isWellFormed,
            int payloadSize, int payloadType, int sequenceNumber, uint ssrc, uint timestamp, int version, int payloadStart)
        {
            Data = data;
            CsrcCount = csrcCount;
            ExtensionHeaderId = extensionHeaderId;
            HasPadding = hasPadding;
            IsMarker = isMarker;
            IsWellFormed = isWellFormed;
            PayloadSize = payloadSize;
            PayloadType = payloadType;
            SequenceNumber = sequenceNumber;
            Ssrc = ssrc;
            Timestamp = timestamp;
            Version = version;
            PayloadStart = payloadStart;
            return this;
        }

        public override string ToString()
        {
            return $"RTP {Timestamp}: Data {Data.Length}";
        }
    }

    public class RawRtcpDataEventArgs : EventArgs
    {
        public RawRtcpDataEventArgs(ReadOnlyMemory<byte> data)
        {
            Data = data;
        }

        // owned by the receiving thread and refilled for each packet
        internal RawRtcpDataEventArgs()
        {
        }

        internal RawRtcpDataEventArgs Set(ReadOnlyMemory<byte> data)
        {
            Data = data;
            return this;
        }

        public ReadOnlyMemory<byte> Data { get; private set; }

        public override string ToString()
        {
            return $"Data {Data.Length}";
        }
    }

    public static class RTSPMessageAuthExtensions
    {
        public static void AddAuthorization(this RtspRequest request, Authentication authentication, Uri uri, uint commandCounter)
        {
            if (authentication == null)
            {
                return;
            }

            string authorization = authentication.GetResponse(commandCounter, uri.AbsoluteUri, request.Request, new byte[0]);

            // remove if already one...
            request.Headers.Remove(RtspHeaderNames.Authorization);
            request.Headers.Add(RtspHeaderNames.Authorization, authorization);
        }
    }

    /// <summary>
    /// Hands out <see cref="ILogger"/>s that write to one <see cref="ILog"/>.
    /// </summary>
    /// <remarks>
    /// What a client builds for itself when it is not given an <see cref="ILoggerFactory"/>. The
    /// logger is looked up per message rather than captured, so <see cref="RTSPClient.Logger"/>
    /// can be assigned after the client exists.
    /// </remarks>
    public class CustomLoggerFactory : ILoggerFactory
    {
        private readonly Func<ILog> _logger;

        /// <summary>
        /// A factory over a logger that may change, which is what a client uses for its own.
        /// </summary>
        public CustomLoggerFactory(Func<ILog> logger)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        /// <summary>
        /// A factory over one fixed logger.
        /// </summary>
        public CustomLoggerFactory(ILog logger)
            : this(() => logger)
        {
        }

        /// <summary>
        /// A factory over a <see cref="DefaultLog"/> of its own.
        /// </summary>
        public CustomLoggerFactory()
            : this(new DefaultLog())
        {
        }

        public void AddProvider(ILoggerProvider provider)
        {  }

        public ILogger CreateLogger(string categoryName)
        {
            return new CustomLogger(_logger);
        }

        public void Dispose()
        {  }
    }

    /// <summary>
    /// Presents an <see cref="ILog"/> as the <see cref="ILogger"/> the client's own code writes to.
    /// </summary>
    /// <remarks>
    /// The client is written against <see cref="ILogger"/> throughout, because its messages are
    /// structured - named values rather than strings already glued together - and that is worth
    /// keeping for a host that has somewhere structured to put them. <see cref="ILog"/> is the
    /// simpler thing a host can implement without taking a dependency on anything, and this is what
    /// joins the two.
    /// <para>
    /// The logger is read through a delegate rather than held, so that assigning
    /// <see cref="RTSPClient.Logger"/> after the client is built takes effect. It used to read a
    /// static class, which is why every client in a process shared one.
    /// </para>
    /// </remarks>
    public class CustomLogger : ILogger
    {
        private readonly Func<ILog> _logger;

        /// <param name="logger">Where to look for the logger each time something is written.</param>
        public CustomLogger(Func<ILog> logger)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        class CustomLoggerScope<TState> : IDisposable
        {
            public CustomLoggerScope(TState state)
            {
                State = state;
            }

            public TState State { get; }
            public void Dispose()
            { }
        }

        public IDisposable BeginScope<TState>(TState state)
        {
            return new CustomLoggerScope<TState>(state);
        }

        /// <summary>
        /// Reports whether anything would actually be written at this level.
        /// </summary>
        /// <remarks>
        /// This gates the per-packet logging on the RTP receive path. Answering "true" unconditionally
        /// made every call site build its message and box its arguments before the sink threw the
        /// result away.
        /// </remarks>
        public bool IsEnabled(LogLevel logLevel)
        {
            ILog logger = _logger();

            if (logger == null)
            {
                return false;
            }

            switch (logLevel)
            {
                case LogLevel.Trace:
                    return logger.IsTraceEnabled;
                case LogLevel.Debug:
                    return logger.IsDebugEnabled;
                case LogLevel.Information:
                    return logger.IsInfoEnabled;
                case LogLevel.Warning:
                    return logger.IsWarningEnabled;
                case LogLevel.Error:
                case LogLevel.Critical:
                    return logger.IsErrorEnabled;
                case LogLevel.None:
                    return false;
                default:
                    return true;
            }
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            ILog logger = _logger();

            if (logger == null || formatter == null)
            {
                return;
            }

            switch (logLevel)
            {
                case LogLevel.Trace:
                    logger.Trace(formatter.Invoke(state, exception), exception);
                    break;

                case LogLevel.Debug:
                    logger.Debug(formatter.Invoke(state, exception), exception);
                    break;

                case LogLevel.Information:
                    logger.Info(formatter.Invoke(state, exception), exception);
                    break;

                case LogLevel.Warning:
                    logger.Warning(formatter.Invoke(state, exception), exception);
                    break;

                case LogLevel.Error:
                case LogLevel.Critical:
                    logger.Error(formatter.Invoke(state, exception), exception);
                    break;

                case LogLevel.None:
                    break;

                default:
                    Debug.WriteLine($"Unknown trace level: {logLevel}");
                    break;
            }
        }
    }

    internal class Utilities
    {
        public static byte[] FromHexString(string hex)
        {
#if !NETCOREAPP
            byte[] raw = new byte[hex.Length / 2];
            for (int i = 0; i < raw.Length; i++)
            {
                raw[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            }
            return raw;
#else
            return Convert.FromHexString(hex);
#endif
        }

        public static string ToHexString(byte[] data)
        {
#if !NETCOREAPP
            string hexString = BitConverter.ToString(data);
            hexString = hexString.Replace("-", "");
            return hexString;
#else
            return Convert.ToHexString(data);
#endif
        }
    }
}
