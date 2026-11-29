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
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;

namespace SharpRTSPServer.Tests
{
    /// <summary>
    /// A failed authentication held back by the throttle waits on a timer, not on a thread.
    /// </summary>
    [TestClass]
    public sealed class AuthenticationHoldTests
    {
        private const string UserName = "admin";
        private const string Password = "password";

        private static readonly byte[] Sps = { 0x67, 0x42, 0x00, 0x1E };
        private static readonly byte[] Pps = { 0x68, 0xCE, 0x3C, 0x80 };

        private static RTSPServer NewServer(int port, TimeSpan delay)
        {
            var server = new RTSPServer(port, new InMemoryUserRepository(UserName, Password))
            {
                // every guess held, from the first
                FailedAuthenticationsBeforeDelay = 1,
                FailedAuthenticationDelay = delay,
                MaxConnections = 0,
            };
            server.AddStreamSource(new RTSPStreamSource("stream1", new H264Track(Sps, Pps), null));
            server.StartListen();
            return server;
        }

        /// <summary>
        /// Makes a guess the way a Digest client does - asks first, is challenged, answers wrongly -
        /// and leaves the answer there, without waiting for the reply.
        /// </summary>
        /// <remarks>
        /// The challenge first, rather than the wrong answer straight away, and not only because it
        /// is what a client does. A connection's first message is usually read on the connection's
        /// own thread, already waiting when the listener starts; the answer arrives after the
        /// listener has had to wait for it, and is handled on the thread pool - which is where a
        /// guess being held does its harm.
        /// </remarks>
        private static TcpClient Guess(int port, string uri)
        {
            var tcp = new TcpClient("127.0.0.1", port) { ReceiveTimeout = 10_000 };
            var stream = tcp.GetStream();

            Write(stream, $"OPTIONS {uri} RTSP/1.0\r\nCSeq: 1\r\n\r\n");
            ReadHeaders(stream); // the challenge, which is not held: there was no answer to fail

            Write(stream, $"OPTIONS {uri} RTSP/1.0\r\nCSeq: 2\r\n" +
                $"Authorization: Digest username=\"{UserName}\", realm=\"SharpRTSPServer\", nonce=\"0\", uri=\"{uri}\", response=\"0\"\r\n\r\n");
            return tcp;
        }

        private static void Write(NetworkStream stream, string text)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
        }

        private static void ReadHeaders(NetworkStream stream)
        {
            var seen = new StringBuilder();
            byte[] one = new byte[1];
            while (!seen.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (stream.Read(one, 0, 1) == 0)
                {
                    throw new System.IO.IOException("The server closed the connection before it challenged.");
                }
                seen.Append((char)one[0]);
            }
        }

        [TestMethod]
        public void GuessesBeingHeldDoNotKeepAnotherClientWaiting()
        {
            // More guesses at once than the tests' thread pool starts with (see TestAssemblySetup).
            // Each held a pool thread asleep, so the honest client's request below had no thread to
            // be handled on until the pool had slowly grown past them all, or the holds ran out.
            // Timed from the first guess, not from the honest client. Every guess is challenged
            // before it answers, and those challenges are requests like any other: with the holds
            // asleep on the pool it was the guessing itself that slowed to a crawl, each challenge
            // waiting behind the guesses before it, until the first holds ran out.
            const int Guesses = 150;
            var delay = TimeSpan.FromSeconds(30); // longer than the whole of this, held or not

            int port = TestPorts.FindFree();
            using var server = NewServer(port, delay);
            string uri = $"rtsp://127.0.0.1:{port}/stream1";

            var guesses = new List<TcpClient>();
            try
            {
                var stopwatch = Stopwatch.StartNew();

                for (int i = 0; i < Guesses; i++)
                {
                    guesses.Add(Guess(port, uri));
                }

                using var honest = new RtspTestClient(port, UserName, Password);
                Assert.AreEqual(200, honest.Send("OPTIONS", uri).StatusCode);
                stopwatch.Stop();

                Assert.IsLessThan(5000, stopwatch.ElapsedMilliseconds,
                    $"{Guesses} guesses being held should not keep other requests waiting");
            }
            finally
            {
                foreach (var guess in guesses)
                {
                    guess.Dispose();
                }
            }
        }

        [TestMethod]
        public void StoppingTheServerEndsAGuessBeingHeld()
        {
            int port = TestPorts.FindFree();
            var server = NewServer(port, TimeSpan.FromSeconds(30));
            string uri = $"rtsp://127.0.0.1:{port}/stream1";

            using var held = Guess(port, uri);
            System.Threading.Thread.Sleep(300);

            server.Dispose();

            // The connection closes rather than being answered thirty seconds from now. The hold
            // stops waiting when the server does, and a guess is not answered early for it.
            var stopwatch = Stopwatch.StartNew();
            held.ReceiveTimeout = 10_000;
            int read;
            try
            {
                read = held.GetStream().Read(new byte[256], 0, 256);
            }
            catch (System.IO.IOException)
            {
                read = 0; // reset rather than closed, which is just as closed
            }
            stopwatch.Stop();

            Assert.AreEqual(0, read, "the held guess should not have been answered");
            Assert.IsLessThan(5000, stopwatch.ElapsedMilliseconds, "the hold should end when the server stops");
        }
    }
}
