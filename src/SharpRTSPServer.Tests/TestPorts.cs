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
using System.Net;
using System.Net.Sockets;

namespace SharpRTSPServer.Tests
{
    internal static class TestPorts
    {
        /// <summary>
        /// Where RTSP ports for tests are taken from: a slice of its own for each target framework.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Below everything the tests reserve for themselves. RTP ranges, multicast ranges and the
        /// client ports named in SETUP requests all sit in fixed bands between forty and fifty eight
        /// thousand, because a test asserting which port was allocated has to know where to look.
        /// </para>
        /// <para>
        /// Asking the operating system for a free port does not respect any of that: it hands out
        /// whatever is unbound, which includes the middle of a band another test is about to use, and
        /// that test then finds its port taken by a server doing nothing wrong. It also hands them
        /// out in runs, so filtering its answers means rejecting fifty in a row and giving up.
        /// </para>
        /// <para>
        /// Below the ports the operating system gives out by itself, too - from 49152 on Windows and
        /// macOS, 32768 on Linux - which is where the band used to be, between 60000 and 65000. Every
        /// connection a test makes takes one of those for its own end, so a port found free could be
        /// taken by somebody's connection before the server got to bind it, and the test failed with
        /// the address already in use.
        /// </para>
        /// <para>
        /// And a slice for each framework, because <c>dotnet test</c> runs the three side by side in
        /// processes of their own. <see cref="Issued"/> keeps the tests of one process off each
        /// other's ports, and knows nothing of the others: two of them could both find a port free
        /// and both bind it, and the second failed.
        /// </para>
        /// </remarks>
#if NETFRAMEWORK
        private const int FirstPort = 20000;
#elif NET11_0_OR_GREATER
        private const int FirstPort = 28000;
#else
        private const int FirstPort = 24000;
#endif

        private const int LastPort = FirstPort + 4000;

        /// <summary>
        /// Ports handed out already, so that two tests running side by side never get the same one.
        /// </summary>
        private static readonly HashSet<int> Issued = new HashSet<int>();

        private static readonly object Gate = new object();

        private static readonly Random Start = new Random();

        private static int _next = -1;

        /// <summary>
        /// Finds a free port for a server under test to bind.
        /// </summary>
        /// <remarks>
        /// Walks the band rather than picking at random, so a run cannot keep landing on ports it has
        /// already used, and checks each one can actually be bound - a port left in TIME_WAIT by an
        /// earlier run is unbindable for a few minutes and there are thousands of them after a full
        /// suite.
        /// </remarks>
        public static int FindFree()
        {
            for (int attempt = 0; attempt < LastPort - FirstPort; attempt++)
            {
                int port;

                lock (Gate)
                {
                    if (_next < 0)
                    {
                        _next = Start.Next(FirstPort, LastPort);
                    }

                    port = _next++;

                    if (_next >= LastPort)
                    {
                        _next = FirstPort;
                    }

                    if (!Issued.Add(port))
                    {
                        continue;
                    }
                }

                if (CanBeBound(port))
                {
                    return port;
                }
            }

            throw new InvalidOperationException(
                $"No free port between {FirstPort} and {LastPort}. There are probably " +
                "thousands of ports in TIME_WAIT from an earlier run; they clear on their own.");
        }

        /// <summary>
        /// Whether the port can actually be bound, rather than merely being unclaimed here.
        /// </summary>
        /// <remarks>
        /// Bound the way the server binds it, every address of both families at once. Checking the
        /// loopback address alone passed a port something held on another address, which the
        /// server's bind then found taken.
        /// </remarks>
        private static bool CanBeBound(int port)
        {
            TcpListener check;

            if (Socket.OSSupportsIPv6)
            {
                check = new TcpListener(IPAddress.IPv6Any, port);
                check.Server.DualMode = true;
            }
            else
            {
                check = new TcpListener(IPAddress.Any, port);
            }

            try
            {
                check.Start();
                return true;
            }
            catch (SocketException)
            {
                return false;
            }
            finally
            {
                check.Stop();
            }
        }
    }
}
