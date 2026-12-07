using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;

/// <summary>
/// The frames of an IVF file: libvpx's container of VP8, VP9 and AV1 - a 32 byte header of the codec, the picture's size
/// and the time base, then each frame of its size and its time. VP8 has no other home than WebM and IVF: MP4 has none.
/// Read once of each path, of every stream that plays it: the frames are only read after.
/// </summary>
internal sealed class IvfFile
{
    /// <summary>The clock of video's RTP timestamps.</summary>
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

    /// <summary>Each frame's time in the clock of video, from the start of the file.</summary>
    public List<long> Clock { get; } = new List<long>();

    /// <summary>The indices of the key frames, in order: the first frame always counted one.</summary>
    private readonly List<int> _keyFrames = new List<int>();

    /// <summary>The time of the whole file in the clock of video: its last frame's time and one frame more.</summary>
    public long DurationClock { get; private set; }

    /// <summary>The file of the path, read the first time it is asked for.</summary>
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
    /// Whether a frame is a key frame: of VP8 its frame tag's P bit clear (RFC 6386 9.1); of VP9 its frame_type, after the
    /// frame marker, the profile and show_existing_frame (VP9 6.2). Of another codec, none but the first.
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
                int at = profile == 3 ? 3 : 2; // the bit of show_existing_frame, counted from the top after the marker and profile
                return (frame[0] >> 6) == 2 && ((frame[0] >> (5 - at)) & 1) == 0 && ((frame[0] >> (4 - at)) & 1) == 0;
            default:
                return false;
        }
    }

    /// <summary>The last key frame at or before a time of the file, in the clock of video.</summary>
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

    /// <summary>The key frame after a frame; the count of the frames where there is none, of the next time round.</summary>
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
