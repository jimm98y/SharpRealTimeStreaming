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

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SharpISOBMFF;
using SharpISOBMFF.Extensions;
using SharpMP4.Readers;
using SharpRTSPServer;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Timer = System.Timers.Timer;

namespace RTSPServerApp;

internal class RTSPServerWorker : BackgroundService
{
    public class MediaFile
    {
        public string FilePath { get; set; }
        public string StreamID { get; set; }
        public bool Shuffle { get; set; }
        // how many AAC frames go in each RTP packet, and how they are laid out: HeadersFirst (RFC 3640) or HeaderBeforeEach
        public int AudioFramesPerPacket { get; set; } = 1;
        public SharpRTSPServer.AACFramesLayout AudioFramesLayout { get; set; }
    }

    public class MediaFileReader : IDisposable
    {
        private bool _disposedValue;
        public string StreamID { get; }
        /// <summary>The stream the file is fed to; the ticker checks it for clients.</summary>
        public RTSPStreamSource Source { get; set; }
        public int VideoRtpBaseTime { get; set; }
        public Timer VideoTimer { get; set; }
        public int AudioRtpBaseTime { get; set; }
        public Timer AudioTimer { get; set; }

        // what each wake-up of the worker's single timer runs for each track; null once stopped
        public Action VideoTick { get; set; }
        public Action AudioTick { get; set; }
        public IsoStream IsoStream { get; set; }

        /// <summary>
        /// How far into the playout the current time through the file begins, in seconds.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A file played on a loop has presentation times that go back to zero every time round,
        /// and RTP timestamps that went back with them would tell the client the stream had
        /// jumped into the past. This carries the playout forward across the joins: every
        /// timestamp sent is this plus the time within the file, so the clock only ever advances.
        /// </para>
        /// <para>
        /// One value for the whole file rather than one per track, which is the point. Each track
        /// used to notice the end on its own and start again on its own, so the sound and the
        /// picture went round at different moments and drifted apart by the difference every time
        /// - a few seconds a loop, never recovered.
        /// </para>
        /// </remarks>
        public double LoopOffsetSeconds { get; set; }

        /// <summary>
        /// The furthest into the file any of its tracks has reached this time round, in seconds.
        /// </summary>
        /// <remarks>
        /// What the loop advances by, so that the track which ran out first does not carry the
        /// others back over ground they had already covered.
        /// </remarks>
        public double FurthestSeconds { get; set; }

        /// <summary>
        /// Whether a track is still handing back samples from where it was before the loop.
        /// </summary>
        /// <remarks>
        /// Putting a track back to its first sample does not take effect at once: the reader has
        /// a fragment in hand and goes on returning what is left of it. Those samples belong to
        /// the end of the file, and feeding them once the offset has moved on sends them a whole
        /// file into the future and then jumps back - which is the tail of the sound playing over
        /// the beginning of the next time round. They are skipped until the track's own times go
        /// backwards, which is the reader actually arriving at the start.
        /// </remarks>
        public bool VideoRewinding { get; set; }

        /// <summary>
        /// While nobody is watching, the track is neither read nor fed but its clock keeps running; when a client returns,
        /// the track is moved to where the clock says it should be playing now (<see cref="RTSPServerWorker"/>'s ResumeAtClock).
        /// </summary>
        public bool VideoIdle { get; set; }
        // the maximum number of samples per track the next tick sends: PACING_MAX_PER_WAKE for each PACING_WAKE_MS since
        //  its pacer's last pass, set by its pacer
        public int MaxPerTick { get; set; } = PACING_MAX_PER_WAKE;
        public bool AudioIdle { get; set; }

        /// <summary>The length of one pass through the file, in seconds, from its tracks' sample timings; 0 until a track resumes.</summary>
        public double DurationSeconds { get; set; }

        /// <summary>
        /// When the video resumes at the keyframe before the clock, the index of the keyframe after it: once the first
        /// keyframe has been fed, giving a joining client a picture at once, reading continues from this one, at its own
        /// time. -1 if there is none.
        /// </summary>
        public int VideoNextKeyFrame { get; set; } = -1;

        public bool AudioRewinding { get; set; }

        /// <summary>
        /// The one clock both tracks are paced by, running from the moment playout starts.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Each track used to be driven by a timer set to its own sample duration, and the rate a
        /// stream leaves at was therefore whatever those timers happened to do. They do not keep the
        /// period asked of them: a Windows timer fires on the system tick, so a period that is not a
        /// multiple of it is rounded up, and the callback's own work is added on top with nothing to
        /// take it off again. The two tracks therefore ran slow by different amounts, which is the
        /// same thing as the sound sliding away from the picture - and it accumulates, so a second
        /// time round the file was seconds out.
        /// </para>
        /// <para>
        /// So the timers no longer decide anything but when to look. What is sent is whatever this
        /// clock says is due, and both tracks read it, which is what makes them unable to separate
        /// however badly the timers behave.
        /// </para>
        /// </remarks>
        public Stopwatch Clock { get; } = new Stopwatch();

        /// <summary>
        /// How far into the playout each track has been sent, in seconds, counting across loops.
        /// </summary>
        /// <remarks>
        /// The sending condition is this against the clock, so a late wake-up sends everything it
        /// missed and an early one sends nothing. Being an absolute playout time, it carries across
        /// a loop unchanged - <see cref="LoopOffsetSeconds"/> has already moved on by the time the
        /// next sample is timed against it.
        /// </remarks>
        public double VideoSentThroughSeconds { get; set; }

        public double AudioSentThroughSeconds { get; set; }

        /// <summary>Where each track was last time it was read, to notice that going backwards.</summary>
        public double VideoLastSeconds { get; set; }

        public double AudioLastSeconds { get; set; }

        public MediaFileReader(string streamID)
        {
            StreamID = streamID;
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposedValue)
            {
                if (disposing)
                {
                    AudioTimer?.Dispose();
                    VideoTimer?.Dispose();
                    IsoStream?.Dispose(); // otherwise the file handle stays open for the life of the process
                }

                _disposedValue = true;
            }
        }

        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }

    private readonly ILoggerFactory _loggerFactory;
    private readonly IConfiguration _configuration;
    private RTSPServer _server;

    private List<MediaFileReader> _mediaFileStreamReaders = new List<MediaFileReader>();

    // stops the pacers' threads
    private volatile bool _stopping;

    /// <summary>
    /// The users this server will authenticate, read from the Users section of appsettings.json.
    /// </summary>
    /// <remarks>
    /// A name and a password apiece, so a server can have several. An empty or missing section
    /// means no repository at all, which is a server that does not authenticate - only appropriate
    /// on a trusted network.
    /// </remarks>
    private static IUserRepository ReadUsers(IConfiguration configuration, string section)
    {
        // Binds straight onto UserInfo, so the section is a list of the same shape the repository
        // hands back: a UserName and a Password apiece.
        UserInfo[] configured = configuration.GetSection(section).Get<UserInfo[]>();

        if (configured == null)
        {
            return null;
        }

        var users = new InMemoryUserRepository();

        foreach (UserInfo user in configured)
        {
            if (!string.IsNullOrEmpty(user?.UserName) && !string.IsNullOrEmpty(user.Password))
            {
                users.Add(user.UserName, user.Password);
            }
        }

        return users.Count > 0 ? users : null;
    }

    /// <summary>
    /// Whether to keep the last keyframe of a stream to start a client on, from appsettings.json.
    /// </summary>
    /// <remarks>
    /// On when the setting is missing, which is what this sample has always done. Set it to false
    /// to have a client that joins mid-group wait for the next real keyframe instead.
    /// </remarks>
    private static bool ReadKeepLastKeyFrame(string value)
    {
        return !bool.TryParse(value, out bool keep) || keep;
    }

    /// <summary>
    /// Basic sends the password in a reversible form, so it stays off unless the config asks for it.
    /// </summary>
    private static RtspAuthenticationScheme ReadAuthenticationScheme(string allowBasicAuthentication)
    {
        return bool.TryParse(allowBasicAuthentication, out bool allowBasic) && allowBasic
            ? RtspAuthenticationScheme.Basic
            : RtspAuthenticationScheme.Digest;
    }

    public RTSPServerWorker(IConfiguration configuration, ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(loggerFactory);

        _loggerFactory = loggerFactory;
        _configuration = configuration;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var _logger = _loggerFactory.CreateLogger<RTSPServerWorker>();

        var hostName = _configuration["RTSPServerApp:HostName"];
        var port = ushort.Parse(_configuration["RTSPServerApp:Port"]);

        bool keepLastKeyFrame = ReadKeepLastKeyFrame(_configuration["RTSPServerApp:KeepLastKeyFrame"]);

        MediaFile[] mediaFiles = _configuration.GetSection("RTSPServerApp:Media").Get<MediaFile[]>();
        if (mediaFiles == null)
            return Task.CompletedTask;

        // how many spare packet buffers of each size to keep, set before any stream is fed; if not set, the library's 16384.
        //  Many streams looping one file in step, which keep and release their keyframes together, need more (RtpPackets.PooledBuffersPerSize)
        if (int.TryParse(_configuration["RTSPServerApp:PooledBuffersPerSize"], out int pooledBuffersPerSize) && pooledBuffersPerSize > 0)
            RtpPackets.PooledBuffersPerSize = pooledBuffersPerSize;

        _server = new RTSPServer(port, ReadUsers(_configuration, "RTSPServerApp:Users"), _loggerFactory);
        _server.AuthenticationScheme = ReadAuthenticationScheme(_configuration["RTSPServerApp:AllowBasicAuthentication"]);
        // if not set, the library's default (RTSPServer.DEFAULT_MAX_CONNECTIONS, 100); 0 means no limit
        if (int.TryParse(_configuration["RTSPServerApp:MaxConnections"], out int maxConnections))
            _server.MaxConnections = maxConnections;
        // seconds without a sign of life before a client is dropped; if not set, the library's default (60); 0 or less means never
        if (double.TryParse(_configuration["RTSPServerApp:SessionTimeoutSeconds"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sessionTimeoutSeconds))
            _server.SessionTimeout = sessionTimeoutSeconds > 0 ? TimeSpan.FromSeconds(sessionTimeoutSeconds) : System.Threading.Timeout.InfiniteTimeSpan;
        List<MediaFileReader> mediaFileReaders = new List<MediaFileReader>();


        foreach (var mediaFile in mediaFiles)
        {
            var mediaFileReader = new MediaFileReader(mediaFile.StreamID);
            ITrack rtspVideoTrack = null;
            ITrack rtspAudioTrack = null;

            string fileName = mediaFile.FilePath;
            RTSPStreamSource streamSource = null;

            if (Path.GetExtension(fileName).ToLowerInvariant() == ".mp4")
            {
                Stream inputFileStream = new BufferedStream(new FileStream(fileName, FileMode.Open, FileAccess.Read, FileShare.Read));
                mediaFileReader.IsoStream = new IsoStream(inputFileStream);
                var fmp4 = new Container();
                fmp4.Read(mediaFileReader.IsoStream);

                VideoReader inputReader = new VideoReader();
                inputReader.Parse(fmp4);
                IEnumerable<SharpMP4.Tracks.ITrack> inputTracks = inputReader.GetTracks();
                IEnumerable<byte[]> videoUnits = null;

                foreach (var inputTrack in inputTracks)
                {
                    if (inputTrack.HandlerType == HandlerTypes.Video)
                    {
                        videoUnits = inputTrack.GetContainerSamples();

                        if (inputTrack is SharpMP4.Tracks.H264Track)
                        {
                            var parameterSets = videoUnits.Take(2).ToList();
                            if (parameterSets.Count < 2)
                            {
                                _logger.LogWarning("Skipping {fileName}: the H264 track has no SPS and PPS.", fileName);
                                continue;
                            }

                            var h264Track = new SharpRTSPServer.H264Track();
                            h264Track.SetParameterSets(parameterSets[0], parameterSets[1]);
                            rtspVideoTrack = h264Track;
                        }
                        else if (inputTrack is SharpMP4.Tracks.H265Track)
                        {
                            var parameterSets = videoUnits.Take(3).ToList();
                            if (parameterSets.Count < 3)
                            {
                                _logger.LogWarning("Skipping {fileName}: the H265 track has no VPS, SPS and PPS.", fileName);
                                continue;
                            }

                            var h265Track = new SharpRTSPServer.H265Track();
                            h265Track.SetParameterSets(parameterSets[0], parameterSets[1], parameterSets[2]);
                            rtspVideoTrack = h265Track;
                        }
                        else if (inputTrack is SharpMP4.Tracks.H266Track)
                        {
                            var parameterSets = videoUnits.Take(2).ToList();
                            if (parameterSets.Count < 2)
                            {
                                _logger.LogWarning("Skipping {fileName}: the H266 track has no SPS and PPS.", fileName);
                                continue;
                            }

                            var h266Track = new SharpRTSPServer.H266Track();
                            h266Track.SetParameterSets(null, null, parameterSets[0], parameterSets[1], null);
                            rtspVideoTrack = h266Track;
                        }
                        else if (inputTrack is SharpMP4.Tracks.AV1Track)
                        {
                            var av1Track = new SharpRTSPServer.AV1Track();
                            av1Track.SetOBUs(videoUnits.ToList());
                            rtspVideoTrack = av1Track;
                        }
                        else if (inputTrack is SharpMP4.Tracks.VP9Track)
                        {
                            // Nothing out of band: what a decoder needs is in each key frame's header.
                            rtspVideoTrack = new SharpRTSPServer.VP9Track();
                        }
                        else
                        {
                            continue;
                        }

                        mediaFileReader.VideoRtpBaseTime = Random.Shared.Next();

                        // sample.PTS is expressed in the MP4 *media* timescale (mdhd, e.g. 12288 for this file),
                        //  but the video RTP/SDP clock is 90000 Hz. Feeding the raw PTS makes the RTP timestamps
                        //  advance ~7x too slowly, so the client renders choppy video. We must rescale the PTS
                        //  into the 90 kHz domain. Note: inputTrack.Timescale cannot be used as the divisor - for
                        //  fragmented MP4 it falls back to the SPS VUI timing (48 here), which does not match the
                        //  media timescale the PTS values are actually expressed in.
                        uint sourceVideoTimescale = GetMediaTimescale(fmp4, inputTrack.TrackID);
                        const int VIDEO_RTP_CLOCK = 90000;

                        double videoSampleSeconds = inputTrack.DefaultSampleDuration / (double)inputTrack.Timescale;

                        // The tick is queued to the thread pool every interval, whether or not
                        //  the last one has returned, and a send held up by a slow client lets the
                        //  next wake-up read later frames and send them first. One wake-up of the
                        //  track at a time keeps the frames in the order they were read, without
                        //  holding up the other track the way sending under the reader's lock would - and
                        //  while one is still sending, the next is skipped rather than blocking a pool thread.
                        object videoFeedGate = new object();
                        var videoFeed = new List<ReadOnlyMemory<byte>>();
                        // the track's samples are all read into this one object, whose data stays valid until the next
                        //  read, so it is fed before then: a new MediaSample per read was half of what the server allocated
                        var videoSample = new MediaSample();
                        // the sample's units are parsed into this list: an enumerable per sample allocated an iterator per sample
                        var videoSampleUnits = new List<ArraySegment<byte>>();
                        // the timings of the track's samples: read on the first resume, then kept
                        SampleTiming[] videoTimings = null;

                        mediaFileReader.VideoTick = () =>
                        {
                            if (!Monitor.TryEnter(videoFeedGate))
                                return;
                            try
                            {
                                // if the file's other track is being fed, this wake-up gives way to it: waiting instead, with every
                                //  audio tick queued behind its file's video, spun half the server's CPU in the lock with 300 streams;
                                //  the next wake-up sends whatever is due
                                if (!Monitor.TryEnter(mediaFileReader))
                                    return;
                                try
                                {
                                    // nothing is read while nobody is watching: with 1000 streams configured and no clients,
                                    //  the server used to read and feed them all, at a cost of a core and a half
                                    if (streamSource.ConnectionList.Count == 0)
                                    {
                                        mediaFileReader.VideoIdle = true;
                                        return;
                                    }
                                    if (mediaFileReader.VideoIdle)
                                    {
                                        mediaFileReader.VideoIdle = false;
                                        mediaFileReader.VideoRewinding = false;
                                        videoTimings ??= inputReader.GetSampleTimings(inputTrack.TrackID);
                                        mediaFileReader.VideoSentThroughSeconds = ResumeAtClock(mediaFileReader, inputReader, inputTrack.TrackID, videoTimings, sourceVideoTimescale, keyFrame: true);
                                    }

                                    // Send what the clock says is due, not one sample per wake-up. See
                                    // MediaFileReader.Clock for why the wake-up cannot be trusted to be
                                    // the sample duration.
                                    for (int sent = 0; sent < mediaFileReader.MaxPerTick; sent++)
                                    {
                                        double due = mediaFileReader.Clock.Elapsed.TotalSeconds + PACING_LEAD_SECONDS;
                                        if (mediaFileReader.VideoSentThroughSeconds > due)
                                            break;

                                        var sample = inputReader.ReadSample(inputTrack.TrackID, videoSample) ? videoSample : null;

                                        if (sample == null)
                                        {
                                            if (mediaFile.Shuffle)
                                            {
                                                StartFileAgain(mediaFileReader, inputReader.Tracks);

                                                // The next time round begins here rather than at the next
                                                // wake-up, so a loop costs no gap in the picture.
                                                continue;
                                            }

                                            // end streaming
                                            mediaFileReader.VideoTick = null;
                                            _server.RemoveStreamSource(streamSource);
                                            break;
                                        }

                                        var units = videoSampleUnits;
                                        units.Clear();
                                        inputReader.ParseSample(inputTrack.TrackID, sample.Data, units);

                                        // Where this sample sits in the file, and where that is in the
                                        // playout - which stops being the same thing once the file has been
                                        // round more than once.
                                        double videoSeconds = (double)sample.PTS / sourceVideoTimescale;
                                        double videoDecodeSeconds = (double)sample.DTS / sourceVideoTimescale;
                                        if (mediaFileReader.VideoRewinding)
                                        {
                                            // Near the beginning of the file, not merely earlier than before.
                                            // Putting the track back to its first sample rewinds the reader as far
                                            // as the fragment it had in hand and no further, so what comes back
                                            // next is the last second or so of the file over again - which is
                                            // exactly what this is here to swallow.
                                            if (videoSeconds >= START_OF_FILE_SECONDS)
                                            {
                                                mediaFileReader.VideoLastSeconds = videoSeconds;

                                                // Swallowed, not waited on: these carry no playout time, so
                                                // stopping here would cost the track a wake-up apiece and put
                                                // it behind the one that had none to swallow.
                                                continue;
                                            }

                                            mediaFileReader.VideoRewinding = false;
                                        }

                                        mediaFileReader.VideoLastSeconds = videoSeconds;
                                        mediaFileReader.FurthestSeconds = Math.Max(
                                            mediaFileReader.FurthestSeconds, videoSeconds + videoSampleSeconds);
                                        mediaFileReader.VideoSentThroughSeconds =
                                            mediaFileReader.LoopOffsetSeconds + videoDecodeSeconds + videoSampleSeconds;

                                        long videoPts = (long)((mediaFileReader.LoopOffsetSeconds + videoSeconds) * VIDEO_RTP_CLOCK);

                                        // Fed under the lock straight from the reader's buffer, not copied: the
                                        //  server packetizes it into its own packets and queues them, so writing
                                        //  to a client is no longer part of feeding - the lock holds up only the
                                        //  stream's other track, and only while packetizing. There is one lock
                                        //  per stream: its two tracks share a reader, other streams do not - with
                                        //  one lock for all, 1000 streams' ticks queued at once all queued on it.
                                        //  Copying each sample was 70% of what the server allocated.
                                        videoFeed.Clear();
                                        AddUnits(videoFeed, units);
                                        rtspVideoTrack.FeedInRawSamples((uint)unchecked(mediaFileReader.VideoRtpBaseTime + videoPts), videoFeed);

                                        // the keyframe before the clock has been sent, giving a joining client a picture at once:
                                        //  the pictures after it are skipped, and the next read is the next keyframe, at its own time
                                        if (mediaFileReader.VideoNextKeyFrame >= 0)
                                        {
                                            int next = mediaFileReader.VideoNextKeyFrame;
                                            mediaFileReader.VideoNextKeyFrame = -1;
                                            inputReader.SeekSample(inputTrack.TrackID, (uint)next);
                                            if (next < videoTimings.Length)
                                            {
                                                mediaFileReader.VideoSentThroughSeconds = mediaFileReader.LoopOffsetSeconds + videoTimings[next].DTS / (double)sourceVideoTimescale;
                                            }
                                            else
                                            {
                                                // if there is none after it, the next one is the first of the next loop: wait for the end
                                                mediaFileReader.VideoSentThroughSeconds = mediaFileReader.LoopOffsetSeconds + mediaFileReader.DurationSeconds;
                                                mediaFileReader.FurthestSeconds = Math.Max(mediaFileReader.FurthestSeconds, mediaFileReader.DurationSeconds);
                                            }
                                        }
                                    }
                                }
                                finally
                                {
                                    Monitor.Exit(mediaFileReader);
                                }
                            }
                            finally
                            {
                                Monitor.Exit(videoFeedGate);
                            }
                        };

                        break;
                    }
                }

                foreach (var inputTrack in inputTracks)
                {
                    if (inputTrack.HandlerType == HandlerTypes.Sound)
                    {
                        if (inputTrack is SharpMP4.Tracks.AACTrack aac)
                        {
                            rtspAudioTrack = new SharpRTSPServer.AACTrack(aac.AudioSpecificConfig.ToBytes(), (int)aac.SamplingRate, aac.ChannelCount);
                            // set per stream: 2 frames per packet halves the number of audio packets sent to each client
                            ((SharpRTSPServer.AACTrack)rtspAudioTrack).FramesPerPacket = mediaFile.AudioFramesPerPacket;
                            ((SharpRTSPServer.AACTrack)rtspAudioTrack).FramesLayout = mediaFile.AudioFramesLayout;
                        }
                        else if (inputTrack is SharpMP4.Tracks.OpusTrack opus)
                        {
                            rtspAudioTrack = new SharpRTSPServer.OpusTrack();
                        }
                        else if (inputTrack is SharpMP4.Tracks.PcmTrack { Companding: not SharpMP4.Tracks.PcmCompanding.None, SampleRate: G711Audio.Clock, ChannelCount: 1 } pcm)
                        {
                            // 8 kHz mono G.711 from a file with QuickTime's 'ulaw' or 'alaw': its samples are read once for
                            //  every stream of the file, and fed 20 ms at a time by the stream's clock - see G711Audio
                            bool aLaw = pcm.Companding == SharpMP4.Tracks.PcmCompanding.ALaw;
                            ITrack g711Track = aLaw ? new SharpRTSPServer.PCMATrack() : new SharpRTSPServer.PCMUTrack();
                            rtspAudioTrack = g711Track;
                            byte[] g711 = G711Audio.Open(fileName, inputReader, inputTrack.TrackID);
                            byte[] silence = new byte[G711Audio.PacketSamples];
                            silence.AsSpan().Fill(G711Audio.Silence(aLaw));
                            mediaFileReader.AudioRtpBaseTime = Random.Shared.Next();
                            long g711Sent = 0; // the clock position, in samples, sent so far
                            var g711Feed = new List<ReadOnlyMemory<byte>>(1) { default };
                            object g711Gate = new object();

                            mediaFileReader.AudioTick = () =>
                            {
                                if (!Monitor.TryEnter(g711Gate))
                                    return;
                                try
                                {
                                    if (streamSource.ConnectionList.Count == 0)
                                    {
                                        mediaFileReader.AudioIdle = true;
                                        return;
                                    }

                                    long due = (long)((mediaFileReader.Clock.Elapsed.TotalSeconds + PACING_LEAD_SECONDS) * G711Audio.Clock);
                                    if (mediaFileReader.AudioIdle)
                                    {
                                        // a client is back: resume from where the clock is playing now
                                        mediaFileReader.AudioIdle = false;
                                        g711Sent = due / G711Audio.PacketSamples * G711Audio.PacketSamples;
                                    }

                                    for (int sent = 0; sent < mediaFileReader.MaxPerTick && g711Sent + G711Audio.PacketSamples <= due; sent++)
                                    {
                                        // the position in the file where the picture is, with loops counted off the same way as the
                                        //  picture's, and silence past the end of the audio when the picture runs longer
                                        long at = g711Sent - (long)Math.Round(mediaFileReader.LoopOffsetSeconds * G711Audio.Clock);
                                        g711Feed[0] = at >= 0 && at + G711Audio.PacketSamples <= g711.Length ? g711.AsMemory((int)at, G711Audio.PacketSamples) : silence;
                                        g711Track.FeedInRawSamples((uint)unchecked(mediaFileReader.AudioRtpBaseTime + g711Sent), g711Feed);
                                        g711Sent += G711Audio.PacketSamples;
                                    }
                                }
                                finally
                                {
                                    Monitor.Exit(g711Gate);
                                }
                            };

                            break;
                        }
                        else
                        {
                            continue;
                        }

                        mediaFileReader.AudioRtpBaseTime = Random.Shared.Next();

                        uint sourceAudioTimescale = GetMediaTimescale(fmp4, inputTrack.TrackID);
                        int audioRtpClock = AudioRtpClockOf(rtspAudioTrack);

                        double audioSampleSeconds = inputTrack.DefaultSampleDuration / (double)inputTrack.Timescale;

                        // As the picture: one wake-up at a time, so frames go out in the order read.
                        object audioFeedGate = new object();
                        var audioFeed = new List<ReadOnlyMemory<byte>>();
                        var audioSample = new MediaSample();
                        var audioSampleUnits = new List<ArraySegment<byte>>();
                        SampleTiming[] audioTimings = null;

                        mediaFileReader.AudioTick = () =>
                        {
                            if (!Monitor.TryEnter(audioFeedGate))
                                return;
                            try
                            {
                                // if the file's other track is being fed, this wake-up gives way to it: waiting instead, with every
                                //  audio tick queued behind its file's video, spun half the server's CPU in the lock with 300 streams;
                                //  the next wake-up sends whatever is due
                                if (!Monitor.TryEnter(mediaFileReader))
                                    return;
                                try
                                {
                                    // as for the picture: nothing is read while nobody is watching
                                    if (streamSource.ConnectionList.Count == 0)
                                    {
                                        mediaFileReader.AudioIdle = true;
                                        return;
                                    }
                                    if (mediaFileReader.AudioIdle)
                                    {
                                        mediaFileReader.AudioIdle = false;
                                        mediaFileReader.AudioRewinding = false;
                                        audioTimings ??= inputReader.GetSampleTimings(inputTrack.TrackID);
                                        mediaFileReader.AudioSentThroughSeconds = ResumeAtClock(mediaFileReader, inputReader, inputTrack.TrackID, audioTimings, sourceAudioTimescale, keyFrame: false);
                                    }

                                    // The same clock as the picture, which is the whole point - see
                                    // MediaFileReader.Clock.
                                    for (int sent = 0; sent < mediaFileReader.MaxPerTick; sent++)
                                    {
                                        double due = mediaFileReader.Clock.Elapsed.TotalSeconds + PACING_LEAD_SECONDS;
                                        if (mediaFileReader.AudioSentThroughSeconds > due)
                                            break;

                                        var sample = inputReader.ReadSample(inputTrack.TrackID, audioSample) ? audioSample : null;

                                        if (sample == null)
                                        {
                                            if (mediaFile.Shuffle)
                                            {
                                                StartFileAgain(mediaFileReader, inputReader.Tracks);
                                                continue;
                                            }

                                            // end streaming
                                            mediaFileReader.AudioTick = null;
                                            _server.RemoveStreamSource(streamSource);
                                            break;
                                        }

                                        var units = audioSampleUnits;
                                        units.Clear();
                                        inputReader.ParseSample(inputTrack.TrackID, sample.Data, units);
                                        // As the video above: the file's units are not the clock the SDP
                                        // declares. For audio the two usually agree, which is why this went
                                        // unnoticed, but a file that counts otherwise should still play.
                                        double audioSeconds = (double)sample.PTS / sourceAudioTimescale;
                                        if (mediaFileReader.AudioRewinding)
                                        {
                                            // Near the beginning of the file, not merely earlier than before - see
                                            // the video track above for why.
                                            if (audioSeconds >= START_OF_FILE_SECONDS)
                                            {
                                                mediaFileReader.AudioLastSeconds = audioSeconds;

                                                // Swallowed, not waited on: these carry no playout time,
                                                // so stopping here would cost the track a wake-up apiece
                                                // and put it behind the one that had none to swallow.
                                                continue;
                                            }

                                            mediaFileReader.AudioRewinding = false;
                                        }

                                        mediaFileReader.AudioLastSeconds = audioSeconds;
                                        mediaFileReader.FurthestSeconds = Math.Max(
                                            mediaFileReader.FurthestSeconds, audioSeconds + audioSampleSeconds);
                                        mediaFileReader.AudioSentThroughSeconds =
                                            mediaFileReader.LoopOffsetSeconds + audioSeconds + audioSampleSeconds;

                                        long audioPts = (long)((mediaFileReader.LoopOffsetSeconds + audioSeconds) * audioRtpClock);
                                        // See the picture track: fed under the lock, straight from the reader's buffer.
                                        audioFeed.Clear();
                                        AddUnits(audioFeed, units);
                                        rtspAudioTrack.FeedInRawSamples((uint)unchecked(mediaFileReader.AudioRtpBaseTime + audioPts), audioFeed);
                                    }
                                }
                                finally
                                {
                                    Monitor.Exit(mediaFileReader);
                                }
                            }
                            finally
                            {
                                Monitor.Exit(audioFeedGate);
                            }
                        };

                        break;
                    }
                }
            }
            else if (Path.GetExtension(fileName).ToLowerInvariant() == ".ivf")
            {
                // VP8 or VP9 from an IVF file - MP4 cannot hold VP8. Its frames are read once for every stream of the file,
                //  and fed as an MP4's are: by the stream's pacer, by the clock, and not at all while nobody is watching
                var ivf = IvfFile.Open(fileName);
                rtspVideoTrack = ivf.FourCC switch
                {
                    "VP80" => new SharpRTSPServer.VP8Track(),
                    "VP90" => new SharpRTSPServer.VP9Track(),
                    _ => throw new NotSupportedException($"No track of the IVF file's {ivf.FourCC}: {fileName}")
                };

                var track = rtspVideoTrack;
                mediaFileReader.VideoRtpBaseTime = Random.Shared.Next();
                int frameIndex = 0;
                long loopClock = 0;
                var feed = new List<ReadOnlyMemory<byte>>(1) { default };

                void Feed(int index)
                {
                    feed[0] = ivf.Frames[index];
                    track.FeedInRawSamples((uint)unchecked(mediaFileReader.VideoRtpBaseTime + loopClock + ivf.Clock[index]), feed);
                }

                // past the last frame: loop again, or without Shuffle, end the stream
                bool Wrap()
                {
                    if (frameIndex < ivf.Frames.Count)
                        return true;
                    if (!mediaFile.Shuffle)
                    {
                        mediaFileReader.VideoTick = null;
                        _server.RemoveStreamSource(streamSource);
                        return false;
                    }
                    frameIndex = 0;
                    loopClock += ivf.DurationClock;
                    return true;
                }

                mediaFileReader.VideoTick = () =>
                {
                    if (!Monitor.TryEnter(mediaFileReader))
                        return;
                    try
                    {
                        if (streamSource.ConnectionList.Count == 0)
                        {
                            mediaFileReader.VideoIdle = true;
                            return;
                        }

                        long now = (long)((mediaFileReader.Clock.Elapsed.TotalSeconds + PACING_LEAD_SECONDS) * IvfFile.VideoClock);
                        if (mediaFileReader.VideoIdle)
                        {
                            // a client is back: resume where the clock is playing now. The key frame before that point is
                            //  fed at once, giving a joining client a picture, then playback goes on from the next key frame, at its time
                            mediaFileReader.VideoIdle = false;
                            loopClock = now / ivf.DurationClock * ivf.DurationClock;
                            int key = ivf.KeyFrameAtOrBefore(now - loopClock);
                            frameIndex = key;
                            Feed(key);
                            frameIndex = ivf.KeyFrameAfter(key);
                            if (!Wrap())
                                return;
                        }

                        for (int sent = 0; sent < mediaFileReader.MaxPerTick; sent++)
                        {
                            if (loopClock + ivf.Clock[frameIndex] > now)
                                break;
                            Feed(frameIndex++);
                            if (!Wrap())
                                return;
                        }
                    }
                    finally
                    {
                        Monitor.Exit(mediaFileReader);
                    }
                };

                _logger.LogDebug($"{mediaFile.StreamID}: {ivf.FourCC} of {ivf.Width}x{ivf.Height}, {ivf.Frames.Count} frames of {ivf.Rate}/{ivf.Scale} a second");
            }
            else
            {
                string[] jpgFiles = Directory.GetFiles(fileName, "*.jpg");
                int jpgFileIndex = 0;

                rtspVideoTrack = new SharpRTSPServer.MJpegTrack();

                mediaFileReader.VideoTimer = new Timer(1000);
                mediaFileReader.VideoTimer.Elapsed += (s, e) =>
                {
                    rtspVideoTrack.FeedInRawSamples((uint)jpgFileIndex * 1000, new List<ReadOnlyMemory<byte>> { File.ReadAllBytes(jpgFiles[jpgFileIndex++ % jpgFiles.Length]) });

                    if(jpgFileIndex % jpgFiles.Length == 0)
                    {
                        if(!mediaFile.Shuffle)
                        {
                            mediaFileReader.VideoTimer.Stop();
                            _server.RemoveStreamSource(streamSource);
                        }
                    }
                };
            }

            streamSource = new RTSPStreamSource(mediaFile.StreamID, rtspVideoTrack, rtspAudioTrack);
            mediaFileReader.Source = streamSource;

            // A client that arrives mid-group has nothing it can decode until the next keyframe.
            // Keeping the last one means it is given a picture straight away, and held on that
            // picture until the stream starts a group it can follow properly. It costs one frame
            // of memory per stream and starts that client on a picture the live stream has moved
            // on from, so it can be turned off.
            streamSource.KeepLastKeyFrame = keepLastKeyFrame;

            _server.AddStreamSource(streamSource);

            mediaFileReaders.Add(mediaFileReader);
        }

        _server.StartListen();

        foreach(var mediaFileReader in mediaFileReaders)
        {
            // Before the timers, so neither track can read a clock that is not running yet and
            // conclude that everything is due.
            mediaFileReader.Clock.Restart();
            mediaFileReader.VideoTimer?.Start();
            mediaFileReader.AudioTimer?.Start();

            _logger.LogInformation($"RTSP URL is rtsp://{hostName}:{port}/{mediaFileReader.StreamID} - authenticate as one of the configured users");
        }

        // The streams are ticked by a few dedicated threads, each handling its share of the streams, not by the thread pool:
        //  with each track's tick queued to the pool every 10 ms - 2000 ticks for 1000 streams - the pool's queue was never
        //  empty, and the server's accepts and its answers to RTSP requests, which also run on the pool, waited behind it -
        //  seconds on a busy machine - so a client's setup timed out. Only streams a client has come to are ticked, until
        //  nobody watches and their tracks are idle again; the rest cost nothing. Each starts idle, so its first client
        //  finds it where the clock is playing now.
        var pacers = new Pacer[Math.Max(2, Environment.ProcessorCount / 4)];
        for (int i = 0; i < pacers.Length; i++)
            pacers[i] = new Pacer();
        for (int i = 0; i < mediaFileReaders.Count; i++)
        {
            var reader = mediaFileReaders[i];
            var pacer = pacers[i % pacers.Length];
            reader.VideoIdle = reader.AudioIdle = true;
            if (reader.Source != null)
                reader.Source.ConnectionsChanged += (s, e) => pacer.Add(reader);
        }
        for (int i = 0; i < pacers.Length; i++)
        {
            var pacer = pacers[i];
            new Thread(() => pacer.Run(() => _stopping)) { IsBackground = true, Name = "Stream pacer #" + i }.Start();
        }

        return Task.CompletedTask;
    }

    // adds a sample's units to its feed: from a list, by index - foreach over an IEnumerable boxed the list's enumerator
    //  for every sample of every track
    private static void AddUnits(List<ReadOnlyMemory<byte>> feed, IEnumerable<ArraySegment<byte>> units)
    {
        if (units is IReadOnlyList<ArraySegment<byte>> list)
        {
            for (int i = 0; i < list.Count; i++)
                feed.Add(list[i]);
            return;
        }
        foreach (ArraySegment<byte> unit in units)
            feed.Add(unit);
    }

    // one thread's share of the streams, ticked every PACING_WAKE_MS: going by the clock, a late tick sends more and an early one none
    private sealed class Pacer
    {
        private readonly List<MediaFileReader> _active = new List<MediaFileReader>();
        private readonly List<MediaFileReader> _ticking = new List<MediaFileReader>();

        public void Add(MediaFileReader reader)
        {
            lock (_active)
            {
                if (!_active.Contains(reader))
                    _active.Add(reader);
            }
        }

        public void Run(Func<bool> stopping)
        {
            long last = System.Diagnostics.Stopwatch.GetTimestamp();
            while (!stopping())
            {
                Thread.Sleep((int)PACING_WAKE_MS);

                // a tick may send PACING_MAX_PER_WAKE samples for each wake interval elapsed since the last pass, up to a
                //  second's worth: when a pass took longer than one interval, on a machine short of CPU, a flat 4 per pass was
                //  less than a track's own rate and its stream fell behind for good
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                double wakes = (now - last) * 1000.0 / System.Diagnostics.Stopwatch.Frequency / PACING_WAKE_MS;
                last = now;
                int maxPerTick = PACING_MAX_PER_WAKE * (int)Math.Clamp(Math.Ceiling(wakes), 1, 1000 / PACING_WAKE_MS);

                // only the list copy is made under the lock, so an arriving client never waits for a tick
                _ticking.Clear();
                lock (_active)
                {
                    for (int i = _active.Count - 1; i >= 0; i--)
                    {
                        var reader = _active[i];
                        if (reader.Source.ConnectionList.Count == 0
                            && (reader.VideoTick == null || reader.VideoIdle) && (reader.AudioTick == null || reader.AudioIdle))
                        {
                            _active.RemoveAt(i);
                            continue;
                        }
                        _ticking.Add(reader);
                    }
                }

                foreach (var reader in _ticking)
                {
                    reader.MaxPerTick = maxPerTick;
                    reader.VideoTick?.Invoke();
                    reader.AudioTick?.Invoke();
                }
            }
        }
    }

    /// <summary>
    /// The clock an audio track's RTP timestamps are counted in, which for these codecs is the
    /// sampling rate.
    /// </summary>
    private static int AudioRtpClockOf(ITrack audioTrack)
    {
        switch (audioTrack)
        {
            case SharpRTSPServer.AACTrack aac:
                return aac.SamplingRate;

            case SharpRTSPServer.OpusTrack _:
                return 48000; // Opus is always carried at 48 kHz, whatever it was encoded at

            default:
                return 90000;
        }
    }

    /// <summary>
    /// How near the beginning of a file counts as the file having started again.
    /// </summary>
    /// <remarks>
    /// One sample is a few tens of milliseconds, so anything under a second is the start. It has to
    /// be a distance from the start rather than a step backwards, because the reader rewinds only as
    /// far as the fragment it had in hand: what it hands back after a loop is the last second or so
    /// of the file over again, which is earlier than before and still not the beginning.
    /// </remarks>
    private const double START_OF_FILE_SECONDS = 1.0;

    /// <summary>
    /// How often to look at the clock, in milliseconds.
    /// </summary>
    /// <remarks>
    /// Shorter than either track's sample duration, so no sample waits on the wake-up rate, and
    /// long enough that the pacer threads do not wake for nothing. The exact figure does not
    /// matter any more: what is sent is decided by the clock, so a wake-up that arrives late
    /// sends more and one that arrives early sends none.
    /// </remarks>
    private const double PACING_WAKE_MS = 10d;

    /// <summary>
    /// How far ahead of the clock to send, in seconds.
    /// </summary>
    /// <remarks>
    /// A packet has to reach the client before its moment, not at it, so the sender runs this
    /// much in front. It is the client's cue to buffer rather than starve; too much of it is
    /// just latency.
    /// </remarks>
    private const double PACING_LEAD_SECONDS = 0.05;

    /// <summary>
    /// The most samples one wake-up will send.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Catching up is still the point, but not all at once. At 512 a track that fell behind - a
    /// wake-up that arrived late, the other track holding the lock through a read - sent everything
    /// it owed in a single burst, and the stream left here in bursts with pauses between them
    /// rather than paced. Measured at the far end of an RTSP to WebRTC proxy, frames arrived up to
    /// 2.3 seconds away from where their own timestamps put them.
    /// </para>
    /// <para>
    /// Four per wake-up at <see cref="PACING_WAKE_MS"/> is 400 samples a second, well over any
    /// frame rate this serves, so catching up still takes a fraction of a second - but spread over
    /// wake-ups instead of dumped into one. The same measurement drops to 0.49 seconds.
    /// </para>
    /// </remarks>
    private const int PACING_MAX_PER_WAKE = 4;

    // Moves a track that has had no client to where the clock says it should be playing now, using its sample timings
    //  rather than reading through it: the loops through the file since then are counted off, then it seeks to its last
    //  sample at or before that point - for the picture, its last keyframe, so a joining client has a picture at once,
    //  with the keyframe after it kept to continue from (MediaFileReader.VideoNextKeyFrame).
    //  Returns that playout time, to be used as the time the track has been sent through.
    private static double ResumeAtClock(MediaFileReader reader, VideoReader input, uint trackID, SampleTiming[] timings, uint timescale, bool keyFrame)
    {
        foreach (var timing in timings)
            reader.DurationSeconds = Math.Max(reader.DurationSeconds, (timing.PTS + timing.Duration) / (double)timescale);

        double at = reader.Clock.Elapsed.TotalSeconds - reader.LoopOffsetSeconds;
        if (reader.DurationSeconds > 0 && at >= reader.DurationSeconds)
        {
            double loops = Math.Floor(at / reader.DurationSeconds);
            reader.LoopOffsetSeconds += loops * reader.DurationSeconds;
            reader.FurthestSeconds = 0;
            at -= loops * reader.DurationSeconds;
        }

        int index = 0;
        for (int i = 0; i < timings.Length && timings[i].DTS <= at * timescale; i++)
        {
            if (!keyFrame || timings[i].IsSyncSample)
                index = i;
        }

        if (keyFrame)
        {
            // if there is none after it, the first keyframe of the next loop
            reader.VideoNextKeyFrame = timings.Length;
            for (int i = index + 1; i < timings.Length; i++)
            {
                if (timings[i].IsSyncSample)
                {
                    reader.VideoNextKeyFrame = i;
                    break;
                }
            }
        }

        input.SeekSample(trackID, (uint)index);
        double seconds = timings.Length > 0 ? timings[index].DTS / (double)timescale : 0;
        reader.FurthestSeconds = Math.Max(reader.FurthestSeconds, seconds);
        return reader.LoopOffsetSeconds + seconds;
    }

    /// <summary>
    /// Starts the file again, carrying the playout clock forward over the join.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every track goes back to the beginning together, whichever of them ran out. They used to go
    /// back one at a time, as each noticed its own end - so a file whose sound is longer than its
    /// picture restarted the picture while the sound played on, and the two were that far apart
    /// from then on, and further again every time round.
    /// </para>
    /// <para>
    /// The offset advances by the furthest any track reached, so nothing is sent with a timestamp
    /// it has already used. Whatever the longer track had left is not sent: a loop has to cut
    /// somewhere, and cutting both tracks at the same instant is what keeps them together.
    /// </para>
    /// </remarks>
    private static void StartFileAgain(MediaFileReader reader, Dictionary<uint, TrackContext> tracks)
    {
        reader.LoopOffsetSeconds += reader.FurthestSeconds;
        reader.FurthestSeconds = 0;

        // Until each track's times go backwards, what it hands back is still the end of the file.
        reader.VideoRewinding = true;
        reader.AudioRewinding = true;

        foreach (var track in tracks)
        {
            track.Value.SampleIndex = 0;
            track.Value.FragmentIndex = 0;
        }
    }

    // Returns the media (mdhd) timescale for the given track. This is the clock the sample PTS/DTS values are
    //  expressed in, which (for fragmented MP4) is not necessarily the same as ITrack.Timescale.
    private static uint GetMediaTimescale(Container container, uint trackID)
    {
        foreach (var moov in container.Children.OfType<MovieBox>())
        {
            foreach (var trak in moov.Children.OfType<TrackBox>())
            {
                var tkhd = trak.Children.OfType<TrackHeaderBox>().FirstOrDefault();
                if (tkhd == null || tkhd.TrackID != trackID)
                    continue;

                var mdhd = trak.Children.OfType<MediaBox>().Single()
                    .Children.OfType<MediaHeaderBox>().Single();
                return mdhd.Timescale;
            }
        }

        throw new InvalidOperationException($"Could not find media timescale for track {trackID}.");
    }

    public override void Dispose()
    {
        base.Dispose();
        _stopping = true;

        for (int i = 0; i < _mediaFileStreamReaders.Count; i++)
        {
            var stream = _mediaFileStreamReaders[i];
            stream.Dispose();
        }

        _mediaFileStreamReaders.Clear();

        _server?.Dispose();
    }
}
