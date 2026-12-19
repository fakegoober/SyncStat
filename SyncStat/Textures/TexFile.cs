using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading;

namespace SyncStat.Textures;

/// <summary>The fields of a .tex header that a conversion looks at.</summary>
internal readonly record struct TexHeader(uint Attribute, uint Format, int Width, int Height, int Depth, byte MipByte, int ArraySize)
{
    public const int Size = 80;
    public const int MaxLevels = 13;

    private const uint B8G8R8A8 = 0x1450;
    private const uint B8G8R8X8 = 0x1451;
    private const uint Bc7 = 0x6432;

    private const uint Plain2D = 0x00800000;
    private const uint TypeBits = 0x13C00000; // the 1D, 2D, 3D, cube and array bits; exactly one is set
    private const uint TargetBits = 0x00300000; // render target and depth-stencil textures

    public int Mips => MipByte & 0x7f;
    public bool Opaque => Format == B8G8R8X8;
    public string FormatName => Format switch { B8G8R8A8 => "B8G8R8A8", B8G8R8X8 => "B8G8R8X8", _ => $"0x{Format:X4}" };

    public static TexHeader Parse(ReadOnlySpan<byte> b) => new(
        BinaryPrimitives.ReadUInt32LittleEndian(b),
        BinaryPrimitives.ReadUInt32LittleEndian(b[4..]),
        BinaryPrimitives.ReadUInt16LittleEndian(b[8..]),
        BinaryPrimitives.ReadUInt16LittleEndian(b[10..]),
        BinaryPrimitives.ReadUInt16LittleEndian(b[12..]),
        b[14], b[15]);

    /// <summary>Why the texture is not one we convert, or null: a plain, uncompressed 2D texture.</summary>
    public string? Unfit()
    {
        if (Format != B8G8R8A8 && Format != B8G8R8X8) return "not uncompressed 8-bit";
        if ((Attribute & TypeBits) != Plain2D || (Attribute & TargetBits) != 0 || Depth > 1 || ArraySize > 1) return "not a plain 2D texture";
        if (Width < 4 || Height < 4 || Mips < 1 || Mips > FullChain(Width, Height)) return "unsupported size or mip count";
        // Direct3D only takes block-compressed textures whose top level is whole 4x4 blocks.
        return Width % 4 != 0 || Height % 4 != 0 ? "size is not a multiple of 4" : null;
    }

    /// <summary>Mip levels down to 1x1, at most what a header holds.</summary>
    private static int FullChain(int width, int height)
        => Math.Min(MaxLevels, 32 - BitOperations.LeadingZeroCount((uint)Math.Max(width, height)));

    public static int Side(int side, int level) => Math.Max(1, side >> level);

    /// <summary>Half of it is still a legal top level.</summary>
    private static bool Halvable(int width, int height) => Side(width, 1) % 4 == 0 && Side(height, 1) % 4 == 0;

    /// <summary>File size after the conversion.</summary>
    public long SizeAsBc7(in TexSettings s)
    {
        var (w, h, mips) = (Width, Height, Mips);
        if (mips == 1 && s.MakeMips) mips = FullChain(w, h);
        while (s.MaxSide > 0 && (w > s.MaxSide || h > s.MaxSide) && Halvable(w, h))
        {
            (w, h) = (Side(w, 1), Side(h, 1));
            if (mips > 1) mips--;
        }
        long size = Size;
        for (var i = 0; i < Math.Min(mips, MaxLevels); i++) size += Bc7Encoder.Size(Side(w, i), Side(h, i));
        return size;
    }

    /// <summary>
    /// Converts a whole .tex file to BC7. The existing mip levels are kept; missing ones are made.
    /// Throws <see cref="InvalidDataException"/> for a file it cannot convert.
    /// </summary>
    public static TexResult Convert(ReadOnlySpan<byte> file, in TexSettings s, Bc7Encoder encoder, CancellationToken cancel)
    {
        if (file.Length < Size) throw new InvalidDataException("short header");
        var head = Parse(file);
        if (head.Unfit() is { } why) throw new InvalidDataException(why);

        // Levels are stored back to back, so each offset must point right after the previous
        // level. Some tools write wrong offsets for non-power-of-two sizes; the chain is cut at
        // the first level that does not line up and made again from the last good one.
        var (w, h, mips) = (head.Width, head.Height, head.Mips);
        var levels = new List<(int Offset, int Length, NativeBuffer? Made)>(MaxLevels);
        long expected = Size;
        var broken = false;
        for (var i = 0; i < mips; i++)
        {
            long offset = BinaryPrimitives.ReadUInt32LittleEndian(file[(28 + i * 4)..]);
            var length = (long)Side(w, i) * Side(h, i) * 4;
            if (i > 0 && (offset != expected || offset + length > file.Length))
            {
                broken = offset != 0;
                mips = i;
                break;
            }
            if (offset < Size || offset + length > file.Length) throw new InvalidDataException($"mip {i} out of bounds");
            expected = offset + length;
            levels.Add(((int)offset, (int)length, null));
        }
        var oldMips = mips;

        NativeBuffer? data = null;
        try
        {
            // Without mip levels a distant surface shimmers.
            if ((mips == 1 && s.MakeMips) || broken)
            {
                for (var (lw, lh) = (Side(w, mips - 1), Side(h, mips - 1)); lw > 1 || lh > 1; (lw, lh) = (Side(lw, 1), Side(lh, 1)))
                    levels.Add(Halved(file, levels[^1], lw, lh, encoder));
            }
            // A smaller size drops the top levels: the next ones are the author's own smaller versions.
            while (s.MaxSide > 0 && (w > s.MaxSide || h > s.MaxSide) && Halvable(w, h))
            {
                if (levels.Count == 1) levels.Add(Halved(file, levels[0], w, h, encoder));
                levels[0].Made?.Dispose();
                levels.RemoveAt(0);
                (w, h) = (Side(w, 1), Side(h, 1));
            }
            while (levels.Count > MaxLevels)
            {
                levels[^1].Made?.Dispose();
                levels.RemoveAt(levels.Count - 1);
            }

            long total = Size;
            for (var i = 0; i < levels.Count; i++) total += Bc7Encoder.Size(Side(w, i), Side(h, i));
            data = new NativeBuffer(total);
            var output = data.Span;
            WriteHeader(output, head, w, h, levels.Count);

            double rgb = 0, alpha = 0;
            var at = Size;
            for (var i = 0; i < levels.Count; i++)
            {
                var (lw, lh) = (Side(w, i), Side(h, i));
                var length = (int)Bc7Encoder.Size(lw, lh);
                // Quality is judged on the top level.
                var readable = encoder.Encode(Pixels(file, levels[i]), lw, lh, head.Opaque, s.Level, s.Perceptual,
                                              output.Slice(at, length), i == 0, out var error, cancel);
                at += length;
                if (i > 0) continue;
                if (!readable) throw new InvalidDataException("the BC7 result could not be read back");
                (rgb, alpha) = (error.RgbPsnr, error.AlphaPsnr);
                // Alpha counts as much as colour: it carries opacity or other data.
                if (s.MinPsnr > 0 && Math.Min(rgb, alpha) < s.MinPsnr)
                {
                    data.Dispose();
                    data = null;
                    break;
                }
            }
            return new TexResult(data, rgb, alpha, $"{head.Width}x{head.Height}/{oldMips}", $"{w}x{h}/{levels.Count}");
        }
        catch
        {
            data?.Dispose();
            throw;
        }
        finally
        {
            foreach (var level in levels) level.Made?.Dispose();
        }
    }

    private static ReadOnlySpan<byte> Pixels(ReadOnlySpan<byte> file, (int Offset, int Length, NativeBuffer? Made) level)
        => level.Made != null ? level.Made.Span : file.Slice(level.Offset, level.Length);

    private static (int, int, NativeBuffer) Halved(ReadOnlySpan<byte> file, (int, int, NativeBuffer?) level, int width, int height, Bc7Encoder encoder)
    {
        var made = new NativeBuffer((long)Side(width, 1) * Side(height, 1) * 4);
        encoder.Halve(Pixels(file, level), width, height, made.Span);
        return (0, made.Length, made);
    }

    private static void WriteHeader(Span<byte> b, in TexHeader old, int width, int height, int levels)
    {
        b[..Size].Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(b, old.Attribute);
        BinaryPrimitives.WriteUInt32LittleEndian(b[4..], Bc7);
        BinaryPrimitives.WriteUInt16LittleEndian(b[8..], (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(b[10..], (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(b[12..], (ushort)old.Depth);
        b[14] = (byte)((old.MipByte & 0x80) | levels);
        b[15] = (byte)old.ArraySize;
        for (var i = 0; i < 3; i++) BinaryPrimitives.WriteUInt32LittleEndian(b[(16 + i * 4)..], (uint)Math.Min(i, levels - 1));
        long at = Size;
        for (var i = 0; i < levels; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(b[(28 + i * 4)..], (uint)at);
            at += Bc7Encoder.Size(Side(width, i), Side(height, i));
        }
    }
}

/// <param name="MaxSide">Larger textures are made smaller until both sides fit; 0 keeps every size.</param>
/// <param name="MakeMips">Make the mip levels of textures that have only one.</param>
/// <param name="Perceptual">Weigh colour as the eye does. For colour maps only; other maps hold data.</param>
/// <param name="MinPsnr">A result below this, in colour or in alpha, is not used.</param>
internal readonly record struct TexSettings(int MaxSide, bool MakeMips, int Level, bool Perceptual, double MinPsnr);

/// <summary>A converted texture. No data: the quality was too low.</summary>
internal sealed record TexResult(NativeBuffer? Data, double Psnr, double AlphaPsnr, string OldSize, string NewSize) : IDisposable
{
    public void Dispose() => Data?.Dispose();
}
