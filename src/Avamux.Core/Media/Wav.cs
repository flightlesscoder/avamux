using System.Buffers.Binary;

namespace Avamux.Core;

/// <summary>PCM WAV files: joining several of the same format into one, and how long one is.</summary>
public static class Wav
{
    private static (byte[] Format, byte[] Data) Read(string file)
    {
        var bytes = File.ReadAllBytes(file);
        if (bytes.Length < 12 || BinaryPrimitives.ReadUInt32BigEndian(bytes) != 0x52494646 /* RIFF */) throw new InvalidDataException($"{file} is not a WAV file.");
        byte[]? format = null, data = null;
        for (var at = 12; at + 8 <= bytes.Length;)
        {
            var id = System.Text.Encoding.ASCII.GetString(bytes, at, 4);
            var size = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 4)), (uint)(bytes.Length - at - 8));
            if (id == "fmt ") format = bytes[(at + 8)..(at + 8 + size)];
            else if (id == "data") data = bytes[(at + 8)..(at + 8 + size)];
            at += 8 + size + (size & 1);
        }
        return (format ?? throw new InvalidDataException($"{file} has no format."), data ?? []);
    }

    /// <summary>Joins WAV files of one format, in order, into <paramref name="outFile"/>.</summary>
    public static void Join(IReadOnlyList<string> files, string outFile)
    {
        var parts = files.Select(Read).ToList();
        var format = parts[0].Format;
        if (parts.Any(p => !p.Format.AsSpan().SequenceEqual(format))) throw new InvalidDataException("The pieces are not of one format.");
        var length = parts.Sum(p => (long)p.Data.Length);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outFile))!);
        using var f = File.Create(outFile);
        using var w = new BinaryWriter(f);
        w.Write("RIFF"u8); w.Write((uint)(4 + 8 + format.Length + 8 + length)); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write((uint)format.Length); w.Write(format);
        w.Write("data"u8); w.Write((uint)length);
        foreach (var p in parts) w.Write(p.Data);
    }

    /// <summary>Writes raw 16-bit little-endian mono samples as a WAV file.</summary>
    public static void WritePcm16(string outFile, ReadOnlySpan<byte> samples, int rate)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outFile))!);
        using var f = File.Create(outFile);
        using var w = new BinaryWriter(f);
        var data = samples.Length & ~1;
        w.Write("RIFF"u8); w.Write((uint)(36 + data)); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16u); w.Write((ushort)1); w.Write((ushort)1); w.Write((uint)rate); w.Write((uint)(rate * 2)); w.Write((ushort)2); w.Write((ushort)16);
        w.Write("data"u8); w.Write((uint)data);
        w.Write(samples[..data]);
    }

    /// <summary>How long a PCM WAV file plays, in seconds.</summary>
    public static double Seconds(string file)
    {
        var (format, data) = Read(file);
        var byteRate = BinaryPrimitives.ReadUInt32LittleEndian(format.AsSpan(8));
        return byteRate == 0 ? 0 : data.Length / (double)byteRate;
    }
}
