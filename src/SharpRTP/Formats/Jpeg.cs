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

namespace SharpRTP
{
    /// <summary>
    /// Sends the images of a Motion JPEG stream (RFC 2435): for a baseline JPEG with three components, 4:2:2 (type 0) or
    /// 4:2:0 (type 1), the standard Huffman tables and a width and height that are multiples of 8 up to 2040, its scan
    /// data goes in packets with a JPEG header, carrying its restart interval if it has a DRI (types 64 and 65), the first
    /// packet carrying its quantization tables (Q of 255). The last packet is marked. Other images are not sent.
    /// </summary>
    internal sealed class JpegPacketizer : IRTPPacketizer
    {
        private byte[] _packet;

        public bool Packetize(ReadOnlySpan<byte> image, uint timestamp, IRTPPayloadWriter writer)
        {
            int maxPayload = PacketBuffer.Ensure(ref _packet, writer);
            if (!Jpeg.TryParse(image, out var jpeg))
                return false;

            // the quantization table header and the tables: 64 bytes per table, or 128 for 16-bit tables
            int tablesLength = jpeg.Luma.Length + jpeg.Chroma.Length;
            int precision = (jpeg.Luma.Length == 128 ? 1 : 0) | (jpeg.Chroma.Length == 128 ? 2 : 0);
            int first = 8 + (jpeg.RestartInterval > 0 ? 4 : 0) + 4 + tablesLength;
            if (first >= maxPayload)
                return false;

            bool sent = true;
            var data = image.Slice(jpeg.ScanStart, jpeg.ScanLength);
            for (int offset = 0; offset < data.Length || offset == 0;)
            {
                var packet = _packet.AsSpan();
                packet[0] = 0; // type-specific
                packet[1] = (byte)(offset >> 16);
                packet[2] = (byte)(offset >> 8);
                packet[3] = (byte)offset;
                packet[4] = (byte)(jpeg.Type + (jpeg.RestartInterval > 0 ? 64 : 0));
                packet[5] = 255;
                packet[6] = (byte)(jpeg.Width >> 3);
                packet[7] = (byte)(jpeg.Height >> 3);
                int length = 8;
                if (jpeg.RestartInterval > 0)
                {
                    // the restart interval, with F and L set and a restart count of 0x3FFF: the fragments do not follow restart intervals
                    packet[length++] = (byte)(jpeg.RestartInterval >> 8);
                    packet[length++] = (byte)jpeg.RestartInterval;
                    packet[length++] = 0xFF;
                    packet[length++] = 0xFF;
                }
                if (offset == 0)
                {
                    packet[length++] = 0; // MBZ
                    packet[length++] = (byte)precision;
                    packet[length++] = (byte)(tablesLength >> 8);
                    packet[length++] = (byte)tablesLength;
                    jpeg.Luma.CopyTo(packet.Slice(length));
                    length += jpeg.Luma.Length;
                    jpeg.Chroma.CopyTo(packet.Slice(length));
                    length += jpeg.Chroma.Length;
                }
                int size = Math.Min(maxPayload - length, data.Length - offset);
                var scan = data.Slice(offset, size);
                offset += size;
                sent &= PacketBuffer.Write(writer, _packet, length, scan, timestamp, offset == data.Length);
                if (data.Length == 0)
                    break;
            }
            return sent;
        }

        /// <summary>True: every image is complete in itself.</summary>
        public bool IsKeyFrame(ReadOnlySpan<byte> image) => true;
    }

    /// <summary>
    /// Reassembles the images from the packets of a Motion JPEG stream (RFC 2435), each as a complete baseline JPEG: from
    /// the JPEG header of its first packet - its type (0, 1, 64 or 65), its size, its quantization tables (derived from Q
    /// or carried in the packet) and its restart interval - it writes the JPEG's own headers, with JFIF and the standard
    /// Huffman tables, then the scan data from the packets of that timestamp, up to the marker. For a Q of 128 or more
    /// with a table length of 0, the tables last received for that Q are used; for a width or height of 0, meaning an
    /// image larger than 2040, the size last given by ONVIF's header extension is used. An image with a lost packet - a
    /// gap in sequence numbers or fragment offsets, a missed marker - is dropped whole.
    /// </summary>
    internal sealed class JpegDepacketizer : IFrameDepacketizer, IRTPHeaderExtensionReader
    {
        private readonly AccessUnitBuffer _unit = new AccessUnitBuffer();
        private readonly byte[] _tables = new byte[256];
        // the tables last carried in a packet with a Q of 128 or more: that Q (-1 if none), their length and precision
        private int _tablesQ = -1, _tablesLength, _tablesPrecision;
        // the size from ONVIF's header extension, or 0 if none
        private int _extensionWidth, _extensionHeight;
        // the Q below 128 that the tables in _tables were computed from, or -1 if none
        private int _madeQ = -1;
        // the headers of the last image, and what they were built from: if the next image has the same, they are copied as they are
        private byte[] _headers = Array.Empty<byte>();
        private readonly byte[] _headersTables = new byte[256];
        private int _headersLength, _headersType = -1, _headersWidth, _headersHeight, _headersTablesLength, _headersPrecision, _headersRestart;
        // for the image being assembled: the expected offset of its next scan data, and where its scan data starts in the buffer
        private int _next, _scan;
        private bool _begun;

        public byte[] Buffer => _unit.Buffer;

        public int Length => _unit.Length;

        public int Dropped => _unit.Dropped;

        public AccessUnitState Add(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker)
        {
            var state = _unit.Begin(sequenceNumber, timestamp, out bool begun);
            if (begun)
            {
                _begun = false;
                // an image's first packet, with an offset of 0: a gap before it belonged to the previous image
                if (payload.Length >= 8 && payload[1] == 0 && payload[2] == 0 && payload[3] == 0)
                    _unit.Broken = false;
            }
            if (payload.Length < 8)
            {
                _unit.Broken = true;
                return _unit.End(state, marker);
            }
            int offset = (payload[1] << 16) | (payload[2] << 8) | payload[3];
            int type = payload[4], q = payload[5], width = payload[6] * 8, height = payload[7] * 8;
            int at = 8, restartInterval = 0;
            if (type >= 64 && type < 128)
            {
                if (payload.Length < at + 4)
                {
                    _unit.Broken = true;
                    return _unit.End(state, marker);
                }
                restartInterval = (payload[at] << 8) | payload[at + 1];
                at += 4;
            }
            if (width == 0 || height == 0)
            {
                // an image larger than 2040: the size comes from ONVIF's header extension
                width = _extensionWidth;
                height = _extensionHeight;
            }
            if ((type & 63) > 1 || type >= 128 || width == 0 || height == 0)
            {
                // a type other than 4:2:2 or 4:2:0
                _unit.Broken = true;
                return _unit.End(state, marker);
            }

            if (offset == 0)
            {
                // the first packet: the tables, then the headers
                int precision = 0, tablesLength = 128;
                if (q >= 128)
                {
                    if (payload.Length < at + 4)
                    {
                        _unit.Broken = true;
                        return _unit.End(state, marker);
                    }
                    precision = payload[at + 1];
                    tablesLength = (payload[at + 2] << 8) | payload[at + 3];
                    at += 4;
                    if (tablesLength == 0 && q == _tablesQ)
                    {
                        // the tables for this Q, given earlier (RFC 2435 3.1.8)
                        tablesLength = _tablesLength;
                        precision = _tablesPrecision;
                    }
                    else if (tablesLength == 0 || tablesLength > _tables.Length || payload.Length < at + tablesLength)
                    {
                        // tables for a Q never given, or too large or cut short: refused
                        _unit.Broken = true;
                        return _unit.End(state, marker);
                    }
                    else
                    {
                        payload.Slice(at, tablesLength).CopyTo(_tables);
                        at += tablesLength;
                        (_tablesQ, _tablesLength, _tablesPrecision) = (q, tablesLength, precision);
                        _madeQ = -1;
                    }
                }
                else
                {
                    if (q != _madeQ)
                        Jpeg.MakeTables(q, _tables);
                    _madeQ = q;
                    _tablesQ = -1;
                }
                _unit.Length = 0;
                var tables = _tables.AsSpan(0, tablesLength);
                if (_headersType == (type & 1) && _headersWidth == width && _headersHeight == height && _headersPrecision == precision &&
                    _headersRestart == restartInterval && tables.SequenceEqual(_headersTables.AsSpan(0, _headersTablesLength)))
                {
                    // the same as the previous image: reuse its headers
                    _unit.Append(_headers.AsSpan(0, _headersLength));
                }
                else
                {
                    Jpeg.WriteHeaders(_unit, type & 1, width, height, tables, precision, restartInterval);
                    if (_headers.Length < _unit.Length)
                        _headers = new byte[_unit.Length];
                    _unit.Buffer.AsSpan(0, _unit.Length).CopyTo(_headers);
                    tables.CopyTo(_headersTables);
                    (_headersLength, _headersType, _headersWidth, _headersHeight, _headersTablesLength, _headersPrecision, _headersRestart) =
                        (_unit.Length, type & 1, width, height, tablesLength, precision, restartInterval);
                }
                _scan = _unit.Length;
                _next = 0;
                _begun = true;
            }
            if (!_begun || offset != _next)
            {
                // the first packet was lost, or one in between
                _unit.Broken = true;
                return _unit.End(state, marker);
            }
            var data = payload.Slice(at);
            _unit.Append(data);
            _next += data.Length;
            if (marker && !_unit.Broken)
            {
                // add the EOI if the scan does not end with one
                if (_unit.Length < _scan + 2 || _unit.Buffer[_unit.Length - 2] != 0xFF || _unit.Buffer[_unit.Length - 1] != 0xD9)
                {
                    var eoi = _unit.Reserve(2);
                    eoi[0] = 0xFF;
                    eoi[1] = 0xD9;
                }
            }
            return _unit.End(state, marker);
        }

        /// <summary>
        /// Reads the width and height from the SOF in ONVIF's JPEG extension (profile 0xFFD8 or 0xFFFF) - on its own, or
        /// after the 12 bytes of its replay extension (0xABAC) - for the following images whose JPEG header has no size.
        /// </summary>
        public void ReadHeaderExtension(ushort profile, ReadOnlySpan<byte> data)
        {
            if (profile == 0xABAC)
            {
                // the replay extension's NTP time and flags, then a nested extension with its own header
                if (data.Length < 16)
                    return;
                profile = (ushort)((data[12] << 8) | data[13]);
                int words = (data[14] << 8) | data[15];
                data = data.Slice(16, Math.Min(words * 4, data.Length - 16));
            }
            if (profile != 0xFFD8 && profile != 0xFFFF)
                return;
            // JPEG marker segments, with 0xFF fill bytes between them
            for (int at = 0; at + 4 <= data.Length;)
            {
                if (data[at] != 0xFF)
                    return;
                byte segment = data[at + 1];
                if (segment == 0xFF)
                {
                    at++;
                    continue;
                }
                int length = (data[at + 2] << 8) | data[at + 3];
                if (length < 2 || at + 2 + length > data.Length)
                    return;
                if ((segment == 0xC0 || segment == 0xC1) && length >= 7)
                {
                    _extensionHeight = (data[at + 5] << 8) | data[at + 6];
                    _extensionWidth = (data[at + 7] << 8) | data[at + 8];
                }
                at += 2 + length;
            }
        }
    }

    internal static class Jpeg
    {
        /// <summary>What RTP needs from a JPEG: its type, size, restart interval, quantization tables and scan data.</summary>
        internal ref struct Image
        {
            public int Type, Width, Height, RestartInterval, ScanStart, ScanLength;
            /// <summary>The luma and chroma quantization tables: 64 bytes each, or 128 for 16-bit tables.</summary>
            public ReadOnlySpan<byte> Luma, Chroma;
        }

        /// <summary>
        /// Parses a baseline JPEG with three components in 4:2:2 or 4:2:0, a luma and a chroma quantization table, and a
        /// width and height that are multiples of 8 up to 2040; its scan data runs up to the EOI. False for any other image.
        /// </summary>
        internal static bool TryParse(ReadOnlySpan<byte> image, out Image jpeg)
        {
            jpeg = default;
            if (image.Length < 4 || image[0] != 0xFF || image[1] != 0xD8)
                return false;
            // the quantization tables by id: where each one's bytes start after its Pq/Tq, and their length
            Span<int> tableStart = stackalloc int[4], tableLength = stackalloc int[4];
            Span<int> componentTable = stackalloc int[3];
            bool frame = false;
            for (int at = 2; at + 4 <= image.Length;)
            {
                if (image[at] != 0xFF)
                    return false;
                byte marker = image[at + 1];
                if (marker == 0xFF)
                {
                    at++; // fill bytes
                    continue;
                }
                int length = (image[at + 2] << 8) | image[at + 3];
                int segment = at + 4, end = at + 2 + length;
                if (length < 2 || end > image.Length)
                    return false;
                switch (marker)
                {
                    case 0xDB: // DQT: tables, each with its precision and id
                        for (int i = segment; i < end;)
                        {
                            int pq = image[i] >> 4, tq = image[i] & 0x0F, size = pq == 0 ? 64 : 128;
                            if (tq > 3 || i + 1 + size > end)
                                return false;
                            tableStart[tq] = i + 1;
                            tableLength[tq] = size;
                            i += 1 + size;
                        }
                        break;
                    case 0xC0: // SOF0, baseline: three components, the first luma sampled 2x1 or 2x2, the others 1x1
                    case 0xC1:
                        if (length < 17 || image[segment] != 8 || image[segment + 5] != 3)
                            return false;
                        jpeg.Height = (image[segment + 1] << 8) | image[segment + 2];
                        jpeg.Width = (image[segment + 3] << 8) | image[segment + 4];
                        if (jpeg.Width == 0 || jpeg.Height == 0 || jpeg.Width > 2040 || jpeg.Height > 2040 || (jpeg.Width & 7) != 0 || (jpeg.Height & 7) != 0)
                            return false;
                        int luma = image[segment + 7];
                        if (luma == 0x21)
                            jpeg.Type = 0;
                        else if (luma == 0x22)
                            jpeg.Type = 1;
                        else
                            return false;
                        if (image[segment + 10] != 0x11 || image[segment + 13] != 0x11)
                            return false;
                        componentTable[0] = image[segment + 8] & 3;
                        componentTable[1] = image[segment + 11] & 3;
                        componentTable[2] = image[segment + 14] & 3;
                        if (componentTable[1] != componentTable[2])
                            return false; // both chroma components must share one table, as RTP requires
                        frame = true;
                        break;
                    case 0xC2: // progressive, lossless, arithmetic: not supported by RTP
                    case 0xC3:
                    case 0xC5:
                    case 0xC6:
                    case 0xC7:
                    case 0xC9:
                    case 0xCA:
                    case 0xCB:
                    case 0xCD:
                    case 0xCE:
                    case 0xCF:
                        return false;
                    case 0xDD: // DRI
                        if (length < 4)
                            return false;
                        jpeg.RestartInterval = (image[segment] << 8) | image[segment + 1];
                        break;
                    case 0xDA: // SOS: the scan data after it, up to the EOI
                        if (!frame)
                            return false;
                        jpeg.ScanStart = end;
                        int scanEnd = image.Length;
                        if (image.Length >= 2 && image[image.Length - 2] == 0xFF && image[image.Length - 1] == 0xD9)
                            scanEnd -= 2;
                        jpeg.ScanLength = Math.Max(0, scanEnd - end);
                        jpeg.Luma = tableLength[componentTable[0]] > 0 ? image.Slice(tableStart[componentTable[0]], tableLength[componentTable[0]]) : default;
                        jpeg.Chroma = tableLength[componentTable[1]] > 0 ? image.Slice(tableStart[componentTable[1]], tableLength[componentTable[1]]) : default;
                        return !jpeg.Luma.IsEmpty && !jpeg.Chroma.IsEmpty;
                }
                at = end;
            }
            return false;
        }

        // the JPEG standard's quantization tables (K.1), in zigzag order: luma, then chroma
        private static readonly byte[] DefaultQuantizers =
        {
            16, 11, 12, 14, 12, 10, 16, 14, 13, 14, 18, 17, 16, 19, 24, 40,
            26, 24, 22, 22, 24, 49, 35, 37, 29, 40, 58, 51, 61, 60, 57, 51,
            56, 55, 64, 72, 92, 78, 64, 68, 87, 69, 55, 56, 80, 109, 81, 87,
            95, 98, 103, 104, 103, 62, 77, 113, 121, 112, 100, 120, 92, 101, 103, 99,
            17, 18, 18, 24, 21, 24, 47, 26, 26, 47, 99, 66, 56, 66, 99, 99,
            99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
            99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
            99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
        };

        /// <summary>Computes the tables for a Q of 1 to 99 (RFC 2435 4.2, appendix A): luma, then chroma, 64 bytes each.</summary>
        internal static void MakeTables(int q, Span<byte> tables)
        {
            int factor = Math.Min(Math.Max(q, 1), 99);
            int scale = factor < 50 ? 5000 / factor : 200 - factor * 2;
            for (int i = 0; i < 128; i++)
                tables[i] = (byte)Math.Min(Math.Max((DefaultQuantizers[i] * scale + 50) / 100, 1), 255);
        }

        // the standard Huffman tables (K.3): the number of codes of each length, then the symbols
        private static readonly byte[] LumaDc = { 0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 };
        private static readonly byte[] ChromaDc = { 0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 };

        private static readonly byte[] LumaAc =
        {
            0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7d,
            0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07,
            0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xa1, 0x08, 0x23, 0x42, 0xb1, 0xc1, 0x15, 0x52, 0xd1, 0xf0,
            0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0a, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x25, 0x26, 0x27, 0x28,
            0x29, 0x2a, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49,
            0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69,
            0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
            0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7,
            0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4, 0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5,
            0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda, 0xe1, 0xe2,
            0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf1, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8,
            0xf9, 0xfa,
        };

        private static readonly byte[] ChromaAc =
        {
            0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 0x77,
            0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71,
            0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91, 0xa1, 0xb1, 0xc1, 0x09, 0x23, 0x33, 0x52, 0xf0,
            0x15, 0x62, 0x72, 0xd1, 0x0a, 0x16, 0x24, 0x34, 0xe1, 0x25, 0xf1, 0x17, 0x18, 0x19, 0x1a, 0x26,
            0x27, 0x28, 0x29, 0x2a, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48,
            0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68,
            0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
            0x88, 0x89, 0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5,
            0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4, 0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3,
            0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda,
            0xe2, 0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8,
            0xf9, 0xfa,
        };

        /// <summary>
        /// Writes the headers of an RFC 2435 JPEG (appendix A): SOI, APP0 with JFIF 1.1 - YCbCr, no density and no
        /// thumbnail - DQT with the tables - luma as id 0, chroma as id 1 - SOF0 for 4:2:2 or 4:2:0, DHT with the standard
        /// tables, DRI if there is a restart interval, SOS.
        /// </summary>
        internal static void WriteHeaders(AccessUnitBuffer unit, int type, int width, int height, ReadOnlySpan<byte> tables, int precision, int restartInterval)
        {
            unit.Append(stackalloc byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 16, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1, 0, 1, 0, 0 });
            // the tables: 16-bit where the table's precision bit is set, otherwise 8-bit
            for (int id = 0, at = 0; id < 2 && at < tables.Length; id++)
            {
                int size = (precision & (1 << id)) != 0 ? 128 : 64;
                if (at + size > tables.Length)
                    size = tables.Length - at;
                Quantization(unit, id, tables.Slice(at, size));
                // with only one table, chroma uses it too
                if (id == 0 && at + size >= tables.Length)
                    Quantization(unit, 1, tables.Slice(at, size));
                at += size;
            }
            unit.Append(stackalloc byte[] { 0xFF, 0xC0, 0, 17, 8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 3,
                1, (byte)(type == 0 ? 0x21 : 0x22), 0, 2, 0x11, 1, 3, 0x11, 1 });
            Huffman(unit, 0x00, LumaDc);
            Huffman(unit, 0x10, LumaAc);
            Huffman(unit, 0x01, ChromaDc);
            Huffman(unit, 0x11, ChromaAc);
            if (restartInterval > 0)
                unit.Append(stackalloc byte[] { 0xFF, 0xDD, 0, 4, (byte)(restartInterval >> 8), (byte)restartInterval });
            unit.Append(stackalloc byte[] { 0xFF, 0xDA, 0, 12, 3, 1, 0x00, 2, 0x11, 3, 0x11, 0, 63, 0 });
        }

        private static void Quantization(AccessUnitBuffer unit, int id, ReadOnlySpan<byte> table)
        {
            int length = 2 + 1 + table.Length;
            unit.Append(stackalloc byte[] { 0xFF, 0xDB, (byte)(length >> 8), (byte)length, (byte)((table.Length == 128 ? 0x10 : 0) | id) });
            unit.Append(table);
        }

        private static void Huffman(AccessUnitBuffer unit, byte classAndId, byte[] table)
        {
            int length = 2 + 1 + table.Length;
            unit.Append(stackalloc byte[] { 0xFF, 0xC4, (byte)(length >> 8), (byte)length, classAndId });
            unit.Append(table);
        }
    }
}
