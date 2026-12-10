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
using System.Linq;
using System.Threading;

namespace SharpRTSPClient.Tests
{
    /// <summary>
    /// Audio as other servers send it: G.722 with its static payload type, as MediaMTX describes it, and G.726 with AAL2
    /// packing, as ffmpeg's encoder publishes it - each is played, and AAL2 is handed out repacked the way RFC 3551 packs it.
    /// </summary>
    [TestClass]
    public class OtherAudioCodecsTests
    {
        private const string SdpHeader =
            "v=0\r\n" +
            "o=- 0 0 IN IP4 127.0.0.1\r\n" +
            "s=test\r\n" +
            "c=IN IP4 127.0.0.1\r\n" +
            "t=0 0\r\n";

        private static byte[] Rtp(int payloadType, ushort sequence, uint timestamp, byte[] payload)
        {
            var packet = new byte[12 + payload.Length];
            packet[0] = 0x80;
            packet[1] = (byte)(0x80 | payloadType);
            packet[2] = (byte)(sequence >> 8);
            packet[3] = (byte)sequence;
            packet[4] = (byte)(timestamp >> 24);
            packet[5] = (byte)(timestamp >> 16);
            packet[6] = (byte)(timestamp >> 8);
            packet[7] = (byte)timestamp;
            packet[11] = 1;
            payload.CopyTo(packet, 12);
            return packet;
        }

        // the codec the client reported, and the frames it handed out, for a stream with one audio track
        private static (string Codec, List<byte[]> Frames) Play(string media, IReadOnlyList<byte[]> packets)
        {
            using var server = new FakeRtspServer(SdpHeader + media)
            {
                RtpAfterPlay = packets.Select(p => ((byte)0, p)).ToList(),
            };
            using var client = new RTSPClient();
            client.AcceptTrack = _ => true;
            string codec = null;
            var frames = new List<byte[]>();
            var received = new CountdownEvent(packets.Count);
            client.NewTrack += (s, e) => codec = e.Codec;
            client.ReceivedData += (s, e) =>
            {
                lock (frames)
                    frames.Add(e.Data.Data.SelectMany(u => u.ToArray()).ToArray());
                if (received.CurrentCount > 0)
                    received.Signal();
            };
            client.Connect(server.BaseUri, RTPTransport.TCP);
            Assert.IsTrue(received.Wait(5000), $"{packets.Count} frames, of {frames.Count}");
            client.Stop();
            return (codec, frames);
        }

        [TestMethod]
        public void G722OfItsStaticPayloadTypeIsPlayed()
        {
            // as MediaMTX describes it: the static payload type, with an RTP clock of 8000 (RFC 3551 4.5.2)
            var payloads = Enumerable.Range(0, 3).Select(i => Enumerable.Range(0, 160).Select(b => (byte)(b + i)).ToArray()).ToArray();
            var (codec, frames) = Play(
                "m=audio 0 RTP/AVP 9\r\na=rtpmap:9 G722/8000\r\na=control:trackID=0\r\n",
                payloads.Select((p, i) => Rtp(9, (ushort)(100 + i), (uint)(160 * i), p)).ToList());

            Assert.AreEqual("G722", codec);
            Assert.AreEqual(3, frames.Count);
            for (int i = 0; i < 3; i++)
                CollectionAssert.AreEqual(payloads[i], frames[i]);
        }

        [TestMethod]
        public void G722OfNoRtpmapIsPlayed()
        {
            var payload = Enumerable.Range(0, 160).Select(b => (byte)b).ToArray();
            var (codec, frames) = Play("m=audio 0 RTP/AVP 9\r\na=control:trackID=0\r\n", new[] { Rtp(9, 1, 0, payload) });
            Assert.AreEqual("G722", codec);
            CollectionAssert.AreEqual(payload, frames.Single());
        }

        // codewords of the given number of bits, packed starting at each octet's most significant bit, as AAL2 packs them
        //  (ITU-T I.366.2), or at its least significant bit, as RFC 3551 4.5.4 does
        private static byte[] Pack(int[] codewords, int bits, bool fromMostSignificant)
        {
            var packed = new byte[codewords.Length * bits / 8];
            for (int k = 0; k < codewords.Length; k++)
            {
                for (int j = 0; j < bits; j++)
                {
                    int at = k * bits + j;
                    int bit = fromMostSignificant ? (codewords[k] >> (bits - 1 - j)) & 1 : (codewords[k] >> j) & 1;
                    packed[at >> 3] |= (byte)(bit << (fromMostSignificant ? 7 - (at & 7) : at & 7));
                }
            }
            return packed;
        }

        [TestMethod]
        [DataRow(16)]
        [DataRow(24)]
        [DataRow(32)]
        [DataRow(40)]
        public void G726OfAal2PackingIsHandedOutPackedAsRfc3551PacksIt(int rate)
        {
            int bits = rate / 8;
            var random = new Random(rate);
            // 20 ms at 8000 codewords a second
            var codewords = Enumerable.Range(0, 2).Select(_ => Enumerable.Range(0, 160).Select(__ => random.Next(1 << bits)).ToArray()).ToArray();
            var (codec, frames) = Play(
                $"m=audio 0 RTP/AVP 96\r\na=rtpmap:96 AAL2-G726-{rate}/8000\r\na=control:trackID=0\r\n",
                codewords.Select((c, i) => Rtp(96, (ushort)(10 + i), (uint)(160 * i), Pack(c, bits, fromMostSignificant: true))).ToList());

            Assert.AreEqual($"G726-{rate}", codec, "reported as the packing it is handed out in");
            Assert.AreEqual(2, frames.Count);
            for (int i = 0; i < 2; i++)
                CollectionAssert.AreEqual(Pack(codewords[i], bits, fromMostSignificant: false), frames[i], $"frame {i}");
        }

        [TestMethod]
        public void G726OfRfc3551PackingIsHandedOutAsItIs()
        {
            var payload = Enumerable.Range(0, 80).Select(b => (byte)(b * 7)).ToArray();
            var (codec, frames) = Play(
                "m=audio 0 RTP/AVP 97\r\na=rtpmap:97 G726-32/8000\r\na=control:trackID=0\r\n",
                new[] { Rtp(97, 1, 0, payload) });
            Assert.AreEqual("G726-32", codec);
            CollectionAssert.AreEqual(payload, frames.Single());
        }
    }
}
