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

using Microsoft.Extensions.Logging;
using Rtsp;
using Rtsp.Messages;
using SharpRTCP;
using SharpRTP;
using SharpRTSPServer.Logging;
using SharpSRTP.SRTP;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.Contracts;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SharpRTSPServer
{
    /// <summary>
    /// RTSP Server Example (c) Roger Hardiman, 2016, 2018, 2020, modified by Lukas Volf, 2024
    /// Released under the MIT Open Source Licence
    ///
    /// Re-uses some code from the Multiplexer example of SharpRTSP
    ///
    /// Creates a server to listen for RTSP Commands (eg OPTIONS, DESCRIBE, SETUP, PLAY)
    /// Accepts VPS/SPS/PPS/NAL H264/H265 video data and sends out to RTSP clients
    /// </summary>
    /// <remarks>
    /// Stream with ffmpeg: ffmpeg.exe -re -stream_loop -1 -i frag_bunny.mp4 -vcodec copy -an -f rtp rtp://127.0.0.1:11111 -vn -acodec copy -f rtp rtp://127.0.0.1:11113
    /// </remarks>
    public class RTSPServer : IRtpSender, IDisposable
    {
        /// <summary>
        /// Dynamic RTP payload type.
        /// </summary>
        public const int DYNAMIC_PAYLOAD_TYPE = 96;  // Dynamic payload type base

        /// <summary>
        /// SDP lines are CRLF terminated per RFC 4566.
        /// </summary>
        private const string SDP_LINE_ENDING = "\r\n";

        /// <summary>
        /// An RTP/RTCP pair is two consecutive ports, RTP on the first.
        /// </summary>
        private const int PORTS_PER_RTP_PAIR = 2;

        private const int NONCE_BYTES = 16;          // 128 bits of entropy for the digest nonce

        /// <summary>
        /// The realm clients authenticate against.
        /// </summary>
        private const string AUTHENTICATION_REALM = "SharpRTSPServer";
        private const int SESSION_ID_BYTES = 12;     // 96 bits of entropy for the RTSP session ID

        /// <summary>
        /// How often idle connections are swept, in milliseconds.
        /// </summary>
        private const int REAP_INTERVAL = 10_000;

        /// <summary>
        /// How many rotated out nonces are still accepted, beyond the current one.
        /// </summary>
        private const int NONCE_GRACE_COUNT = 1;

        /// <summary>
        /// How many connections may be part way through their handshake at once. Past this the accept
        /// loop waits, so a flood of half open connections cannot use up memory without bound.
        /// </summary>
        private const int MAX_PENDING_HANDSHAKES = 64;

        /// <summary>
        /// How long an RTCP packet waits for its turn on a connection before being given up on.
        /// </summary>
        private static readonly TimeSpan RTCP_SEND_LOCK_TIMEOUT = TimeSpan.FromSeconds(2);

        private const string PUBLIC_HEADER = "Public";

        /// <summary>
        /// The methods this server answers, as reported to a client that asks with OPTIONS.
        /// </summary>
        /// <remarks>
        /// Every one of these is handled; anything not on it is refused with 501. Keep the two in
        /// step - a client is entitled to believe this and to send nothing else.
        /// </remarks>
        public const string SupportedMethods =
            "OPTIONS, DESCRIBE, SETUP, PLAY, PAUSE, GET_PARAMETER, SET_PARAMETER, TEARDOWN";

        /// <summary>
        /// Whether this server implements the method a request asks for.
        /// </summary>
        /// <remarks>
        /// The counterpart of <see cref="SupportedMethods"/>, which is what clients are told. A
        /// method belongs in both or neither.
        /// </remarks>
        private static bool IsImplemented(RtspRequest message)
        {
            switch (message)
            {
                case RtspRequestOptions _:
                case RtspRequestDescribe _:
                case RtspRequestSetup _:
                case RtspRequestPlay _:
                case RtspRequestPause _:
                case RtspRequestGetParameter _:
                case RtspRequestSetParameter _:
                case RtspRequestTeardown _:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// How long closing a connection waits for its writer to leave the transport before giving up
        /// on disposing it. The socket is already closed by then, so a write in progress has failed.
        /// </summary>
        private static readonly TimeSpan CLOSE_WAIT_FOR_WRITER = TimeSpan.FromSeconds(5);

        /// <summary>
        /// How long closing a connection waits for its writer before deciding this is not the
        /// ordinary end of a session and the socket has to be closed to break the write.
        /// </summary>
        private static readonly TimeSpan QUIET_CLOSE_WAIT_FOR_WRITER = TimeSpan.FromMilliseconds(250);

        /// <summary>
        /// How long handing a connection's UDP ports back waits for its writer to be out of them. A
        /// UDP send waits on nothing at the far end, so this only has to cover the send itself.
        /// </summary>
        private static readonly TimeSpan RELEASE_WAIT_FOR_WRITER = TimeSpan.FromSeconds(1);

        /// <summary>
        /// Default value of <see cref="MaxQueuedFramesPerConnection"/>. At twenty five frames a
        /// second this is a couple of seconds of video.
        /// </summary>
        public const int DEFAULT_MAX_QUEUED_FRAMES = 64;

        /// <summary>
        /// Default value of <see cref="MaxQueuedBytesPerConnection"/>.
        /// </summary>
        public const long DEFAULT_MAX_QUEUED_BYTES = 4L * 1024 * 1024;

        /// <summary>
        /// Default value of <see cref="RtcpSenderReportInterval"/>.
        /// </summary>
        public static readonly TimeSpan DEFAULT_RTCP_INTERVAL = TimeSpan.FromSeconds(5);

        /// <summary>
        /// How long the accept loop waits after a failure before trying again.
        /// </summary>
        private static readonly TimeSpan ACCEPT_RETRY_DELAY = TimeSpan.FromMilliseconds(50);

        /// <summary>
        /// Default value of <see cref="HandshakeTimeout"/>.
        /// </summary>
        public static readonly TimeSpan DEFAULT_HANDSHAKE_TIMEOUT = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Default value of <see cref="SessionTimeout"/>: the 60 seconds RFC 2326 12.37 gives a
        /// session whose server names no timeout.
        /// </summary>
        public static readonly TimeSpan DEFAULT_SESSION_TIMEOUT = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Default value of <see cref="NonceLifetime"/>.
        /// </summary>
        /// <remarks>
        /// Zero, meaning the nonce is not rotated. See <see cref="NonceLifetime"/> for why the
        /// hardening is not the default.
        /// </remarks>
        public static readonly TimeSpan DEFAULT_NONCE_LIFETIME = TimeSpan.Zero;

        /// <summary>
        /// Default value of <see cref="MaxConnections"/>.
        /// </summary>
        public const int DEFAULT_MAX_CONNECTIONS = 100;

        /// <summary>
        /// Default value of <see cref="MulticastPortRangeStart"/>.
        /// </summary>
        public const int DEFAULT_MULTICAST_PORT_RANGE_START = 52000;

        /// <summary>
        /// Default value of <see cref="MulticastPortRangeEnd"/>.
        /// </summary>
        public const int DEFAULT_MULTICAST_PORT_RANGE_END = 52500;

        /// <summary>
        /// Default value of <see cref="RtpPortRangeStart"/>.
        /// </summary>
        public const int DEFAULT_RTP_PORT_RANGE_START = 50000;

        /// <summary>
        /// Default value of <see cref="RtpPortRangeEnd"/>.
        /// </summary>
        /// <remarks>
        /// 500 pairs. The range is deliberately below the one SharpRTSPClient allocates from, so a
        /// client and a server sharing a machine do not compete for the same ports.
        /// </remarks>
        public const int DEFAULT_RTP_PORT_RANGE_END = 51000;

        /// <summary>
        /// Session name.
        /// </summary>
        public string SessionName { get; set; } = "SharpRTSP";

        private readonly List<RTSPConnection> _connectionList = new List<RTSPConnection>(); // list of RTSP Listeners

        /// <summary>
        /// The threads that write media to clients, shared by all of them. Made when the server
        /// starts listening, so that the settings governing it can be changed until then.
        /// </summary>
        private RtpWriterPool _writers;
        private readonly IRtspListenSocket _serverListener;
        private readonly TcpListener _tcpListener;
        private readonly RemoteCertificateValidationCallback _userCertificateValidationCallback;
        private readonly bool _handshakeOffTheAcceptLoop;
        private readonly SemaphoreSlim _pendingHandshakes = new SemaphoreSlim(MAX_PENDING_HANDSHAKES, MAX_PENDING_HANDSHAKES);
        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger _logger;

        // Where the next RTP/RTCP pair is looked for, see AllocateUdpPair. Read and advanced from the
        // RTSP receive thread of every connection, so it is guarded.
        private readonly object _rtpPortCursorLock = new object();
        private int _rtpPortCursor = -1;

        private CancellationTokenSource _stopping;
        private bool _disposed;
        private Task _listenThread;
        private Timer _reaperTimer;
        private readonly IUserRepository _users;

        // Newest first. The first is what clients are challenged with; the rest are nonces that have
        // just been rotated out and are still accepted, so that rotating does not fail a request that
        // was already on its way. Replaced wholesale, and read from the RTSP receive threads, which
        // take one copy per message - so a change never leaves a request half checked.
        //
        // Nonces rather than whole challenges, because a challenge is per user now: it is checked by
        // rebuilding the one the client answered from the password of whichever user it named. Empty
        // means the server has no user repository and does not authenticate at all.
        private volatile string[] _nonces = new string[0];
        private RtspAuthenticationScheme _authenticationScheme = RtspAuthenticationScheme.Digest;
        private Timer _nonceTimer;

        /// <summary>
        /// Event raised when an RTSP message is received. Point of extensibility.
        /// </summary>
        public event EventHandler<RtspMessageEventArgs> ReceivedRtspMessage;

        /// <summary>
        /// Where this server says what it is doing and what it could not do.
        /// </summary>
        /// <remarks>
        /// <para>
        /// This server's own, not the process's. It used to be a static class, so two servers in one
        /// program wrote to the same place and switching trace on for a noisy one switched it on for
        /// all of them. Assign <see cref="NullLog.Instance"/> for a server that should say
        /// nothing, or an <see cref="ILog"/> of your own to send it somewhere.
        /// </para>
        /// <para>
        /// Ignored when an <see cref="ILoggerFactory"/> was passed to the constructor: that is the
        /// host saying where its logging goes, and this would be a second answer to the same
        /// question. Can be assigned at any time, including while the server is running.
        /// </para>
        /// </remarks>
        public ILog Logger
        {
            get { return _ownLogger; }
            set
            {
                _ownLogger = value;

                // The tracks report where the server does, and this can be assigned at any time, so
                // the ones already added are brought along rather than left pointing at the old one.
                lock (_connectionList)
                {
                    foreach (RTSPStreamSource streamSource in StreamSources)
                    {
                        foreach (ITrack track in streamSource.Tracks)
                        {
                            if (track is TrackBase known)
                            {
                                known.Logger = value;
                            }
                        }
                    }
                }
            }
        }

        private ILog _ownLogger = new DefaultLog();

        /// <summary>
        /// Raised once a request has authenticated, to ask whether that client may have the stream
        /// it is asking for.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Authentication says who a client is and nothing about what it is entitled to. Without a
        /// handler here the two are the same thing: any client that knows the password reaches every
        /// stream the server offers, which is what this server did before this existed and what it
        /// still does when nobody subscribes.
        /// </para>
        /// <para>
        /// A handler refuses by calling <see cref="StreamAuthorizationEventArgs.Deny"/>. It is
        /// raised for every request that names a stream - DESCRIBE, SETUP, PLAY and the rest - and
        /// before the connection is attached to the stream, so a refused client is never sent any of
        /// its media. It is not raised for OPTIONS, which is about the server rather than any one
        /// stream.
        /// </para>
        /// <para>
        /// It runs on the connection's own receive thread, so a handler that blocks holds up that
        /// client and no other. One that throws is logged and the request refused - a handler that
        /// cannot decide must not be a way in.
        /// </para>
        /// </remarks>
        public event EventHandler<StreamAuthorizationEventArgs> AuthorizeStream;

        /// <summary>
        /// Counts failed authentication attempts per address, so guessing is slow.
        /// </summary>
        private readonly AuthenticationThrottle _authenticationThrottle = new AuthenticationThrottle();

        /// <summary>
        /// How many times in a row an address may fail to authenticate before its failures start
        /// being answered slowly. Five by default; zero turns the throttle off.
        /// </summary>
        /// <remarks>
        /// A wrong password already costs the client its connection, but reconnecting is cheap, so
        /// on its own that bounds nothing. See <see cref="AuthenticationThrottle"/>.
        /// </remarks>
        public int FailedAuthenticationsBeforeDelay
        {
            get { return _authenticationThrottle.Failures; }
            set { _authenticationThrottle.Failures = value; }
        }

        /// <summary>
        /// How long a failed attempt from an address past
        /// <see cref="FailedAuthenticationsBeforeDelay"/> is held before it is refused. One second
        /// by default; zero turns the throttle off.
        /// </summary>
        public TimeSpan FailedAuthenticationDelay
        {
            get { return _authenticationThrottle.Delay; }
            set { _authenticationThrottle.Delay = value; }
        }

        public string SrtpCryptoSuite { get; set; } = null;

        /// <summary>
        /// Largest number of simultaneous client connections the server will hold. Connections beyond
        /// this are closed straight away, so that a client opening sockets and walking away cannot use
        /// up all of the server's memory and UDP ports. Set to zero for no limit.
        /// </summary>
        public int MaxConnections { get; set; } = DEFAULT_MAX_CONNECTIONS;

        /// <summary>
        /// How many client connections the server is holding, counted against
        /// <see cref="MaxConnections"/>.
        /// </summary>
        /// <remarks>
        /// Includes connections that have been accepted but have not sent a request yet, which is
        /// what the limit counts too - so this is the number the limit is actually applied to,
        /// rather than the number that have got as far as asking for a stream.
        /// </remarks>
        public int ConnectionCount
        {
            get { lock (_connectionList) { return _connectionList.Count; } }
        }

        /// <summary>
        /// First port of the range a UDP SETUP allocates its RTP/RTCP pair from.
        /// Change it with <see cref="SetRtpPortRange"/>.
        /// </summary>
        public int RtpPortRangeStart { get; private set; } = DEFAULT_RTP_PORT_RANGE_START;

        /// <summary>
        /// One past the last port of the range a UDP SETUP allocates its RTP/RTCP pair from.
        /// Change it with <see cref="SetRtpPortRange"/>.
        /// </summary>
        public int RtpPortRangeEnd { get; private set; } = DEFAULT_RTP_PORT_RANGE_END;

        /// <summary>
        /// Sets the range of local ports a UDP SETUP allocates its RTP/RTCP pair from. Each SETUP
        /// takes one consecutive pair, so the range holds (<paramref name="lastPort"/> -
        /// <paramref name="firstPort"/>) / 2 simultaneous UDP sessions. Once they are all taken,
        /// SETUP answers 461 and the client falls back to a TCP transport.
        /// </summary>
        /// <param name="firstPort">First port of the range, inclusive.</param>
        /// <param name="lastPort">Last port of the range, exclusive.</param>
        /// <remarks>
        /// Set this before <see cref="StartListen"/>. Open the range on any firewall or NAT in front
        /// of the server, and keep it clear of the range an RTSP client on the same machine uses -
        /// they would otherwise take ports from each other.
        /// </remarks>
        public void SetRtpPortRange(int firstPort, int lastPort)
        {
            ValidateRtpPortRange(firstPort, lastPort);

            RtpPortRangeStart = firstPort;
            RtpPortRangeEnd = lastPort;

            lock (_rtpPortCursorLock)
            {
                _rtpPortCursor = -1; // the old cursor means nothing in the new range
            }
        }

        internal static void ValidateRtpPortRange(int firstPort, int lastPort)
        {
            if (firstPort < IPEndPoint.MinPort || firstPort > IPEndPoint.MaxPort)
                throw new ArgumentOutOfRangeException(nameof(firstPort), firstPort, "The first port is not a port number.");

            if (lastPort < IPEndPoint.MinPort || lastPort > IPEndPoint.MaxPort)
                throw new ArgumentOutOfRangeException(nameof(lastPort), lastPort, "The last port is not a port number.");

            // an RTP/RTCP pair is two consecutive ports, so a range narrower than that holds nothing
            if (lastPort - firstPort < 2)
                throw new ArgumentOutOfRangeException(nameof(lastPort), lastPort, "The port range has to hold at least one RTP/RTCP pair.");
        }

        /// <summary>
        /// How clients are challenged to authenticate. <see cref="RtspAuthenticationScheme.Digest"/>
        /// by default.
        /// </summary>
        /// <remarks>
        /// Switching to <see cref="RtspAuthenticationScheme.Basic"/> makes clients send the password
        /// in a reversible form, so only do it for clients that cannot do Digest, and preferably only
        /// with a TLS certificate configured. Set this before calling <see cref="StartListen"/>.
        /// </remarks>
        public RtspAuthenticationScheme AuthenticationScheme
        {
            get { return _authenticationScheme; }
            set
            {
                if (_authenticationScheme == value)
                    return;

                _authenticationScheme = value;
                ResetAuthentication();
            }
        }

        /// <summary>
        /// How long a Digest nonce is offered to clients before a fresh one replaces it.
        /// <see cref="DEFAULT_NONCE_LIFETIME"/> by default.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The nonce used to be made once and kept for the life of the server, which left a captured
        /// Authorization header replayable for exactly as long as the server ran. Rotating bounds
        /// that to roughly twice this, since the nonce just rotated out is still accepted so that a
        /// request already in flight is not failed.
        /// </para>
        /// <para>
        /// Off by default, and deliberately so. A client that answers under a rotated out nonce is
        /// told the nonce is stale and challenged again, which is what RFC 2617 asks for and costs a
        /// round trip and no user interaction - but only for a client that acts on it. One that
        /// treats any 401 as a wrong password gives up instead, and a long running session that
        /// would otherwise have run for days ends. Whether the clients on the other end do the right
        /// thing is not something the server can know, so turning this on is the deployment's call.
        /// </para>
        /// <para>
        /// Set it to <see cref="TimeSpan.Zero"/> for no rotation. Nothing rotates while the server is
        /// not listening, and Basic has no nonce to rotate.
        /// </para>
        /// </remarks>
        public TimeSpan NonceLifetime { get; set; } = DEFAULT_NONCE_LIFETIME;

        /// <summary>
        /// How long a connection may go without a sign of life from its client before the server
        /// drops it. <see cref="DEFAULT_SESSION_TIMEOUT"/> by default.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Any RTSP request counts as a sign of life, and so does the client's RTCP - a receiver
        /// report over UDP or over the interleaved connection. The value is told to the client as
        /// the <c>timeout</c> of the Session header of the SETUP response (RFC 2326 12.37), rounded
        /// up to whole seconds, so that a client that paces its keepalives by it paces them by this.
        /// </para>
        /// <para>
        /// Raise it for clients - some NVRs and hardware decoders - that send their keepalives less
        /// often than once a minute and have their stream dropped each time. Set it to
        /// <see cref="Timeout.InfiniteTimeSpan"/> or <see cref="TimeSpan.Zero"/> for no timeout at
        /// all: connections are then dropped only once their socket is closed or fails, and a
        /// client that vanishes without either - a pulled cable, over UDP - holds its connection
        /// and its UDP ports until the server stops, so prefer a long timeout to none. With none,
        /// the Session header names no timeout, and a client takes that for 60 seconds and keeps
        /// sending its keepalives, which does no harm.
        /// </para>
        /// <para>
        /// Idle connections are looked for every ten seconds, so a connection is dropped up to that
        /// long after its timeout. May be changed while the server runs: sessions already set up
        /// were told the old value, and are held to the new one.
        /// </para>
        /// </remarks>
        public TimeSpan SessionTimeout { get; set; } = DEFAULT_SESSION_TIMEOUT;

        /// <summary>
        /// How long a newly accepted connection has to finish its handshake before it is dropped.
        /// <see cref="DEFAULT_HANDSHAKE_TIMEOUT"/> by default.
        /// </summary>
        /// <remarks>
        /// A connection that has been accepted but has not said anything yet costs a socket and, for
        /// TLS, a slot among the handshakes in flight. Without a limit one that never speaks holds
        /// what it took for as long as it likes. Does not apply to the HTTP tunnel, whose handshake
        /// the library reads inside the accept.
        /// </remarks>
        public TimeSpan HandshakeTimeout { get; set; } = DEFAULT_HANDSHAKE_TIMEOUT;

        /// <summary>
        /// How many frames may be waiting to go out on one connection before the oldest are dropped.
        /// <see cref="DEFAULT_MAX_QUEUED_FRAMES"/> by default.
        /// </summary>
        /// <remarks>
        /// A client that stops reading cannot be allowed to grow a queue without bound, and it is
        /// live media, so a client that has fallen behind is better served by what is happening now
        /// than by working through what it missed. Frames are dropped whole, so a client never
        /// receives half of one. Raise it for a client that is expected to stall briefly and catch
        /// up; lower it to keep the delay to a struggling client shorter.
        /// </remarks>
        public int MaxQueuedFramesPerConnection { get; set; } = DEFAULT_MAX_QUEUED_FRAMES;

        /// <summary>
        /// How many bytes of media may be waiting to go out on one connection before the oldest are
        /// dropped. <see cref="DEFAULT_MAX_QUEUED_BYTES"/> by default.
        /// </summary>
        /// <remarks>
        /// Alongside <see cref="MaxQueuedFramesPerConnection"/>, because the two bound different
        /// things: a frame count bounds how far behind a client may fall, a byte count bounds what
        /// that costs. Sixty four frames of audio and sixty four of high bitrate video are not
        /// remotely the same amount of memory.
        /// </remarks>
        public long MaxQueuedBytesPerConnection { get; set; } = DEFAULT_MAX_QUEUED_BYTES;

        /// <summary>
        /// The most threads the server will use to write media, across all of its clients.
        /// </summary>
        /// <remarks>
        /// Not a thread per client: a write to a client that is reading takes microseconds, so a few
        /// threads carry a great many of them. The number matters only for clients that have stopped
        /// reading, since a write to one of those holds its thread until the socket is closed - so
        /// this is really how many stalled clients the server tolerates before the ones behind them
        /// start to wait. Set it before <see cref="StartListen"/>; it is read once.
        /// </remarks>
        public int MaxWriterThreads { get; set; } = RtpWriterPool.DEFAULT_MAX_THREADS;

        /// <summary>
        /// Whether a client may ask to be sent the media over multicast.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Off by default. A group is not a client: once one is open the media goes onto the local
        /// segment, where anyone who joins the group and listens on the port receives it, with no
        /// authentication of any kind at the RTP layer. So a single client that authenticates can
        /// make the server publish the stream to everything on the link - which is what multicast
        /// is for, but not something to do because a client asked.
        /// </para>
        /// <para>
        /// Turn it on where that is the intent. <see cref="MulticastTimeToLive"/> keeps it on the
        /// local link, and pairing it with SAVP and
        /// <see cref="RTSPStreamSource.SharedSrtpKey"/> means only clients that were given the key
        /// can read what the group carries. Clients refused a group fall back to a transport of
        /// their own, as they did when it was not implemented.
        /// </para>
        /// </remarks>
        public bool MulticastEnabled { get; set; } = false;

        /// <summary>
        /// The group the media is sent to.
        /// </summary>
        /// <remarks>
        /// From the administratively scoped range, which is the part of the multicast space set aside
        /// for use within one organisation and never routed onto the internet. Streams share the
        /// group and are told apart by their ports, which is how a receiver filters them anyway.
        /// </remarks>
        public string MulticastAddress { get; set; } = "239.1.1.1";

        /// <summary>
        /// How far multicast media is allowed to travel, in routed hops.
        /// </summary>
        /// <remarks>
        /// One by default, which keeps it on the local link. Anything more needs the routing between
        /// here and there to have been arranged for it, so it is a deliberate choice rather than
        /// something to be helpful about.
        /// </remarks>
        public int MulticastTimeToLive { get; set; } = 1;

        /// <summary>
        /// First port of the range multicast groups take their ports from.
        /// </summary>
        /// <remarks>
        /// Its own range, separate from the one unicast sessions use. A group's ports are not a
        /// client's: they are named in the reply to every client that joins, and stay until the last
        /// of them has gone.
        /// </remarks>
        public int MulticastPortRangeStart { get; private set; } = DEFAULT_MULTICAST_PORT_RANGE_START;

        /// <summary>
        /// Last port of the range multicast groups take their ports from.
        /// </summary>
        public int MulticastPortRangeEnd { get; private set; } = DEFAULT_MULTICAST_PORT_RANGE_END;

        /// <summary>
        /// Sets the range of ports multicast groups take their ports from.
        /// </summary>
        public void SetMulticastPortRange(int firstPort, int lastPort)
        {
            ValidateRtpPortRange(firstPort, lastPort);

            MulticastPortRangeStart = firstPort;
            MulticastPortRangeEnd = lastPort;
        }

        /// <summary>
        /// How many threads the server is currently using to write media, across all of its clients.
        /// </summary>
        /// <remarks>
        /// Worth watching. It follows the number of clients that are being written to at this
        /// instant, so in normal service it settles at a handful whatever the audience; if it is
        /// near <see cref="MaxWriterThreads"/> then that many clients are sitting in writes that
        /// have not come back, which means they have stopped reading.
        /// </remarks>
        public int WriterThreadCount => _writers?.ThreadCount ?? 0;

        /// <summary>
        /// How often a sender report goes out on a playing stream.
        /// <see cref="DEFAULT_RTCP_INTERVAL"/> by default.
        /// </summary>
        /// <remarks>
        /// A sender report carries the mapping between wall clock and RTP timestamps, which is what
        /// lets a receiver line up audio against video. One is sent as soon as a stream starts
        /// playing, and then at this interval. It used to be one before every single packet, which is
        /// not what RFC 3550 has in mind - RTCP is meant to be a few per cent of what the session
        /// sends, not half of it.
        /// </remarks>
        public TimeSpan RtcpSenderReportInterval { get; set; } = DEFAULT_RTCP_INTERVAL;

        /// <summary>
        /// The streams this server offers. Guarded by the connection list lock.
        /// </summary>
        private readonly List<RTSPStreamSource> StreamSources = new List<RTSPStreamSource>();

        // StreamSources by ID as of its last change, so that frames find their stream without the lock and without searching
        //  every stream: with 1000 streams, every frame compared up to 1000 IDs under a lock that all of them took
        private volatile Dictionary<string, RTSPStreamSource> _streamsById = new Dictionary<string, RTSPStreamSource>();

        /// <summary>
        /// TLS certificate used for RTSPS and HTTPS.
        /// </summary>
        public X509Certificate2 TlsCertificate { get; private set; } = null;

        /// <summary>
        /// Use RTSP/RTSPS over HTTP/HTTPS.
        /// </summary>
        public bool UseHttpTunnel { get; private set; } = false;

        /// <summary>
        /// Initializes a new instance of the <see cref="RTSPServer"/> class.
        /// </summary>
        /// <param name="portNumber">Port number.</param>
        /// <param name="users">
        /// Where the server looks a user up, or null for a server that does not authenticate at all
        /// - which is only appropriate on a trusted network.
        /// </param>
        public RTSPServer(
            int portNumber,
            IUserRepository users)
            : this(portNumber, users, (ILoggerFactory)null)
        { }

        /// <summary>
        /// Initializes a new instance of the <see cref="RTSPServer"/> class.
        /// </summary>
        /// <param name="portNumber">Port number.</param>
        /// <param name="users">
        /// Where the server looks a user up, or null for a server that does not authenticate at all
        /// - which is only appropriate on a trusted network.
        /// </param>
        /// <param name="loggerFactory">Logger factory.</param>
        public RTSPServer(
            int portNumber,
            IUserRepository users,
            ILoggerFactory loggerFactory)
            : this(portNumber, users, false, null, loggerFactory)
        { }

        /// <summary>
        /// Initializes a new instance of the <see cref="RTSPServer"/> class.
        /// </summary>
        /// <param name="portNumber">Port number.</param>
        /// <param name="users">
        /// Where the server looks a user up, or null for a server that does not authenticate at all
        /// - which is only appropriate on a trusted network.
        /// </param>
        /// <param name="useHttpTunnel">RTSP over HTTP.</param>
        /// <param name="tlsCertificate">TLS certificate used for RTSPS and HTTPS.</param>
        /// <param name="loggerFactory">Logger factory.</param>
        /// <param name="userCertificateValidationCallback">Certificate validation callback.</param>
        public RTSPServer(
            int portNumber,
            IUserRepository users,
            bool useHttpTunnel,
            X509Certificate2 tlsCertificate,
            ILoggerFactory loggerFactory,
            RemoteCertificateValidationCallback userCertificateValidationCallback = null)
            : this(portNumber, users, useHttpTunnel, tlsCertificate, null, loggerFactory, userCertificateValidationCallback)
        { }

        /// <summary>
        /// Initializes a new instance of the <see cref="RTSPServer"/> class.
        /// </summary>
        /// <param name="portNumber">Port number.</param>
        /// <param name="users">
        /// Where the server looks a user up, or null for a server that does not authenticate at all
        /// - which is only appropriate on a trusted network.
        /// </param>
        /// <param name="useHttpTunnel">RTSP over HTTP.</param>
        /// <param name="tlsCertificate">TLS certificate used for RTSPS and HTTPS.</param>
        /// <param name="srtpCryptoSuite">SRTP crypto suite <see cref="SrtpCryptoSuites"/>.</param>
        /// <param name="loggerFactory">Logger factory.</param>
        /// <param name="userCertificateValidationCallback">Certificate validation callback.</param>
        public RTSPServer(
            int portNumber,
            IUserRepository users,
            bool useHttpTunnel,
            X509Certificate2 tlsCertificate,
            string srtpCryptoSuite,
            ILoggerFactory loggerFactory,
            RemoteCertificateValidationCallback userCertificateValidationCallback = null)
        {
            if (portNumber < IPEndPoint.MinPort || portNumber > IPEndPoint.MaxPort)
            {
                throw new ArgumentOutOfRangeException(nameof(portNumber), portNumber, "Port number must be between System.Net.IPEndPoint.MinPort and System.Net.IPEndPoint.MaxPort");
            }

            Contract.EndContractBlock();

            // Over this server's own logger, read per message, so assigning Logger later works.
            if (loggerFactory == null)
                loggerFactory = new CustomLoggerFactory(() => Logger);

            _loggerFactory = loggerFactory;
            _logger = loggerFactory.CreateLogger<RTSPServer>();

            this.UseHttpTunnel = useHttpTunnel;
            this.TlsCertificate = tlsCertificate;
            this.SrtpCryptoSuite = srtpCryptoSuite;

            _users = users;

            ResetAuthentication();

            RegisterRtspUriScheme();

            var tcpListener = CreateListener(portNumber);
            _tcpListener = tcpListener;
            _userCertificateValidationCallback = userCertificateValidationCallback;
            _serverListener = useHttpTunnel switch
            {
                true when tlsCertificate is null => new RtspOverHttpListenSocket(tcpListener, loggerFactory),
                true => new RtspOverHttpTLSListenSocket(tcpListener, tlsCertificate, userCertificateValidationCallback, loggerFactory),
                false when tlsCertificate is null => new RtspListenSocket(tcpListener, loggerFactory: loggerFactory),
                false => new RtspTlsListenSocket(tcpListener, tlsCertificate, userCertificateValidationCallback, loggerFactory),
            };

            // The listen socket accepts and completes the TLS handshake in the same call, so one
            // client that connects and then says nothing holds the accept loop and no other client
            // gets in. Where we can build the transport ourselves - a TLS server that is not
            // tunnelled, the tunnel handshake being the library's to read - the accept is taken here
            // instead and the handshake done away from the loop, under a timeout.
            //
            // Only where there is a handshake to wait on. A plaintext server has none, so it keeps
            // the straightforward path, where a connection is counted against MaxConnections the
            // moment it is accepted rather than once it has negotiated.
            _handshakeOffTheAcceptLoop = !useHttpTunnel && tlsCertificate != null;

        }

        /// <summary>
        /// A credential to build a challenge from, which needs a realm and a nonce and nothing else.
        /// </summary>
        /// <remarks>
        /// The WWW-Authenticate header says what to answer and where, not who is answering, so the
        /// user in it is never read. Validation builds its own from the user the request named.
        /// </remarks>
        private static readonly NetworkCredential ChallengeCredential = new NetworkCredential(string.Empty, string.Empty);

        /// <summary>
        /// The WWW-Authenticate header clients are challenged with.
        /// </summary>
        private string BuildChallenge(string nonce)
        {
            if (_authenticationScheme == RtspAuthenticationScheme.Basic)
            {
                return new AuthenticationBasic(ChallengeCredential, AUTHENTICATION_REALM).GetServerResponse();
            }

            return new AuthenticationDigest(ChallengeCredential, AUTHENTICATION_REALM, nonce, string.Empty).GetServerResponse();
        }

        /// <summary>
        /// Says once that Basic without TLS sends the password in a reversible form.
        /// </summary>
        private void WarnIfBasicIsInTheClear()
        {
            if (_authenticationScheme != RtspAuthenticationScheme.Basic || TlsCertificate != null || _users == null)
            {
                return;
            }

            _logger.LogWarning(
                "Basic authentication is enabled without a TLS certificate. The user name and password " +
                "will be sent in a reversible form and can be read off the network. Use Digest, or " +
                "configure a TLS certificate so the connection is encrypted.");
        }

        /// <summary>
        /// The user name a request offers, which is unverified - it is whatever the client put in
        /// the header, and says only which user to check the rest of it against.
        /// </summary>
        private static string OfferedUserName(string authorization)
        {
            if (string.IsNullOrEmpty(authorization))
            {
                return null;
            }

            if (authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    // "user:password", base64 encoded, and a password may itself contain a colon
                    string pair = Encoding.UTF8.GetString(Convert.FromBase64String(authorization.Substring(6).Trim()));
                    int separator = pair.IndexOf(':');

                    return separator < 0 ? pair : pair.Substring(0, separator);
                }
                catch (Exception)
                {
                    // not base64, or not a pair - which is a malformed header rather than a user
                    return null;
                }
            }

            Match userName = Regex.Match(authorization, "username=\"([^\"]*)\"");

            return userName.Success ? userName.Groups[1].Value : null;
        }

        /// <summary>
        /// The user a request names, or null where there is no such user.
        /// </summary>
        private UserInfo LookUpUser(RtspRequest message)
        {
            if (!message.Headers.TryGetValue("Authorization", out string authorization))
            {
                return null;
            }

            string offered = OfferedUserName(authorization);

            if (string.IsNullOrEmpty(offered))
            {
                return null;
            }

            try
            {
                return _users.GetUser(offered);
            }
            catch (Exception ex)
            {
                // The repository is someone else's code and is on the path of every request. One
                // that throws must not be a way in, and must not take the connection with it.
                _logger.LogError(ex, "The user repository threw looking up {userName}", offered);
                return null;
            }
        }

        /// <summary>
        /// Whether a request answered the challenge correctly, and as whom.
        /// </summary>
        /// <remarks>
        /// The answer is checked by rebuilding the challenge the client saw from the password of the
        /// user it named. Only someone who knows that password can produce an answer that fits, so
        /// naming a user is not evidence of being one.
        /// </remarks>
        private bool TryAuthenticate(RtspRequest message, string[] nonces, out string userName)
        {
            userName = null;

            UserInfo user = LookUpUser(message);

            if (user == null || string.IsNullOrEmpty(user.Password))
            {
                return false;
            }

            var credential = new NetworkCredential(user.UserName, user.Password);

            try
            {
                if (_authenticationScheme == RtspAuthenticationScheme.Basic)
                {
                    // no nonce in Basic, so there is one answer and it does not go stale
                    if (!new AuthenticationBasic(credential, AUTHENTICATION_REALM).IsValid(message))
                    {
                        return false;
                    }

                    userName = user.UserName;
                    return true;
                }

                // The one being handed out, and any just rotated out of it.
                foreach (string nonce in nonces)
                {
                    if (new AuthenticationDigest(credential, AUTHENTICATION_REALM, nonce, string.Empty).IsValid(message))
                    {
                        userName = user.UserName;
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not check the Authorization header from a client");
            }

            return false;
        }

        /// <summary>
        /// Whether a request answered its challenge correctly, but under a nonce this server has
        /// since rotated away.
        /// </summary>
        /// <remarks>
        /// Checked by rebuilding the challenge as the client saw it and asking whether the answer
        /// fits. Only someone who knows the password can produce an answer that does, so this does
        /// not let a replayed header in - it is refused either way. It only decides whether the
        /// client is told to try again, or told it got the password wrong.
        /// </remarks>
        private bool HasStaleNonce(RtspRequest message)
        {
            if (_authenticationScheme != RtspAuthenticationScheme.Digest)
            {
                return false;
            }

            if (!message.Headers.TryGetValue("Authorization", out string authorization) || string.IsNullOrEmpty(authorization))
            {
                return false;
            }

            var nonce = Regex.Match(authorization, "nonce=\"([^\"]+)\"");
            if (!nonce.Success)
            {
                return false;
            }

            UserInfo user = LookUpUser(message);

            if (user == null || string.IsNullOrEmpty(user.Password))
            {
                // no such user, so it is not a good answer under an old nonce either
                return false;
            }

            try
            {
                var asTheClientSawIt = new AuthenticationDigest(
                    new NetworkCredential(user.UserName, user.Password),
                    AUTHENTICATION_REALM, nonce.Groups[1].Value, string.Empty);

                return asTheClientSawIt.IsValid(message);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not check whether the nonce was merely stale");
                return false;
            }
        }

        /// <summary>
        /// Starts again from a single fresh challenge, forgetting any nonce handed out so far.
        /// </summary>
        private void ResetAuthentication()
        {
            _nonces = _users == null ? new string[0] : new[] { RandomGenerator.NextHexToken(NONCE_BYTES) };
            WarnIfBasicIsInTheClear();
        }

        /// <summary>
        /// Puts a fresh nonce in front, keeping the one it replaces acceptable for a while.
        /// </summary>
        private void RotateNonce()
        {
            try
            {
                // Basic carries no nonce, so there would be nothing to rotate and every rotation
                // would just be a challenge the client has to answer again for no gain.
                if (_authenticationScheme != RtspAuthenticationScheme.Digest)
                {
                    return;
                }

                string[] previous = _nonces;

                if (previous.Length == 0)
                {
                    // no user repository, so the server is open and there is nothing to rotate
                    return;
                }

                var rotated = new List<string>(NONCE_GRACE_COUNT + 1) { RandomGenerator.NextHexToken(NONCE_BYTES) };

                for (int i = 0; i < previous.Length && rotated.Count <= NONCE_GRACE_COUNT; i++)
                {
                    rotated.Add(previous[i]);
                }

                _nonces = rotated.ToArray();
                _logger.LogDebug("Rotated the authentication nonce, {count} still accepted", rotated.Count);
            }
            catch (Exception ex)
            {
                // this runs on a pooled thread, an escaping exception would take the process down
                _logger.LogError(ex, "Error rotating the authentication nonce");
            }
        }

        /// <summary>
        /// Registers the rtsp/rtsps URI schemes. Registration is process wide and can only happen once,
        /// so a second server - or a race between two of them - must not be allowed to fail here.
        /// </summary>
        private static void RegisterRtspUriScheme()
        {
            try
            {
                RtspUtils.RegisterUri();
            }
            catch (InvalidOperationException)
            {
                // already registered by another instance, which is exactly what we wanted
            }
        }

        /// <summary>
        /// Starts the server listener.
        /// </summary>
        public void StartListen()
        {
            ThrowIfDisposed();

            // Starting twice used to overwrite the cancellation source, the accept task and the timer
            // without stopping any of them, leaving two accept loops running and no way to reach the
            // first one again.
            if (_listenThread != null)
            {
                throw new InvalidOperationException("The server is already listening. Call StopListen before starting it again.");
            }

            ArmTunnelHandshakeTimeout();

            _serverListener.Start();
            _stopping = new CancellationTokenSource();
            _writers = _writers ?? new RtpWriterPool(_logger, MaxWriterThreads);

            // Unwrap, so the task handed back is the accept loop itself rather than the one that
            // starts it - the outer task completes at the first await, and StopListen waiting on it
            // would return while the loop was still running.
            _listenThread = Task.Factory.StartNew(() => AcceptConnection(_stopping.Token),
                _stopping.Token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();

            // Idle connections are also swept from the media path, but a server with no media flowing
            // would never get there and would hold on to their sockets and UDP ports indefinitely.
            _reaperTimer = new Timer(_ => ReapIdleConnectionsSafely(), null, REAP_INTERVAL, REAP_INTERVAL);

            if (NonceLifetime > TimeSpan.Zero)
            {
                _nonceTimer = new Timer(_ => RotateNonce(), null, NonceLifetime, NonceLifetime);
            }
        }

        /// <summary>
        /// Bounds the handshake the HTTP tunnel reads inside its accept.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Every other arrangement lets the handshake happen away from the accept loop, under
        /// <see cref="HandshakeTimeout"/> - see <see cref="HandshakeAndAdmitAsync"/>. The tunnel
        /// cannot: reading the HTTP request that opens it is the library's, and it happens inside
        /// the accept. So a client that connected and then said nothing held the loop and nobody
        /// else got in at all - one socket, no credentials, and the server stopped accepting while
        /// everything already connected carried on, so nothing looked wrong from the outside.
        /// </para>
        /// <para>
        /// A receive timeout on the listening socket is inherited by the sockets accepted from it,
        /// and it applies to blocking reads - which is what that handshake is - so the read gives up
        /// rather than waiting for ever. It does not apply to overlapped reads, which is what the
        /// RTSP session that follows uses, so a connection that gets as far as being a session is
        /// unaffected and the sixty second RTSP timeout still governs it.
        /// </para>
        /// <para>
        /// Windows inherits these on accept. Where a platform does not, the tunnel is back to
        /// relying on whatever the client does, so prefer a plain TLS listener if that matters.
        /// </para>
        /// </remarks>
        private void ArmTunnelHandshakeTimeout()
        {
            if (!UseHttpTunnel || HandshakeTimeout <= TimeSpan.Zero)
            {
                return;
            }

            double milliseconds = HandshakeTimeout.TotalMilliseconds;
            int timeout = milliseconds >= int.MaxValue ? int.MaxValue : (int)milliseconds;

            try
            {
                _tcpListener.Server.ReceiveTimeout = timeout;
                _tcpListener.Server.SendTimeout = timeout;
            }
            catch (Exception ex)
            {
                // Not fatal: the server still works, it is just back to being held up by a client
                // that connects and says nothing.
                _logger.LogWarning(ex, "Could not put a {timeout}ms timeout on the HTTP tunnel handshake", timeout);
            }
        }

        private void ReapIdleConnectionsSafely()
        {
            try
            {
                var pending = new List<PendingTeardown>();

                lock (_connectionList)
                {
                    ReapIdleConnections(pending);
                }

                // Outside the lock. This is the sweep that drops stalled clients, and each one of
                // those is a wait - doing them here rather than above is the whole point.
                FinishTeardowns(pending);
            }
            catch (Exception ex)
            {
                // this runs on a pooled thread, an escaping exception would take the process down
                _logger.LogError(ex, "Error while sweeping idle connections");
            }
        }

        private async Task AcceptConnection(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                IRtspTransport rtspSocket;
                Socket acceptedSocket = null;

                try
                {
                    if (_handshakeOffTheAcceptLoop)
                    {
                        // Accept only. Building the transport - which is where TLS negotiates - and
                        // admitting the connection happen on their own task, so a client that never
                        // speaks delays nobody but itself.
                        await _pendingHandshakes.WaitAsync(cancellationToken).ConfigureAwait(false);

                        TcpClient tcpClient;
                        try
                        {
                            tcpClient = await AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                        }
                        catch
                        {
                            _pendingHandshakes.Release();
                            throw;
                        }

                        _ = Task.Run(() => HandshakeAndAdmitAsync(tcpClient), CancellationToken.None);
                        continue;
                    }

                    // Wait for an incoming TCP Connection
                    if (_serverListener.GetType() == typeof(RtspListenSocket))
                    {
                        // For plain TCP, the listen socket's accept is done here instead, to the same effect, so that the
                        //  client is kept and its socket can be asked before each frame whether a client that stopped
                        //  reading is pushing back, on every target: on .NET Framework the transport's stream does not expose its socket
                        TcpClient tcpClient = await AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                        rtspSocket = new RtspTcpTransport(tcpClient);
                        acceptedSocket = tcpClient.Client;
                    }
                    else
                    {
                        rtspSocket = await _serverListener.AcceptAsync(cancellationToken);
                    }
                }
                catch (Exception ex) when (cancellationToken.IsCancellationRequested)
                {
                    // StopListen stops the listener and cancels the token, and whichever of the two
                    // the accept notices first surfaces as an exception. Nothing has gone wrong.
                    _logger.LogDebug(ex, "The accept loop is stopping");
                    return;
                }
                catch (Exception ex) when (ex is ObjectDisposedException || ex is InvalidOperationException)
                {
                    // The listener itself is gone, so there is nothing left to accept on and retrying
                    // would spin. Anything else is the fault of the one connection being accepted.
                    _logger.LogWarning(ex, "The listener is no longer usable, the server has stopped accepting connections");
                    return;
                }
                catch (Exception ex)
                {
                    // One connection that cannot be accepted must not take the server with it. A
                    // client that opens the RTSPS port and sends something that is not a TLS
                    // ClientHello fails the handshake inside the accept, and that used to end this
                    // loop for good: the server stopped taking new connections while everything
                    // already connected carried on, so nothing looked wrong from the outside.
                    _logger.LogWarning(ex, "Could not accept a connection");

                    // A failure that repeats - running out of file handles, say - would otherwise
                    // spin this loop as fast as the machine allows.
                    await Task.Delay(ACCEPT_RETRY_DELAY, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    AdmitConnection(rtspSocket, acceptedSocket);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not admit the connection from {remoteEndPoint}", TryGetRemoteEndPoint(rtspSocket));
                    TryCloseTransport(rtspSocket);
                }
            }
        }

        private async Task<TcpClient> AcceptTcpClientAsync(CancellationToken cancellationToken)
        {
#if NET6_0_OR_GREATER
            return await _tcpListener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
#else
            using (cancellationToken.Register(() => _tcpListener.Stop()))
            {
                return await _tcpListener.AcceptTcpClientAsync().ConfigureAwait(false);
            }
#endif
        }

        /// <summary>
        /// Finishes a connection off the accept loop: negotiates whatever the transport needs, then
        /// admits it. Anything that takes longer than <see cref="HandshakeTimeout"/> is dropped.
        /// </summary>
        private async Task HandshakeAndAdmitAsync(TcpClient tcpClient)
        {
            try
            {
                // Building the transport is where TLS negotiates, and it blocks until the client
                // completes the handshake or never does. So that is the part with a deadline on it,
                // on a dedicated thread rather than a pooled one - the pool adds threads only
                // slowly, and a handful of connections sitting in a handshake was enough to make an
                // honest client wait seconds for a thread to run its own on.
                Task<IRtspTransport> handshake = Task.Factory.StartNew(
                    () => BuildTransport(tcpClient),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);

                Task finished = await Task.WhenAny(handshake, Task.Delay(HandshakeTimeout)).ConfigureAwait(false);

                if (!ReferenceEquals(finished, handshake))
                {
                    // Closing the socket is what unblocks it, since it is sitting on a read that will
                    // never be answered.
                    _logger.LogWarning("Dropping the connection from {remoteEndPoint}, it did not finish its handshake in time",
                        TryGetRemoteEndPoint(tcpClient));
                    TryClose(tcpClient);

                    // let it unwind on its own rather than holding this task, and its slot, on it
                    _ = handshake.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default);
                    return;
                }

                // Registering is the server's own bookkeeping, and it takes the connection list lock
                // that the media path holds too. Timing it would drop a blameless client whenever the
                // server itself was busy, so it happens after the clock has stopped.
                // Pass the socket it was built on: on .NET Framework the stream does not expose it
                AdmitConnection(await handshake.ConfigureAwait(false), tcpClient.Client);
            }
            catch (Exception ex)
            {
                // One connection that cannot be brought up must not take the server with it, which is
                // the whole point of doing this away from the accept loop.
                _logger.LogWarning(ex, "Could not bring up the connection from {remoteEndPoint}", TryGetRemoteEndPoint(tcpClient));
                TryClose(tcpClient);
            }
            finally
            {
                _pendingHandshakes.Release();
            }
        }

        /// <summary>
        /// Wraps an accepted socket in the transport this server speaks, negotiating TLS if it has a
        /// certificate. This is what the listen socket would otherwise do inside the accept.
        /// </summary>
        private IRtspTransport BuildTransport(TcpClient tcpClient)
        {
            if (TlsCertificate == null)
            {
                return new RtspTcpTransport(tcpClient);
            }

            return new RtspTcpTlsTransport(tcpClient, TlsCertificate, _userCertificateValidationCallback);
        }

        private static string TryGetRemoteEndPoint(TcpClient tcpClient)
        {
            try
            {
                return tcpClient?.Client?.RemoteEndPoint?.ToString() ?? "unknown";
            }
            catch (Exception)
            {
                return "unknown";
            }
        }

        private void TryClose(TcpClient tcpClient)
        {
            try
            {
                tcpClient?.Close();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error closing a socket");
            }
        }

        /// <summary>
        /// Takes on a freshly accepted connection, unless the server is already full.
        /// </summary>
        private void AdmitConnection(IRtspTransport rtspSocket, Socket socket = null)
        {
            RtspListener listener = RegisterConnection(rtspSocket, socket);
            listener?.Start();
        }

        /// <summary>
        /// Puts a freshly accepted connection on the books, and hands back the listener to start, or
        /// null if the server is already full and the connection has been let go. <paramref name="socket"/> is, when the
        /// server built the transport itself, the socket the transport was built on.
        /// </summary>
        private RtspListener RegisterConnection(IRtspTransport rtspSocket, Socket socket = null)
        {
            _logger.LogDebug("Connection from {remoteEndPoint}", rtspSocket.RemoteEndPoint);

            RtspListener newListener = new RtspListener(rtspSocket, _loggerFactory.CreateLogger<RtspListener>());
            newListener.MessageReceivedAsync = RTSPMessageReceivedAsync;

            // Built before the lock is taken. The accept loop is single threaded, so every moment
            // spent holding this lock is a moment the next connection waits to be counted - and the
            // limit is only as accurate as that counting is prompt.
            var candidate = new RTSPConnection()
            {
                Listener = newListener,
                Transport = rtspSocket
            };

            // Made with the connection rather than on its first frame, so that a producer only ever
            // has to read it - making one would need a lock, and the producer is the one thread that
            // must not wait for anything here.
            candidate.Outbound = new OutboundQueue(
                _writers,
                MaxQueuedFramesPerConnection,
                MaxQueuedBytesPerConnection,
                frame => WriteQueuedFrame(candidate, frame),
                TryGetRemoteEndPoint(rtspSocket),
                _logger,
                KeyFrameWait);

            candidate.Outbound.NeedsKeyFrame = () => OnKeyFrameNeeded(candidate);
            candidate.Outbound.IsReady = () => candidate.Play;
            // For TCP, the socket the server accepted is asked before each frame is written; TLS and HTTP behave as before
            if (rtspSocket.GetType() != typeof(RtspTcpTransport))
                socket = null;
            if (socket != null)
            {
                candidate.Outbound.CanWrite = () =>
                {
                    try
                    {
                        return socket.Poll(0, SelectMode.SelectWrite);
                    }
                    catch (Exception)
                    {
                        // closed: the write will find that out, as it did before
                        return true;
                    }
                };
            }

            // Add the RtspListener to the RTSPConnections List
            bool accepted;
            var sweptAway = new List<PendingTeardown>();
            lock (_connectionList)
            {
                // sweep first, so that connections that have already gone away do not count
                // towards the limit and keep a legitimate client out
                ReapIdleConnections(sweptAway);

                accepted = MaxConnections <= 0 || _connectionList.Count < MaxConnections;
                if (accepted)
                {
                    _connectionList.Add(candidate);
                }
            }

            // Off this thread. This is the accept loop, and shutting a stalled session down waits
            // for its writer - doing that here would make the next client wait for the last one to
            // come apart, which is the stall moved rather than removed.
            FinishTeardownsInBackground(sweptAway);

            if (!accepted)
            {
                candidate.Outbound.Dispose();
            }

            if (!accepted)
            {
                _logger.LogWarning("Refusing connection from {remoteEndPoint}, the limit of {maxConnections} connections is reached",
                    rtspSocket.RemoteEndPoint, MaxConnections);
                newListener.MessageReceivedAsync = null;
                newListener.Dispose();
                return null;
            }

            return newListener;
        }

        /// <summary>
        /// Takes a connection back off the books, for one that was registered and then turned out not
        /// to be worth keeping.
        /// </summary>
        private void DropConnection(RtspListener listener)
        {
            var pending = new List<PendingTeardown>();

            lock (_connectionList)
            {
                foreach (RTSPConnection connection in _connectionList.Where(c => c.Listener == listener).ToArray())
                {
                    DetachSession(connection, pending);
                }
            }

            FinishTeardowns(pending);
        }

        /// <summary>
        /// The remote end point of a transport that may already be broken, for a log line.
        /// </summary>
        private static string TryGetRemoteEndPoint(IRtspTransport transport)
        {
            try
            {
                return transport?.RemoteEndPoint?.ToString() ?? "unknown";
            }
            catch (Exception)
            {
                return "unknown";
            }
        }

        private void TryCloseTransport(IRtspTransport transport)
        {
            try
            {
                transport?.Close();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error closing a transport");
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(RTSPServer));
            }
        }

        /// <summary>
        /// Listens on every address of the machine, over IPv6 as well as IPv4 where it can.
        /// </summary>
        /// <remarks>
        /// A dual mode socket takes both, and hands an IPv4 client back as an address mapped into
        /// IPv6 - which is why anywhere that reads a client address puts it back through
        /// <see cref="MediaDestination"/> before using it. A machine with IPv6 turned off falls back
        /// to IPv4 rather than failing to start.
        /// </remarks>
        private static TcpListener CreateListener(int portNumber)
        {
            if (Socket.OSSupportsIPv6)
            {
                try
                {
                    var dualStack = new TcpListener(IPAddress.IPv6Any, portNumber);
                    dualStack.Server.DualMode = true;
                    return dualStack;
                }
                catch (Exception)
                {
                    // the machine will not have it, so ask for what it will
                }
            }

            return new TcpListener(IPAddress.Any, portNumber);
        }

        /// <summary>
        /// The address to send this client's media to, as a socket API will accept it.
        /// </summary>
        /// <remarks>
        /// Two things have to come off. An IPv4 client arriving on a dual mode socket is reported as
        /// an IPv4 address mapped into IPv6, and sending to it in that form asks for an IPv6 socket
        /// where an IPv4 one is wanted. A link local IPv6 address carries a scope, which means
        /// something only on the machine that wrote it down.
        /// <para>
        /// This used to be the address with everything after the first colon cut off, which does
        /// nothing at all to an IPv4 address - there is no port on it to remove - and reduces an IPv6
        /// address to nothing, so the media went nowhere.
        /// </para>
        /// </remarks>
        internal static string MediaDestination(IPAddress address)
        {
            if (address == null)
            {
                return null;
            }

            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }
            else if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0)
            {
                address = new IPAddress(address.GetAddressBytes());
            }

            return address.ToString();
        }

        /// <summary>
        /// The address family a client's media has to be sent in.
        /// </summary>
        /// <remarks>
        /// An IPv4 client arriving on a dual mode listener is reported as an IPv4 address mapped into
        /// IPv6, and is served from an IPv4 socket like any other - the mapping is how the listener
        /// describes it, not how the client is reached.
        /// </remarks>
        internal static AddressFamily MediaFamily(IPAddress address)
        {
            if (address == null || address.IsIPv4MappedToIPv6)
            {
                return AddressFamily.InterNetwork;
            }

            return address.AddressFamily;
        }

        /// <summary>
        /// Stops the server listener.
        /// </summary>
        public void StopListen()
        {
            _reaperTimer?.Dispose();
            _reaperTimer = null;

            _nonceTimer?.Dispose();
            _nonceTimer = null;

            _serverListener.Stop();

            // Cancel before waiting, and take local copies: calling this twice, or racing Dispose,
            // must not end up cancelling a source that has already been disposed.
            CancellationTokenSource stopping = _stopping;
            Task listenThread = _listenThread;
            _stopping = null;
            _listenThread = null;

            if (stopping != null)
            {
                try
                {
                    stopping.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // already stopped
                }
            }

            if (listenThread != null)
            {
                try
                {
                    listenThread.Wait();
                }
                catch (AggregateException ex)
                {
                    // the loop stops on cancellation, which arrives here as an exception rather than
                    // as a fault worth reporting
                    _logger.LogDebug(ex, "The accept loop ended with an exception");
                }
            }

            stopping?.Dispose();
        }

        /// <summary>
        /// Handles one request from a connection. The listener reads that connection's next request
        /// only once what this returns has completed.
        /// </summary>
        /// <remarks>
        /// Completes at once for every request but a failed authentication the throttle holds back,
        /// which completes once the held reply has gone. That waits on a timer rather than on a
        /// thread: this runs on the thread pool, and a sleep here held a pool thread for each guess
        /// being held, so a client guessing on many connections at once starved every other
        /// client's requests of the threads they are handled on.
        /// </remarks>
        private ValueTask RTSPMessageReceivedAsync(RtspListener listener, RtspChunkEventArgs e)
        {
            Task held = null;

            // Anything that escapes here is swallowed by the listener, which then closes the socket
            // and leaves the client waiting without a reply. Answer with a 500 instead so the failure
            // is visible on both ends.
            try
            {
                HandleRtspRequest(listener, listener, e, ref held);
            }
            catch (IOException ex)
            {
                // the client is gone: there is nobody to answer, and when many leave at once each one is not an error
                _logger.LogDebug(ex, "The client {remoteEndPoint} left before its RTSP request was answered", listener.RemoteEndPoint);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error handling an RTSP request from {remoteEndPoint}", listener.RemoteEndPoint);
                TrySendInternalServerError(listener, e.Message as RtspRequest);
            }

            return held == null ? default : new ValueTask(held);
        }

        /// <summary>
        /// Raises <see cref="ReceivedRtspMessage"/> without letting a handler fail the request.
        /// </summary>
        /// <remarks>
        /// This is a point of extensibility, so the code on the other end of it is not ours. An
        /// exception from there used to come back as a 500 for a request the server had already
        /// handled correctly, and on some paths after the reply had gone out.
        /// </remarks>
        private void RaiseReceivedRtspMessage(object sender, RtspMessageEventArgs args)
        {
            try
            {
                ReceivedRtspMessage?.Invoke(sender, args);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A ReceivedRtspMessage handler threw");
            }
        }

        /// <summary>
        /// Best effort error reply. The connection may already be gone, which is not worth reporting.
        /// </summary>
        private void TrySendInternalServerError(RtspListener listener, RtspRequest request)
        {
            if (request == null)
            {
                return;
            }

            try
            {
                RtspResponse errorResponse = request.CreateResponse();
                errorResponse.ReturnCode = 500; // Internal Server Error
                listener.SendMessage(errorResponse);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not send the error reply");
            }
        }

        /// <param name="listener">The connection the request came in on.</param>
        /// <param name="sender">What raised the request, passed on to <see cref="ReceivedRtspMessage"/>.</param>
        /// <param name="e">The request.</param>
        /// <param name="held">
        /// Set to the reply still to be sent when the request is a failed authentication the
        /// throttle holds back; the connection's next request waits for it. Left alone otherwise.
        /// </param>
        private void HandleRtspRequest(RtspListener listener, object sender, RtspChunkEventArgs e, ref Task held)
        {

            if (!(e.Message is RtspRequest message))
            {
                _logger.LogWarning("RTSP message is not a request. Invalid dialog.");
                return;
            }

            // Log the request line only. Dumping the whole message would put the client's
            // Authorization header - and with Basic auth its credentials - into the log.
            _logger.LogDebug("RTSP {method} {uri} received from {remoteEndPoint}",
                message.RequestTyped, message.RtspUri, listener.RemoteEndPoint);

            // Check if the RTSP Message has valid authentication (validating the answer against the
            // password of whichever user it named, and the realm and nonce).
            // One snapshot for the whole check, so a rotation cannot validate against one nonce and
            // then challenge with another.
            string[] nonces = _nonces;

            // Null on a server with no user repository, which is one that does not authenticate at
            // all. Otherwise it is the user the request proved it is - not the one it claimed -
            // which is the only thing about the client worth handing to an authorization handler.
            string authenticatedUser = null;
            string throttleKey = AuthenticationThrottle.KeyFor(listener.RemoteEndPoint);

            if (nonces.Length > 0)
            {
                // Challenge with the newest, but accept any that is still within its grace period.
                string challenge = BuildChallenge(nonces[0]);

                if (message.Headers.ContainsKey("Authorization"))
                {
                    // The Header contained Authorization. A correct answer lets the request
                    // through; a wrong one costs the client its connection, and a merely expired
                    // nonce gets a fresh challenge on the connection it already has.
                    if (TryAuthenticate(message, nonces, out authenticatedUser))
                    {
                        // It got the password right, so it starts clean again - an honest client
                        // that mistyped once is not left being answered slowly.
                        _authenticationThrottle.Succeeded(throttleKey);
                    }
                    else
                    {
                        // Answering correctly under a nonce we no longer hold is not a failed login,
                        // it is a session that has outlived the nonce it started with. RFC 2617 calls
                        // that stale: the client redoes the digest against the new nonce and carries
                        // on, and only a client that cannot do that is any worse off than before.
                        bool staleNonce = HasStaleNonce(message);

                        // A nonce that has merely expired is not a wrong password, so it is not
                        // counted and not delayed - the client is entitled to answer the new
                        // challenge and carry on.
                        if (!staleNonce)
                        {
                            _authenticationThrottle.Failed(throttleKey);

                            TimeSpan delay = _authenticationThrottle.DelayFor(throttleKey);
                            if (delay > TimeSpan.Zero)
                            {
                                held = RejectAuthenticationAfterAsync(delay, throttleKey, listener, message, challenge);
                                return;
                            }
                        }

                        RejectAuthentication(listener, message, challenge, staleNonce);
                        return;
                    }
                }
                else
                {
                    // Send a 401 Authentication Failed, with the challenge in WWW-Authenticate
                    //  so the client knows which scheme and realm to authenticate against
                    RtspResponse authorizationResponse = message.CreateResponse();
                    authorizationResponse.AddHeader("WWW-Authenticate: " + challenge);
                    authorizationResponse.ReturnCode = 401;
                    listener.SendMessage(authorizationResponse);
                    return;
                }
            }

            // Update the RTSP Keepalive Timeout. This belongs to the connection rather than to any one
            // stream, and has to happen before the URI is looked at: a client that uses OPTIONS on the
            // base URL as its keepalive would otherwise never refresh its session.
            // Match on the listener itself - matching on the remote address alone would pick the wrong
            // connection whenever two clients share a source address (localhost, NAT, ...).
            lock (_connectionList)
            {
                _connectionList.Find(c => c.Listener == listener)?.UpdateKeepAlive();
            }

            // OPTIONS says what the server supports. It is not about any one stream, and clients and
            // health checks send it to the base URL, which used to be answered 404.
            if (message is RtspRequestOptions)
            {
                RtspResponse optionsResponse = message.CreateResponse();

                // What this server actually answers, rather than the list the transport fills in by
                // default. That one named ANNOUNCE, SET_PARAMETER and REDIRECT, and a client that
                // took it at its word got no reply at all.
                optionsResponse.Headers[PUBLIC_HEADER] = SupportedMethods;

                listener.SendMessage(optionsResponse);
                RaiseReceivedRtspMessage(sender, new RtspMessageEventArgs(message));
                return;
            }

            // Before the URI or the session are looked at, because neither is the client's mistake:
            // a method this server does not implement should be told so, not given a complaint about
            // a session it was never going to have.
            if (!IsImplemented(message))
            {
                _logger.LogDebug("Refusing {method} from {remoteEndPoint}, this server does not implement it",
                    message.RequestTyped, listener.RemoteEndPoint);

                RtspResponse notImplemented = message.CreateResponse();
                notImplemented.ReturnCode = 501; // Not Implemented
                listener.SendMessage(notImplemented);
                return;
            }

            var streamSource = GetStreamSource(message.RtspUri);
            if (streamSource == null)
            {
                // invalid URI
                RtspResponse notFoundResponse = message.CreateResponse();
                notFoundResponse.ReturnCode = 404;
                listener.SendMessage(notFoundResponse);
                return;
            }

            // Before the connection is attached to the stream below, which is what would start it
            // being sent the media.
            if (!IsAuthorizedForStream(listener, message, streamSource.StreamID, authenticatedUser))
            {
                return;
            }

            lock (_connectionList)
            {
                var oneConnection = _connectionList.Find(c => c.Listener == listener);
                if (oneConnection != null && !streamSource.ConnectionList.Contains(oneConnection))
                {
                    streamSource.ConnectionList.Add(oneConnection);
                    streamSource.Connections = streamSource.ConnectionList.ToArray();
                }
            }

            // Handle message without session
            switch (message)
            {
                case RtspRequestDescribe describeMessage:
                    HandleDescribe(listener, message);
                    RaiseReceivedRtspMessage(sender, new RtspMessageEventArgs(message));
                    return;
                case RtspRequestSetup setupMessage:
                    HandleSetup(listener, setupMessage);
                    RaiseReceivedRtspMessage(sender, new RtspMessageEventArgs(message));
                    return;
            }

            // handle message needing session from here
            var connection = ConnectionBySessionId(message.Session);

            // The session must belong to the connection the request arrived on, otherwise any client could
            // control (and TEARDOWN) another client's session just by naming its session ID.
            if (connection != null && connection.Listener != listener)
            {
                _logger.LogWarning("Session {sessionId} does not belong to {remoteEndPoint}, rejecting", message.Session, listener.RemoteEndPoint);
                connection = null;
            }

            if (connection is null)
            {
                // Session ID was not found in the list of Sessions. Send a 454 error
                RtspResponse notFound = message.CreateResponse();
                notFound.ReturnCode = 454; // Session Not Found
                listener.SendMessage(notFound);
                return;
            }

            switch (message)
            {
                case RtspRequestPlay playMessage:
                    {
                        // Where the client asked to play from, and how fast. A live stream can do
                        // neither, and says so rather than starting from the beginning and hoping.
                        if (!TryStartPlaying(listener, playMessage, streamSource, out string range, out string scale))
                        {
                            return;
                        }

                        // 'RTP-Info: url=rtsp://192.168.1.195:8557/h264/track1;seq=33026;rtptime=3014957579,url=rtsp://192.168.1.195:8557/h264/track2;seq=42116;rtptime=3335975101'
                        // One entry per stream that was actually set up, naming that track's control
                        // URL. Both entries used to be sent whatever the source held, so a video only
                        // stream announced an audio track that had never been set up and never would
                        // send, under the session URL rather than either track's own.
                        // The rtptime is what pairs a track's RTP clock with the start of the range
                        // above, and without it a receiver has nothing to line the tracks up by until
                        // the first sender report arrives. It is the timestamp of the last frame this
                        // track produced: the first frame this client receives is the next one, so
                        // the pairing is out by at most a frame, and it is what a live source can
                        // honestly say. A track that has produced nothing yet says nothing, rather
                        // than naming a time that means nothing.
                        // A client listening to a group has no stream of its own, so what it is told
                        // about is the group's - which is the numbering it will actually receive.
                        RTPStream[] playing = connection.Streams
                            .Select((stream, trackId) => stream.IsMulticast
                                ? streamSource.Multicast?.Sender.Streams[trackId]
                                : stream.RtpChannel != null ? stream : null)
                            .ToArray();

                        string rtpInfo = string.Join(",",
                            playing
                                .Select((stream, trackId) => new { stream, trackId })
                                .Where(x => x.stream != null)
                                .Select(x =>
                                {
                                    // The track with this ID, not the first track of the kind that
                                    // ID happens to cast to. Casting it meant a stream with two
                                    // video tracks reported the second one under the first audio
                                    // track's control URL, or under the session URL when there was
                                    // no audio track to find.
                                    string control = streamSource.GetTrackControl(streamSource.TrackById(x.trackId));
                                    string entry = $"url={TrackControlUri(message.RtspUri, control)};seq={x.stream.SequenceNumber}";

                                    if (streamSource.TryGetLastRtpTimestamp(x.trackId, out uint rtpTimestamp))
                                    {
                                        entry += $";rtptime={rtpTimestamp}";
                                    }

                                    return entry;
                                }));

                        // Send the reply
                        RtspResponse playResponse = message.CreateResponse();
                        playResponse.AddHeader("Range: " + range);

                        if (scale != null)
                        {
                            playResponse.AddHeader("Scale: " + scale);
                        }

                        if (!string.IsNullOrEmpty(rtpInfo))
                        {
                            playResponse.AddHeader("RTP-Info: " + rtpInfo);
                        }
                        // Answer and start playing under this connection's send lock, which the media
                        // path takes too. Done outside it, a sample produced between the response
                        // going out and the session being marked as playing was dropped, so a client
                        // that fed the moment its PLAY was answered lost whatever fell in that
                        // window; and marking it first without the lock would let the media overtake
                        // the response on the wire. It is the connection's lock rather than the
                        // server's, so answering a slow client does not stall everyone else.
                        lock (connection.SendLock)
                        {
                            foreach (var stream in connection.Streams)
                            {
                                if (stream.RtpChannel != null)
                                {
                                    stream.MustSendRtcpPacket = true;
                                }
                            }

                            // Marked as playing before the reply goes out, not after. What keeps the
                            // media behind the reply is this lock, which every write to this
                            // connection takes - so a producer that sees the session playing while
                            // the reply is still being written waits here and goes out after it.
                            // Setting the flag afterwards instead left a window where the client had
                            // the reply and fed a sample, and the sample was turned away for a
                            // session that was not marked as playing yet.
                            connection.Play = true;
                            connection.HasEverPlayed = true;

                            listener.SendMessage(playResponse);
                        }

                        // Only now is it known which stream this connection is watching, so this is
                        // where it learns what that stream can be expected to produce and what it
                        // may fall back on.
                        RTSPStreamSource watching = streamSource;
                        connection.Outbound.StreamProducesKeyFrames = () => watching.HasProducedKeyFrame;

                        if (streamSource.KeepLastKeyFrame)
                        {
                            connection.Outbound.LastKeyFrame = () => watching.LastKeyFrameOrNull();
                        }

                        // Whatever was produced while this client was still setting up has been
                        // waiting on its queue rather than being thrown away. It can go now, after
                        // the reply and the flag so that it cannot overtake the response.
                        connection.Outbound.Resume();

                        // Outside the connection's lock, because the group is not this connection and
                        // taking one lock while holding another is how the two orders meet.
                        StartMulticastIfListening(connection, streamSource);

                        RaiseReceivedRtspMessage(sender, new RtspMessageEventArgs(message, connection));
                    }
                    return;
                case RtspRequestPause pauseMessage:
                    {
                        connection.Play = false;

                        RtspResponse pauseResponse = message.CreateResponse();

                        // A stream that can be moved about is stopped where it is, so that playing
                        // again carries on from there rather than from wherever it would have reached
                        // had it been left running. A live one is not stopped: the world goes on.
                        IPlaybackControl playback = streamSource.PlaybackControl;

                        if (playback != null && NobodyElseIsPlaying(streamSource, connection))
                        {
                            try
                            {
                                playback.Pause();

                                // where it stopped, which is what a client needs in order to know
                                // what it has and has not seen
                                pauseResponse.AddHeader("Range: " + NptRange.Format(playback.Position, null));
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "Error pausing {streamID}", streamSource.StreamID);
                            }
                        }

                        listener.SendMessage(pauseResponse);
                        RaiseReceivedRtspMessage(sender, new RtspMessageEventArgs(message, connection));
                    }
                    return;
                case RtspRequestGetParameter getParameterMessage:
                    {
                        // Create the response to GET_PARAMETER
                        RtspResponse getParameterResponse = message.CreateResponse();
                        listener.SendMessage(getParameterResponse);
                        RaiseReceivedRtspMessage(sender, new RtspMessageEventArgs(message, connection));
                    }
                    return;
                case RtspRequestSetParameter setParameterMessage:
                    {
                        // With no body this is the keepalive that ONVIF clients send, and answering
                        // it is all that is wanted. With a body it is asking to set something, and
                        // this server has no parameters to set - so say that rather than pretend.
                        RtspResponse setParameterResponse = message.CreateResponse();

                        if (setParameterMessage.Data.Length > 0)
                        {
                            setParameterResponse.ReturnCode = 451; // Parameter Not Understood
                        }

                        listener.SendMessage(setParameterResponse);
                        RaiseReceivedRtspMessage(sender, new RtspMessageEventArgs(message, connection));
                    }
                    return;
                case RtspRequestTeardown teardownMessage:
                    {
                        // Acknowledge before dropping the connection. RFC 2326 requires a response to
                        // TEARDOWN, and RemoveSession disposes this listener as part of the cleanup.
                        listener.SendMessage(message.CreateResponse());

                        RemoveSession(connection);

                        RaiseReceivedRtspMessage(sender, new RtspMessageEventArgs(message, connection));
                    }
                    return;
                default:
                    {
                        // Not reached while this and IsImplemented agree, and here so that they
                        // cannot quietly stop agreeing: a method added to one and not the other is
                        // answered rather than dropped.
                        RtspResponse unhandled = message.CreateResponse();
                        unhandled.ReturnCode = 501; // Not Implemented
                        listener.SendMessage(unhandled);
                    }
                    return;
            }
        }

        /// <summary>
        /// Holds a failed attempt for as long as the throttle says, then answers it.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The connection reads nothing more until this completes, so it delays this client and
        /// nothing else. That is the whole mechanism: the cost of a guess is paid by whoever is
        /// guessing, and a client cannot get round it by sending its next guess without waiting for
        /// the answer to the last.
        /// </para>
        /// <para>
        /// A timer, not a sleep. The handler runs on the thread pool, and a sleep held a pool thread
        /// for every guess being held: a client guessing on many connections at once - up to
        /// <see cref="MaxConnections"/> of them - starved every other client's requests of the
        /// threads they are handled on, and the whole server stopped answering.
        /// </para>
        /// </remarks>
        private async Task RejectAuthenticationAfterAsync(TimeSpan delay, string throttleKey, RtspListener listener,
            RtspRequest message, string challenge)
        {
            _logger.LogDebug("Holding a failed authentication from {address} for {delay}", throttleKey, delay);

            try
            {
                CancellationToken stopping;
                try
                {
                    stopping = _stopping?.Token ?? CancellationToken.None;
                }
                catch (ObjectDisposedException)
                {
                    stopping = new CancellationToken(true);
                }

                try
                {
                    await Task.Delay(delay, stopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The server is going away, which is a fine reason to stop waiting. Its
                    // connections are being closed, this one with them, so there is no one to
                    // answer: the guess goes unanswered rather than early.
                    listener.Dispose();
                    return;
                }

                RejectAuthentication(listener, message, challenge, staleNonce: false);
            }
            catch (IOException ex)
            {
                _logger.LogDebug(ex, "The client {address} left before its failed authentication was answered", throttleKey);
            }
            catch (Exception ex)
            {
                // Nothing is to come out of here. The listener ends the connection on a task that
                // fails, and this is the end the connection is already heading for.
                _logger.LogError(ex, "Error answering a failed authentication from {address}", throttleKey);
                listener.Dispose();
            }
        }

        /// <summary>
        /// Answers a request whose authentication failed: a fresh challenge, and for anything but a
        /// stale nonce, the end of the connection.
        /// </summary>
        private void RejectAuthentication(RtspListener listener, RtspRequest message, string challenge, bool staleNonce)
        {
            RtspResponse authorizationResponse = message.CreateResponse();
            authorizationResponse.AddHeader("WWW-Authenticate: " + challenge
                + (staleNonce ? ", stale=\"true\"" : string.Empty));
            authorizationResponse.ReturnCode = 401;
            listener.SendMessage(authorizationResponse);

            if (staleNonce)
            {
                // The connection stays: tearing it down would end a session the client is
                // entitled to continue, and it is what the client sees as the server
                // hanging up on it mid stream.
                _logger.LogDebug("Challenging {remoteEndPoint} again, its nonce has expired", listener.RemoteEndPoint);
                return;
            }

            // Taken off the books properly rather than just dropped from the list. A
            // connection that had already started playing is also in the stream source's
            // list and owns UDP sockets; leaving those behind kept it streaming to nobody,
            // invisible to both the idle sweep and the connection limit.
            var unauthorized = new List<PendingTeardown>();

            lock (_connectionList)
            {
                foreach (var staleConnection in _connectionList.Where(c => c.Listener == listener).ToArray())
                {
                    DetachSession(staleConnection, unauthorized);
                }
            }

            FinishTeardowns(unauthorized);

            listener.Dispose();
        }

        /// <summary>
        /// Asks whoever is listening whether this client may have this stream, and answers the
        /// client itself if the answer is no.
        /// </summary>
        /// <returns>True if the request should go ahead.</returns>
        private bool IsAuthorizedForStream(RtspListener listener, RtspRequest message, string streamId, string authenticatedUser)
        {
            EventHandler<StreamAuthorizationEventArgs> handler = AuthorizeStream;

            if (handler == null)
            {
                // Nobody is deciding, so authentication is the only gate - which is what this server
                // did before there was anywhere to decide.
                return true;
            }

            var args = new StreamAuthorizationEventArgs(streamId, message, listener.RemoteEndPoint, authenticatedUser);

            try
            {
                handler(this, args);
            }
            catch (Exception ex)
            {
                // A handler that cannot answer must not be a way in. This is the one place where
                // swallowing an exception from someone else's code would hand out the thing it was
                // asked to protect, so this one refuses instead.
                _logger.LogError(ex, "An AuthorizeStream handler threw for {streamID}, refusing the request", streamId);
                args.Deny(500);
            }

            if (args.IsAuthorized)
            {
                return true;
            }

            _logger.LogWarning("Refusing {method} on {streamID} from {remoteEndPoint} for {user}: not authorized",
                message.RequestTyped, streamId, listener.RemoteEndPoint, authenticatedUser ?? "an unauthenticated client");

            RtspResponse denied = message.CreateResponse();
            denied.ReturnCode = args.DeniedStatusCode;

            // A 401 is an invitation to try again as somebody else, so it carries the challenge that
            // says how. Anything else is final and does not.
            if (args.DeniedStatusCode == 401)
            {
                string[] nonces = _nonces;

                if (nonces.Length > 0)
                {
                    denied.AddHeader("WWW-Authenticate: " + BuildChallenge(nonces[0]));
                }
            }

            listener.SendMessage(denied);
            return false;
        }

        private void HandleSetup(RtspListener listener, RtspRequestSetup setupMessage)
        {
            // Check the RTSP transport
            // If it is UDP or Multicast, create the sockets
            // If it is RTP over RTSP we send data via the RTSP Listener

            // FIXME client may send more than one possible transport.
            // very rare
            RtspTransport transport;
            try
            {
                // A SETUP that names no transport at all is not asking for a default one. The parsed
                // form of an absent header is a transport like any other - and its multicast flag
                // happens to be set - so without this a client that said nothing would be answered
                // with a multicast group it never asked to join.
                if (!setupMessage.Headers.ContainsKey(RtspHeaderNames.Transport))
                {
                    _logger.LogWarning("SETUP from {remoteEndPoint} named no transport", listener.RemoteEndPoint);
                    SendUnsupportedTransport(listener, setupMessage);
                    return;
                }

                RtspTransport[] transports = setupMessage.GetTransports();
                transport = transports.Length > 0 ? transports[0] : null;
            }
            catch (Exception ex)
            {
                // the Transport header is client supplied, so failing to parse it is their error
                _logger.LogWarning(ex, "Could not parse the Transport header from {remoteEndPoint}", listener.RemoteEndPoint);
                SendUnsupportedTransport(listener, setupMessage);
                return;
            }

            // Construct the Transport: reply from the Server to the client
            RtspTransport transportReply = null;
            IRtpTransport rtpTransport = null;

            // Set when this SETUP is for a group rather than for a stream of this client's own. The
            // client's own stream is not reached until further down, where the session is looked up.
            MulticastDelivery multicastDelivery = null;


            RTSPStreamSource streamSource = GetStreamSource(setupMessage.RtspUri);
            if (streamSource == null)
            {
                // track not found
                RtspResponse setupResponse = setupMessage.CreateResponse();
                setupResponse.ReturnCode = 404;
                listener.SendMessage(setupResponse);
                return;
            }

            // Whichever track this URL names, of however many the stream has and whatever kind they
            // are. It used to be a choice between the video one and the audio one, which is a stream
            // with exactly one of each.
            ITrack setupTrack = null;

            foreach (ITrack candidate in streamSource.Tracks)
            {
                if (AddressesTrack(setupMessage.RtspUri, streamSource.GetTrackControl(candidate)))
                {
                    setupTrack = candidate;
                    break;
                }
            }

            if (setupTrack == null)
            {
                // track not found
                RtspResponse setupResponse = setupMessage.CreateResponse();
                setupResponse.ReturnCode = 404;
                listener.SendMessage(setupResponse);
                return;
            }

            uint trackSSRC = setupTrack.SSRC;
            int trackId = setupTrack.ID;
            TrackType trackType = setupTrack.Kind;

            if (transport == null)
            {
                // no transport we could even look at
                SendUnsupportedTransport(listener, setupMessage);
                return;
            }

            // SAVP means the media is encrypted under a key the client can only have got from the
            // SDP. A SETUP that skipped DESCRIBE has no key, so there is nothing we could send that
            // it could read - and sending it unprotected instead would quietly undo the encryption
            // the server was configured for, which is what used to happen.
            if (setupTrack.RtpProfile == RtpProfiles.SAVP)
            {
                bool wantsMulticast = transport != null
                    && transport.LowerTransport == RtspTransport.LowerTransportType.UDP
                    && transport.IsMulticast;

                // One key and several senders is safe only where the senders differ in their SSRC,
                // which is what the keystream is worked out from. A track that forwards what it
                // receives keeps the SSRC and the numbering of whatever produced it, so every client
                // would send identical packets under the one key - two plaintexts under one
                // keystream, which anyone holding both could unwind. A group is still fine: there is
                // one sender, whatever SSRC it uses.
                if (streamSource.SharedSrtpKey && !wantsMulticast && PreservesSourceHeaders(setupTrack))
                {
                    _logger.LogWarning(
                        "Refusing a unicast SETUP of {trackType} on {streamID} from {remoteEndPoint}: it forwards the source's own headers, which every client would then send under the one shared key",
                        trackType, streamSource.StreamID, listener.RemoteEndPoint);
                    SendUnsupportedTransport(listener, setupMessage);
                    return;
                }

                RTSPConnection existingConnection = ConnectionByListener(listener);
                if (existingConnection == null || existingConnection.StreamFor(trackId).Context == null)
                {
                    _logger.LogWarning(
                        "Refusing SETUP of the SAVP track {trackType} from {remoteEndPoint}: there are no SRTP keys for it, the client did not DESCRIBE first",
                        trackType, listener.RemoteEndPoint);

                    RtspResponse noKeysResponse = setupMessage.CreateResponse();
                    noKeysResponse.ReturnCode = 400; // Bad Request
                    listener.SendMessage(noKeysResponse);
                    return;
                }
            }

            if (transport.LowerTransport == RtspTransport.LowerTransportType.TCP)
            {
                if (transport.Interleaved == null)
                {
                    // interleaved channels are required for RTP over RTSP, and the header is
                    // client supplied, so a missing one is answered rather than dereferenced
                    _logger.LogWarning("SETUP from {remoteEndPoint} asked for TCP without interleaved channels", listener.RemoteEndPoint);
                    SendUnsupportedTransport(listener, setupMessage);
                    return;
                }

                var tcpTransport = new RtpTcpTransport(listener)
                {
                    DataChannel = transport.Interleaved.First,
                    ControlChannel = transport.Interleaved.Second,
                };
                // the client's RTCP over the connection - its receiver reports, sent every few seconds - counts as a keepalive,
                //  as it does over UDP (RFC 2326 12.37): with only its RTSP requests counted, a client that sent them late because
                //  its host was busy had its session dropped at the session timeout while it was still receiving
                tcpTransport.ControlReceived += (localSender, localE) =>
                {
                    using (localE.Data)
                    {
                        try
                        {
                            ConnectionByRtpTransport(localSender as IRtpTransport)?.UpdateKeepAlive();
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "Error handling RTCP over the connection");
                        }
                    }
                };
                tcpTransport.Start();
                rtpTransport = tcpTransport;
                // RTP over RTSP mode
                transportReply = new RtspTransport()
                {
                    SSrc = trackSSRC.ToString("X8"), // Convert to Hex, padded to 8 characters,
                    LowerTransport = RtspTransport.LowerTransportType.TCP,
                    Interleaved = new PortCouple(transport.Interleaved.First, transport.Interleaved.Second)
                };
            }
            else if (transport.LowerTransport == RtspTransport.LowerTransportType.UDP && !transport.IsMulticast)
            {
                if (transport.ClientPort == null)
                {
                    // we have nowhere to send the RTP without the client's ports
                    _logger.LogWarning("SETUP from {remoteEndPoint} asked for UDP without a client port", listener.RemoteEndPoint);
                    SendUnsupportedTransport(listener, setupMessage);
                    return;
                }

                // RTP over UDP mode
                // Create a pair of UDP sockets - One is for the Data (eg Video/Audio), one is for the RTCP
                RtpUdpTransport udpPair;
                try
                {
                    udpPair = AllocateUdpPair(MediaFamily(listener.RemoteEndPoint.Address));
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is SocketException)
                {
                    // Every pair in the range is taken. Tell the client rather than letting this
                    // surface as an unhandled error, and let it fall back to a TCP transport.
                    // UDPSocket scans the range itself, swallowing the SocketException from each
                    // port it cannot bind, and reports the range being used up as an
                    // InvalidOperationException - so it is that, not a SocketException, that
                    // normally arrives here.
                    _logger.LogError(ex, "Ran out of UDP ports for SETUP from {remoteEndPoint}", listener.RemoteEndPoint);
                    SendUnsupportedTransport(listener, setupMessage);
                    return;
                }
                string destination = MediaDestination(listener.RemoteEndPoint.Address);
                udpPair.SetDataDestination(destination, transport.ClientPort.First);
                udpPair.SetControlDestination(destination, transport.ClientPort.Second);
                udpPair.ControlReceived += (localSender, localE) =>
                {
                    // This runs on the library's receive thread, so anything that escapes is an
                    // unhandled exception on a thread we do not own. The payload is handed back
                    // whatever happens, rather than only when nothing went wrong.
                    using (localE.Data)
                    {
                        try
                        {
                            // RTCP data received
                            _logger.LogDebug("RTCP data received {localSender} {length}", localSender, localE.Data.Data.Length);
                            var connection = ConnectionByRtpTransport(localSender as IRtpTransport);
                            connection?.UpdateKeepAlive();

                            // And read, rather than only counted as a sign of life. What a client
                            // says about how the media is reaching it is the only account of that
                            // there is: every packet this server sent, it sent successfully.
                            ReadReceptionReports(connection, localE.Data.Data.Span);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Error handling an RTCP packet");
                        }
                    }
                };
                udpPair.Start(); // start listening for data on the UDP ports

                // Pass the Port of the two sockets back in the reply
                transportReply = new RtspTransport()
                {
                    SSrc = trackSSRC.ToString("X8"), // Convert to Hex, padded to 8 characters,
                    LowerTransport = RtspTransport.LowerTransportType.UDP,
                    IsMulticast = false,
                    ServerPort = new PortCouple(udpPair.DataPort, udpPair.ControlPort),
                    ClientPort = transport.ClientPort
                };

                rtpTransport = udpPair;
            }
            else if (transport.LowerTransport == RtspTransport.LowerTransportType.UDP && transport.IsMulticast)
            {
                if (!MulticastEnabled)
                {
                    _logger.LogWarning("Refusing multicast SETUP from {remoteEndPoint}, multicast is turned off on this server",
                        listener.RemoteEndPoint);
                    SendUnsupportedTransport(listener, setupMessage);
                    return;
                }

                // Protecting a group needs a key everyone in it holds. Without one, each client has
                // been handed a key of its own in its own SDP, and none of them could read a stream
                // sent under any of the others.
                if (setupTrack.RtpProfile == RtpProfiles.SAVP && !streamSource.SharedSrtpKey)
                {
                    _logger.LogWarning(
                        "Refusing multicast SETUP of the protected track {trackType} from {remoteEndPoint}: its SRTP key belongs to each client, set SharedSrtpKey on the stream for a key the group can share",
                        trackType, listener.RemoteEndPoint);
                    SendUnsupportedTransport(listener, setupMessage);
                    return;
                }

                // A group is one address, and a client can only join one of its own family. Telling
                // an IPv6 client to listen to an IPv4 group names somewhere it cannot go.
                if (!IPAddress.TryParse(MulticastAddress, out IPAddress group) ||
                    group.AddressFamily != MediaFamily(listener.RemoteEndPoint.Address))
                {
                    _logger.LogWarning(
                        "Refusing multicast SETUP from {remoteEndPoint}: the group {group} is not in the family this client arrived on",
                        listener.RemoteEndPoint, MulticastAddress);
                    SendUnsupportedTransport(listener, setupMessage);
                    return;
                }

                MulticastDelivery delivery;

                try
                {
                    delivery = JoinMulticastGroup(streamSource, setupTrack);
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is SocketException)
                {
                    _logger.LogWarning(ex, "Could not open a multicast group for {streamID} {trackType}",
                        streamSource.StreamID, trackType);
                    SendUnsupportedTransport(listener, setupMessage);
                    return;
                }

                // The client is told where to listen and is then left alone. It has no transport of
                // its own - the media goes to the group once, however many are listening - so its
                // stream is marked rather than given a channel, and the fan out passes over it.
                multicastDelivery = delivery;

                transportReply = new RtspTransport()
                {
                    SSrc = delivery.Sender.StreamFor(trackId).SSRC.ToString("X8"),
                    LowerTransport = RtspTransport.LowerTransportType.UDP,
                    IsMulticast = true,
                    Destination = delivery.GroupAddress,
                    Port = new PortCouple(delivery.PortOf(trackId), delivery.PortOf(trackId) + 1),
                    TTL = MulticastTimeToLive,
                };
            }

            if (transportReply != null)
            {
                // Update the stream within the session with transport information.
                // The SETUP applies to the connection it arrived on - matching on the remote address would
                // pick the wrong connection whenever two clients share a source address (localhost, NAT, ...).
                string copyOfSessionId;

                lock (_connectionList)
                {
                    var connection = _connectionList.Find(x => x.Listener == listener);
                    if (connection == null)
                    {
                        // the connection was dropped (eg. timed out) between arrival and handling of this SETUP
                        ReleaseTransport(rtpTransport);

                        // A group made for this client a moment ago, which it is now never going to
                        // listen to. Left alone it would go on holding its sockets with nobody to
                        // ever take it apart, since what takes a group apart is its last listener
                        // leaving and it would never have had one.
                        //
                        // Done here rather than outside the lock, which is where a group being shut
                        // down is normally seen to: nothing has ever been written to this one, so
                        // there is no writer to wait for.
                        if (multicastDelivery != null && multicastDelivery.Listeners.Count == 0)
                        {
                            RTSPConnection orphan = CloseMulticastGroup(streamSource);

                            if (orphan != null)
                            {
                                ReleaseUdpTransports(orphan);
                            }
                        }

                        RtspResponse goneResponse = setupMessage.CreateResponse();
                        goneResponse.ReturnCode = 454; // Session Not Found
                        listener.SendMessage(goneResponse);
                        return;
                    }

                    // In the SDP the H264/H265 video track is TrackID 0 and the Audio Track is TrackID 1
                    RTPStream stream = connection.StreamFor(trackId);

                    // The SSRC belongs to the stream this SETUP is for. Putting it on the connection
                    // meant the second SETUP overwrote the first, so both streams went out under one
                    // SSRC while each SETUP reply had announced a different one.
                    //
                    // Where the key belongs to the stream, every client holds the same one, and what
                    // keeps that safe is that no two senders share an SSRC - so a client sent the
                    // media one to one is given one nothing has used before. A client listening to a
                    // group sends nothing itself and takes the group's.
                    stream.SSRC = streamSource.SharedSrtpKey && multicastDelivery == null
                        ? streamSource.ReserveSsrc()
                        : trackSSRC;

                    // and the reply has to name the one it will actually hear
                    transportReply.SSrc = stream.SSRC.ToString("X8");
                    stream.RequiresSrtp = setupTrack.RtpProfile == RtpProfiles.SAVP;

                    // a repeated SETUP for the same track would otherwise leak the sockets of the previous one
                    if (stream.RtpChannel != null && !ReferenceEquals(stream.RtpChannel, rtpTransport))
                    {
                        ReleaseTransport(stream.RtpChannel);
                    }

                    stream.RtpChannel = rtpTransport;

                    // A client listening to a group is counted rather than written to, so that the
                    // group lasts exactly as long as somebody wants it.
                    stream.IsMulticast = multicastDelivery != null;

                    if (multicastDelivery != null)
                    {
                        multicastDelivery.Listeners.Add(connection);
                    }

                    // When there is Video and Audio there are two SETUP commands.
                    // For the first SETUP command we will generate the connection.SessionId and return a SessionID in the Reply.
                    // For the 2nd command the client will send us the SessionID.
                    if (string.IsNullOrEmpty(connection.SessionId))
                    {
                        connection.SessionId = RandomGenerator.NextHexToken(SESSION_ID_BYTES);
                    }

                    // Copy the Session ID, as we use it in the reply
                    copyOfSessionId = connection.SessionId;
                }

                RtspResponse setupResponse = setupMessage.CreateResponse();
                setupResponse.Headers[RtspHeaderNames.Transport] = transportReply.ToString();
                setupResponse.Session = copyOfSessionId;
                // with no timeout, none is named: the client takes that to mean 60 seconds and keeps sending its keepalives
                TimeSpan sessionTimeout = SessionTimeout;
                if (sessionTimeout > TimeSpan.Zero)
                {
                    setupResponse.Timeout = (int)Math.Min(int.MaxValue, Math.Ceiling(sessionTimeout.TotalSeconds));
                }
                listener.SendMessage(setupResponse);
            }
            else
            {
                RtspResponse setupResponse = setupMessage.CreateResponse();

                // unsupported transport
                setupResponse.ReturnCode = 461;
                listener.SendMessage(setupResponse);
            }
        }

        /// <summary>
        /// Tells the client we cannot provide the transport it asked for, instead of leaving it
        /// waiting on a connection we dropped.
        /// </summary>
        private static void SendUnsupportedTransport(RtspListener listener, RtspRequest setupMessage)
        {
            RtspResponse setupResponse = setupMessage.CreateResponse();
            setupResponse.ReturnCode = 461; // Unsupported Transport
            listener.SendMessage(setupResponse);
        }

        private void HandleDescribe(RtspListener listener, RtspRequest message)
        {
            _logger.LogDebug("Request for {RtspUri}", message.RtspUri);

            // TODO. Check the requested URL is valid. In this example we accept any RTSP URL

            var StreamSource = GetStreamSource(message.RtspUri);

            // if the SPS and PPS are not defined yet, we have to return an error
            if (!StreamSource.Tracks.Any() || StreamSource.Tracks.Any(track => !track.IsReady))
            {
                RtspResponse describeResponse2 = message.CreateResponse();
                describeResponse2.ReturnCode = 400; // 400 Bad Request
                listener.SendMessage(describeResponse2);
                return;
            }

            string sdp = GenerateSDP(StreamSource, listener);
            if (sdp == null)
            {
                // the connection went away between this request arriving and being handled
                RtspResponse goneResponse = message.CreateResponse();
                goneResponse.ReturnCode = 454; // Session Not Found
                listener.SendMessage(goneResponse);
                return;
            }

            byte[] sdpBytes = Encoding.UTF8.GetBytes(sdp);

            // Create the response to DESCRIBE
            // This must include the Session Description Protocol (SDP)
            RtspResponse describeResponse = message.CreateResponse();

            describeResponse.AddHeader("Content-Base: " + message.RtspUri);
            describeResponse.AddHeader("Content-Type: application/sdp");
            describeResponse.Data = sdpBytes;
            describeResponse.AdjustContentLength();
            listener.SendMessage(describeResponse);
        }

        /// <summary>
        /// The "a=crypto" attribute for a stream, deriving the SRTP keys it announces.
        /// </summary>
        /// <remarks>
        /// The key lives in the SDP, which is why it is made here: a client that never receives the
        /// SDP has no way to read anything the server would send it.
        /// </remarks>
        private string BuildCryptoAttribute(RTSPStreamSource streamSource, RTPStream stream, int trackId)
        {
            if (string.IsNullOrEmpty(SrtpCryptoSuite))
            {
                throw new InvalidOperationException(
                    "A track asked for the SAVP profile but the server has no SRTP crypto suite configured. " +
                    "Pass one to the RTSPServer constructor, or leave the track on AVP.");
            }

            WarnIfSrtpKeysTravelInTheClear();

            // A stream whose key belongs to the stream derives it once and announces the same one to
            // everybody, which is the only way a group can read what is sent to it. The client's own
            // stream is given the same keys, so that the SETUP which follows can tell this client has
            // been told them.
            RTPStream keyHolder = streamSource.SharedSrtpKey ? streamSource.GroupKey(trackId) : stream;

            byte[] masterKeySalt = keyHolder.PrepareSrtpContext(SrtpCryptoSuite);

            if (!ReferenceEquals(keyHolder, stream))
            {
                // The keys, not the context. Every sender on a stream that shares a key still needs
                // its own crypto state, or the two advance it past each other and neither can be read.
                stream.Context = keyHolder.CreateSeparateContext();
            }

            var mki = keyHolder.Context.EncodeRtpContext.Mki;

            string optionalMki = "";
            if (mki.Length > 0)
            {
                // ffplay does not seem to support MKI or any optional parameters in crypto
                // appending a zero byte at the end to yield always positive value of the BigInteger
                optionalMki = $"|{new BigInteger(mki.ToArray())}:{mki.Length}";
            }

            // https://www.rfc-editor.org/rfc/rfc4568.txt
            return $"a=crypto:1 {SrtpCryptoSuite} inline:{Convert.ToBase64String(masterKeySalt)}{optionalMki}";
        }

        /// <summary>
        /// Whether the warning about SRTP keys on a plaintext connection has already been given.
        /// </summary>
        private int _warnedAboutSrtpInTheClear;

        /// <summary>
        /// Says, once, that the keys this server is about to hand out are not protected on the way.
        /// </summary>
        /// <remarks>
        /// SRTP as RFC 4568 describes it puts the master key in the SDP, so the DESCRIBE that
        /// carries it has to be encrypted or the key is readable by anyone on the path - and with
        /// the key, so is every packet it protects. Configured without a TLS certificate, the
        /// encryption is therefore decorative, and nothing downstream would report it. The same
        /// warning is given for Basic authentication without TLS, and for the same reason.
        /// </remarks>
        private void WarnIfSrtpKeysTravelInTheClear()
        {
            if (TlsCertificate != null)
            {
                return;
            }

            // Once per server. This is reached from DESCRIBE, so per client and per track otherwise.
            if (Interlocked.Exchange(ref _warnedAboutSrtpInTheClear, 1) != 0)
            {
                return;
            }

            _logger.LogWarning(
                "SRTP is configured but this server has no TLS certificate. The master key is carried in the SDP, " +
                "so anyone who can read the DESCRIBE can read the media it protects. Configure a TLS certificate " +
                "and offer the stream over rtsps://.");
        }

        /// <summary>
        /// Adds an "a=crypto" attribute to each media section of an overridden SDP whose track asked
        /// for SAVP and that does not already carry one.
        /// </summary>
        /// <remarks>
        /// The keys are per connection, so this runs per DESCRIBE rather than once when the SDP is
        /// set. A section that already has a crypto attribute is left alone - whoever wrote that SDP
        /// is managing the keys themselves, and SETUP will tell them if the server disagrees.
        /// </remarks>
        private string AddMissingCryptoAttributes(string sdp, RTSPStreamSource streamSource, RTSPConnection connection)
        {
            if (!streamSource.Tracks.Any(track => track.RtpProfile == RtpProfiles.SAVP))
            {
                // nothing to add, so hand back exactly what we were given rather than reformatting it
                return sdp;
            }

            var lines = new List<string>();
            using (var textReader = new StringReader(sdp))
            {
                string line;
                while ((line = textReader.ReadLine()) != null)
                {
                    lines.Add(line);
                }
            }

            // Sections are matched to tracks by their media type, not their position. An SDP that
            // lists audio before video used to get each track's keys written into the other one's
            // section, so the client decrypted with the wrong key and simply saw nothing.
            List<RTSPStreamSource.MediaSection> sections = RTSPStreamSource.ParseMediaSections(sdp);
            List<ITrack> describes = streamSource.TrackOfEachSection(sections);

            StringBuilder builder = new StringBuilder();
            int mediaSection = -1;

            foreach (string line in lines)
            {
                builder.Append(line).Append(SDP_LINE_ENDING);

                if (!line.StartsWith("m="))
                {
                    continue;
                }

                mediaSection++;

                if (mediaSection >= sections.Count || sections[mediaSection].HasCrypto)
                {
                    continue;
                }

                ITrack track = mediaSection < describes.Count ? describes[mediaSection] : null;

                if (track != null && track.RtpProfile == RtpProfiles.SAVP)
                {
                    RTPStream stream = connection.StreamFor(track.ID);
                    builder.Append(BuildCryptoAttribute(streamSource, stream, track.ID)).Append(SDP_LINE_ENDING);
                }
            }

            return builder.ToString();
        }

        /// <summary>
        /// The control URL of one track, built from the control attribute the SDP advertises.
        /// </summary>
        private static string TrackControlUri(Uri sessionUri, string control)
        {
            if (string.IsNullOrEmpty(control))
            {
                return sessionUri.ToString();
            }

            // a control attribute is allowed to be a whole URL, in which case it stands alone
            if (Uri.TryCreate(control, UriKind.Absolute, out Uri absolute))
            {
                return absolute.ToString();
            }

            return sessionUri.ToString().TrimEnd('/') + "/" + control.TrimStart('/');
        }

        /// <summary>
        /// Whether a SETUP URI addresses the track with the given control attribute.
        /// </summary>
        private static bool AddressesTrack(Uri setupUri, string control)
        {
            if (setupUri == null || string.IsNullOrEmpty(control))
            {
                return false;
            }

            if (Uri.TryCreate(control, UriKind.Absolute, out Uri absolute))
            {
                return string.Equals(setupUri.ToString().TrimEnd('/'), absolute.ToString().TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase);
            }

            string path = setupUri.AbsolutePath.TrimEnd('/');
            string wanted = control.Trim('/');

            return path.EndsWith("/" + wanted, StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, wanted, StringComparison.OrdinalIgnoreCase);
        }

        private RTSPStreamSource GetStreamSource(Uri rtspUri)
        {
            string streamID = rtspUri.AbsolutePath.TrimStart('/').Split('/').First();
            return GetStreamSource(streamID);
        }

        /// <remarks>
        /// Takes the connection list lock, which also guards <see cref="StreamSources"/>. The lock is
        /// re-entrant, so callers that already hold it can call this too.
        /// </remarks>
        private RTSPStreamSource GetStreamSource(string streamID)
        {
            lock (_connectionList)
            {
                // Written out rather than with a lambda. This is asked twice for every frame of
                // every stream - once to find out whether anyone is listening and once to hand the
                // frame over - and a lambda that reads streamID captures it, so each call made a
                // closure and a delegate to throw away.
                for (int i = 0; i < StreamSources.Count; i++)
                {
                    RTSPStreamSource candidate = StreamSources[i];

                    if (candidate.StreamID == streamID)
                    {
                        return candidate;
                    }
                }

                return null;
            }
        }

        private string GenerateSDP(RTSPStreamSource streamSource, RtspListener listener)
        {
            RTSPConnection connection = ConnectionByListener(listener);
            if (connection == null)
            {
                // dropped between the request arriving and being handled
                return null;
            }

            if (!string.IsNullOrEmpty(streamSource.Sdp))
            {
                // An overridden SDP used to be handed back as it stood, which meant no SRTP keys were
                // ever derived for it - so a server configured for SAVP sent the media in the clear.
                return AddMissingCryptoAttributes(streamSource.Sdp, streamSource, connection);
            }

            StringBuilder sdp = new StringBuilder();

            // Generate the SDP
            // The sprop-parameter-sets provide the SPS and PPS for H264 video
            // The packetization-mode defines the H264 over RTP payloads used but is Optional
            sdp.Append("v=0\r\n");
            sdp.Append("o=user 123 0 IN IP4 0.0.0.0\r\n");
            sdp.Append($"s={SessionName}\r\n");
            sdp.Append("c=IN IP4 0.0.0.0\r\n");

            // How long the media runs, where it has an end. This is what says a stream can be moved
            // about at all: a client with no range in the description has no reason to think there
            // is anything to seek to, and will not offer it.
            TimeSpan? duration = streamSource.PlaybackControl?.Duration;

            if (duration.HasValue)
            {
                sdp.Append("a=range:").Append(NptRange.Format(TimeSpan.Zero, duration.Value)).Append(SDP_LINE_ENDING);
            }

            // Every track the stream carries, in the order it holds them - which is the order a
            // client will read them in, and the order the media sections have to be in for anything
            // matching them up by position to agree with this.
            foreach (ITrack track in streamSource.Tracks)
            {
                track.BuildSDP(sdp);

                if (track.RtpProfile == RtpProfiles.SAVP)
                {
                    sdp.Append(BuildCryptoAttribute(streamSource, connection.StreamFor(track.ID), track.ID))
                        .Append(SDP_LINE_ENDING);
                }
            }

            return sdp.ToString();
        }

        private RTSPConnection ConnectionByRtpTransport(IRtpTransport rtpTransport)
        {
            if (rtpTransport == null)
                return null;

            lock (_connectionList)
            {
                // Every stream, not just the first two. This used to read the connection's Video and
                // Audio properties, which are Streams[0] and Streams[1] - so RTCP arriving on the
                // UDP pair of any track after those two found no connection at all: its keepalive
                // was never refreshed, so the idle sweep dropped a session whose client was talking,
                // and its reception reports were thrown away.
                foreach (RTSPConnection connection in _connectionList)
                {
                    foreach (RTPStream stream in connection.Streams)
                    {
                        if (stream.RtpChannel == rtpTransport)
                        {
                            return connection;
                        }
                    }
                }

                return null;
            }
        }

        private RTSPConnection ConnectionBySessionId(string sessionId)
        {
            if (sessionId == null)
                return null;

            lock (_connectionList)
            {
                return _connectionList.Find(c => c.SessionId == sessionId);
            }
        }

        private RTSPConnection ConnectionByListener(RtspListener listener)
        {
            if (listener == null)
                return null;

            lock (_connectionList)
            {
                return _connectionList.Find(c => c.Listener == listener);
            }
        }

        public void SendRawRTP(RTSPConnection connection, RTPStream stream, List<Memory<byte>> rtpPackets)
        {
            SendRawRTP(connection, stream, rtpPackets, false);
        }

        /// <summary>
        /// Sends RTP packets to one connection.
        /// </summary>
        /// <param name="connection">The connection to send on.</param>
        /// <param name="stream">The stream of that connection the packets belong to.</param>
        /// <param name="rtpPackets">The packets to send.</param>
        /// <param name="preserveSourceHeaders">
        /// Leave the SSRC and sequence numbers already in the packets alone, for a track forwarding
        /// RTP produced elsewhere. Otherwise both are overwritten with this server's own.
        /// </param>
        public void SendRawRTP(RTSPConnection connection, RTPStream stream, List<Memory<byte>> rtpPackets, bool preserveSourceHeaders)
        {
            if (!TrySendRawRTP(connection, stream, rtpPackets, preserveSourceHeaders))
            {
                // outside the send lock: see RTSPConnection.SendLock for why that order matters
                RemoveSession(connection);
            }
        }

        /// <summary>
        /// Writes one queued frame. Runs on that connection's own writer thread.
        /// </summary>
        /// <remarks>
        /// The sequence numbers and the sender report are produced here rather than when the frame
        /// was queued, so that they describe what is actually going out and in what order - a frame
        /// dropped while waiting must not leave a gap in the numbering the client is given.
        /// </remarks>
        private void WriteQueuedFrame(RTSPConnection connection, QueuedFrame frame)
        {
            bool dropConnection = false;

            lock (connection.SendLock)
            {
                if (!connection.Play)
                {
                    return;
                }

                RTPStream stream = connection.Streams[frame.StreamType];
                if (stream.RtpChannel == null)
                {
                    return;
                }

                if (frame.PreserveSourceHeaders)
                {
                    stream.SSRC = frame.SourceSsrc;
                }

                // Trace, not debug, and asked first. This is a line per frame per client watching -
                // at twenty-five frames a second and five clients, a hundred and twenty-five lines a
                // second, each of which gathers its arguments into an array, boxes the two numbers
                // and builds a string. Measured, it was seven hundred bytes of garbage per frame per
                // client and the whole of what the server still allocated while streaming; the rest
                // of the send path came to sixty-four. Debug is for what happens once a request or
                // once a session, which is worth having on; this is the packet firehose.
                if (_logger.IsEnabled(LogLevel.Trace))
                {
                    _logger.LogTrace("Sending RTP session {sessionId} {TransportLogName} RTP timestamp={rtpTimestamp}. Sequence={sequenceNumber}",
                        connection.SessionId, TransportLogName(stream.RtpChannel), frame.RtpTimestamp, stream.SequenceNumber);
                }

                // Decided here rather than when the frame was queued, so the report describes what is
                // actually going out and when. A report that fails is not on its own a reason to drop
                // the connection - the packet that follows it will say so more reliably. Not with a
                // kept keyframe sent again, whose RTP timestamp is not now: see TakeReplayedKeyFrame.
                bool replayed = connection.Outbound != null && connection.Outbound.TakeReplayedKeyFrame(frame);
                if (!replayed && IsSenderReportDue(stream))
                {
                    if (SendRTCPSenderReport(frame.RtpTimestamp, connection, stream))
                    {
                        stream.MustSendRtcpPacket = false;
                        stream.LastSenderReportUtc = DateTime.UtcNow;
                    }
                }

                // The frame's own packets, sent as they are. They were copied into a list of this
                // connection's own, which is nothing beside the copy of every packet that used to
                // happen before that - and is just as unnecessary, since sending does not change
                // them.
                dropConnection = !TrySendRawRTP(connection, stream, frame.Packets.Items, frame.PreserveSourceHeaders);
            }

            // outside the send lock: see RTSPConnection.SendLock for why that order matters
            if (dropConnection)
            {
                RemoveSession(connection);
            }
        }

        /// <summary>
        /// Raised for each report a client sends about how the media is reaching it.
        /// </summary>
        /// <remarks>
        /// The one thing a sender cannot see for itself. Every packet it sent left successfully, so
        /// a stream that is arriving in pieces looks exactly like one that is not - until the
        /// receiver says otherwise.
        /// </remarks>
        public event EventHandler<ReceptionReportEventArgs> ReceptionReportReceived;

        /// <summary>
        /// Reads the report blocks out of RTCP a client sent, and records what they say.
        /// </summary>
        /// <remarks>
        /// Reports about SSRCs this connection is not sending under are passed over: a compound
        /// packet may carry blocks about several sources, and only the ones about this server's own
        /// streams mean anything here.
        /// </remarks>
        private void ReadReceptionReports(RTSPConnection connection, ReadOnlySpan<byte> rtcp)
        {
            if (connection == null)
            {
                return;
            }

            foreach (var (reporter, block) in RTCPUtilities.ReadReportBlocks(rtcp))
            {
                ReadOneReport(connection, reporter, block);
            }
        }

        private void ReadOneReport(RTSPConnection connection, uint reporter, ReportBlock block)
        {
            uint aboutSsrc = block.SSRC;

            RTPStream stream = null;
            int trackId = -1;

            RTPStream[] streams = connection.Streams;

            for (int i = 0; i < streams.Length; i++)
            {
                if (streams[i] != null && streams[i].SSRC == aboutSsrc && streams[i].RtpChannel != null)
                {
                    stream = streams[i];
                    trackId = i;
                    break;
                }
            }

            if (stream == null)
            {
                // about something this connection is not sending
                return;
            }

            double fractionLost = block.FractionLost / 256.0;
            int cumulative = block.CumulativeLost;
            uint highest = block.ExtendedHighestSequence;
            uint jitter = block.Jitter;
            uint lastSenderReport = block.LastSenderReport;
            uint delaySince = block.DelaySinceLastSenderReport;

            TimeSpan? roundTrip = null;

            // Only where this answers a report we actually sent. Taking the time since the last one
            // regardless would measure the gap between reports rather than the round trip.
            if (lastSenderReport != 0
                && lastSenderReport == stream.LastSenderReportMiddle32
                && stream.LastSenderReportSentUtc != DateTime.MinValue)
            {
                double heldSeconds = delaySince / 65536.0;
                TimeSpan sinceSent = DateTime.UtcNow - stream.LastSenderReportSentUtc;
                TimeSpan trip = sinceSent - TimeSpan.FromSeconds(heldSeconds);

                if (trip >= TimeSpan.Zero)
                {
                    roundTrip = trip;
                }
            }

            stream.LastReportedFractionLost = fractionLost;
            stream.LastReportedCumulativeLost = cumulative;
            stream.LastReportedJitter = jitter;
            stream.LastReportedRoundTrip = roundTrip;
            stream.LastReceptionReportUtc = DateTime.UtcNow;

            if (fractionLost > 0)
            {
                _logger.LogDebug(
                    "Session {sessionId} track {trackId} reports {percent:F1}% of the last interval missing, {lost} altogether",
                    connection.SessionId, trackId, fractionLost * 100.0, cumulative);
            }

            ReceptionReportReceived?.Invoke(this, new ReceptionReportEventArgs(
                connection.SessionId, trackId, reporter, fractionLost, cumulative, highest, jitter, roundTrip));
        }

        /// <summary>
        /// Says that a write to a client failed, as loudly as the reason deserves.
        /// </summary>
        /// <remarks>
        /// A client going away is the ordinary end of a session, not a fault: players close, networks
        /// drop, people stop watching. It used to be three warnings and a stack trace each time, which
        /// buries the failures that are worth looking at among the ones that are not.
        /// </remarks>
        private void ReportWriteFailure(RTSPConnection connection, Exception exception, string what)
        {
            string remoteEndPoint = DescribeRemoteEndPoint(connection);

            if (exception == null || IsClientGone(exception))
            {
                _logger.LogDebug("Session {sessionId} at {remoteEndPoint} has gone away, dropping it ({what})",
                    connection.SessionId, remoteEndPoint, what);
                return;
            }

            _logger.LogWarning(exception, "Error writing {what} to session {sessionId} at {remoteEndPoint}, dropping it",
                what, connection.SessionId, remoteEndPoint);
        }

        /// <summary>
        /// Whether an exception from a write means the client is no longer there.
        /// </summary>
        private static bool IsClientGone(Exception exception)
        {
            for (Exception e = exception; e != null; e = e.InnerException)
            {
                if (e is ObjectDisposedException || e is IOException)
                {
                    return true;
                }

                if (e is SocketException socket)
                {
                    switch (socket.SocketErrorCode)
                    {
                        case SocketError.ConnectionReset:
                        case SocketError.ConnectionAborted:
                        case SocketError.Shutdown:
                        case SocketError.NotConnected:
                        case SocketError.OperationAborted:
                        case SocketError.Interrupted:
                            return true;
                    }
                }

                // The transport reports a closed connection as a plain exception carrying a message,
                // so for that one there is nothing better to go on than the message.
                if (e.Message.IndexOf("Connection is lost", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// The remote end point of a connection that may already have been torn down, for a log line.
        /// </summary>
        private static string DescribeRemoteEndPoint(RTSPConnection connection)
        {
            try
            {
                return connection?.Listener?.RemoteEndPoint?.ToString() ?? "an unknown address";
            }
            catch (Exception)
            {
                return "an unknown address";
            }
        }

        /// <summary>
        /// Works out what a PLAY is asking for, does it, and says what to report back.
        /// </summary>
        /// <returns>
        /// False when the request could not be honoured, in which case the client has already been
        /// answered and the caller should stop.
        /// </returns>
        private bool TryStartPlaying(RtspListener listener, RtspRequest playMessage,
            RTSPStreamSource streamSource, out string range, out string scale)
        {
            range = null;
            scale = null;

            IPlaybackControl playback = streamSource.PlaybackControl;

            string requestedRange = HeaderOrNull(playMessage, "Range");
            string requestedScale = HeaderOrNull(playMessage, "Scale");

            // ---- how fast ----
            if (requestedScale != null)
            {
                if (!double.TryParse(requestedScale.Trim(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double wanted)
                    || wanted == 0)
                {
                    Refuse(listener, playMessage, 400, "a scale of '{scale}' is not a rate", requestedScale);
                    return false;
                }

                if (playback == null || !playback.TrySetScale(wanted))
                {
                    // RFC 2326 asks for the nearest rate that can be managed rather than a refusal,
                    // and for the reply to say which - so a client is never left believing it got
                    // something it did not.
                    scale = "1";
                }
                else
                {
                    scale = playback.Scale.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
                }
            }

            // ---- from where ----
            if (requestedRange == null)
            {
                // Nothing asked for, so carry on from wherever this is. For a stream that was paused
                // that is where it was paused; for a live one it is now.
                if (playback != null)
                {
                    try
                    {
                        playback.Resume();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Error resuming {streamID}", streamSource.StreamID);
                    }

                    range = NptRange.Format(playback.Position, null);
                }
                else
                {
                    range = NptRange.FormatLive();
                }

                return true;
            }

            if (!NptRange.TryParse(requestedRange, out NptRange asked))
            {
                // Either nonsense, or a unit this server does not measure in. Guessing at what was
                // meant would play something other than what was asked for and say it had complied.
                Refuse(listener, playMessage, 456, "the range '{range}' is not one this stream understands", requestedRange);
                return false;
            }

            if (playback == null || !playback.CanSeek)
            {
                // "npt=0-" is what almost every client sends on every PLAY, this one included, and
                // it means the beginning of whatever the server has. On a live stream that is now.
                // Reading it as a seek and refusing it turns away every client there is - which is
                // exactly what it did.
                bool asksForWhateverThereIs = asked.IsNow
                    || (asked.Start.HasValue && asked.Start.Value == TimeSpan.Zero);

                if (!asksForWhateverThereIs)
                {
                    // A point that is actually somewhere, on a stream that cannot go there. Saying so
                    // is better than playing from now and reporting success.
                    Refuse(listener, playMessage, 456, "this stream is live, so there is no '{range}' to play from", requestedRange);
                    return false;
                }

                range = playback == null ? NptRange.FormatLive() : NptRange.Format(playback.Position, null);
                return true;
            }

            TimeSpan? duration = playback.Duration;

            if (duration.HasValue && asked.Start.Value > duration.Value)
            {
                Refuse(listener, playMessage, 457, "this stream has nothing at '{range}'", requestedRange);
                return false;
            }

            try
            {
                playback.SeekTo(asked.Start.Value);
                playback.Resume();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error seeking {streamID} to {position}", streamSource.StreamID, asked.Start);
                Refuse(listener, playMessage, 457, "this stream could not be played from '{range}'", requestedRange);
                return false;
            }

            // Where it actually went, which need not be where it was asked to go - a video usually
            // has to start at a key frame.
            range = NptRange.Format(playback.Position, asked.End);
            return true;
        }

        /// <summary>
        /// Whether this is the last client playing a stream, and so whether pausing means anything.
        /// </summary>
        /// <remarks>
        /// One client pausing must not stop the media for the others. A stream is only really paused
        /// when nobody is left watching it.
        /// </remarks>
        private bool NobodyElseIsPlaying(RTSPStreamSource streamSource, RTSPConnection except)
        {
            lock (_connectionList)
            {
                foreach (RTSPConnection connection in streamSource.ConnectionList)
                {
                    if (!ReferenceEquals(connection, except) && connection.Play)
                    {
                        return false;
                    }
                }

                return true;
            }
        }

        private static string HeaderOrNull(RtspRequest message, string name)
        {
            return message.Headers.TryGetValue(name, out string value) ? value : null;
        }

        private void Refuse(RtspListener listener, RtspRequest request, int code, string why, string detail)
        {
            _logger.LogWarning("Refusing PLAY from {remoteEndPoint}: " + why.Replace("{range}", "{detail}").Replace("{scale}", "{detail}"),
                listener.RemoteEndPoint, detail);

            RtspResponse response = request.CreateResponse();
            response.ReturnCode = code;
            listener.SendMessage(response);
        }

        /// <summary>
        /// Whether this stream owes its client a sender report.
        /// </summary>
        /// <remarks>
        /// One as soon as the stream starts playing, so the client gets the mapping between wall
        /// clock and RTP timestamps straight away, and then one per interval.
        /// </remarks>
        private bool IsSenderReportDue(RTPStream stream)
        {
            if (stream.MustSendRtcpPacket)
            {
                return true;
            }

            TimeSpan interval = RtcpSenderReportInterval;
            if (interval <= TimeSpan.Zero)
            {
                return false;
            }

            return DateTime.UtcNow - stream.LastSenderReportUtc >= interval;
        }

        /// <summary>
        /// Writes RTP to one connection, reporting whether it got there rather than acting on it.
        /// </summary>
        /// <returns>False if the connection could not be written to and should be dropped.</returns>
        private bool TrySendRawRTP(RTSPConnection connection, RTPStream stream, List<Memory<byte>> rtpPackets, bool preserveSourceHeaders)
        {
            lock (connection.SendLock)
            {
            if (!connection.Play)
                return true;

            if (!CanSend(stream, "RTP"))
                return true;

            bool writeError = false;
            Exception writeException = null;
            uint writtenBytes = 0;
            uint writtenPackets = 0;

            // The connection's, not this call's, and empty on the way in because the last frame gave
            // everything back before letting the lock go.
            List<byte[]> rented = connection.RentedForSend;
            // for TCP, the frame's packets are written in one go once they have all been prepared
            var tcp = stream.RtpChannel as RtpTcpTransport;
            List<Memory<byte>> ready = connection.ReadyForSend;

            try
            {
            // There could be more than 1 RTP packet (if the data is fragmented)
            foreach (var r in rtpPackets)
            {
                var rtpPacket = r;
                var context = stream.Context;

                if (preserveSourceHeaders)
                {
                    // Forwarded untouched. The sequence number is still followed, so the RTP-Info of a
                    // later PLAY and anything else reading it reports what actually went out.
                    stream.SequenceNumber = (ushort)(RTPPacketUtil.ReadSequenceNumber(rtpPacket.Span) + 1);
                }

                // Stamped and protected in a copy of this connection's own, not in what was handed in.
                // One frame is shared by every connection watching the stream, and the sequence number,
                // the SSRC and the keys are this connection's - writing them into the shared bytes
                // meant each client stamping over the others, and whichever won was what they all
                // received. One copy, with room enough for the protection, stamped and then protected
                // in place: a copy to stamp and another to protect meant each packet was copied
                // twice for each client of an encrypted stream, which is every WebRTC client.
                // Pooled, as this is per packet and per client, and collecting the garbage it would
                // make lands on these same writer threads.
                byte[] own = null;
                if (!preserveSourceHeaders || context != null)
                {
                    int length = rtpPacket.Length;
                    own = ArrayPool<byte>.Shared.Rent(
                        context != null ? context.CalculateRequiredSrtpPayloadLength(length) : length);
                    rented.Add(own);

                    rtpPacket.CopyTo(own);
                    rtpPacket = own.AsMemory(0, length);

                    if (!preserveSourceHeaders)
                    {
                        // Add the specific data for each transmission
                        RTPPacketUtil.WriteSequenceNumber(rtpPacket.Span, stream.SequenceNumber);
                        stream.SequenceNumber++;

                        // Add the specific SSRC for each transmission
                        RTPPacketUtil.WriteSSRC(rtpPacket.Span, stream.SSRC);
                    }
                }

                if (context != null)
                {
                    int ret = context.ProtectRtp(own, rtpPacket.Length, out var len);

                    if (ret != 0)
                    {
                        // Not an exception. One thrown here unwound into the writer pool, which logs
                        // at Debug and moves on - so a stream that could no longer be protected went
                        // quiet with nothing said at any level anyone runs in production, and the
                        // connection stayed open sending nothing. It cannot be sent unprotected, so
                        // the honest outcome is to say so and drop the client.
                        _logger.LogError(
                            "SRTP could not protect an RTP packet for session {sessionId} (error {error}), dropping it - it cannot be sent unencrypted",
                            connection.SessionId, ret);
                        return false;
                    }

                    rtpPacket = own.AsMemory(0, len);
                }

                //Debug.Assert(connection.Streams[streamType].RtpChannel != null, "If connection.Streams[streamType].RtpChannel is null here the program did not handle well connection problem");
                try
                {
                    // send the whole NAL. ** We could fragment the RTP packet into smaller chunks that fit within the MTU
                    // Send to the IP address of the Client
                    // Send to the UDP Port the Client gave us in the SETUP command
                    var channel = stream.RtpChannel;
                    if (channel != null)
                    {
                        if (tcp != null)
                            ready.Add(rtpPacket);
                        else
                            channel.WriteToDataPort(rtpPacket.Span);
                        writtenBytes += (uint)rtpPacket.Span.Length;
                        writtenPackets++;
                    }
                    else
                    {
                        writeError = true;
                    }
                }
                catch (Exception e)
                {
                    writeError = true;
                    writeException = e;
                    break; // exit out of foreach loop
                }
            }

            if (!writeError && ready.Count > 0)
            {
                try
                {
                    tcp.WriteToDataPort(ready);
                }
                catch (Exception e)
                {
                    writeError = true;
                    writeException = e;
                }
            }

            if (writeError)
            {
                ReportWriteFailure(connection, writeException, "RTP");
                return false;
            }

            stream.OctetCount += writtenBytes;
            // the RTCP Sender Report reports this back to the receiver so it can work out packet loss
            stream.RtpPacketCount += writtenPackets;
            return true;
            }
            finally
            {
                ready.Clear();
                for (int i = 0; i < rented.Count; i++)
                {
                    ArrayPool<byte>.Shared.Return(rented[i]);
                }

                // Emptied here rather than on the way in, so that the list never outlives the lock
                // holding references to buffers somebody else has since been lent.
                rented.Clear();
            }
            }
        }

        [ThreadStatic]
        private static SenderReport t_senderReport;

        private bool SendRTCPSenderReport(uint rtpTimestamp, RTSPConnection connection, RTPStream stream)
        {
            // an empty report, with no report blocks, as this server receives nothing
            int length = RTCPUtilities.GetSenderReportLength(0);
            // on the stack: a few dozen bytes, sent before this returns - MemoryPool<byte>.Shared would allocate an owner for each report
            {
                Span<byte> rtcpSenderReport = stackalloc byte[length];
                DateTime sentAt = DateTime.UtcNow;
                // the thread's own instance, refilled: it is written out before this returns
                var report = t_senderReport ??= new SenderReport();
                report.SSRC = stream.SSRC;
                report.NTPTimestamp = SenderReport.ToNTPTimestamp(sentAt);
                report.RTPTimestamp = rtpTimestamp;
                report.PacketCount = stream.RtpPacketCount;
                report.OctetCount = stream.OctetCount;
                RTCPUtilities.WriteSenderReport(rtcpSenderReport, report);

                // Noted before it goes, so that a report answering it can be matched to it: the
                // middle of the timestamp is the part a receiver echoes back.
                stream.LastSenderReportMiddle32 = report.CompactNTP;

                stream.LastSenderReportSentUtc = sentAt;

                return SendRawRTCP(connection, stream, rtcpSenderReport);

                // Clear the flag. A timer may set this to True again at some point to send regular Sender Reports
                //HACK  connection.must_send_rtcp_packet = false; // A Timer may set this to true again later in case it is used as a Keepalive (eg IndigoVision)
            }
        }

        private bool SendRTCPBye(RTSPConnection connection, RTPStream stream)
        {
            {
                Span<byte> rtcpBye = stackalloc byte[RTCPUtilities.GoodbyeLength];
                RTCPUtilities.WriteGoodbye(rtcpBye, stream.SSRC);

                return SendRawRTCP(connection, stream, rtcpBye);
            }
        }

        public bool SendRawRTCP(RTSPConnection connection, RTPStream stream, Span<byte> rtcpSenderReport)
        {
            if (!CanSend(stream, "RTCP"))
                return false;

            // The same lock the RTP takes, so a report keeps its place among the packets it reports
            // on. Only for as long as it is worth waiting, though: a writer stuck sending to a client
            // that has stopped reading holds this until TCP gives up on it, which is a minute or so,
            // and a courtesy report is not worth delaying a teardown by that. Where the caller
            // already holds the lock - the normal path, reporting on a frame it is about to send -
            // this is taken again straight away.
            if (!Monitor.TryEnter(connection.SendLock, RTCP_SEND_LOCK_TIMEOUT))
            {
                _logger.LogDebug("Skipping RTCP for session {sessionId}, it is busy writing", connection.SessionId);
                return false;
            }

            // for SRTP, the buffer for the protected packet comes from the pool: a new array each time would be an allocation per report
            byte[] rented = null;
            try
            {
            try
            {
                // A multicast listener has no channel of its own - the group's sender carries its
                // media and its reports - so there is nothing to send to it here.
                if (stream.RtpChannel == null)
                {
                    return true;
                }

                if (stream.Context != null)
                {
                    byte[] rtcp = rented = ArrayPool<byte>.Shared.Rent(stream.Context.EncodeRtcpContext.CalculateRequiredSrtcpPayloadLength(rtcpSenderReport.Length));
                    rtcpSenderReport.CopyTo(rtcp);
                    int ret = stream.Context.EncodeRtcpContext.ProtectRtcp(rtcp, rtcpSenderReport.Length, out var len);

                    if (ret != 0)
                    {
                        // As with the RTP above: said plainly rather than thrown into a catch that
                        // logs at Debug, and never sent in the clear.
                        _logger.LogError(
                            "SRTP could not protect an RTCP packet for session {sessionId} (error {error}), it will not be sent",
                            connection.SessionId, ret);
                        return false;
                    }

                    rtcpSenderReport = rtcp.AsSpan().Slice(0, len);
                }

                // Send to the IP address of the Client
                // Send to the UDP Port the Client gave us in the SETUP command
                stream.RtpChannel?.WriteToControlPort(rtcpSenderReport);
            }
            catch (Exception e)
            {
                ReportWriteFailure(connection, e, "RTCP");
                return false;
            }
            return true;
            }
            finally
            {
                Monitor.Exit(connection.SendLock);
                if (rented != null)
                    ArrayPool<byte>.Shared.Return(rented);
            }
        }

        /// <summary>
        /// A session that has been taken off the books and still has to be shut down.
        /// </summary>
        /// <remarks>
        /// Shutting one down waits on its writer, and a write to a client that has stopped reading
        /// does not come back until the socket is closed. That wait must not happen under the
        /// connection list lock, so what is left to do is carried out of the lock in one of these
        /// and finished by <see cref="FinishTeardowns"/>.
        /// </remarks>
        private readonly struct PendingTeardown
        {
            public PendingTeardown(RTSPConnection connection, RtspListener listener, List<RTSPConnection> finishedGroups)
            {
                Connection = connection;
                Listener = listener;
                FinishedGroups = finishedGroups;
            }

            public RTSPConnection Connection { get; }

            public RtspListener Listener { get; }

            /// <summary>Groups this connection was the last listener of, or null for none.</summary>
            public List<RTSPConnection> FinishedGroups { get; }
        }

        /// <summary>
        /// Drops a connection and releases its transports.
        /// </summary>
        /// <remarks>
        /// For callers holding nothing. A caller that already holds the connection list lock must
        /// use <see cref="DetachSession"/> and then <see cref="FinishTeardowns"/> once it has let
        /// go - otherwise the slow half of this runs under that lock, which is the stall the
        /// outbound queue exists to prevent.
        /// </remarks>
        private void RemoveSession(RTSPConnection connection)
        {
            var pending = new List<PendingTeardown>(1);

            lock (_connectionList)
            {
                DetachSession(connection, pending);
            }

            FinishTeardowns(pending);
        }

        /// <summary>
        /// Takes a session off the books, and notes what is left to shut down.
        /// </summary>
        /// <remarks>
        /// Everything here is bookkeeping that has to happen under the connection list lock and that
        /// waits for nothing. The parts that wait - saying goodbye to a group, handing UDP ports
        /// back, closing the socket - are added to <paramref name="pending"/> for
        /// <see cref="FinishTeardowns"/> to do once the lock has been let go.
        /// <para>
        /// The caller must hold the connection list lock.
        /// </para>
        /// </remarks>
        private void DetachSession(RTSPConnection connection, List<PendingTeardown> pending)
        {
            Debug.Assert(Monitor.IsEntered(_connectionList), "DetachSession is bookkeeping under the connection list lock");

            // Deliberately not under the connection's send lock. The writer holds that while it
            // is in a write, and a write to a client that has stopped reading does not come back
            // until the socket is closed - which is what this session is on its way to doing. So
            // waiting for the lock here would wait for the very thing this is here to end.
            if (!_connectionList.Contains(connection))
            {
                // already gone, and a second disposal of its transports is not wanted
                return;
            }

            connection.Play = false; // stop sending data

            // Before the connection is taken off the lists, since that is where the groups it was
            // listening to are found. What it leaves empty is shut down outside the lock.
            List<RTSPConnection> finishedGroups = LeaveMulticastGroups(connection);

            // stops the writer taking any more work, and hands back what it was still holding
            connection.Outbound?.Dispose();
            connection.Outbound = null;

            // Deliberately left attached. Taking a transport off a connection is half of
            // releasing it, and doing that here - with the writer possibly part way through a
            // frame on it - makes the rest of that frame fail on a channel that went null
            // underneath it, and reports a session that ended perfectly well as a lost client.
            // Both halves happen together in FinishTeardowns, with the writer held out.
            RtspListener listener = connection.Listener;

            _connectionList.Remove(connection);
            foreach (var streamSource in StreamSources)
            {
                if (streamSource.ConnectionList.Remove(connection))
                    streamSource.Connections = streamSource.ConnectionList.ToArray();

                // The last one out takes the key with them. Nobody is holding it, so replacing it
                // breaks nothing - and it is what gives the stream its SSRCs back, since what
                // must not repeat is an SSRC under the key it was used with.
                if (streamSource.SharedSrtpKey && streamSource.ConnectionList.Count == 0)
                {
                    streamSource.ReleaseSharedSrtpKey();
                }
            }

            pending.Add(new PendingTeardown(connection, listener, finishedGroups));
        }

        /// <summary>
        /// Finishes off sessions on a thread of its own, for callers that must not be delayed.
        /// </summary>
        /// <remarks>
        /// The accept loop, chiefly. A sweep there exists only to keep the connection count honest,
        /// and the sessions it drops have already been taken off the books - so nothing is waiting
        /// on their sockets being closed except the sockets themselves.
        /// </remarks>
        private void FinishTeardownsInBackground(List<PendingTeardown> pending)
        {
            if (pending == null || pending.Count == 0)
            {
                return;
            }

            Task.Run(() => FinishTeardowns(pending));
        }

        /// <summary>
        /// Finishes off sessions that have been taken off the books: says goodbye to whatever groups
        /// they emptied, hands their UDP ports back and closes their sockets.
        /// </summary>
        /// <remarks>
        /// Every part of this waits for the connection's writer, for up to a few seconds where the
        /// client at the other end has stopped reading. It must therefore run with the connection
        /// list lock let go: holding it across these waits stopped every other connection, every
        /// RTSP request, every accept and the media of every stream for as long as they took, and a
        /// sweep dropping several stalled clients at once multiplied that by how many.
        /// </remarks>
        private void FinishTeardowns(List<PendingTeardown> pending)
        {
            Debug.Assert(!Monitor.IsEntered(_connectionList), "FinishTeardowns waits for writers and must not hold the connection list lock");

            if (pending == null)
            {
                return;
            }

            for (int i = 0; i < pending.Count; i++)
            {
                PendingTeardown teardown = pending[i];

                try
                {
                    ShutDownMulticastSenders(teardown.FinishedGroups);
                    ReleaseUdpTransports(teardown.Connection);
                    CloseConnection(teardown.Connection, teardown.Listener);
                }
                catch (Exception ex)
                {
                    // One session that will not come apart must not leave the others attached, and
                    // some callers of this run on timer or pool threads where an escape would end
                    // the process.
                    _logger.LogWarning(ex, "Error shutting down session {sessionId}", teardown.Connection?.SessionId);
                }
            }

            pending.Clear();
        }

        /// <summary>
        /// Whether a track sends on what it was given, headers and all, rather than restamping it.
        /// </summary>
        private static bool PreservesSourceHeaders(ITrack track) =>
            track is ProxyTrack proxyTrack && proxyTrack.PreserveSourceHeaders;

        /// <summary>
        /// Makes sure this stream has a group carrying the given track, and hands it back.
        /// </summary>
        /// <remarks>
        /// Called under the connection list lock, which is what keeps two clients setting up the same
        /// track at the same time from opening two groups for it.
        /// </remarks>
        private MulticastDelivery JoinMulticastGroup(RTSPStreamSource streamSource, ITrack track)
        {
            int trackId = track.ID;

            lock (_connectionList)
            {
                MulticastDelivery delivery = streamSource.Multicast;

                if (delivery == null)
                {
                    delivery = new MulticastDelivery
                    {
                        GroupAddress = MulticastAddress,
                        Sender = new RTSPConnection
                        {
                            SessionId = "multicast " + streamSource.StreamID,
                        },
                    };

                    delivery.Sender.Outbound = new OutboundQueue(
                        _writers,
                        MaxQueuedFramesPerConnection,
                        MaxQueuedBytesPerConnection,
                        frame => WriteQueuedFrame(delivery.Sender, frame),
                        "the " + streamSource.StreamID + " multicast group",
                        _logger);

                    streamSource.Multicast = delivery;

                    // In the list frames are handed to, and only that one. It is not a client: there
                    // is no connection to time out, no session to tear down and nobody to answer.
                    streamSource.ConnectionList.Add(delivery.Sender);
                    streamSource.Connections = streamSource.ConnectionList.ToArray();
                }

                if (!delivery.Carries(trackId))
                {
                    // The port the group listens on, which is a number the clients are told and not
                    // one this server binds. Sending to a group does not mean sending from the port
                    // it arrives on, and binding it here would be taking a port out of the hands of
                    // anything on this machine that wanted to listen to the group.
                    int groupPort = NextMulticastPort();

                    // The sockets it is sent from are ordinary ones, out of the ordinary range, in
                    // the family of the group they send to.
                    RtpUdpTransport group = AllocateUdpPair(
                        IPAddress.Parse(delivery.GroupAddress).AddressFamily);

                    try
                    {
                        group.MulticastTimeToLive = MulticastTimeToLive;
                        group.SetDataDestination(delivery.GroupAddress, groupPort);
                        group.SetControlDestination(delivery.GroupAddress, groupPort + 1);
                        group.Start();
                    }
                    catch (Exception)
                    {
                        ReleaseTransport(group);
                        throw;
                    }

                    RTPStream stream = delivery.Sender.StreamFor(trackId);
                    stream.RtpChannel = group;

                    // Under the key the SDP announced to everybody, which is what makes what the
                    // group sends readable by all of them and by nobody else.
                    stream.Context = streamSource.SharedSrtpKey
                        ? streamSource.GroupKey(trackId).CreateSeparateContext()
                        : null;
                    stream.SSRC = track.SSRC;

                    // Put beyond use, so that no client sent the stream one to one is ever handed the
                    // SSRC the group is already sending under.
                    streamSource.ReserveSsrc(stream.SSRC);
                    stream.MustSendRtcpPacket = true;

                    delivery.RtpPort[trackId] = groupPort;

                    _logger.LogInformation("Sending {streamID} track {trackId} ({kind}) to {group}:{port}, ttl {ttl}",
                        streamSource.StreamID, trackId, track.Kind, delivery.GroupAddress, groupPort, MulticastTimeToLive);
                }

                return delivery;
            }
        }

        /// <summary>
        /// The next unused port for a group to be listened to on.
        /// </summary>
        /// <remarks>
        /// Handed out rather than bound. Nothing here listens on it - it is where the receivers do -
        /// so all this has to do is not name the same one twice while two groups are running.
        /// Called under the connection list lock.
        /// </remarks>
        private int NextMulticastPort()
        {
            for (int port = MulticastPortRangeStart; port + 1 < MulticastPortRangeEnd; port += PORTS_PER_RTP_PAIR)
            {
                if (_multicastPortsInUse.Contains(port))
                {
                    continue;
                }

                _multicastPortsInUse.Add(port);
                return port;
            }

            throw new InvalidOperationException(
                $"Every multicast port between {MulticastPortRangeStart} and {MulticastPortRangeEnd} is in use.");
        }

        /// <summary>
        /// The ports groups are currently being listened to on. Guarded by the connection list lock.
        /// </summary>
        private readonly HashSet<int> _multicastPortsInUse = new HashSet<int>();

        /// <summary>
        /// Starts the group for a client that has just begun playing, if it is listening to one.
        /// </summary>
        /// <remarks>
        /// The group sends nothing until somebody is playing, and keeps sending while anybody still
        /// is. It is the second of those that makes it a group: the media does not restart, pause or
        /// stop because one of the clients did.
        /// </remarks>
        private void StartMulticastIfListening(RTSPConnection connection, RTSPStreamSource streamSource)
        {
            bool listening = false;

            foreach (RTPStream stream in connection.Streams)
            {
                listening |= stream.IsMulticast;
            }

            if (!listening)
            {
                return;
            }

            lock (_connectionList)
            {
                MulticastDelivery delivery = streamSource.Multicast;

                if (delivery == null || !delivery.Listeners.Contains(connection))
                {
                    return;
                }

                delivery.Sender.Play = true;
            }
        }

        /// <summary>
        /// Takes a client out of whatever groups it was listening to, and shuts down any that nobody
        /// is left listening to.
        /// </summary>
        /// <remarks>
        /// Called while the connection list lock is held, as the session is being removed.
        /// </remarks>
        private List<RTSPConnection> LeaveMulticastGroups(RTSPConnection connection)
        {
            List<RTSPConnection> finished = null;

            foreach (RTSPStreamSource streamSource in StreamSources)
            {
                MulticastDelivery delivery = streamSource.Multicast;

                if (delivery == null || !delivery.Listeners.Remove(connection))
                {
                    continue;
                }

                if (delivery.Listeners.Count > 0)
                {
                    continue;
                }

                // The last one has gone, so there is nobody to send to.
                _logger.LogInformation("Nobody is listening to the {streamID} multicast group any more, shutting it down",
                    streamSource.StreamID);

                (finished = finished ?? new List<RTSPConnection>()).Add(CloseMulticastGroup(streamSource));
            }

            return finished;
        }

        /// <summary>
        /// Takes a stream's group apart and hands back its sender, for the caller to finish with.
        /// </summary>
        /// <remarks>
        /// Everything that can be done while the connection list is held is done here: the group is
        /// taken off the stream, out of the list frames are handed to, and its port given back.
        /// Saying goodbye and letting the sockets go are not, because both wait on whatever is
        /// writing the group, and every other connection and request on the server is waiting behind
        /// this lock. <see cref="ShutDownMulticastSenders"/> does those, outside it.
        /// </remarks>
        private RTSPConnection CloseMulticastGroup(RTSPStreamSource streamSource)
        {
            MulticastDelivery delivery = streamSource.Multicast;

            if (delivery == null)
            {
                return null;
            }

            streamSource.Multicast = null;
            streamSource.ConnectionList.Remove(delivery.Sender);
            streamSource.Connections = streamSource.ConnectionList.ToArray();
            delivery.Listeners.Clear();

            foreach (int groupPort in delivery.RtpPort.Values)
            {
                _multicastPortsInUse.Remove(groupPort);
            }

            delivery.Sender.Play = false;
            delivery.Sender.Outbound?.Dispose();
            delivery.Sender.Outbound = null;

            return delivery.Sender;
        }

        /// <summary>
        /// Says goodbye to a group that nobody is listening to any more, and lets its sockets go.
        /// </summary>
        private void ShutDownMulticastSenders(List<RTSPConnection> senders)
        {
            if (senders == null)
            {
                return;
            }

            foreach (RTSPConnection sender in senders)
            {
                if (sender == null)
                {
                    continue;
                }

                foreach (RTPStream stream in sender.Streams)
                {
                    if (stream.RtpChannel != null)
                    {
                        SendRTCPBye(sender, stream);
                    }
                }

                ReleaseUdpTransports(sender);
            }
        }

        /// <summary>
        /// Hands a connection's UDP ports back, once its writer is out of them.
        /// </summary>
        /// <remarks>
        /// Disposing a socket while the writer is in the middle of sending on it is how a torn down
        /// session ends up throwing from inside a write - the writer holds the reference it read
        /// before the teardown started, and finds it disposed underneath itself.
        /// <para>
        /// A UDP send does not block on anything the far end does, so the wait is short. If it
        /// somehow expires the ports are handed back anyway: there are only five hundred pairs, and
        /// a write that loses the race throws where it is already handled.
        /// </para>
        /// </remarks>
        private void ReleaseUdpTransports(RTSPConnection connection)
        {
            if (!connection.Streams.Any(stream => IsUdp(stream.RtpChannel)))
            {
                return;
            }

            bool exclusive = Monitor.TryEnter(connection.SendLock, RELEASE_WAIT_FOR_WRITER);

            try
            {
                if (!exclusive)
                {
                    _logger.LogDebug("Session {sessionId} is still writing, handing its UDP ports back regardless",
                        connection.SessionId);
                }

                DetachAndRelease(connection, IsUdp);
            }
            finally
            {
                if (exclusive)
                {
                    Monitor.Exit(connection.SendLock);
                }
            }
        }

        private static bool IsUdp(IRtpTransport transport) =>
            transport is RtpUdpTransport || transport is UDPSocket || transport is MulticastUDPSocket;

        /// <summary>
        /// Takes the connection's matching transports off it and releases them, in that order and
        /// without letting go in between.
        /// </summary>
        /// <remarks>
        /// Called with the connection's send lock held, so a writer is either not in a frame yet - in
        /// which case it will find the connection no longer playing - or has finished the one it was
        /// in. Either way no write sees half of this.
        /// </remarks>
        private void DetachAndRelease(RTSPConnection connection, Func<IRtpTransport, bool> matches)
        {
            foreach (RTPStream stream in connection.Streams)
            {
                IRtpTransport transport = stream.RtpChannel;

                if (transport == null || !matches(transport))
                {
                    continue;
                }

                stream.RtpChannel = null;
                ReleaseTransport(transport);
            }
        }

        /// <summary>
        /// Shuts the socket and everything on it down, away from the connection list lock.
        /// </summary>
        /// <remarks>
        /// Closing an interleaved transport, or the listener itself, can wait on a write already in
        /// progress - and a write to a client that has stopped reading does not come back until TCP
        /// gives up on it, which is a minute or so. Doing that while holding the connection list
        /// would stall every other connection, every request and every other stream for that minute,
        /// which is the stall the outbound queue exists to prevent in the first place.
        /// </remarks>
        private void CloseConnection(RTSPConnection connection, RtspListener listener)
        {
            Action close = () =>
            {
                // A session that ends the ordinary way has no writer to interrupt, so the listener
                // is asked to stop first and closes its own socket in its own time. Closing the
                // socket underneath it instead makes the read it has outstanding fail, which is a
                // warning and a stack trace on every clean goodbye for something that went perfectly
                // well.
                bool exclusive = Monitor.TryEnter(connection.SendLock, QUIET_CLOSE_WAIT_FOR_WRITER);

                if (!exclusive)
                {
                    // Something is still writing. Closing the socket is what fails a write that is
                    // stuck, and it is safe to do underneath one - it is the disposing that is not -
                    // so that comes first here and the wait for the writer comes after it.
                    TryCloseTransport(connection.Transport);

                    // The wait is longer now because the socket is closed, so a write that was stuck
                    // in it has failed. If it somehow has not, the transport is left to the finalizer
                    // rather than pulled out from under the thread using it: disposing one while a
                    // write is in it is the kind of fault that lands later and somewhere else.
                    exclusive = Monitor.TryEnter(connection.SendLock, CLOSE_WAIT_FOR_WRITER);
                }

                if (!exclusive)
                {
                    _logger.LogWarning(
                        "Session {sessionId} is still being written to, leaving its transports to be collected rather than disposing them underneath it",
                        connection.SessionId);
                    return;
                }

                try
                {
                    // whatever was not handed back already - the interleaved ones, which share the
                    // connection's own socket rather than holding a port of their own
                    DetachAndRelease(connection, transport => true);

                    try
                    {
                        // Which closes the connection socket too, so nothing else has to.
                        listener?.Dispose();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Error disposing an RTSP listener");
                    }

                    // In case the listener did not own it, or there never was one.
                    TryCloseTransport(connection.Transport);
                }
                finally
                {
                    Monitor.Exit(connection.SendLock);
                }
            };

            // Always off this thread. Waiting for the writer is a wait, however short, and the
            // callers of this hold nothing but must not be delayed by it.
            Task.Run(close);
        }

        /// <summary>
        /// Takes the next free RTP/RTCP port pair out of the configured range.
        /// </summary>
        /// <remarks>
        /// UDPSocket always restarts its scan at the port it is handed, so allocating from the start
        /// of the range every time makes each SETUP fail a bind on every pair this server already
        /// holds. Those failures are caught and retried, but each one is a first-chance
        /// SocketException ("Only one usage of each socket address ... is normally permitted"), so a
        /// second SETUP on the same session reports one, a third two, and so on. Carrying a cursor
        /// past the last pair handed out means the common case binds on the first try.
        /// </remarks>
        private RtpUdpTransport AllocateUdpPair(AddressFamily addressFamily)
        {
            int cursor;
            lock (_rtpPortCursorLock)
            {
                cursor = _rtpPortCursor;
            }

            RtpUdpTransport udpPair = null;

            if (cursor > RtpPortRangeStart && cursor + PORTS_PER_RTP_PAIR <= RtpPortRangeEnd)
            {
                try
                {
                    udpPair = new RtpUdpTransport(cursor, RtpPortRangeEnd, addressFamily, _logger);
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is SocketException)
                {
                    // nothing free above the cursor - fall through and sweep the range from the start
                }
            }

            // The first allocation, and every one after the cursor has run off the end or found the
            // tail full. A full sweep is also what tells us the range is really exhausted, so this
            // is the call whose failure the caller turns into a 461.
            udpPair = udpPair ?? new RtpUdpTransport(RtpPortRangeStart, RtpPortRangeEnd, addressFamily, _logger);

            lock (_rtpPortCursorLock)
            {
                int next = udpPair.DataPort + PORTS_PER_RTP_PAIR;
                _rtpPortCursor = next + PORTS_PER_RTP_PAIR <= RtpPortRangeEnd ? next : RtpPortRangeStart;
            }

            return udpPair;
        }

        /// <summary>
        /// Whether anything may go out on this stream.
        /// </summary>
        /// <remarks>
        /// A stream whose track asked for SAVP but that has no SRTP context cannot be sent on at all.
        /// Sending it in the clear would be worse than sending nothing: the server was configured to
        /// encrypt, and nothing downstream would report that it had not.
        /// </remarks>
        private bool CanSend(RTPStream stream, string what)
        {
            if (!stream.RequiresSrtp || stream.Context != null)
            {
                return true;
            }

            // at frame rate this would be a log flood, so it is said once per stream
            if (!stream.ReportedMissingSrtpKeys)
            {
                stream.ReportedMissingSrtpKeys = true;
                _logger.LogError("Dropping {what} for a stream that asked for SAVP but has no SRTP keys - refusing to send it unprotected", what);
            }

            return false;
        }

        /// <summary>
        /// Shuts a transport down and releases it.
        /// </summary>
        /// <remarks>
        /// Stop has to come first. Disposing a UDP pair on its own leaves its sockets bound until a
        /// finalizer eventually runs, so the ports stay taken - and there are only 500 pairs to hand
        /// out, after which SETUP fails with "Only one usage of each socket address ... is normally
        /// permitted". The client releases its own transports the same way.
        /// </remarks>
        private void ReleaseTransport(IRtpTransport transport)
        {
            if (transport == null)
            {
                return;
            }

            try
            {
                transport.Stop();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error stopping an RTP transport");
            }

            try
            {
                transport.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error disposing an RTP transport");
            }
        }

        private static string TransportLogName(IRtpTransport transport)
        {
            switch (transport)
            {
                case RtpTcpTransport _:
                    return "TCP";
                case RtpUdpTransport _:
                    return "UDP";
                case MulticastUDPSocket _:
                    return "Multicast";
                case UDPSocket _:
                    return "UDP";
                default:
                    return "";
            }
        }

        #region IDisposable

        /// <summary>
        /// Dispose.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_disposed)
            {
                return;
            }

            if (disposing)
            {
                _disposed = true;

                StopListen();

                DisconnectAllClients();

                List<RTSPStreamSource> streamSources;
                lock (_connectionList)
                {
                    streamSources = StreamSources.ToList();
                    StreamSources.Clear();
                    _streamsById = new Dictionary<string, RTSPStreamSource>();
                }

                foreach (var streamSource in streamSources)
                {
                    if (streamSource is IDisposable disposableStreamSource)
                    {
                        disposableStreamSource.Dispose();
                    }
                }

                _pendingHandshakes.Dispose();

                // After the clients, since it is what writes to them
                _writers?.Dispose();
            }
        }

        /// <summary>
        /// Says goodbye to every connected client and releases their sockets. Without this the
        /// listeners and UDP pairs would stay open until they are finalized.
        /// </summary>
        private void DisconnectAllClients()
        {
            RTSPConnection[] connections;

            lock (_connectionList)
            {
                connections = _connectionList.ToArray();
            }

            // Saying goodbye waits on each connection's writer, so it happens with the list lock let
            // go, like the teardown that follows it.
            foreach (RTSPConnection connection in connections)
            {
                foreach (var stream in connection.Streams)
                {
                    if (stream.RtpChannel != null)
                    {
                        SendRTCPBye(connection, stream);
                    }
                }

                RemoveSession(connection);
            }
        }

        #endregion // IDisposable

        #region Track sink

        /// <summary>
        /// Drops connections that have timed out and reports how many are left on the given stream.
        /// </summary>
        /// <param name="streamID">Stream to report on.</param>
        /// <param name="currentRtspCount">Number of connections on the stream.</param>
        /// <param name="currentRtspPlayCount">Number of those connections that are playing.</param>
        public void CheckTimeouts(string streamID, out int currentRtspCount, out int currentRtspPlayCount)
        {
            var pending = new List<PendingTeardown>();

            try
            {
                lock (_connectionList)
                {
                    ReapIdleConnections(pending);

                    var streamSource = GetStreamSource(streamID);
                    if (streamSource == null)
                    {
                        currentRtspCount = 0;
                        currentRtspPlayCount = 0;
                        return;
                    }

                    currentRtspCount = streamSource.ConnectionList.Count;
                    currentRtspPlayCount = streamSource.ConnectionList.Count(c => c.Play);
                }
            }
            finally
            {
                // Whatever the sweep took off the books is shut down here, with the lock let go -
                // including on the way out of the early return above.
                FinishTeardowns(pending);
            }
        }

        /// <summary>
        /// Removes every connection whose socket has gone, and every one that has not been heard
        /// from within <see cref="SessionTimeout"/>.
        /// </summary>
        /// <remarks>
        /// The caller must hold the connection list lock, and must pass whatever this collects to
        /// <see cref="FinishTeardowns"/> once it has let go of it - the sessions are off the books
        /// when this returns but their sockets are not yet closed. Runs on a timer as well as from
        /// the media path, so that idle connections and their UDP sockets are released even when
        /// nothing is being streamed.
        /// </remarks>
        private void ReapIdleConnections(List<PendingTeardown> pending)
        {
            // zero or less (Timeout.InfiniteTimeSpan) means no timeout: only closed connections are removed
            TimeSpan sessionTimeout = SessionTimeout;
            bool timesOut = sessionTimeout > TimeSpan.Zero;
            DateTime now = DateTime.UtcNow;

            // Convert to Array to allow us to delete from the connection list while iterating
            foreach (RTSPConnection connection in _connectionList.ToArray())
            {
                // A client that goes away without a TEARDOWN would otherwise keep its UDP port pair
                // for the whole RTSP timeout. There are only 500 pairs, so a client that reconnects
                // in a loop exhausts them long before any of them are handed back.
                if (connection.IsDisconnected)
                {
                    _logger.LogDebug("Removing session {sessionId}, the connection was closed", connection.SessionId);
                    DetachSession(connection, pending);
                    continue;
                }

                // compares the time elapsed rather than subtracting the timeout from now: a timeout of years must not land before the earliest date
                if (timesOut && now - connection.TimeSinceLastRtspKeepAlive > sessionTimeout)
                {
                    _logger.LogDebug("Removing session {sessionId} due to TIMEOUT", connection.SessionId);
                    DetachSession(connection, pending);
                }
            }
        }

        public bool CanAcceptNewSamples(string streamID)
        {
            // Deliberately not CheckTimeouts. This is asked for every frame of every stream, and that
            // sweeps every connection on the server looking for ones to drop - work with a timer of
            // its own, and done again on every accept. All this needs to know is whether anyone is
            // listening, so that a producer can skip packetizing into the void.
            // read from the snapshots, without the lock that every stream's frames used to take
            {
                if (streamID == null || !_streamsById.TryGetValue(streamID, out RTSPStreamSource streamSource))
                {
                    return false;
                }

                // Anyone attached, not just anyone playing: a producer that starts its stream when
                // the first client asks for it hands over the keyframe while that client is still
                // saying SETUP and PLAY, and turning it away then meant the one frame the client
                // actually needed was the one frame never made.
                if (streamSource.Connections.Length > 0)
                {
                    return true;
                }

                // And with nobody attached at all, where the stream keeps its last keyframe. A
                // producer that starts on demand hands that frame over before the client it started
                // for has finished connecting, so a stream that only starts producing once somebody
                // is attached is a stream whose first keyframe is always the one that got away.
                // The cost is packetising for a client that may never come; not keeping one puts
                // that back to nothing.
                return streamSource.KeepLastKeyFrame;
            }
        }

        /// <summary>
        /// Raised when a client has nothing it can show and a keyframe would let it start.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A client joining a stream that is already running arrives in the middle of a group of
        /// pictures. Everything until the next keyframe is described in terms of pictures it never
        /// saw, so there is nothing for it to show until that keyframe comes round - up to a whole
        /// group, which is a second or two of sound playing against a blank picture, and a stream
        /// that starts that far out of step.
        /// </para>
        /// <para>
        /// Most encoders can be asked for a keyframe on demand. Handling this and doing so turns
        /// that wait into nothing. Ignoring it is safe: the wait simply runs its course.
        /// </para>
        /// <para>
        /// Raised on whichever thread produced the frame that found the client waiting, once per
        /// wait rather than once per frame. A handler that blocks holds up that producer, and one
        /// that throws is logged and otherwise ignored.
        /// </para>
        /// </remarks>
        public event EventHandler<KeyFrameNeededEventArgs> KeyFrameNeeded;

        /// <summary>
        /// How long a client goes without a picture while waiting for one it can start on, before
        /// the server gives up waiting and sends what it has.
        /// </summary>
        /// <remarks>
        /// Whether a frame can be started on is read out of the bytes, and a producer may hand over
        /// something the tracks here cannot read that way. Waiting for ever on that would show
        /// nothing at all, which is worse than showing something imperfect, so the wait ends.
        /// </remarks>
        public TimeSpan KeyFrameWait { get; set; } = OutboundQueue.DEFAULT_KEY_FRAME_WAIT;

        private void OnKeyFrameNeeded(RTSPConnection connection)
        {
            EventHandler<KeyFrameNeededEventArgs> handler = KeyFrameNeeded;
            if (handler == null)
            {
                return;
            }

            handler(this, new KeyFrameNeededEventArgs(connection.SessionId));
        }

        public void FeedInRawRTP(string streamID, int streamType, uint rtpTimestamp, RtpPackets rtpPackets)
        {
            // Taken over before anything can go wrong, so that every way out of here - a stream that
            // does not exist, a track that does not, an exception - still releases what the caller
            // handed over. It promised not to.
            QueuedFrame frame = QueuedFrame.Take();
            frame.Fill(rtpPackets);

            try
            {
                FanOut(streamID, streamType, rtpTimestamp, frame);
            }
            finally
            {
                // the producer's own share, now that every connection has been offered the frame
                frame.Release();
            }
        }

        private void FanOut(string streamID, int streamType, uint rtpTimestamp, QueuedFrame frame)
        {
            // A track ID, not a kind: a stream can carry several tracks of a kind, and this says
            // which one of them the media is for.
            if (streamType < 0)
                throw new ArgumentOutOfRangeException(nameof(streamType), streamType, "A track ID is not negative.");

            RTSPConnection[] connections = null;
            int listening;
            ITrack track;
            bool preserveSourceHeaders;

            // Not under the list lock: the stream and its connections are read from snapshots, rebuilt under it on each change.
            // That lock used to be taken for every frame of every stream - with 1000 streams, a third of the server's CPU was
            // spent waiting on it - and before that, held across the writing, it stopped every other connection, every RTSP
            // request and every other stream until a write to a client that was not reading finished.
            {
                if (streamID == null || !_streamsById.TryGetValue(streamID, out RTSPStreamSource streamSource))
                {
                    _logger.LogWarning("Dropping RTP for unknown stream {streamID}", streamID);
                    return;
                }

                // A track that forwards RTP from elsewhere can ask for it to go out exactly as it
                // arrived, rather than being restamped as if this server had produced it.
                track = streamSource.TrackById(streamType);

                if (track == null)
                {
                    _logger.LogWarning("Dropping RTP for track {trackId}, which {streamID} does not have",
                        streamType, streamID);
                    return;
                }

                preserveSourceHeaders = track is ProxyTrack proxyTrack && proxyTrack.PreserveSourceHeaders;

                // Carried with the frame so that a queue which has to throw something away knows
                // what it would be throwing: sound and pictures are not equal claims on one budget.
                frame.Kind = track.Kind;

                if (frame.Kind == TrackType.Video && frame.IsKeyFrame)
                {
                    // Noted so that connections know holding a picture back is waiting for something
                    // that actually happens on this stream.
                    streamSource.HasProducedKeyFrame = true;

                    // Kept before it goes anywhere, so that a client with nothing to show has
                    // something to fall back on. One frame, replacing the one before it.
                    if (streamSource.KeepLastKeyFrame)
                    {
                        // the frame is kept and the connections read still under the lock, since a connection starting there takes
                        // the kept frame: one that joins either finds it kept or is sent it, never both - and only for a key frame
                        lock (_connectionList)
                        {
                            streamSource.KeepAsLastKeyFrame(frame);
                            connections = streamSource.Connections;
                        }
                    }
                }

                // The snapshot, which the list changing while we write does not change.
                connections ??= streamSource.Connections;
                listening = connections.Length;
            }

            frame.StreamType = streamType;
            frame.RtpTimestamp = rtpTimestamp;
            frame.PreserveSourceHeaders = preserveSourceHeaders;

            // The RTP keeps the source's SSRC, so the sender reports have to name it too - a
            // receiver ties the two together by SSRC and ignores one that does not match.
            frame.SourceSsrc = preserveSourceHeaders ? track.SSRC : 0u;

            // One frame, offered to every connection watching. Nothing about it differs between
            // them, which is why it is not copied for any of them.
            for (int i = 0; i < listening; i++)
            {
                RTSPConnection connection = connections[i];

                // No lock here, deliberately. The lock that orders writes to a connection is held
                // by its writer for as long as a write takes, and a write to a client that has
                // stopped reading takes until TCP gives up - so waiting for it here would put the
                // producer back exactly where this queue is meant to take it out of. Whether the
                // connection is playing is set by PLAY before it writes its reply, so a frame
                // produced the instant that reply arrived is queued behind it rather than dropped.
                //
                // Note: 'continue', not 'return' - one connection that is paused must not stop the
                // data going to every other connection on this stream.
                //
                // A connection still setting up is queued to rather than skipped. It is milliseconds
                // from wanting this, and for a producer that starts its stream when the first client
                // asks for it, what falls in that window is the beginning of the stream - the
                // keyframe that client cannot start without. Its queue holds what it is given until
                // PLAY, and is as bounded as anyone else's. One that has been paused is skipped as
                // before: it asked for nothing, and stale media on resuming is not an answer.
                if (!connection.Play && connection.HasEverPlayed)
                    continue;

                RTPStream stream = connection.StreamOrNull(streamType);

                OutboundQueue outbound = connection.Outbound;

                if (stream == null || stream.RtpChannel == null || outbound == null)
                    continue;

                // Handed to the connection rather than written here. Writing took as long as the
                // client took to read, and every client on the stream waited its turn on this one
                // thread, so one that stopped reading held up the media for all of them.
                frame.AddRef();
                outbound.Enqueue(frame);
            }

            // Nothing is dropped here any more. A frame is handed to a connection rather than written
            // to it, so whether it could be sent is not known until later - the writer drops the
            // connection when its own write fails.
        }

        #endregion // Track sink

        #region Tracks

        /// <summary>
        /// The packetizers this server's tracks send with, keyed by encoding name in any case, each built from the payload
        /// format of the track it sends and the options. Initially SharpRTP's, from <see cref="RTPPayloadFormats.Packetizers"/>.
        /// Setting one adds a codec - sent by a <see cref="PayloadFormatTrack"/> with that name - or replaces the one with that
        /// name for this library's tracks; removing one means this server does not send that codec. A track takes these when
        /// its stream source is added (<see cref="AddStreamSource"/>), and builds its packetizer from them when it sends its
        /// first frame: change them before that. For H264, H265 and H266, a replacement must be an
        /// <see cref="IRTPNalUnitPacketizer"/>: their tracks hand it NAL units.
        /// </summary>
        public IDictionary<string, Func<RTPPayloadFormat, RTPPacketizerOptions, IRTPPacketizer>> Packetizers { get; } = CreatePacketizers();

        private static IDictionary<string, Func<RTPPayloadFormat, RTPPacketizerOptions, IRTPPacketizer>> CreatePacketizers()
        {
            var packetizers = new Dictionary<string, Func<RTPPayloadFormat, RTPPacketizerOptions, IRTPPacketizer>>(StringComparer.OrdinalIgnoreCase);
            foreach (var codec in RTPPayloadFormats.Packetizers)
                packetizers[codec.Key] = codec.Value;
            return packetizers;
        }

        public void AddStreamSource(RTSPStreamSource streamSource)
        {
            if (streamSource == null)
                throw new ArgumentNullException(nameof(streamSource));

            foreach (ITrack track in streamSource.Tracks)
            {
                track.Sink = this;
                track.StreamID = streamSource.StreamID;

                // so a track reports wherever the server it has just joined does, and sends with its packetizers
                if (track is TrackBase known)
                {
                    known.Logger = Logger;
                    known.Packetizers = Packetizers;
                }
            }

            // the list is read by the RTSP and media threads under this lock, so it has to be taken to write it too
            lock (_connectionList)
            {
                if (StreamSources.Any(x => x.StreamID == streamSource.StreamID))
                {
                    throw new ArgumentException($"A stream source with the ID '{streamSource.StreamID}' has already been added.", nameof(streamSource));
                }

                // Two tracks with the same SSRC would break demultiplexing on the receiver. SSRCs are drawn at
                // random, and among a thousand tracks two occasionally draw the same one: a drawn SSRC that is
                // taken is drawn again. One set by hand is not the server's to change, so a clash with it is refused.
                var taken = new HashSet<uint>(StreamSources.SelectMany(TrackSSRCs));
                foreach (ITrack track in streamSource.Tracks)
                {
                    while (!taken.Add(track.SSRC))
                    {
                        if (track is TrackBase drawn && !drawn.SsrcSet)
                        {
                            drawn.DrawSsrcAgain();
                        }
                        else
                        {
                            throw new ArgumentException($"SSRC {track.SSRC} is already used by another track. Every track must have a unique SSRC.", nameof(streamSource));
                        }
                    }
                }

                StreamSources.Add(streamSource);
                _streamsById = StreamSources.ToDictionary(x => x.StreamID);
            }
        }

        /// <summary>
        /// The SSRCs of whichever tracks a stream source has.
        /// </summary>
        private static List<uint> TrackSSRCs(RTSPStreamSource streamSource)
        {
            var ssrcs = new List<uint>(2);

            foreach (ITrack track in streamSource.Tracks)
            {
                ssrcs.Add(track.SSRC);
            }

            return ssrcs;
        }

        public void RemoveStreamSource(RTSPStreamSource streamSource)
        {
            if (streamSource == null)
                throw new ArgumentNullException(nameof(streamSource));

            RTSPConnection finishedGroup;
            RTSPConnection[] watching;

            lock (_connectionList)
            {
                if (!this.StreamSources.Contains(streamSource))
                {
                    return;
                }

                foreach (ITrack track in streamSource.Tracks)
                {
                    track.Sink = null;
                }

                // Taken under the lock, said goodbye to and shut down outside it - both of those
                // wait on the connection's writer, and this lock is what the whole server is behind.
                var clients = new List<RTSPConnection>(streamSource.ConnectionList.Count);

                foreach (RTSPConnection connection in streamSource.ConnectionList)
                {
                    // Not the group's own sender: it has no session to remove, so it is taken apart
                    // below rather than left holding its sockets.
                    if (streamSource.Multicast != null && ReferenceEquals(connection, streamSource.Multicast.Sender))
                    {
                        continue;
                    }

                    clients.Add(connection);
                }

                watching = clients.ToArray();

                // Whatever is left of the group. Usually nothing, because the last client to be
                // removed below takes it with them - but a group outlives its listeners if a SETUP
                // created one and then could not finish, and a stream being taken away is the end of
                // its group whether anyone was listening or not.
                finishedGroup = CloseMulticastGroup(streamSource);

                this.StreamSources.Remove(streamSource);
                _streamsById = StreamSources.ToDictionary(x => x.StreamID);
            }

            foreach (RTSPConnection connection in watching)
            {
                foreach (var stream in connection.Streams)
                {
                    SendRTCPBye(connection, stream);
                }

                RemoveSession(connection);
            }

            ShutDownMulticastSenders(new List<RTSPConnection> { finishedGroup });
        }

        public ReadOnlyCollection<RTSPStreamSource> GetStreamSources()
        {
            lock (_connectionList)
            {
                // a snapshot, so the caller cannot observe the list changing underneath them
                return new ReadOnlyCollection<RTSPStreamSource>(StreamSources.ToList());
            }
        }

        #endregion // Tracks
    }
}
