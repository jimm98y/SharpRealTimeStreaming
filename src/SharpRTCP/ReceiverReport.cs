// SharpRTCP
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

using System.Collections.Generic;

namespace SharpRTCP
{
    /// <summary>
    /// A receiver report (RFC 3550 6.4.2): sent by a receiver, with a report block about each source it receives - how much
    /// of it arrived, how unevenly, and which of the source's sender reports it answers. With no blocks, it says only that
    /// the receiver is there.
    /// </summary>
    public sealed class ReceiverReport
    {
        /// <summary>The SSRC of the report's sender: the receiver.</summary>
        public uint SSRC { get; set; }

        /// <summary>One block per source received, identified by its <see cref="ReportBlock.SSRC"/>; at most 31 are written.</summary>
        public List<ReportBlock> Reports { get; } = new List<ReportBlock>();

        public override string ToString() => $"RR {SSRC:X8} of {Reports.Count} blocks";
    }
}
