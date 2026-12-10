using SharpMP4.Readers;
using System;
using System.Collections.Concurrent;
using System.IO;

/// <summary>
/// The whole G.711 audio track of a file - QuickTime's 'ulaw' or 'alaw', 8 kHz mono - as one run of bytes, one byte per
/// sample. The MP4 reader returns every audio sample as a separate file sample, 8000 per second, too many to read and time
/// one at a time for every stream; so the track is read once per path, shared by every stream that plays it, and sent by
/// the clock in 20 ms packets.
/// </summary>
internal static class G711Audio
{
    /// <summary>The clock rate of G.711's RTP timestamps: one tick per sample.</summary>
    public const int Clock = 8000;

    /// <summary>The number of samples in a packet: 20 ms, as the static payload types specify (RFC 3551 4.5).</summary>
    public const int PacketSamples = 160;

    private static readonly ConcurrentDictionary<string, Lazy<byte[]>> Files = new ConcurrentDictionary<string, Lazy<byte[]>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>The samples of the given track of the file at the path, read from the reader the first time they are requested.</summary>
    public static byte[] Open(string path, VideoReader reader, uint trackID) =>
        Files.GetOrAdd(Path.GetFullPath(path), _ => new Lazy<byte[]>(() => Read(reader, trackID))).Value;

    private static byte[] Read(VideoReader reader, uint trackID)
    {
        using var all = new MemoryStream();
        var sample = new MediaSample();
        while (reader.ReadSamples(trackID, Clock, sample))
            all.Write(sample.Data.Array, sample.Data.Offset, sample.Data.Count);
        return all.ToArray();
    }

    /// <summary>The silence byte for each law: the code for a sample value of 0 - 0xD5 for A-law, 0xFF for mu-law.</summary>
    public static byte Silence(bool aLaw) => aLaw ? (byte)0xD5 : (byte)0xFF;
}
