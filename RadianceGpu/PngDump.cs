using System;
using System.IO;
using System.IO.Compression;

namespace RadianceCascadesTML.Gpu;

/// <summary>Minimal PNG writer (8-bit RGB, no interlace) for debug readbacks.</summary>
public static unsafe class PngDump
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }

    private static uint Crc32(byte[] data, int offset, int count)
    {
        uint c = 0xFFFFFFFFu;
        for (int i = 0; i < count; i++)
            c = CrcTable[(c ^ data[offset + i]) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    private static void WriteChunk(Stream s, string type, byte[] data, int count)
    {
        byte[] len = new byte[4];
        WriteU32(len, 0, (uint)count);
        s.Write(len, 0, 4);
        byte[] typeAndData = new byte[count + 4];
        for (int i = 0; i < 4; i++) typeAndData[i] = (byte)type[i];
        Buffer.BlockCopy(data, 0, typeAndData, 4, count);
        s.Write(typeAndData, 0, typeAndData.Length);
        uint crc = Crc32(typeAndData, 0, typeAndData.Length);
        WriteU32(len, 0, crc);
        s.Write(len, 0, 4);
    }

    private static void WriteU32(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16);
        b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }

    /// <summary>Visualize the ALPHA channel as grayscale (for ImGui atlas forensics).</summary>
    public static void WriteAlpha(string path, byte* bgra, int width, int height, int rowPitch)
    {
        int stride = width * 3;
        byte[] raw = new byte[(stride + 1) * height];
        fixed (byte* rp = raw)
        {
            for (int y = 0; y < height; y++)
            {
                byte* src = bgra + (long)y * rowPitch;
                byte* dst = rp + (long)y * (stride + 1) + 1;
                dst[-1] = 0;
                for (int x = 0; x < width; x++)
                {
                    byte a = src[x * 4 + 3];
                    dst[x * 3 + 0] = a; dst[x * 3 + 1] = a; dst[x * 3 + 2] = a;
                }
            }
        }
        WritePngRaw(path, raw, width, height);
    }

    /// <summary>bgra: top-down BGRA8 rows of width*4 bytes.</summary>
    public static void WriteRgb(string path, byte* bgra, int width, int height, int rowPitch)
    {
        int stride = width * 3;
        byte[] raw = new byte[(stride + 1) * height];
        fixed (byte* rp = raw)
        {
            for (int y = 0; y < height; y++)
            {
                byte* src = bgra + (long)y * rowPitch;
                byte* dst = rp + (long)y * (stride + 1) + 1; // +1 for filter byte
                dst[-1] = 0; // filter: none
                for (int x = 0; x < width; x++)
                {
                    dst[x * 3 + 0] = src[x * 4 + 2];
                    dst[x * 3 + 1] = src[x * 4 + 1];
                    dst[x * 3 + 2] = src[x * 4 + 0];
                }
            }
        }

        WritePngRaw(path, raw, width, height);
    }

    /// <summary>rgba: top-down RGBA8 rows of width*4 bytes (no channel swap).</summary>
    public static void WriteRgbFromRgba(string path, byte* rgba, int width, int height, int rowPitch)
    {
        int stride = width * 3;
        byte[] raw = new byte[(stride + 1) * height];
        fixed (byte* rp = raw)
        {
            for (int y = 0; y < height; y++)
            {
                byte* src = rgba + (long)y * rowPitch;
                byte* dst = rp + (long)y * (stride + 1) + 1;
                dst[-1] = 0;
                for (int x = 0; x < width; x++)
                {
                    dst[x * 3 + 0] = src[x * 4 + 0];
                    dst[x * 3 + 1] = src[x * 4 + 1];
                    dst[x * 3 + 2] = src[x * 4 + 2];
                }
            }
        }
        WritePngRaw(path, raw, width, height);
    }

    private static void WritePngRaw(string path, byte[] raw, int width, int height)
    {
        int stride = width * 3;
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        fs.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);

        byte[] ihdr = new byte[13];
        WriteU32(ihdr, 0, (uint)width);
        WriteU32(ihdr, 4, (uint)height);
        ihdr[8] = 8; ihdr[9] = 2; ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
        WriteChunk(fs, "IHDR", ihdr, 13);

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Fastest, true))
                z.Write(raw, 0, raw.Length);
            compressed = ms.ToArray();
        }
        WriteChunk(fs, "IDAT", compressed, compressed.Length);
        WriteChunk(fs, "IEND", Array.Empty<byte>(), 0);
    }
}
