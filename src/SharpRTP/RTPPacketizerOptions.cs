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
    /// How a packetizer sends, beyond what its payload format specifies: passed to
    /// <see cref="RTPPayloadFormats.CreatePacketizer"/>; when none is given, the defaults apply.
    /// </summary>
    public sealed class RTPPacketizerOptions
    {
        /// <summary>
        /// For mpeg4-generic, the number of access units in each packet (RFC 3640 3.2.1), 1 by default. With more, the
        /// units are held until that many have arrived, then sent with the first one's timestamp, as many in each packet
        /// as fit in the writer's payload: fewer packets, but the earlier units are delayed by those waited for - with two
        /// AAC units of 1024 samples at 44.1 kHz, by 23 ms. The held units are written to the writer passed to the call
        /// that completes them.
        /// </summary>
        public int FramesPerPacket { get; set; } = 1;

        /// <summary>
        /// For mpeg4-generic with <see cref="FramesPerPacket"/> above 1: write each access unit's own AU-headers-length
        /// and AU header before it, instead of one AU header section for all of them up front. This is not part of
        /// RFC 3640; it is for receivers that read only one AU header per section. SharpRTP's depacketizer reads both.
        /// </summary>
        public bool HeaderBeforeEachFrame { get; set; }
    }
}
