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
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Buffers;
using System.IO;

namespace Rtsp.Rtp
{
    /// <summary>
    /// Puts VP8 frames back together from their packets.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The payload descriptor is taken off every packet and the payloads from the start of a frame -
    /// the S bit with partition index 0 - to the marker are joined up again, as one frame a VP8
    /// decoder can be given as it stands.
    /// </para>
    /// <para>
    /// A frame that lost a packet is dropped rather than handed up with a hole in it, and nothing is
    /// handed up before the first key frame, since a decoder can do nothing with what comes before.
    /// </para>
    /// <see href="https://datatracker.ietf.org/doc/html/rfc7741" />
    /// </remarks>
    public class VP8Payload : IPayloadProcessor
    {
        /// <summary>
        /// The largest a frame may grow before it is given up as broken: there so that a sender
        /// which never sets the marker cannot have this collect for ever.
        /// </summary>
        private const int MOST_FRAME_BYTES = 16 * 1024 * 1024;

        private readonly ILogger _logger;
        private readonly MemoryPool<byte> _memoryPool;

        private readonly MemoryStream _frame = new MemoryStream();

        private bool _inFrame;
        private bool _seenKeyFrame;
        private uint _timestamp;
        private int _lastSequenceNumber = -1;

        public VP8Payload(ILogger<VP8Payload> logger = null, MemoryPool<byte> memoryPool = null)
        {
            _logger = logger as ILogger ?? NullLogger.Instance;
            _memoryPool = memoryPool ?? MemoryPool<byte>.Shared;
        }

        public RawMediaFrame ProcessPacket(RtpPacket packet)
        {
            // A packet missing in the middle of a frame leaves a hole no decoder can read past.
            int sequenceNumber = packet.SequenceNumber;
            if (_lastSequenceNumber >= 0 && sequenceNumber != ((_lastSequenceNumber + 1) & 0xFFFF))
            {
                DropFrame();
            }
            _lastSequenceNumber = sequenceNumber;

            // A new timestamp is a new frame: whatever was left of the last one is never finishing.
            if (_inFrame && packet.Timestamp != _timestamp)
            {
                DropFrame();
            }

            ReadOnlySpan<byte> payload = packet.Payload;

            if (!TryReadDescriptor(payload, out Descriptor descriptor))
            {
                _logger.LogDebug("Dropping a VP8 packet whose payload descriptor is malformed");
                DropFrame();
                return RawMediaFrame.Empty;
            }

            ReadOnlySpan<byte> data = payload.Slice(descriptor.Length);

            if (descriptor.StartOfFrame)
            {
                // A frame still open here lost its end, and the marker with it.
                DropFrame();

                // A decoder can start on a key frame, and on nothing earlier: the P bit of the
                // frame tag, the first byte of a frame, is clear on one.
                if (data.Length > 0 && (data[0] & 0x01) == 0)
                {
                    _seenKeyFrame = true;
                }

                _inFrame = _seenKeyFrame;
                _timestamp = packet.Timestamp;
            }

            if (!_inFrame)
            {
                return RawMediaFrame.Empty;
            }

            // straight into the stream's own buffer: no copy of the packet's on the way
            int start = (int)_frame.Length;
            _frame.SetLength(start + data.Length);
            data.CopyTo(_frame.GetBuffer().AsSpan(start));

            if (_frame.Length > MOST_FRAME_BYTES)
            {
                DropFrame();
                return RawMediaFrame.Empty;
            }

            if (!packet.IsMarker)
            {
                return RawMediaFrame.Empty;
            }

            int length = (int)_frame.Length;
            IMemoryOwner<byte> owner = _memoryPool.Rent(length);
            Memory<byte> frame = owner.Memory.Slice(0, length);
            _frame.GetBuffer().AsSpan(0, length).CopyTo(frame.Span);
            DropFrame();

            // handed over whole, and the owner with it - it disposes it
            return new RawMediaFrame(new[] { (ReadOnlyMemory<byte>)frame }, new[] { owner })
            {
                ClockTimestamp = DateTime.UtcNow,
                RtpTimestamp = _timestamp,
            };
        }

        private void DropFrame()
        {
            _frame.SetLength(0);
            _inFrame = false;
        }

        internal readonly struct Descriptor
        {
            public int Length { get; }
            public bool StartOfFrame { get; }

            public Descriptor(int length, bool startOfFrame)
            {
                Length = length;
                StartOfFrame = startOfFrame;
            }
        }

        /// <summary>
        /// Reads the payload descriptor and says how long it is.
        /// </summary>
        /// <remarks>
        ///  0 1 2 3 4 5 6 7
        /// +-+-+-+-+-+-+-+-+
        /// |X|R|N|S|R| PID |
        /// +-+-+-+-+-+-+-+-+
        /// X:   |I|L|T|K| RSV   |
        /// I:   |M| PictureID   | and its second byte if M
        /// L:   |   TL0PICIDX   |
        /// T/K: |TID|Y| KEYIDX  |
        /// </remarks>
        internal static bool TryReadDescriptor(ReadOnlySpan<byte> payload, out Descriptor descriptor)
        {
            descriptor = default;

            if (payload.Length < 1)
                return false;

            int first = payload[0];
            bool x = (first & 0x80) != 0;
            bool s = (first & 0x10) != 0;
            int partition = first & 0x07;

            int at = 1;

            if (x)
            {
                if (at >= payload.Length)
                    return false;

                int extension = payload[at++];
                bool i = (extension & 0x80) != 0;
                bool l = (extension & 0x40) != 0;
                bool tk = (extension & 0x30) != 0;

                if (i)
                {
                    if (at >= payload.Length)
                        return false;

                    at += (payload[at] & 0x80) != 0 ? 2 : 1;
                }

                if (l)
                    at++;

                if (tk)
                    at++;
            }

            if (at > payload.Length)
                return false;

            descriptor = new Descriptor(at, s && partition == 0);
            return true;
        }
    }
}
