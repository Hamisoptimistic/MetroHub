using System;
using System.Globalization;
using System.Text;
using System.Threading;
using Serilog;
using Serilog.Core;

using MetroHub.Core.Services;

namespace MetroHub.Core.Media;

/// <summary>
/// Dedicated, size-capped Serilog sink for diagnosing local and online video wallpaper lifecycles.
/// Writes aligned, session-grouped entries to <c>logs/video_wallpaper.log</c> off the UI thread.
/// </summary>
internal static class VideoWallpaperLog
{
    private static readonly string ContinuationIndent = new(' ', 38);
    private static readonly Lock InitLock = new();
    private static Logger? _logger;
    private static int _nextId;

    public static string LogFilePath => AppPaths.ResolveLogFile("video_wallpaper.log");

    public static int NextId() => Interlocked.Increment(ref _nextId);

    public static void Section(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return;
        string header = $"{Environment.NewLine}── {DateTime.Now:yyyy-MM-dd HH:mm:ss} · {title} ─────────────────────────────";
        WriteRaw(header);
    }

    public static void Card(string title, params (string Label, string? Value)[] fields)
    {
        if (string.IsNullOrWhiteSpace(title)) return;
        var sb = new StringBuilder(256).AppendFormat(
            CultureInfo.InvariantCulture,
            "{0}── {1:yyyy-MM-dd HH:mm:ss} · {2} ─────────────────────────────",
            Environment.NewLine, DateTime.Now, title);
        foreach ((string label, string? value) in fields)
        {
            if (!string.IsNullOrWhiteSpace(label) && !string.IsNullOrWhiteSpace(value))
                sb.AppendLine().AppendFormat(CultureInfo.InvariantCulture, "  {0,-9} : {1}", label, value);
        }
        WriteRaw(sb.ToString());
    }

    public static string FormatSourceLabel(string? rawUrl)
    {
        if (!Uri.TryCreate(rawUrl?.Trim(), UriKind.Absolute, out Uri? uri)) return SummarizeUrl(rawUrl);
        if (uri.IsFile) return $"Local ({System.IO.Path.GetFileName(uri.LocalPath)})";

        string host = uri.Host.ToLowerInvariant();
        string lastSeg = uri.AbsolutePath.Trim('/') is { Length: > 0 } p ? p.Split('/')[^1] : string.Empty;
        if (IsHostMatch(host, "youtube.com") || host.Equals("youtu.be", StringComparison.Ordinal))
        {
            string? v = Array.Find(uri.Query.TrimStart('?').Split('&'), static q => q.StartsWith("v=", StringComparison.OrdinalIgnoreCase))?[2..];
            string id = !string.IsNullOrEmpty(v)
                ? Uri.UnescapeDataString(v)
                : (string.Equals(lastSeg, "watch", StringComparison.OrdinalIgnoreCase) ? string.Empty : lastSeg);
            return string.IsNullOrEmpty(id) ? "YouTube" : $"YouTube ({id})";
        }
        if (IsHostMatch(host, "bilibili.com") || host.Equals("b23.tv", StringComparison.Ordinal))
            return string.IsNullOrEmpty(lastSeg) ? "Bilibili" : $"Bilibili ({lastSeg})";
        if (IsHostMatch(host, "twitch.tv"))
            return string.IsNullOrEmpty(lastSeg) ? "Twitch" : $"Twitch ({lastSeg})";
        if (IsHostMatch(host, "kick.com"))
            return string.IsNullOrEmpty(lastSeg) ? "Kick" : $"Kick ({lastSeg})";
        if (IsHostMatch(host, "soundcloud.com"))
            return string.IsNullOrEmpty(lastSeg) ? "SoundCloud" : $"SoundCloud ({lastSeg})";
        return uri.Host;
    }

    private static bool IsHostMatch(string host, string domain) =>
        host.Equals(domain, StringComparison.Ordinal) ||
        host.EndsWith("." + domain, StringComparison.Ordinal);

    public static void Info(string stage, string action, string details, params string?[] extraLines) =>
        WriteEntry("INF", stage, action, details, ex: null, extraLines);

    public static void Warn(string stage, string action, string details, Exception? ex = null, params string?[] extraLines) =>
        WriteEntry("WRN", stage, action, details, ex, extraLines);

    public static void Error(Exception? ex, string context, string stage, string action, string details, params string?[] extraLines)
    {
        WriteEntry("ERR", stage, action, details, ex, extraLines);
        if (ex is not null)
        {
            Safe.Log(ex, context);
        }
    }

    public static string SummarizeUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return "(empty)";

        string trimmed = rawUrl.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
        {
            if (uri.IsFile) return uri.LocalPath;

            string path = uri.AbsolutePath;
            if (path.Length > 48)
            {
                path = $"{path[..18]}...{path[^16..]}";
            }

            string query = string.IsNullOrEmpty(uri.Query)
                ? string.Empty
                : (uri.Query.Length > 40 ? "?[query]" : uri.Query);

            return $"{uri.Scheme}://{uri.Authority}{path}{query}";
        }

        return trimmed.Length <= 120 ? trimmed : $"{trimmed[..120]}...[{trimmed.Length}ch]";
    }

    public static void Shutdown()
    {
        lock (InitLock)
        {
            Logger? existing = _logger;
            _logger = null;
            if (existing is null) return;
            try { existing.Dispose(); }
            catch { /* Shutdown must never throw. */ }
        }
    }

    private static void WriteEntry(string level, string stage, string action, string details, Exception? ex, string?[] extraLines)
    {
        var sb = new StringBuilder(128);
        sb.AppendFormat(CultureInfo.InvariantCulture, "{0:HH:mm:ss.fff} {1,-3}  {2,-10} {3,-8} {4}", DateTime.Now, level, stage, action, details);

        foreach (string? line in extraLines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            sb.AppendLine();
            sb.Append(ContinuationIndent).Append(line);
        }

        string formatted = sb.ToString();
        try
        {
            Logger? logger = GetOrCreateLogger();
            if (logger is null) return;
            switch (level)
            {
                case "ERR": logger.Error(ex, "{Entry}", formatted); break;
                case "WRN": logger.Warning(ex, "{Entry}", formatted); break;
                default: logger.Information("{Entry}", formatted); break;
            }
        }
        catch { /* Logging must never fault callers. */ }
    }

    private static void WriteRaw(string line)
    {
        try { GetOrCreateLogger()?.Information("{Entry}", line); }
        catch { /* Logging must never fault callers. */ }
    }

    private static Logger? GetOrCreateLogger()
    {
        Logger? existing = Volatile.Read(ref _logger);
        if (existing is not null) return existing;

        lock (InitLock)
        {
            if (_logger is not null) return _logger;
            try
            {
                string path = LogFilePath;
                AppPaths.EnsureDirectory(path);
                _logger = new LoggerConfiguration()
                    .MinimumLevel.Information()
                    .WriteTo.File(
                        path: path,
                        fileSizeLimitBytes: 2 * 1024 * 1024,
                        rollOnFileSizeLimit: true,
                        retainedFileCountLimit: 2,
                        buffered: true,
                        flushToDiskInterval: TimeSpan.FromSeconds(1),
                        outputTemplate: "{Message:lj}{NewLine}{Exception}",
                        formatProvider: CultureInfo.InvariantCulture)
                    .CreateLogger();
                return _logger;
            }
            catch
            {
                return null;
            }
        }
    }
}
