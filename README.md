# SharpRTSP client and server
This is a thin wrapper around the fantastic SharpRTSP, mostly based off their sample code with some API enhancements to make it easier to use. Added support for streaming Opus, AV1 and H266.

> **Upgrading from 0.7.x?** See [doc/migration.md](doc/migration.md).

## SharpRTSPClient
Simple RTSP client that supports MJPEG, H264, H265, H266, AV1, VP9 for video and AAC, Opus, PCMU and PCMA for audio.

[![NuGet version](https://img.shields.io/nuget/v/SharpRTSPClient.svg?style=flat-square)](https://www.nuget.org/packages/SharpRTSPClient)

Create the RTSP client:
```cs
using (RTSPClient client = new RTSPClient())
{
...
}
```

Subscribe to the tracks the stream offers, and to the media arriving on them:
```cs
client.NewTrack += (sender, e) => { ... }
client.ReceivedData += (sender, e) => { ... }
```

`NewTrack` is raised once per track as the description is read. It carries the track's index in
`e.TrackIndex`, what sort of media it is in `e.Kind`, the codec in `e.Codec`, and codec-specific
information from the SDP - SPS/PPS and the like - in `e.StreamConfigurationData`.

`ReceivedData` carries the frame in `e.Data`, and the same `e.TrackIndex` and `e.Kind` so you can
tell which track it came from: of H.264, H.265 and H.266 each NAL unit behind its start code, of AV1
each OBU with its size field, of the others the frame whole (see [SharpRTP](#sharprtp)). `ReceivedRawRTP` and `ReceivedRawRTCP` report the packets themselves
the same way.

For re-connection, you can optionally subscribe the `Stopped` event:
```cs
client.Stopped += (sender, e) => 
{ 
   client.TryReconnect();
}
```
Connect to the RTSP stream:
```cs
client.Connect("rtsp://localhost:8554/stream1", RTPTransport.TCP); 
```
Now you will start receiving callbacks with audio/video payload. 

To disconnect the RTSP stream, call `Stop` or just dispose the client:
```cs
client.Stop();
```

### Encrypted streams

For RTSPS, use an `rtsps://` URL. A certificate validation callback can be supplied if the server presents a certificate your machine does not trust:
```cs
client.Connect("rtsps://localhost:8322/stream1", RTPTransport.TCP, "admin", "password",
    userCertificateSelectionCallback: (sender, cert, chain, errors) => errors == SslPolicyErrors.None);
```

SRTP is negotiated automatically: when the SDP offers a `SAVP`/`SAVPF` profile with a `crypto`
attribute, the client derives the keys and decrypts RTP and RTCP for you, on every track it sets up.
The keys stay inside the client. To send RTCP on a protected stream, hand the client the
unprotected bytes and it will protect them with the right track's keys:

```cs
client.SendRTCP(trackIndex, client.BuildRtcpReceiverReport(ssrc));
```

### Streams with more than one track of a kind

A stream is however many tracks it has: two qualities, two languages, or the metadata describing
what is in the picture. Every one of them is reported the same way, and says which it is:

```cs
client.AcceptTrack = _ => true;   // take all of them, not just the first of each kind

client.NewTrack += (s, e) => Console.WriteLine($"track {e.TrackIndex}: {e.Kind} {e.Codec}");
client.ReceivedData += (s, e) => Save(e.TrackIndex, e.Data);
client.ReceivedRawRTP += (s, e) => Inspect(e.TrackIndex, e.Data);
client.ReceivedRawRTCP += (s, e) => Inspect(e.TrackIndex, e.Data);
```

Every one of these says which track it is about, and `TrackCount` says how many there are.
`SendRTCP` and `GetSsrc`/`SetSsrc` take the same index.

Which of the offered tracks are set up is `AcceptTrack`, one question per track:

```cs
client.AcceptTrack = _ => true;                            // everything on offer
client.AcceptTrack = t => t.Kind == TrackKind.Video;       // pictures only
client.AcceptTrack = t => t.Codec == "H265";               // the H265 one of two video tracks
client.AcceptTrack = t => t.AcceptedSoFar < 2;             // the first two, whatever they are
```

It is asked before anything is bound for the track, so one passed over costs no transport, no
`SETUP` and nothing on the wire, and it is only asked about tracks this client could actually play.
Unset, it takes the first track of each kind. `MaxTracks` bounds what a description can make the
client set up whatever the filter says.

### Knowing why a stream ended

The `Stopped` event reports a `StoppedReason` so you can decide whether reconnecting makes sense:

| Reason | Meaning |
| --- | --- |
| `ConnectionFailed` | The TCP/TLS connection could not be established. |
| `Unauthorized` | The credentials were rejected. |
| `NotFound` | The server does not have the requested stream. |
| `RtcpBye` | The server sent an RTCP BYE for the stream we were receiving. |
| `ServerError` | The server rejected a request with an error we cannot recover from. |
| `UnsupportedMedia` | The SDP described no media this client can play. |
| `ProtocolError` | The RTSP dialog failed unexpectedly. Details are in the log. |
| `EncryptionUnavailable` | The SDP described the media as encrypted but gave no key this client can use, so it stopped rather than accept the media unprotected. |

Retrying is only worthwhile for `ConnectionFailed`, `RtcpBye` and sometimes `ServerError`; the rest will fail again the same way.

## SharpRTSPServer
Simple RTSP server that supports MJPEG, H264, H265, H266, AV1, VP9 for video and AAC, Opus, PCMU and PCMA for audio. 

[![NuGet version](https://img.shields.io/nuget/v/SharpRTSPServer.svg?style=flat-square)](https://www.nuget.org/packages/SharpRTSPServer)

Create the server on port 8554:
```cs
using (var server = new RTSPServer(8554, new InMemoryUserRepository("admin", "password")))
{
...
}
```

Create tracks for the media you want to stream. For instance H264 video with AAC audio:
```cs
var h264Track = new H264Track();
h264Track.SetParameterSets(sps, pps); // Sequence Parameter Set (SPS) and Picture Parameter Set (PPS) are provided by your video source as byte[] 

var aacTrack = new AACTrack(audioSpecificConfig, samplingRate, channelCount); // audioSpecificConfig is provided by your audio source as byte[], samplingRate and channelCount are also properties of the audio source
```

Create a stream source from the tracks an add it to the server:
```cs
var streamSource = new RTSPStreamSource("stream1", h264Track, aacTrack);
server.AddStreamSource(streamSource);
```

Multiple streams can be added, each identified by unique stream ID:
```cs
var streamSource2 = new RTSPStreamSource("stream2", h265Track, null);
server.AddStreamSource(streamSource2);
```

Start listening for incoming requests:
```cs
server.StartListen();
```

To stream video, use the track instances and call `FeedInRawSamples` in regular intervals:
```cs
h264Track.FeedInRawSamples(rtpVideoBaseTime + videoPTS, new List<byte[]> { nal1, nal2, ... });
```

The same applies to audio:
```cs
aacTrack.FeedInRawSamples(rtpAudioBaseTime + audioPTS, new List<byte[]> { aacFrame });
```

### Available tracks

| Video | Audio |
| --- | --- |
| `H264Track`, `H265Track`, `H266Track`, `AV1Track`, `VP9Track`, `MJpegTrack` | `AACTrack`, `OpusTrack`, `PCMATrack`, `PCMUTrack` |

`ProxyTrack` forwards RTP that has already been packetized elsewhere, which is what the FFmpeg and PCAPNG samples use. Pair it with `RTSPStreamSource.OverrideSDP` to supply the SDP yourself.

### RTSPS, SRTP and HTTP tunnelling

The full constructor takes a TLS certificate, an HTTP tunnelling flag and an SRTP crypto suite:
```cs
using (var server = new RTSPServer(8322, new InMemoryUserRepository("admin", "password"),
    useHttpTunnel: false,
    tlsCertificate: certificate,
    srtpCryptoSuite: SrtpCryptoSuites.AES_CM_128_HMAC_SHA1_80,
    loggerFactory: null))
{
    ...
}
```

Passing a certificate makes the server listen for `rtsps://`; combining it with `useHttpTunnel` gives RTSP over HTTPS. To stream SRTP, also set the track's profile:
```cs
h264Track.RtpProfile = RtpProfiles.SAVP;
```
The server then generates per-connection keys and advertises them in the SDP `a=crypto` attribute.

Configure SRTP together with a TLS certificate and
offer the stream over `rtsps://`; the server logs a warning if you ask for SRTP without one.

### Multicast

Multicast is **off** by default. A group is not a client: once one is open the media goes onto the
local segment, where anything that joins the group and listens on the port receives it, with no
authentication at the RTP layer at all. Turn it on where that is what you want:

```cs
server.MulticastEnabled = true;
server.MulticastAddress = "239.1.1.1";
server.MulticastTimeToLive = 1; // one hop, so it stays on the local link
```

To keep a group readable only by clients that were given the key, set the track to `SAVP` and the
stream source's `SharedSrtpKey`, so every member is handed the one key the group sends under.

### Limits and access control

`MaxConnections` caps how many clients the server will hold at once (100 by default, `0` disables the limit). RTSPServerApp takes it from `RTSPServerApp:MaxConnections` of its `appsettings.json`.

Connections that go quiet for longer than `SessionTimeout` are dropped and their sockets released. It is 60 seconds by default, the value RFC 2326 gives a session, and any RTSP request or RTCP receiver report from the client counts as a sign of life. The server tells the client the value as the `timeout` of the `Session` header of its SETUP response. Raise it for NVRs, hardware decoders and other clients that send their keepalives less often than once a minute:

```cs
server.SessionTimeout = TimeSpan.FromMinutes(5);
```

`Timeout.InfiniteTimeSpan` or `TimeSpan.Zero` turns the timeout off: connections are then dropped only once their socket is closed or fails, so a client that vanishes without closing it holds its connection and UDP ports until the server stops - prefer a long timeout to none. RTSPServerApp takes it, in seconds, from `RTSPServerApp:SessionTimeoutSeconds` (`0` for none).

### Packet buffers

Every stream's packets are built in buffers of one pool, which keeps up to `RtpPackets.PooledBuffersPerSize` spare buffers of each size (16384 by default). The number of buffers lent out is not limited, but whenever it rises by more than that since it was last lower, the difference is allocated, and when it falls by more, the surplus is dropped. Once none of a packet's size is spare, one of the next size up is lent, so packets of one size can swing by up to twice the setting, half of it in buffers twice as long. A server of many streams fed in step - the same file looped on hundreds of streams at once, whose kept keyframes are all replaced together - can swing past it. Raise it before the first stream is fed; the spare buffers are kept for the life of the process:

```cs
RtpPackets.PooledBuffersPerSize = 65536;
```

RTSPServerApp takes it from `RTSPServerApp:PooledBuffersPerSize`.

The server challenges clients with **Digest** access authentication by default. Basic is available for clients and hardware decoders that cannot do Digest, but it is off unless you ask for it:

```cs
server.AuthenticationScheme = RtspAuthenticationScheme.Basic;
```

Basic sends the user name and password base64 encoded, which anyone who can read the traffic can reverse, so only enable it together with a TLS certificate. The server logs a warning if you turn it on without one. Set the scheme before calling `StartListen`.

The sample servers expose this in `appsettings.json`, off by default, alongside their users:
```json
{
  "Users": [
    {
      "UserName": "admin",
      "Password": "password"
    },
    {
      "UserName": "viewer",
      "Password": "viewer-password"
    }
  ],
  "AllowBasicAuthentication": false
}
```

The client side needs no configuration: it answers whichever of the two schemes a server challenges it with.

#### Users

The server is given an `IUserRepository`, so it can have as many users as it likes:

```cs
var users = new InMemoryUserRepository()
    .Add("alice", "alice-password")
    .Add("bob", "bob-password");

using (var server = new RTSPServer(8554, users))
{
    ...
}
```

It is asked per request rather than read once, so users added or removed while the server is running
take effect on the next request - though removing one does not end the sessions they already have.
Anything larger or longer lived than a handful of users in memory belongs behind an
`IUserRepository` of your own:

```cs
public interface IUserRepository
{
    UserInfo GetUser(string userName);
}
```

The name it is given is whatever the client put in its Authorization header and is not evidence of
anything; the server checks the password against whatever comes back. Returning null refuses. A
repository that throws refuses too, and says so in the log.

Passing no repository at all disables authentication entirely, which is only appropriate on a
trusted network.

Repeated failures from one address are answered slowly, so that guessing a password over a series of
fresh connections is not free:

```cs
server.FailedAuthenticationsBeforeDelay = 5;              // per address, in a row
server.FailedAuthenticationDelay = TimeSpan.FromSeconds(1);
```

An address that authenticates successfully starts clean again, so a client that mistyped its password
once pays nothing. Set either to zero to turn the throttle off.

#### Per-stream authorization

Authentication says who a client is; it says nothing about which streams it may have. Handle
`AuthorizeStream` to decide:

```cs
server.AuthorizeStream += (sender, e) =>
{
    if (!TenantOwns(e.UserName, e.StreamID))
    {
        e.Deny(404); // or 403 to say no outright, 401 to invite them to be somebody else
    }
};
```

It is raised for every request that names a stream — DESCRIBE, SETUP, PLAY and the rest — after the
request has authenticated and before the connection is attached to the stream, so a refused client is
never sent any of its media. `e.UserName` is the user the request actually proved it is; everything
else on the request came from the client. A handler that throws refuses the request. With no handler
the server behaves as it always did: any client that authenticates reaches every stream.

## SharpRTCP

The RTCP both the client and the server speak (RFC 3550): sender and receiver reports, report
blocks, source descriptions, Picture Loss Indications and goodbyes, each read, written into a buffer
or created. It is referenced by both, and can be used without either.

[![NuGet version](https://img.shields.io/nuget/v/SharpRTCP.svg?style=flat-square)](https://www.nuget.org/packages/SharpRTCP)

Reading what a compound packet carries:
```cs
foreach (var (offset, length) in RTCPUtilities.SplitCompoundPacket(datagram))
{
    ReadOnlySpan<byte> packet = datagram.AsSpan(offset, length);
    if (RTCPUtilities.TryReadSenderReport(packet, out SenderReport report))
    {
        Console.WriteLine($"{report.SSRC:X8} sent RTP {report.RTPTimestamp} at {report.NTPTime:O}");
    }
}
```

Writing one:
```cs
byte[] rtcp = RTCPUtilities.CreateCompoundPacket(
    RTCPUtilities.CreateReceiverReport(new ReceiverReport { SSRC = ssrc }),
    RTCPUtilities.CreateSourceDescription(ssrc, "client@example.com"));
```

## SharpRTP

RTP payload formats of no transport: the packets of an encoded frame, and the frames of the packets.
A packetizer writes payloads and markers, and the caller wraps each in its own RTP header, so the same
code serves RTSP, WebRTC or anything else that sends RTP. A depacketizer is given the packets of a
source in order and hands back each whole frame, or says one was lost: of video, a key frame to ask for.

| Encoding name | Payload format | A frame is |
|---|---|---|
| H264, H265, H266 | RFC 6184, 7798, 9328 | an access unit of Annex B |
| AV1 | AV1 RTP v1.0 | a temporal unit of OBUs of their sizes |
| VP9, VP8 | RFC 9628, 7741 | a frame |
| JPEG | RFC 2435 | a baseline JPEG, 4:2:2 or 4:2:0, of the standard Huffman tables |
| MP4V-ES | RFC 6416 | a frame |
| vnd.onvif.metadata | ONVIF Streaming | a document, framed of the marker |
| mpeg4-generic | RFC 3640 | an AAC access unit, of an ADTS header or not |
| AMR, AMR-WB | RFC 4867 | frames of the storage format |
| MP2T | RFC 2250 | transport packets |
| opus, PCMU, PCMA, G722, G726-16/24/32/40, AAL2-G726-16/24/32/40 | RFC 3551; AAL2 of ITU-T I.366.2 | a frame a packet |

```cs
var format = new RTPPayloadFormat("H264", 90000, fmtp: "packetization-mode=1");
IRTPPacketizer packetizer = RTPPayloadFormats.CreatePacketizer(format);
packetizer.Packetize(accessUnit, rtpTimestamp, writer);          // writer: IRTPPayloadWriter

IRTPDepacketizer depacketizer = RTPPayloadFormats.CreateDepacketizer(format);
depacketizer.Depacketize(payload, sequenceNumber, rtpTimestamp, marker, sink); // sink: IRTPFrameSink
```

`IsKeyFrame` tells whether a viewer joining could start on a frame. Of VP8, VP9 and AV1, a depacketizer hands
back nothing before the first key frame or sequence header, and says so as it would of a frame lost. Of JPEG,
it reads ONVIF's header extension of an image larger than 2040 pixels (`IRTPHeaderExtensionReader`).
`RTPPacketizerOptions.FramesPerPacket` sends several AAC access units in a packet. The packetizers of H.264,
H.265 and H.266 are `IRTPNalUnitPacketizer`s too: they take an access unit's NAL units apart, as a list of
`ReadOnlyMemory<byte>`, with no need to join them in Annex B first.

Sending and receiving allocate nothing once their buffers have grown to the stream. A writer that also implements
`IRTPPayloadPartsWriter` is given a fragment's payload header and its data apart, and saves a copy of the data.

The server's tracks and the client are built on it:

- A track hands its samples to the packetizer of its codec. Small NAL units and OBUs go together in one packet
  (STAP-A, AP, an AV1 packet of several OBU elements), and an AAC frame larger than a packet goes in fragments.
  H.264, H.265 and H.266 NAL units may be bare, behind a start code, or behind an mp4's four byte length, which
  is taken off. Several samples of VP8, MPEG-4 Visual or metadata are the parts of one frame; several of VP9, the
  frames of one picture, sent as their superframe.
- The client's `ReceivedData` hands out each frame as its depacketizer makes it whole: of AAC, one access unit
  an event. A frame of a lost packet is dropped rather than handed out broken, and of VP8, VP9 and AV1 nothing
  is handed out before the first key frame. AAC of `AAC-lbr` and AMR-WB are played too, and G.722 of its static
  payload type 9. G.726 of AAL2's packing (`AAL2-G726-32`, as ffmpeg's encoder sends it) is handed out packed as
  RFC 3551's `G726-32` is, and reported under that name, so a caller reads one layout whichever the server sends.

[SharpWebRTC](https://github.com/jimm98y/SharpWebRTC) is built on it too: its `PeerConnection.SendFrame` and
`FrameReceived` use these packetizers and depacketizers, and its packet writer takes the payload in parts.

## Logging

Both libraries report through an `ILog` that belongs to the client or server rather than to the
process. Nothing is shared between two of them, so one noisy stream can be followed without turning
trace on for everything else:

```cs
var client = new RTSPClient();
client.Logger = new DefaultLog { Sink = line => myLog.Write(line) };

// or say nothing at all
var quiet = new RTSPServer(8554, users) { Logger = NullLog.Instance };
```

`ILog` is five methods and five switches, and implementing it takes no dependency on anything:

```cs
public interface ILog
{
    void LogError(string error);
    void LogWarning(string warning);
    void LogInfo(string info);
    void LogDebug(string debug);
    void LogTrace(string trace);

    bool IsErrorEnabled { get; set; }
    bool IsWarningEnabled { get; set; }
    bool IsInfoEnabled { get; set; }
    bool IsDebugEnabled { get; set; }
    bool IsTraceEnabled { get; set; }
}
```

`DefaultLog` is what a client or server uses when it is not given anything: it writes to the debug
output, and its `Sink` can be pointed elsewhere without implementing the interface. Trace is off on
it, deliberately - that is the level the per-packet lines are written at, and formatting them costs
more than sending the media does.

Hosts that already use `Microsoft.Extensions.Logging` can pass an `ILoggerFactory` to the
constructor instead, and the messages arrive structured. Doing that overrides `Logger`.

`DefaultLog` and `NullLog` are named for their pairing with `ILog`; `NullLogger` would have collided
with `Microsoft.Extensions.Logging.Abstractions.NullLogger`.

## Samples

### RTSP Server App
Simple RTSP server that supports streaming video from multiple MP4 files.

### RTSP Recorder App
Demonstrates how to record RTSP and save it as mp4.

### FFmpeg RTSP Server
Sample RTSP server for ffmpeg RTP streams. Fully configurable in appsettings.json.

### PCAPNG RTSP Server
PoC of re-playing RTSP from a Wireshark PcapNg file. 

## Credits
Most of the work has been done by SharpRTSP (https://github.com/ngraziano/SharpRTSP), this is just a convenience wrapper around it.
