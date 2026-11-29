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
using System.Threading;

namespace SharpRTSPServer.Tests
{
    /// <summary>
    /// Process wide set up, once before any test runs.
    /// </summary>
    [TestClass]
    public static class TestAssemblySetup
    {
        /// <summary>
        /// Gives the thread pool enough threads to start with that the tests cannot starve the
        /// servers they are testing.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The tests run in parallel on pool threads, and most of them block one - a synchronous
        /// read waiting for the server's reply, a sleep waiting for a timer. The server answers
        /// that reply on a pool thread too: its listener awaits each read, and the handshake,
        /// the timers and the teardowns are pooled work. The pool starts with one thread per
        /// processor and adds more only slowly, so with every one of them in a test waiting on a
        /// server, the server waited for a thread to answer on - up to three seconds and more with
        /// the three target frameworks' runs side by side, and reads with a ten second timeout that
        /// failed for it. Stacks taken during those waits found every pool thread in a test's read
        /// or sleep, and the server's own work queued behind them.
        /// </para>
        /// <para>
        /// A server in an application is not in that position: it is not sharing its pool with
        /// threads sat waiting for it. What the server does to the pool itself has to be caught
        /// without this - <see cref="AuthenticationHoldTests"/> holds more guesses at once than
        /// this gives the pool, for that reason.
        /// </para>
        /// </remarks>
        [AssemblyInitialize]
        public static void Initialize(TestContext context)
        {
            int workers = Math.Max(64, Environment.ProcessorCount * 8);
            ThreadPool.GetMinThreads(out int minWorkers, out int minIo);
            if (minWorkers < workers)
            {
                ThreadPool.SetMinThreads(workers, minIo);
            }
        }
    }
}
