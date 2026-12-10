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
using SharpRTP;

namespace SharpRTSPClient
{
    /// <summary>The units a codec's frames are handed out in.</summary>
    internal enum FrameUnits
    {
        /// <summary>The whole frame.</summary>
        Whole,

        /// <summary>For H.264, H.265 and H.266: each NAL unit separately, after its 4-byte start code.</summary>
        NalUnits,

        /// <summary>For AV1: each OBU separately, with its size field; the temporal delimiter is left out.</summary>
        Obus,

        /// <summary>
        /// For AAL2-G726: the whole frame, with its codewords repacked the way G726-* packs them (RFC 3551 4.5.4) - starting
        /// from each octet's least significant bit - whereas AAL2 packs them from the most significant bit (ITU-T I.366.2).
        /// </summary>
        Aal2G726,
    }

    /// <summary>
    /// Reports the frames from a track's depacketizer as they arrive - for video, split into NAL units or OBUs, as the
    /// payload processors this replaced delivered them, so that existing consumers read them as before.
    /// </summary>
    /// <remarks>
    /// A frame's bytes belong to the depacketizer again once <see cref="Frame"/> returns: they are reported before that,
    /// and are valid only while <see cref="RTSPClient.ReceivedData"/> runs - as they always were.
    /// </remarks>
    internal sealed class TrackFrames : IRTPFrameSink
    {
        private readonly RTSPClient _client;
        private readonly ClientTrack _track;
        private readonly FrameUnits _shape;
        private readonly int _bitsPerCodeword;
        private readonly List<ReadOnlyMemory<byte>> _units = new List<ReadOnlyMemory<byte>>();
        private byte[] _repacked = Array.Empty<byte>();

        /// <param name="client">The client whose events report the frames.</param>
        /// <param name="track">The track the frames belong to.</param>
        /// <param name="shape">The units a frame is handed out in.</param>
        /// <param name="bitsPerCodeword">For <see cref="FrameUnits.Aal2G726"/>, the number of bits per codeword: 2, 3, 4 or 5.</param>
        internal TrackFrames(RTSPClient client, ClientTrack track, FrameUnits shape, int bitsPerCodeword = 0)
        {
            _client = client;
            _track = track;
            _shape = shape;
            _bitsPerCodeword = bitsPerCodeword;
        }

        /// <summary>
        /// When the frames were captured, taken from the ONVIF replay extension (ONVIF Streaming 6.3) of the last packet that
        /// carried it; <see cref="DateTime.MinValue"/> if none has.
        /// </summary>
        internal DateTime Clock = DateTime.MinValue;

        public void Frame(byte[] buffer, int offset, int count, uint timestamp)
        {
            var frame = new ReadOnlyMemory<byte>(buffer, offset, count);
            _units.Clear();
            if (_shape == FrameUnits.NalUnits)
                AnnexB.Split(frame, _units);
            else if (_shape == FrameUnits.Obus)
                Av1.Split(frame, _units);
            else if (_shape == FrameUnits.Aal2G726)
                _units.Add(Rfc3551Packed(frame.Span));
            else
                _units.Add(frame);

            if (_units.Count > 0)
                _client.FrameReceived(_track, _units, timestamp, Clock);
        }

        public void Lost() => _client.FrameLost(_track);

        // reads each AAL2-G726 codeword starting from the most significant bit and writes it starting from the least
        //  significant bit, as RFC 3551 packs them; trailing bits that do not make a whole codeword are dropped
        private ReadOnlyMemory<byte> Rfc3551Packed(ReadOnlySpan<byte> frame)
        {
            int bits = _bitsPerCodeword;
            if (_repacked.Length < frame.Length)
                _repacked = new byte[frame.Length];
            Span<byte> packed = _repacked.AsSpan(0, frame.Length);
            packed.Clear();
            int codewords = frame.Length * 8 / bits;
            for (int k = 0, at = 0; k < codewords; k++, at += bits)
            {
                int codeword = 0;
                for (int j = 0; j < bits; j++)
                    codeword = (codeword << 1) | ((frame[(at + j) >> 3] >> (7 - ((at + j) & 7))) & 1);
                for (int j = 0; j < bits; j++)
                    packed[(at + j) >> 3] |= (byte)(((codeword >> j) & 1) << ((at + j) & 7));
            }
            return new ReadOnlyMemory<byte>(_repacked, 0, frame.Length);
        }
    }
}
