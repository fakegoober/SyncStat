using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace SyncStat.Textures;

/// <summary>
/// Folder names the way the player knows them. On Linux the game runs in Wine, where /home/me is
/// called Z:\home\me. Both kinds are accepted there, and the Linux name is the one shown.
/// </summary>
internal static unsafe class HostPath
{
    private static readonly delegate* unmanaged[Cdecl]<char*, byte*> UnixName = FindUnixName();
    private static readonly ConcurrentDictionary<string, string?> Drives = new(StringComparer.OrdinalIgnoreCase);

    public static bool InWine { get; } = UnixName != null || Environment.GetEnvironmentVariable("WINEHOMEDIR") != null;

    /// <summary>
    /// The home folder outside Wine, as a Windows path; null on Windows. Wine keeps HOME back from
    /// Windows programs and tells them in a variable of its own, which newer versions have renamed.
    /// </summary>
    public static string? Home { get; } = FindHome();

    /// <summary>A typed or stored path as Windows calls it. Takes /home/me and ~/ in Wine.</summary>
    public static string ToWindows(string path)
    {
        path = path.Trim().Trim('"');
        if (!InWine) return path;
        if (Home != null && (path == "~" || path.StartsWith("~/", StringComparison.Ordinal)))
            return Path.Combine(Home, path[1..].TrimStart('/').Replace('/', '\\'));
        return path.StartsWith('/') ? "Z:" + path.Replace('/', '\\') : path;
    }

    /// <summary>
    /// A typed path made complete. A name without a drive or leading slash would end up in the
    /// game's own folder, so it is refused.
    /// </summary>
    public static string Full(string path)
    {
        var full = ToWindows(path);
        if (!Path.IsPathFullyQualified(full))
            throw new IOException($"Enter a full path, such as {(InWine ? "/home/me/Backups" : @"D:\Backups")}.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(full));
    }

    /// <summary>A Windows path as the player knows it: the Linux name in Wine, or else the path itself.</summary>
    public static string Show(string path)
    {
        if (!InWine || path.Length < 3 || path[1] != ':' || path[2] != '\\') return path;
        // Drive letters are links to folders. Where one leads does not change while the game runs.
        var drive = path[0] is 'Z' or 'z' ? "" : Drives.GetOrAdd(path[..3], Resolve);
        return drive == null ? path : path.Length == 3 && drive.Length > 0 ? drive : drive + "/" + path[3..].Replace('\\', '/');
    }

    /// <summary>
    /// The path, then ever shorter forms of it with the middle left out:
    /// /mnt/disk/backups/mods/originals, /mnt/disk/…/mods/originals, /mnt/…/originals, …/originals.
    /// </summary>
    public static IEnumerable<string> Shorter(string path)
    {
        yield return path;
        var mark = path.Contains('/') ? '/' : '\\';
        var parts = path.TrimEnd(mark).Split(mark);
        for (var keep = parts.Length - 1; keep > 1; keep--)
        {
            // The end says more than the start, so it gets the odd one.
            var (head, tail) = (keep / 2, keep - keep / 2);
            if (head == 1 && parts[0].Length == 0) continue; // only the leading slash
            yield return string.Join(mark, parts[..head]) + mark + "…" + mark + string.Join(mark, parts[^tail..]);
        }
        if (parts.Length > 1) yield return "…" + mark + parts[^1];
    }

    private static delegate* unmanaged[Cdecl]<char*, byte*> FindUnixName()
        => NativeLibrary.TryLoad("kernel32", out var kernel) && NativeLibrary.TryGetExport(kernel, "wine_get_unix_file_name", out var found)
            ? (delegate* unmanaged[Cdecl]<char*, byte*>)found
            : null;

    private static string? FindHome()
    {
        if (Environment.GetEnvironmentVariable("WINE_HOST_HOME") is { } host && host.StartsWith('/')) return "Z:" + host.Replace('/', '\\');
        if (Environment.GetEnvironmentVariable("WINEHOMEDIR") is not { } dir || !dir.StartsWith(@"\??\", StringComparison.Ordinal)) return null;
        dir = dir[4..];
        return dir.StartsWith(@"unix\", StringComparison.Ordinal) ? @"Z:\" + dir[5..] : dir;
    }

    /// <summary>The Linux folder a drive letter stands for, without a slash at the end; null if it is not known.</summary>
    private static string? Resolve(string drive)
    {
        if (UnixName == null) return null;
        byte* name;
        fixed (char* d = drive) name = UnixName(d);
        if (name == null) return null;
        var found = Marshal.PtrToStringUTF8((nint)name);
        HeapFree(GetProcessHeap(), 0, (nint)name);
        // Older versions name the link in the Wine folder instead of where it leads.
        return found == null || found.Contains("/dosdevices/", StringComparison.Ordinal) ? null : found.TrimEnd('/');
    }

    [DllImport("kernel32", ExactSpelling = true)]
    private static extern nint GetProcessHeap();

    [DllImport("kernel32", ExactSpelling = true)]
    private static extern int HeapFree(nint heap, uint flags, nint memory);
}
