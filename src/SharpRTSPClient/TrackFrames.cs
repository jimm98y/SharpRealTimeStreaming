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
        /// <summary>The frame whole.</summary>
        Whole,

        /// <summary>Of H.264, H.265 and H.266: each NAL unit apart, behind its start code of 4 bytes.</summary>
        NalUnits,

        /// <summary>Of AV1: each OBU apart, of its size field; the temporal delimiter left out.</summary>
        Obus,

        /// <summary>
        /// Of AAL2-G726: the frame whole, its codewords packed again as G726-* packs them (RFC 3551 4.5.4) - from each
        /// octet's least significant bit - where AAL2 packs them from its most (ITU-T I.366.2).
        /// </summary>
        Aal2G726,
    }

    /// <summary>
    /// The frames of a track's depacketizer, reported as they come - of video, NAL units and OBUs apart, as the payload
    /// processors this replaced handed them out, so that whatever reads them reads them as it did.
    /// </summary>
    /// <remarks>
    /// A frame's bytes are the depacketizer's own again once its <see cref="Frame"/> returns: reported before, and
    /// valid only while <see cref="RTSPClient.ReceivedData"/> runs - as they always were.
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
        /// <param name="track">The track the frames are of.</param>
        /// <param name="shape">The units a frame is handed out in.</param>
        /// <param name="bitsPerCodeword">Of <see cref="FrameUnits.Aal2G726"/>, the bits of a codeword: 2, 3, 4 or 5.</param>
        internal TrackFrames(RTSPClient client, ClientTrack track, FrameUnits shape, int bitsPerCodeword = 0)
        {
            _client = client;
            _track = track;
            _shape = shape;
            _bitsPerCodeword = bitsPerCodeword;
        }

        /// <summary>
        /// When the frames were taken, of the ONVIF replay extension (ONVIF Streaming 6.3) of the last packet that had it;
        /// of none, <see cref="DateTime.MinValue"/>.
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

        // the codewords of AAL2-G726, each read from the most significant bit on, written from the least significant bit
        //  on as RFC 3551 packs them; of the frame's bits, those of no whole codeword dropped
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
