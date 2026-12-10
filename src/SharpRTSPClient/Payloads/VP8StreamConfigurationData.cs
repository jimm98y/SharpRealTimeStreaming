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

namespace SharpRTSPClient
{
    /// <summary>
    /// What the SDP says about a VP8 stream.
    /// </summary>
    /// <remarks>
    /// There is nothing a decoder needs out of band - each key frame says its own size - so what is
    /// left are the limits a receiver may have announced on what it can decode.
    /// <see href="https://datatracker.ietf.org/doc/html/rfc7741#section-6.1" />
    /// </remarks>
    public class VP8StreamConfigurationData : IStreamConfigurationData
    {
        /// <summary>
        /// The fmtp's format parameters as the SDP wrote them, without the "a=fmtp:&lt;payload type&gt; "
        /// in front; null where the SDP has no fmtp for the stream.
        /// </summary>
        public string Fmtp { get; set; }

        /// <summary>
        /// The max-fr: the maximum number of frames per second; 0 where the SDP gives none.
        /// </summary>
        public int MaxFrameRate { get; set; }

        /// <summary>
        /// The max-fs: the largest frame size, in 16x16 macroblocks; 0 where the SDP gives none.
        /// </summary>
        public int MaxFrameSize { get; set; }

        /// <summary>
        /// Reads the limits out of the fmtp's format parameters, which may be null or empty.
        /// </summary>
        /// <exception cref="FormatException">A max-fr or max-fs is there but is not a positive number.</exception>
        public static VP8StreamConfigurationData Parse(string formatParameter)
        {
            var parameters = FormatParameters.Parse(formatParameter);
            return new VP8StreamConfigurationData
            {
                Fmtp = formatParameter,
                MaxFrameRate = parameters.GetInt("max-fr", 0, 1, int.MaxValue),
                MaxFrameSize = parameters.GetInt("max-fs", 0, 1, int.MaxValue),
            };
        }

        public override string ToString()
        {
            return $"Max frame rate: {MaxFrameRate}, max frame size: {MaxFrameSize}";
        }
    }
}
