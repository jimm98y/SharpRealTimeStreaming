using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;

/// <summary>
/// The frames of an IVF file, libvpx's container for VP8, VP9 and AV1: a 32 byte header with the codec, the picture size
/// and the time base, then each frame preceded by its size and timestamp. VP8 can only be stored in WebM and IVF: MP4 has
/// no mapping for it. Each path is read once and shared by every stream that plays it; after that the frames are only read.
/// </summary>
internal sealed class IvfFile
{
    /// <summary>The clock rate of video RTP timestamps.</summary>
    public const int VideoClock = 90000;

    private static readonly ConcurrentDictionary<string, Lazy<IvfFile>> Files = new ConcurrentDictionary<string, Lazy<IvfFile>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>The codec's FOURCC: VP80, VP90 or AV01.</summary>
    public string FourCC { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>The time base: a frame's time is its timestamp times <see cref="Scale"/> over <see cref="Rate"/> seconds.</summary>
    public uint Rate { get; private set; }
    public uint Scale { get; private set; }

    public List<byte[]> Frames { get; } = new List<byte[]>();

    /// <summary>Each frame's time on the video clock, from the start of the file.</summary>
    public List<long> Clock { get; } = new List<long>();

    /// <summary>The indices of the key frames, in order; the first frame is always counted as one.</summary>
    private readonly List<int> _keyFrames = new List<int>();

    /// <summary>The duration of the whole file on the video clock: the last frame's time plus one frame.</summary>
    public long DurationClock { get; private set; }

    /// <summary>The file at the path, read the first time it is requested.</summary>
    public static IvfFile Open(string path) => Files.GetOrAdd(Path.GetFullPath(path), p => new Lazy<IvfFile>(() => Read(p))).Value;

    private static IvfFile Read(string path)
    {
        byte[] file = File.ReadAllBytes(path);
        if (file.Length < 32 || Encoding.ASCII.GetString(file, 0, 4) != "DKIF")
            throw new InvalidDataException($"Not an IVF file: {path}");

        var span = file.AsSpan();
        int headerLength = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(6));
        var ivf = new IvfFile
        {
            FourCC = Encoding.ASCII.GetString(file, 8, 4),
            Width = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(12)),
            Height = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(14)),
            Rate = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(16)),
            Scale = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(20)),
        };
        if (ivf.Rate == 0 || ivf.Scale == 0)
            throw new InvalidDataException($"An IVF file of no time base: {path}");

        for (int at = headerLength; at + 12 <= file.Length;)
        {
            int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(at));
            ulong timestamp = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(at + 4));
            at += 12;
            if (length < 0 || at + length > file.Length)
                throw new InvalidDataException($"An IVF frame runs past the end of the file: {path}");
            byte[] frame = span.Slice(at, length).ToArray();
            if (ivf.Frames.Count == 0 || IsKeyFrame(ivf.FourCC, frame))
                ivf._keyFrames.Add(ivf.Frames.Count);
            ivf.Frames.Add(frame);
            ivf.Clock.Add(ivf.ToClock(timestamp));
            at += length;
        }
        if (ivf.Frames.Count == 0)
            throw new InvalidDataException($"An IVF file of no frames: {path}");
        ivf.DurationClock = ivf.Clock[ivf.Clock.Count - 1] + ivf.ToClock(1);
        return ivf;
    }

    private long ToClock(ulong timestamp) => (long)(timestamp * (ulong)VideoClock * Scale / Rate);

    /// <summary>
    /// Whether a frame is a key frame: for VP8, the P bit of its frame tag is clear (RFC 6386 9.1); for VP9, its frame_type,
    /// which follows the frame marker, the profile and show_existing_frame (VP9 6.2). For other codecs, only the first frame
    /// counts.
    /// </summary>
    internal static bool IsKeyFrame(string fourCC, ReadOnlySpan<byte> frame)
    {
        if (frame.IsEmpty)
            return false;
        switch (fourCC)
        {
            case "VP80":
                return (frame[0] & 0x01) == 0;
            case "VP90":
                int profile = ((frame[0] >> 5) & 1) | (((frame[0] >> 4) & 1) << 1);
                int at = profile == 3 ? 3 : 2; // the position of the show_existing_frame bit, counted from the top after the marker and profile
                return (frame[0] >> 6) == 2 && ((frame[0] >> (5 - at)) & 1) == 0 && ((frame[0] >> (4 - at)) & 1) == 0;
            default:
                return false;
        }
    }

    /// <summary>The last key frame at or before a time in the file, on the video clock.</summary>
    public int KeyFrameAtOrBefore(long clock)
    {
        int found = _keyFrames[0];
        foreach (int key in _keyFrames)
        {
            if (Clock[key] > clock)
                break;
            found = key;
        }
        return found;
    }

    /// <summary>The next key frame after a frame; if there is none, the frame count, so the next loop starts there.</summary>
    public int KeyFrameAfter(int index)
    {
        foreach (int key in _keyFrames)
        {
            if (key > index)
                return key;
        }
        return Frames.Count;
    }
}
