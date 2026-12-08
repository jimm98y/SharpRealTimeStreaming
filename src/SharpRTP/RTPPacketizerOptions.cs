// SharpRTP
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


namespace SharpRTP
{
    /// <summary>
    /// How a packetizer sends, beyond what its payload format says: of <see cref="RTPPayloadFormats.CreatePacketizer"/>,
    /// of none, the defaults.
    /// </summary>
    public sealed class RTPPacketizerOptions
    {
        /// <summary>
        /// Of mpeg4-generic, the access units of each packet (RFC 3640 3.2.1), 1 by default. Of more, those given are held
        /// until as many, then sent as one packet of the first's timestamp - as many as fit in each, of the writer's
        /// payload: fewer packets, the earlier units later by those waited for, of two of AAC of 1024 samples at 44.1 kHz,
        /// 23 ms. Those held are written of the writer of the call that completes them.
        /// </summary>
        public int FramesPerPacket { get; set; } = 1;

        /// <summary>
        /// Of mpeg4-generic of <see cref="FramesPerPacket"/> of more than 1: before each access unit its own AU-headers-length
        /// and AU header, not one AU header section of them all before them - not of RFC 3640, of receivers that read one AU
        /// header of a section; SharpRTP's depacketizer reads both.
        /// </summary>
        public bool HeaderBeforeEachFrame { get; set; }
    }
}
