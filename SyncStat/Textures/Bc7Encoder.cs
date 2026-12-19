using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace SyncStat.Textures;

/// <summary>
/// The BC7 encoder: ffxiv-bc7.dll from penumbra-compress, and the threads that run it. It is
/// loaded for one run and unloaded afterwards, so the file is free for a plugin update the rest
/// of the time.
/// <para>
/// The threads are the encoder's own and run below normal priority. The thread pool is left
/// alone: it is shared with every other plugin, and a texture keeps a thread busy for long.
/// </para>
/// </summary>
internal sealed unsafe class Bc7Encoder : IDisposable
{
    private const int Interface = 1;

    /// <summary>Encoder and profile names, as the backup log has them.</summary>
    public const string Name = "bc7e";
    public static readonly string[] Levels = ["ultrafast", "veryfast", "fast", "basic", "slow", "veryslow", "slowest"];
    public const int DefaultLevel = 4;

    private readonly nint library;
    private readonly delegate* unmanaged[Cdecl]<byte*, int, int, int, int, int, int, int, byte*, ulong*, int> encodeBlocks;
    private readonly delegate* unmanaged[Cdecl]<byte*, int, int, byte*, void> halve;

    private readonly Thread[] threads;
    private readonly SemaphoreSlim begin = new(0);
    private readonly SemaphoreSlim finished = new(0);
    private volatile bool closing;

    // The image the threads are working on.
    private byte* source, target;
    private int width, height, level, blocks, chunk, next;
    private bool opaque, perceptual, measure, failed;
    private ulong rgbError, alphaError;
    private CancellationToken cancel;

    public Bc7Encoder(string path, int threadCount)
    {
        library = NativeLibrary.Load(path);
        try
        {
            var version = ((delegate* unmanaged[Cdecl]<int>)NativeLibrary.GetExport(library, "ffxiv_bc7_interface"))();
            if (version != Interface) throw new InvalidOperationException($"{Path.GetFileName(path)} has interface {version}, not {Interface}");
            encodeBlocks = (delegate* unmanaged[Cdecl]<byte*, int, int, int, int, int, int, int, byte*, ulong*, int>)NativeLibrary.GetExport(library, "ffxiv_bc7_blocks");
            halve = (delegate* unmanaged[Cdecl]<byte*, int, int, byte*, void>)NativeLibrary.GetExport(library, "ffxiv_bc7_halve");
            ((delegate* unmanaged[Cdecl]<void>)NativeLibrary.GetExport(library, "ffxiv_bc7_start"))();
        }
        catch
        {
            NativeLibrary.Free(library);
            throw;
        }

        threads = new Thread[Math.Max(1, threadCount)];
        for (var i = 0; i < threads.Length; i++)
        {
            threads[i] = new Thread(Loop) { IsBackground = true, Name = "SyncStat BC7", Priority = ThreadPriority.BelowNormal };
            threads[i].Start();
        }
    }

    /// <summary>Squared error of an encoded image, over every pixel of every block.</summary>
    public readonly record struct Error(ulong Rgb, ulong Alpha, long Pixels)
    {
        /// <summary>Quality in dB; 99 means no error at all.</summary>
        public double RgbPsnr => Psnr(Rgb, Pixels * 3);
        public double AlphaPsnr => Psnr(Alpha, Pixels);

        private static double Psnr(ulong sum, long count)
            => sum == 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 / ((double)sum / count));
    }

    /// <summary>Bytes of a BC7 image.</summary>
    public static long Size(int width, int height) => (long)((width + 3) / 4) * ((height + 3) / 4) * 16;

    /// <summary>
    /// Encodes one B8G8R8A8 image. <paramref name="error"/> is only filled in when
    /// <paramref name="measure"/> is set; the result is false if the encoded image could not be
    /// decoded again to measure it. Ends early, with an exception, when cancelled.
    /// </summary>
    public bool Encode(ReadOnlySpan<byte> bgra, int width, int height, bool opaque, int level, bool perceptual, Span<byte> output,
                       bool measure, out Error error, CancellationToken cancel)
    {
        // The library trusts its arguments; this is the only way in.
        if (width <= 0 || height <= 0 || bgra.Length != (long)width * height * 4 || output.Length != Size(width, height))
            throw new ArgumentException("The image and its buffers do not match.");
        cancel.ThrowIfCancellationRequested();
        fixed (byte* from = bgra)
        fixed (byte* to = output)
        {
            source = from;
            target = to;
            (this.width, this.height) = (width, height);
            (this.opaque, this.level, this.perceptual, this.measure) = (opaque, level, perceptual, measure);
            blocks = (width + 3) / 4 * ((height + 3) / 4);
            // Small enough that a stop is quick, and that a thread the game pushed aside does not hold up the rest.
            chunk = Math.Clamp(blocks / (threads.Length * 8), 64, 2048);
            (next, failed, rgbError, alphaError) = (0, false, 0, 0);
            this.cancel = cancel;
            begin.Release(threads.Length);
            for (var i = 0; i < threads.Length; i++) finished.Wait(CancellationToken.None);
            source = target = null;
        }
        cancel.ThrowIfCancellationRequested();
        error = new Error(rgbError, alphaError, blocks * 16L);
        return !failed;
    }

    private void Loop()
    {
        var error = stackalloc ulong[2];
        while (true)
        {
            begin.Wait();
            if (closing) return;
            error[0] = error[1] = 0;
            var ok = true;
            while (!cancel.IsCancellationRequested)
            {
                var first = Interlocked.Add(ref next, chunk) - chunk;
                if (first >= blocks) break;
                ok &= encodeBlocks(source, width, height, opaque ? 1 : 0, level, perceptual ? 1 : 0,
                                   first, Math.Min(chunk, blocks - first), target, measure ? error : null) != 0;
            }
            Interlocked.Add(ref rgbError, error[0]);
            Interlocked.Add(ref alphaError, error[1]);
            if (!ok) Volatile.Write(ref failed, true);
            finished.Release();
        }
    }

    /// <summary>Makes the next smaller mip level of a 4-channel image.</summary>
    public void Halve(ReadOnlySpan<byte> image, int width, int height, Span<byte> output)
    {
        if (width <= 0 || height <= 0 || image.Length != (long)width * height * 4
            || output.Length != (long)Math.Max(1, width / 2) * Math.Max(1, height / 2) * 4)
            throw new ArgumentException("The image and its buffers do not match.");
        fixed (byte* from = image)
        fixed (byte* to = output)
            halve(from, width, height, to);
    }

    public void Dispose()
    {
        closing = true;
        begin.Release(threads.Length);
        foreach (var thread in threads) thread.Join();
        begin.Dispose();
        finished.Dispose();
        NativeLibrary.Free(library);
    }
}

/// <summary>
/// Memory for texture data, outside the garbage collector's heap. Textures are tens of
/// megabytes each; as arrays they would set off collections that pause the whole game.
/// </summary>
internal sealed unsafe class NativeBuffer : IDisposable
{
    private byte* pointer;

    public NativeBuffer(long length)
    {
        if (length is < 0 or > int.MaxValue) throw new IOException($"{length} bytes is too large for a texture");
        Length = (int)length;
        pointer = (byte*)NativeMemory.Alloc((nuint)Math.Max(1, length));
    }

    ~NativeBuffer() => Free();

    public int Length { get; }

    public Span<byte> Span
    {
        get
        {
            ObjectDisposedException.ThrowIf(pointer == null, this);
            return new Span<byte>(pointer, Length);
        }
    }

    public void Dispose()
    {
        Free();
        GC.SuppressFinalize(this);
    }

    private void Free()
    {
        NativeMemory.Free(pointer);
        pointer = null;
    }
}
