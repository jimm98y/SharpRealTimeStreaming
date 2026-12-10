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
using System.Buffers;
using System.Collections.Generic;
using System.Threading;

namespace SharpRTSPServer
{
    /// <summary>
    /// The packets of one frame, and the memory holding them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A track asks for each packet by length, fills it in, and never sees a buffer or a pool. The
    /// whole lot is handed to the sink, which releases it once the last client has been sent the
    /// frame - so the memory outlives the call that made it, which is what lets a frame be sent
    /// without being copied.
    /// </para>
    /// <para>
    /// This replaced a pair of lists and an owner object per packet, all made fresh for every frame
    /// of every stream and thrown away milliseconds later. The lists are part of this and are reused
    /// with it, keeping whatever capacity they grew to, because the next frame of a stream is the
    /// same shape as the last.
    /// </para>
    /// </remarks>
    public sealed class RtpPackets : IReadOnlyList<Memory<byte>>
    {
        /// <summary>
        /// Where the buffers come from.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Not the shared pool. These are rented by whichever thread produced the frame and given
        /// back by whichever wrote it, and the shared pool keeps a small cache per thread - so a
        /// buffer handed back by a writer never reaches the producer that wants one, and the producer
        /// allocates instead. A pool without that cache costs a lock and gives back what it was given.
        /// </para>
        /// <para>
        /// Deeper than the default of fifty buffers a size, because the buffers of every frame still
        /// queued for a client are out on loan at once - a client that is a little behind, times the
        /// packets in a frame, is past fifty without trying. Past the depth the pool simply allocates,
        /// which is what it was quietly doing. With 1024, and 1000 streams each keeping its last
        /// keyframe and all fed on one timer wake-up, it still ran dry and allocated 1.6 MB a second.
        /// The buffers are allocated only as they are needed, so a small server keeps no more than it
        /// lends.
        /// </para>
        /// </remarks>
        private static ArrayPool<byte> Buffers = ArrayPool<byte>.Create(MOST_BYTES, DEFAULT_BUFFERS_OF_A_SIZE);

        /// <summary>The largest packet worth pooling. RTP over a sane network is nowhere near this.</summary>
        private const int MOST_BYTES = 1024 * 1024;

        private const int DEFAULT_BUFFERS_OF_A_SIZE = 16384;

        private static int _buffersOfASize = DEFAULT_BUFFERS_OF_A_SIZE;

        /// <summary>
        /// How many spare buffers of each size are kept in the pool shared by the packets of every stream; 16384 unless set.
        /// </summary>
        /// <remarks>
        /// <para>
        /// This does not limit the buffers lent out, only the spare ones kept: beyond it, a returned buffer is released to
        /// the GC, and a request made when none is spare allocates a new one. So the number lent out can swing by this much
        /// without anything being allocated or dropped. A server where the frames in flight across all its streams, plus
        /// the keyframes kept for joining clients, rise and fall by more than this allocates and drops the difference each
        /// time. When no buffer of a packet's size is spare, the pool lends one of the next size up if it has one, and keeps
        /// it at that size when it is returned; so for packets of one size, the swing absorbed is up to twice this, half of
        /// it in buffers twice as long. Streams fed in step (many streams of one file, looped together) keep and release
        /// their keyframes together: with 1000 of them, the swing was some 30000 buffers of 2 KB, and the server allocated
        /// 3 to 7 MB each minute.
        /// </para>
        /// <para>
        /// Buffers are allocated only as they are needed and, once returned, kept for the life of the process, up to this
        /// many of each size: with a larger number, the memory of the largest swing stays allocated. Set it before the
        /// first stream is fed. If it is set later, the spare buffers kept until then are released, and the buffers still
        /// lent out go into the new pool when they are returned.
        /// </para>
        /// </remarks>
        public static int PooledBuffersPerSize
        {
            get => Volatile.Read(ref _buffersOfASize);
            set
            {
                if (value < 1)
                {
                    throw new ArgumentOutOfRangeException(nameof(value), value, "A pool keeps at least one buffer of a size.");
                }

                Volatile.Write(ref Buffers, ArrayPool<byte>.Create(MOST_BYTES, value));
                Volatile.Write(ref _buffersOfASize, value);
            }
        }

        /// <remarks>
        /// Slots taken and filled with Interlocked operations, not a concurrent bag or a stack under a lock. A bag keeps a
        /// list per thread and is at its best when the same thread puts things in and takes them out; here one thread
        /// always puts and another always takes, so every take was a steal from another thread's list - which locks
        /// anyway, and allocates on the way. And with a stack under a lock, every frame of 1000 streams waited on the others.
        /// </remarks>
        private static readonly RtpPackets[] Spare = new RtpPackets[MOST_SPARE];

        // How many packets a frame's lists have room for at first: a 90 KB key frame at 1400 bytes a packet. When the lists
        //  grew only to what each held, each of the many in the pool grew on its first key frame, long after the stream started
        private const int TYPICAL_PACKETS = 64;

        /// <summary>
        /// How many are kept for reuse. A burst must not leave a pool the size of the burst behind
        /// it; past this they are simply made and dropped, as they all were before.
        /// </summary>
        // With 1000 streams fed on one timer wake-up, a frame of each is out at once: with 64, the rest were allocated and
        //  dropped every time. With 1024, and 1000 streams whose clients were behind, a few frames of each were out at once;
        //  each time the clients caught up the excess was dropped and allocated again for the next frames - 3.5 MB/s. A
        //  frame's lists, sized for 64 packets, take about 1.5 KB; with all 4096 spare, 6 MB
        private const int MOST_SPARE = 4096;

        private readonly List<byte[]> _rented = new List<byte[]>(TYPICAL_PACKETS);

        /// <summary>
        /// Whether these have been given back, so that giving them back twice cannot happen.
        /// </summary>
        /// <remarks>
        /// The worst thing that could go wrong here. Returning a buffer to the pool twice has it
        /// lent to two callers at once, who then write over each other - media that is subtly wrong,
        /// in a way that looks like a fault in something else entirely.
        /// </remarks>
        private int _released;

        /// <summary>
        /// The packets themselves. Held as the concrete list so that whatever sends them can walk it
        /// by index without an enumerator.
        /// </summary>
        internal readonly List<Memory<byte>> Items = new List<Memory<byte>>(TYPICAL_PACKETS);

        /// <summary>
        /// Whether a decoder could start on this frame, having seen nothing before it.
        /// </summary>
        /// <remarks>
        /// <para>
        /// True unless a track says otherwise, because that is the answer that never withholds
        /// anything: sound, metadata and every format made of self contained frames are always
        /// startable, and a video format nothing here can read is better sent than held back.
        /// </para>
        /// <para>
        /// It matters when frames have to be thrown away. A picture that refers to one which was
        /// dropped does not decode into a slightly worse picture - it decodes into rubbish, and goes
        /// on doing so for every frame until the next one a decoder can start on. So once anything
        /// has been dropped there is no sense sending the rest of that group, and a client joining
        /// halfway through one has nothing to gain from its remainder either.
        /// </para>
        /// </remarks>
        public bool IsKeyFrame { get; set; } = true;

        /// <summary>
        /// How many packets this frame came to.
        /// </summary>
        public int Count => Items.Count;

        /// <summary>
        /// One of them.
        /// </summary>
        public Memory<byte> this[int index] => Items[index];

        /// <summary>
        /// Somewhere to build the next packet of this frame, of exactly this length.
        /// </summary>
        /// <remarks>
        /// The memory belongs to the frame from here on. It stays valid until the frame has been
        /// sent, and a track must not hold on to it past the call it was asked for in.
        /// </remarks>
        public Memory<byte> Rent(int length)
        {
            if (length < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(length), length, "A packet is not shorter than nothing.");
            }

            byte[] buffer = Buffers.Rent(length);
            _rented.Add(buffer);

            // Sliced to what was asked for: the pool hands back something at least that big, and the
            // extra at the end is nobody's business.
            var packet = new Memory<byte>(buffer, 0, length);
            Items.Add(packet);

            return packet;
        }

        /// <summary>
        /// Working memory for building a packet, which is not itself a packet.
        /// </summary>
        /// <remarks>
        /// Some formats have to take a copy of a sample and edit it - AV1 strips the size field out
        /// of an OBU and clears the bit that said it was there - and that copy is not something to
        /// send. It comes from the same pool and goes back with everything else, so a track cannot
        /// leak it by taking one of the ways out of a loop that does not pass the end.
        /// </remarks>
        public Memory<byte> RentScratch(int length)
        {
            if (length < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(length), length, "Working memory is not shorter than nothing.");
            }

            byte[] buffer = Buffers.Rent(length);
            _rented.Add(buffer);

            return new Memory<byte>(buffer, 0, length);
        }

        public IEnumerator<Memory<byte>> GetEnumerator() => Items.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => Items.GetEnumerator();

        /// <summary>
        /// An empty one to fill in, reused if there is one going spare.
        /// </summary>
        public static RtpPackets Take()
        {
            // start at a slot chosen by this thread's ID, so threads taking at the same time use different slots
            for (int i = 0, at = Environment.CurrentManagedThreadId; i < Spare.Length; i++, at++)
            {
                ref RtpPackets slot = ref Spare[at % Spare.Length];
                RtpPackets spare;
                if (Volatile.Read(ref slot) != null && (spare = Interlocked.Exchange(ref slot, null)) != null)
                {
                    spare._released = 0;
                    spare.IsKeyFrame = true;
                    return spare;
                }
            }

            return new RtpPackets();
        }

        /// <summary>
        /// Gives the memory back, and this with it.
        /// </summary>
        /// <remarks>
        /// Called by whatever took the frame over, once the last client has been sent it. Calling it
        /// twice would hand the same buffers back twice and they would then be lent to two people at
        /// once, so whoever owns the frame owns this too.
        /// </remarks>
        public void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            for (int i = 0; i < _rented.Count; i++)
            {
                Buffers.Return(_rented[i]);
            }

            _rented.Clear();
            Items.Clear();

            for (int i = 0, at = Environment.CurrentManagedThreadId; i < Spare.Length; i++, at++)
            {
                ref RtpPackets slot = ref Spare[at % Spare.Length];
                if (Volatile.Read(ref slot) == null && Interlocked.CompareExchange(ref slot, this, null) == null)
                    return;
            }
        }
    }
}
