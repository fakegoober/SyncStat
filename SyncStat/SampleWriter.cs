using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SyncStat;

/// <summary>
/// Appends JSON lines to samples/YYYY-MM-DD.jsonl (local date) on a background task so the
/// framework thread never touches the disk. Files are opened shared, so they can be read
/// while the game runs.
/// </summary>
public sealed class SampleWriter : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private readonly Channel<string> queue = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource cts = new();
    private readonly Task pump;

    public string Directory { get; }
    public long LinesWritten => Interlocked.Read(ref linesWritten);
    public string? LastError { get; private set; }

    private long linesWritten;

    public SampleWriter(string directory)
    {
        Directory = directory;
        System.IO.Directory.CreateDirectory(directory);
        pump = Task.Run(PumpAsync);
    }

    public void Write(object record) => queue.Writer.TryWrite(JsonSerializer.Serialize(record, Json));

    private async Task PumpAsync()
    {
        StreamWriter? sw = null;
        string? openPath = null;
        try
        {
            while (await queue.Reader.WaitToReadAsync(cts.Token).ConfigureAwait(false))
            {
                try
                {
                    var path = Path.Combine(Directory, $"{DateTime.Now:yyyy-MM-dd}.jsonl");
                    if (path != openPath)
                    {
                        sw?.Dispose();
                        var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                        sw = new StreamWriter(fs, new UTF8Encoding(false));
                        openPath = path;
                    }
                    while (queue.Reader.TryRead(out var line))
                    {
                        sw!.Write(line);
                        sw.Write('\n');
                        Interlocked.Increment(ref linesWritten);
                    }
                    sw!.Flush();
                    LastError = null;
                }
                catch (IOException ex)
                {
                    LastError = ex.Message;
                    sw?.Dispose();
                    sw = null;
                    openPath = null;
                    await Task.Delay(1000, cts.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            // Drain what is left on shutdown.
            try
            {
                if (sw != null)
                {
                    while (queue.Reader.TryRead(out var line)) { sw.Write(line); sw.Write('\n'); }
                    sw.Flush();
                }
            }
            catch (IOException) { }
            sw?.Dispose();
        }
    }

    public void Dispose()
    {
        queue.Writer.TryComplete();
        try { pump.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        cts.Cancel();
        cts.Dispose();
    }
}
