using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using MetroHub.Core.Services;

using MetroHub.Core.Media;
using MetroHub.Presentation.Controllers;

namespace MetroHub.Presentation.Media;

/// <summary>
/// Evicts WinINet streaming cache entries (<c>mms://</c> / <c>videoplayback</c>) and orphaned
/// <c>videoplayback*.dat</c> files in <c>INetCache\IE</c>, retrying after Media Foundation closes handles.
/// </summary>
internal static class WinInetVideoCacheCleaner
{
    private static readonly DateTime s_processStartUtc = DateTime.UtcNow;
    private static readonly Dictionary<string, int> s_activeUrls = new(StringComparer.OrdinalIgnoreCase);
    private static int s_startupSweepScheduled;

    [StructLayout(LayoutKind.Sequential)]
    private struct CacheEntryInfo
    {
        public uint dwStructSize;
        public IntPtr lpszSourceUrlName, lpszLocalFileName;
        public uint CacheEntryType, dwUseCount, dwHitRate, dwSizeLow, dwSizeHigh;
        public long LastModifiedTime, ExpireTime, LastAccessTime, LastSyncTime;
        public IntPtr lpHeaderInfo;
        public uint dwHeaderInfoSize;
        public IntPtr lpszFileExtension;
        public uint dwExemptDelta;
    }

    [DllImport("wininet.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteUrlCacheEntryW(string lpszUrlName);

    [DllImport("wininet.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr FindFirstUrlCacheEntryW(string? pattern, IntPtr buffer, ref uint size);

    [DllImport("wininet.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextUrlCacheEntryW(IntPtr handle, IntPtr buffer, ref uint size);

    [DllImport("wininet.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindCloseUrlCache(IntPtr handle);

    internal static string? TryBuildWinInetMmsUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) &&
        !uri.IsLoopback &&
        (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
         uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) &&
        !uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
            ? $"mms://{uri.Host}:{uri.Port}{uri.PathAndQuery}"
            : null;

    internal static bool IsStreamingVideoCacheUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) &&
        (url.StartsWith("mms://", StringComparison.OrdinalIgnoreCase) ||
         (url.Contains("googlevideo.com", StringComparison.OrdinalIgnoreCase) &&
          url.Contains("/videoplayback", StringComparison.OrdinalIgnoreCase)));

    internal static bool AreSameStreamingVideo(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, TryBuildWinInetMmsUrl(b), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(TryBuildWinInetMmsUrl(a), b, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!IsStreamingVideoCacheUrl(a) || !IsStreamingVideoCacheUrl(b) ||
            !Uri.TryCreate(a, UriKind.Absolute, out Uri? ua) || !Uri.TryCreate(b, UriKind.Absolute, out Uri? ub))
            return false;

        if (string.Equals(ua.PathAndQuery, ub.PathAndQuery, StringComparison.OrdinalIgnoreCase)) return true;

        var qa = HttpUtility.ParseQueryString(ua.Query);
        var qb = HttpUtility.ParseQueryString(ub.Query);
        return !string.IsNullOrEmpty(qa["id"]) && qa["id"] == qb["id"] &&
               !string.IsNullOrEmpty(qa["ei"]) && qa["ei"] == qb["ei"] && qa["itag"] == qb["itag"];
    }

    internal static void ScheduleStartupSweep()
    {
        if (AppPaths.IsTestProcess || Interlocked.Exchange(ref s_startupSweepScheduled, 1) != 0) return;
        Task.Run(() => Safe.TryIgnore(RunStartupSweep, "WinInetVideoCacheCleaner.StartupSweep"))
            .FireAndForget("WinInetVideoCacheCleaner.StartupSweep");
    }

    internal static void Acquire(string? url)
    {
        if (AppPaths.IsTestProcess || TryBuildWinInetMmsUrl(url) is null) return;
        lock (s_activeUrls) s_activeUrls[url!] = s_activeUrls.GetValueOrDefault(url!) + 1;
    }

    internal static void ReleaseAndEvict(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || TryBuildWinInetMmsUrl(url) is null) return;
        if (!AppPaths.IsTestProcess)
        {
            lock (s_activeUrls)
            {
                if (s_activeUrls.TryGetValue(url, out int n) && n > 1) { s_activeUrls[url] = n - 1; return; }
                s_activeUrls.Remove(url);
            }
            if (IsActive(url)) return;
        }
        EvictUrl(url);
    }

    internal static void EvictUrl(string? url)
    {
        if (AppPaths.IsTestProcess || TryBuildWinInetMmsUrl(url) is not string mmsUrl) return;
        Safe.TryIgnore(() => { if (!DeleteUrlCacheEntryW(mmsUrl)) _ = DeleteUrlCacheEntryW(url!); }, "WinInetVideoCacheCleaner.Evict");

        Task.Run(async () =>
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool remaining = DeleteMatchingEntries(url!, paths);
            int[] delays = [400, 1500];
            foreach (int delay in delays)
            {
                await Task.Delay(delay).ConfigureAwait(false);
                if (IsActive(url!)) return;
                remaining = DeleteMatchingEntries(url!, paths);
                HashSet<string> live = GetReferencedPaths();
                paths.RemoveWhere(p => !live.Contains(p) && TryDeleteFile(p));
                if (!remaining && paths.Count == 0) return;
            }
        }).FireAndForget("WinInetVideoCacheCleaner.DelayedEvict");
    }

    internal static (int DeletedCount, long DeletedBytes) DeleteOrphanedVideoFiles(
        string rootDir, IReadOnlySet<string> referencedPaths, DateTime cutoffUtc)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir)) return (0, 0);
        int count = 0; long bytes = 0;
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (string path in Directory.EnumerateFiles(rootDir, "videoplayback*.dat", opts))
        {
            try
            {
                string full = Path.GetFullPath(path);
                if (referencedPaths.Contains(full)) continue;
                var info = new FileInfo(full);
                if (!info.Exists || info.LastWriteTimeUtc >= cutoffUtc) continue;
                long len = info.Length;
                info.Delete();
                count++; bytes += len;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return (count, bytes);
    }

    private static void RunStartupSweep()
    {
        int evicted = 0;
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ForEachEntry((url, file, accessUtc) =>
        {
            if (!IsStreamingVideoCacheUrl(url) || accessUtc >= s_processStartUtc || IsActive(url)) return;
            if (!string.IsNullOrWhiteSpace(file)) candidates.Add(Path.GetFullPath(file));
            if (DeleteUrlCacheEntryW(url)) evicted++;
        });

        HashSet<string> live = GetReferencedPaths();
        foreach (string f in candidates) if (!live.Contains(f)) TryDeleteFile(f);
        string ieDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "INetCache", "IE");
        (int orphans, long bytes) = DeleteOrphanedVideoFiles(ieDir, live, s_processStartUtc);
        if (evicted > 0 || orphans > 0)
            VideoWallpaperLog.Info("Cache", "Sweep", $"evicted={evicted}  orphans={orphans}  freedMB={bytes / (1024.0 * 1024.0):0.1}");
    }

    private static bool DeleteMatchingEntries(string targetUrl, HashSet<string> paths)
    {
        bool remaining = false;
        ForEachEntry((url, file, _) =>
        {
            if (!AreSameStreamingVideo(url, targetUrl)) return;
            if (!string.IsNullOrWhiteSpace(file)) paths.Add(Path.GetFullPath(file));
            if (!DeleteUrlCacheEntryW(url)) remaining = true;
        });
        return remaining;
    }

    private static HashSet<string> GetReferencedPaths()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ForEachEntry((_, file, _) => { if (!string.IsNullOrWhiteSpace(file)) Safe.TryIgnore(() => paths.Add(Path.GetFullPath(file)), "WinInetVideoCacheCleaner.Path"); });
        return paths;
    }

    private static void ForEachEntry(Action<string, string?, DateTime> visitor)
    {
        uint size = 16384;
        IntPtr buf = Marshal.AllocHGlobal((int)size), handle = IntPtr.Zero;
        try
        {
            handle = FindFirstUrlCacheEntryW(null, buf, ref size);
            if (handle == IntPtr.Zero && Marshal.GetLastWin32Error() == 122 && size <= 1048576)
            {
                Marshal.FreeHGlobal(buf); buf = Marshal.AllocHGlobal((int)size);
                handle = FindFirstUrlCacheEntryW(null, buf, ref size);
            }
            for (bool ok = handle != IntPtr.Zero; ok;)
            {
                var info = Marshal.PtrToStructure<CacheEntryInfo>(buf);
                string? url = Marshal.PtrToStringUni(info.lpszSourceUrlName);
                long ft = info.LastAccessTime > 0 ? info.LastAccessTime : info.LastModifiedTime;
                DateTime utc = ft > 0 ? SafeFromFileTime(ft) : DateTime.MinValue;
                if (!string.IsNullOrWhiteSpace(url)) visitor(url, Marshal.PtrToStringUni(info.lpszLocalFileName), utc);

                uint next = size;
                if (!(ok = FindNextUrlCacheEntryW(handle, buf, ref next)) && Marshal.GetLastWin32Error() == 122 && next <= 1048576)
                {
                    Marshal.FreeHGlobal(buf); size = next; buf = Marshal.AllocHGlobal((int)size);
                    ok = FindNextUrlCacheEntryW(handle, buf, ref next);
                }
            }
        }
        catch (Exception ex) { Safe.Ignore(ex, "WinInetVideoCacheCleaner.Enumerate"); }
        finally { if (handle != IntPtr.Zero) FindCloseUrlCache(handle); Marshal.FreeHGlobal(buf); }
    }

    private static DateTime SafeFromFileTime(long ft) { try { return DateTime.FromFileTimeUtc(ft); } catch { return DateTime.MinValue; } }
    private static bool TryDeleteFile(string path) { try { if (File.Exists(path)) File.Delete(path); return true; } catch { return false; } }
    private static bool IsActive(string url) { lock (s_activeUrls) { foreach (var k in s_activeUrls.Keys) if (AreSameStreamingVideo(url, k)) return true; } return false; }
}
