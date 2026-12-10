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

#if NETCOREAPP // .NET Framework has no count of what a thread allocates
using System;
using System.Collections.Generic;

namespace SharpRTSPServer.Tests
{
    /// <summary>
    /// The spare buffers kept of the packets of every stream, of <see cref="RtpPackets.PooledBuffersPerSize"/>: a swing of
    /// the buffers lent out within it costs nothing, past it the difference is made again.
    /// </summary>
    [TestClass]
    [DoNotParallelize] // the pool is the process's, and the test sets its size
    public sealed class RtpPacketsPoolTests
    {
        // of frames of 30 packets each: of 100 of them, 3000 buffers out at once
        private const int FRAMES = 100;
        private const int PACKETS_A_FRAME = 30;

        private static long LendAndGiveBack()
        {
            var frames = new List<RtpPackets>(FRAMES);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < FRAMES; i++)
            {
                var packets = RtpPackets.Take();
                for (int p = 0; p < PACKETS_A_FRAME; p++)
                    packets.Rent(1400);
                frames.Add(packets);
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            foreach (var packets in frames)
                packets.Release();
            return allocated;
        }

        [TestMethod]
        public void ASwingWithinThePooledBuffersAllocatesNothing()
        {
            int was = RtpPackets.PooledBuffersPerSize;
            try
            {
                RtpPackets.PooledBuffersPerSize = 4096;
                Assert.AreEqual(4096, RtpPackets.PooledBuffersPerSize);
                LendAndGiveBack();
                // the list of the frames held aside, the buffers and frames of the pool's
                Assert.IsLessThan(2048L, LendAndGiveBack(), "of 3000 buffers lent again, of 4096 kept");

                // of fewer kept than lent: of 1000 of 2 KB kept and, once none, 1000 of the next size up, 4 KB - the rest,
                //  1000, made again, 2 KB each
                RtpPackets.PooledBuffersPerSize = 1000;
                LendAndGiveBack();
                long again = LendAndGiveBack();
                Assert.IsTrue(again > 900L * 2048 && again < 1100L * 2072, $"{again} of 3000 buffers lent again, of 1000 kept of each size");
            }
            finally
            {
                RtpPackets.PooledBuffersPerSize = was;
            }
        }

        [TestMethod]
        public void ThePooledBuffersAreAtLeastOne()
        {
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => RtpPackets.PooledBuffersPerSize = 0);
            Assert.AreEqual(16384, RtpPackets.PooledBuffersPerSize, "unchanged, of the default");
        }
    }
}
#endif
