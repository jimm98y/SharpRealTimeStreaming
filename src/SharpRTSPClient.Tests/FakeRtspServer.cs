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
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace SharpRTSPClient.Tests
{
    /// <summary>
    /// A stand-in RTSP server that answers the client's handshake with canned responses, so the
    /// client's own dialog and SDP handling can be exercised without a real server or a camera.
    /// </summary>
    internal sealed class FakeRtspServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Thread _thread;
        private readonly string _sdp;
        private readonly CancellationTokenSource _stopping = new CancellationTokenSource();
        private readonly List<string> _requests = new List<string>();
        private readonly List<string> _rawRequests = new List<string>();
        private readonly object _requestsLock = new object();

        public int Port { get; }

        /// <summary>The methods the client sent, in order.</summary>
        public IReadOnlyList<string> Requests
        {
            get { lock (_requestsLock) { return _requests.ToArray(); } }
        }

        /// <summary>The requests the client sent, headers and all, in order.</summary>
        public IReadOnlyList<string> RawRequests
        {
            get { lock (_requestsLock) { return _rawRequests.ToArray(); } }
        }

        /// <param name="address">The address listened on: IPv4 loopback unless given; IPv6 loopback for a server that only IPv6 reaches.</param>
        public FakeRtspServer(string sdp, IPAddress address = null)
        {
            _sdp = sdp;
            _address = address ?? IPAddress.Loopback;

            _listener = new TcpListener(_address, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

            _thread = new Thread(Serve) { IsBackground = true, Name = "FakeRtspServer" };
            _thread.Start();
        }

        private readonly IPAddress _address;

        public string BaseUri => _address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"rtsp://[{_address}]:{Port}/stream1"
            : $"rtsp://{_address}:{Port}/stream1";

        /// <summary>Challenge every request that arrives without an Authorization header.</summary>
        public bool RequireAuthentication { get; set; }

        /// <summary>The nonce currently being handed out. Change it to make the client's one stale.</summary>
        public string Nonce { get; set; } = "0000000000000001";

        /// <summary>Method after which the nonce is replaced, to expire it mid dialog.</summary>
        public string RotateNonceAfter { get; set; }

        /// <summary>
        /// RTP packets sent interleaved once PLAY is answered, each on its channel, as a server sending RTP over TCP does.
        /// </summary>
        public IReadOnlyList<(byte Channel, byte[] Packet)> RtpAfterPlay { get; set; }

        /// <summary>
        /// Answer a nonce this server did not hand out with a plain 401 rather than a stale one, as many
        /// cameras do once a connection is gone: they keep no record of the nonces of earlier connections.
        /// </summary>
        public bool RefuseUnknownNonce { get; set; }

        /// <summary>Answer OPTIONS without asking for credentials, as many cameras do.</summary>
        public bool OptionsWithoutAuthentication { get; set; }

        /// <summary>Refuse every answer, and never call it stale - what a wrong password looks like.</summary>
        public bool AlwaysRefuse { get; set; }

        /// <summary>Method that is received but never answered, as a hung server would.</summary>
        public string IgnoreMethod { get; set; }

        /// <summary>Method after whose reply the server closes the connection.</summary>
        public string CloseAfter { get; set; }

        /// <summary>
        /// A session does not outlive its connection, as on many cameras: a request naming one on a
        /// later connection, before a SETUP there, is answered 454.
        /// </summary>
        public bool ForgetSessions { get; set; }

        private bool _setUpHere;

        /// <summary>How many times a request was refused because its nonce had gone stale.</summary>
        public int StaleChallenges => _staleChallenges;

        private int _staleChallenges;

        /// <summary>How many connections the server has accepted.</summary>
        public int Connections => _connections;

        private int _connections;
        private volatile TcpClient _client;

        /// <summary>Closes the connection being served, as a server that goes away would; the next is accepted.</summary>
        public void DropConnection()
        {
            _client?.Close();
        }

        private void Serve()
        {
            // one connection at a time, and another after it: a client that reconnects is served again
            while (!_stopping.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = _listener.AcceptTcpClient();
                }
                catch (Exception)
                {
                    return; // stopped
                }

                Interlocked.Increment(ref _connections);
                _client = client;
                _setUpHere = false;
                try
                {
                    using (client)
                    using (var stream = client.GetStream())
                    {
                        ServeConnection(stream);
                    }
                }
                catch (Exception)
                {
                    // the client closing mid-dialog is a normal end to a test
                }
            }
        }

        private void ServeConnection(NetworkStream stream)
        {
            var buffer = new StringBuilder();
            var chunk = new byte[4096];

            while (!_stopping.IsCancellationRequested)
            {
                int read = stream.Read(chunk, 0, chunk.Length);
                if (read == 0)
                    break;

                buffer.Append(Encoding.ASCII.GetString(chunk, 0, read));

                // requests here never carry a body, so the blank line ends each one
                string pending = buffer.ToString();
                int end;
                while ((end = pending.IndexOf("\r\n\r\n", StringComparison.Ordinal)) >= 0)
                {
                    string request = pending.Substring(0, end);
                    pending = pending.Substring(end + 4);
                    if (!Respond(stream, request))
                        return;
                }

                buffer.Clear();
                buffer.Append(pending);
            }
        }

        /// <summary>Answers one request. False when the server is to close the connection.</summary>
        private bool Respond(NetworkStream stream, string request)
        {
            string method = request.Split(' ')[0];
            string cseq = Match(request, @"CSeq:\s*(\d+)") ?? "1";
            string session = Match(request, @"Session:\s*([^\s;\r\n]+)");

            lock (_requestsLock)
            {
                _requests.Add(method);
                _rawRequests.Add(request);
            }

            if (IgnoreMethod != null && IgnoreMethod == method)
            {
                return true;
            }

            if (method == "SETUP")
            {
                _setUpHere = true;
            }
            else if (ForgetSessions && session != null && !_setUpHere)
            {
                SendStatus(stream, cseq, "454 Session Not Found");
                return true;
            }

            if (RequireAuthentication && !(OptionsWithoutAuthentication && method == "OPTIONS"))
            {
                string authorization = Match(request, @"Authorization:\s*(.+)");

                if (authorization == null)
                {
                    SendUnauthorized(stream, cseq, stale: false);
                    return true;
                }

                if (AlwaysRefuse)
                {
                    SendUnauthorized(stream, cseq, stale: false);
                    return true;
                }

                string presented = Match(authorization, "nonce=\"([^\"]+)\"");
                if (presented != Nonce)
                {
                    // the password was right, the nonce simply outlived the session
                    Interlocked.Increment(ref _staleChallenges);
                    SendUnauthorized(stream, cseq, stale: !RefuseUnknownNonce);
                    return true;
                }
            }

            switch (method)
            {
                case "OPTIONS":
                    Send(stream, cseq, "Public: OPTIONS, DESCRIBE, SETUP, PLAY, PAUSE, TEARDOWN, GET_PARAMETER");
                    break;

                case "DESCRIBE":
                    byte[] body = Encoding.UTF8.GetBytes(_sdp);
                    Send(stream, cseq,
                        new[] { "Content-Type: application/sdp", $"Content-Length: {body.Length}" },
                        body);
                    break;

                case "SETUP":
                    string transport = Match(request, @"Transport:\s*(.+)")?.Trim() ?? "RTP/AVP/TCP;unicast;interleaved=0-1";
                    Send(stream, cseq,
                        $"Transport: {transport}",
                        $"Session: {session ?? "FAKE0001"};timeout=60");
                    break;

                default:
                    Send(stream, cseq, session != null ? $"Session: {session}" : null);
                    if (method == "PLAY" && RtpAfterPlay != null)
                    {
                        // '$', the channel, the length, the packet (RFC 2326 10.12)
                        foreach (var (channel, packet) in RtpAfterPlay)
                        {
                            stream.Write(new byte[] { (byte)'$', channel, (byte)(packet.Length >> 8), (byte)packet.Length }, 0, 4);
                            stream.Write(packet, 0, packet.Length);
                        }
                        stream.Flush();
                    }
                    break;
            }

            if (RotateNonceAfter != null && RotateNonceAfter == method)
            {
                Nonce = Guid.NewGuid().ToString("N");
            }

            return CloseAfter == null || CloseAfter != method;
        }

        private void SendUnauthorized(NetworkStream stream, string cseq, bool stale)
        {
            string challenge = $"WWW-Authenticate: Digest realm=\"FakeRealm\", nonce=\"{Nonce}\""
                + (stale ? ", stale=\"true\"" : string.Empty);

            var response = new StringBuilder();
            response.Append("RTSP/1.0 401 Unauthorized\r\n");
            response.Append("CSeq: ").Append(cseq).Append("\r\n");
            response.Append(challenge).Append("\r\n");
            response.Append("\r\n");

            byte[] head = Encoding.ASCII.GetBytes(response.ToString());
            stream.Write(head, 0, head.Length);
            stream.Flush();
        }

        private static void SendStatus(NetworkStream stream, string cseq, string status)
        {
            byte[] head = Encoding.ASCII.GetBytes($"RTSP/1.0 {status}\r\nCSeq: {cseq}\r\n\r\n");
            stream.Write(head, 0, head.Length);
            stream.Flush();
        }

        private static void Send(NetworkStream stream, string cseq, params string[] headers)
        {
            Send(stream, cseq, headers, null);
        }

        private static void Send(NetworkStream stream, string cseq, string[] headers, byte[] body)
        {
            var response = new StringBuilder();
            response.Append("RTSP/1.0 200 OK\r\n");
            response.Append("CSeq: ").Append(cseq).Append("\r\n");

            foreach (var header in headers)
            {
                if (!string.IsNullOrEmpty(header))
                {
                    response.Append(header).Append("\r\n");
                }
            }

            response.Append("\r\n");

            byte[] head = Encoding.ASCII.GetBytes(response.ToString());
            stream.Write(head, 0, head.Length);

            if (body != null)
            {
                stream.Write(body, 0, body.Length);
            }

            stream.Flush();
        }

        private static string Match(string text, string pattern)
        {
            var match = Regex.Match(text, pattern, RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value : null;
        }

        /// <summary>
        /// Blocks until the client has sent the given method, or the timeout expires.
        /// </summary>
        public bool WaitForRequest(string method, int timeoutMs = 5000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                lock (_requestsLock)
                {
                    if (_requests.Contains(method))
                        return true;
                }
                Thread.Sleep(20);
            }
            return false;
        }

        public void Dispose()
        {
            _stopping.Cancel();
            try { _listener.Stop(); } catch (SocketException) { }
            DropConnection();
            _thread.Join(2000);
            _stopping.Dispose();
        }
    }
}
