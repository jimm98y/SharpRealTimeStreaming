using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

/// <summary>
/// The frames of an IVF file: libvpx's container of VP8, VP9 and AV1 - a 32 byte header of the codec, the picture's size
/// and the time base, then each frame of its size and its time. VP8 has no other home than WebM and IVF: MP4 has none.
/// </summary>
internal sealed class IvfFile
{
    /// <summary>The codec's FOURCC: VP80, VP90 or AV01.</summary>
    public string FourCC { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>The time base: a frame's time is its timestamp times <see cref="Scale"/> over <see cref="Rate"/> seconds.</summary>
    public uint Rate { get; private set; }
    public uint Scale { get; private set; }

    public List<(byte[] Data, ulong Timestamp)> Frames { get; } = new List<(byte[], ulong)>();

    public static IvfFile Read(string path)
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
            ivf.Frames.Add((span.Slice(at, length).ToArray(), timestamp));
            at += length;
        }
        return ivf;
    }

    /// <summary>A frame's time in the 90 kHz clock of video, from the start of the file.</summary>
    public long ToClock(ulong timestamp) => (long)(timestamp * 90000UL * Scale / Rate);

    /// <summary>The time of the whole file in the 90 kHz clock: its last frame's time and one frame more.</summary>
    public long DurationClock => Frames.Count == 0 ? 0 : ToClock(Frames[Frames.Count - 1].Timestamp) + ToClock(1);
}
