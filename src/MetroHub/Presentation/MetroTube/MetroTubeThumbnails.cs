using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using MetroHub.Core.Media;
using MetroHub.Core.Services;

namespace MetroHub.Presentation.MetroTube;

/// <summary>
/// Single bounded-concurrency thumbnail loader shared by Search, Collection, and Library views.
/// </summary>
internal static class MetroTubeThumbnails
{
    private const int MaxConcurrency = 4;

    public static async Task LoadAsync<T>(
        IReadOnlyList<T> items,
        Func<T, string?> getUrl,
        Action<T, BitmapImage> setBitmap,
        CancellationToken ct)
    {
        if (items.Count == 0 || ct.IsCancellationRequested) return;

        var options = new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrency, CancellationToken = ct };
        try
        {
            await Parallel.ForEachAsync(items, options, async (item, token) =>
            {
                string? url = getUrl(item);
                if (string.IsNullOrWhiteSpace(url)) return;

                try
                {
                    BitmapImage? bmp = await OnlineVideoThumbnailCache.GetInMemoryAsync(url, token).ConfigureAwait(false);
                    var dispatcher = Application.Current?.Dispatcher;
                    if (bmp is null || dispatcher is null || token.IsCancellationRequested) return;

                    await dispatcher.InvokeAsync(() =>
                    {
                        if (!token.IsCancellationRequested) setBitmap(item, bmp);
                    });
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Safe.Ignore(ex, "MetroTubeThumbnails.Load");
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }
}
