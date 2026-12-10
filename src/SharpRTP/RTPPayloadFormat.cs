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

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace SharpRTP
{
    /// <summary>
    /// A payload format as SDP gives it: the encoding name, clock rate and channels of its rtpmap, and the parameters of
    /// its fmtp.
    /// </summary>
    public sealed class RTPPayloadFormat
    {
        /// <param name="name">The encoding name, as the rtpmap has it: "H264", "opus", in any case.</param>
        /// <param name="clockRate">The clock rate of the RTP timestamps.</param>
        /// <param name="channels">The number of audio channels; 1 for video.</param>
        /// <param name="fmtp">The fmtp's parameters, each "name=value", separated by ';'; null if there are none.</param>
        public RTPPayloadFormat(string name, int clockRate, int channels = 1, string fmtp = null)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            if (clockRate <= 0)
                throw new ArgumentOutOfRangeException(nameof(clockRate));
            ClockRate = clockRate;
            Channels = channels > 0 ? channels : 1;
            Fmtp = fmtp ?? string.Empty;
            Parameters = new ReadOnlyDictionary<string, string>(ParseFmtp(Fmtp));
        }

        /// <summary>The encoding name, as the rtpmap has it.</summary>
        public string Name { get; }

        public int ClockRate { get; }

        public int Channels { get; }

        /// <summary>The fmtp's parameters as they were given; empty if there are none.</summary>
        public string Fmtp { get; }

        /// <summary>The fmtp's parameters, with case-insensitive names; a parameter without a value has an empty one.</summary>
        public IReadOnlyDictionary<string, string> Parameters { get; }

        /// <summary>A parameter's value as an integer; <paramref name="defaultValue"/> if it is missing or not a number.</summary>
        public int GetInt(string parameter, int defaultValue) =>
            Parameters.TryGetValue(parameter, out var value) && int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int number) ? number : defaultValue;

        public override string ToString() => Fmtp.Length > 0 ? $"{Name}/{ClockRate}/{Channels} {Fmtp}" : $"{Name}/{ClockRate}/{Channels}";

        private static Dictionary<string, string> ParseFmtp(string fmtp)
        {
            var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in fmtp.Split(';'))
            {
                string item = part.Trim();
                if (item.Length == 0)
                    continue;
                int equals = item.IndexOf('=');
                if (equals < 0)
                    parameters[item] = string.Empty;
                else
                    parameters[item.Substring(0, equals).Trim()] = item.Substring(equals + 1).Trim();
            }
            return parameters;
        }
    }
}
