using SharpMP4.Readers;
using System;
using System.Collections.Concurrent;
using System.IO;

/// <summary>
/// The G.711 audio of a file - QuickTime's 'ulaw' or 'alaw' of 8 kHz mono - whole, as one run of bytes: a byte a sample.
/// MP4's reader has each sample a sample of the file, 8000 of a second, too many to read and time one at a time of every
/// stream; so it is read once of each path, of every stream that plays it, and sent of the clock in packets of 20 ms.
/// </summary>
internal static class G711Audio
{
    /// <summary>The clock of G.711's RTP timestamps: a sample each.</summary>
    public const int Clock = 8000;

    /// <summary>The samples of a packet: 20 ms, as the static payload types have it (RFC 3551 4.5).</summary>
    public const int PacketSamples = 160;

    private static readonly ConcurrentDictionary<string, Lazy<byte[]>> Files = new ConcurrentDictionary<string, Lazy<byte[]>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>The samples of the track of the file of the path, read of the reader the first time they are asked for.</summary>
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

    /// <summary>Silence of a law: the code of a sample of 0 - A-law's 0xD5, mu-law's 0xFF.</summary>
    public static byte Silence(bool aLaw) => aLaw ? (byte)0xD5 : (byte)0xFF;
}
