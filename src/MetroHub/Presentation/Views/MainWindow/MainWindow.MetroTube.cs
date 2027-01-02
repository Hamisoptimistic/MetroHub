using System.Windows;
using MetroHub.Presentation.MetroTube;

namespace MetroHub;

public sealed partial class MainWindow
{
    private MetroTubeShellView? _metroTubeShell;
    private bool _isMetroTubeOpen;
    private bool _wallpaperHostWasVisible;
    private bool _mediaOverlayWasVisible;

    private void OnSidebarMetroTubeToggleRequested(object? sender, System.EventArgs e)
    {
        SetMetroTubeOpen(!_isMetroTubeOpen);
    }

    internal void SetMetroTubeOpen(bool open)
    {
        if (_isMetroTubeOpen == open) return;
        _isMetroTubeOpen = open;

        if (open)
        {
            if (AllAppsDrawer != null && AllAppsDrawer.IsOpen)
            {
                AllAppsDrawer.Close();
            }

            if (_metroTubeShell == null)
            {
                _metroTubeShell = new MetroTubeShellView();
                MetroTubeHost.Content = _metroTubeShell;
            }

            _wallpaperHostWasVisible = CustomWallpaperHost != null && CustomWallpaperHost.Visibility == Visibility.Visible;
            _mediaOverlayWasVisible = MediaControlOverlay != null && MediaControlOverlay.Visibility == Visibility.Visible;

            BackdropManager.PauseVideo(hideBackdropWindow: true);
            if (CustomWallpaperHost != null) CustomWallpaperHost.Visibility = Visibility.Collapsed;
            if (MediaControlOverlay != null) MediaControlOverlay.Visibility = Visibility.Collapsed;
            if (ContentScrollViewer != null) ContentScrollViewer.Visibility = Visibility.Collapsed;

            MetroTubeHost.Visibility = Visibility.Visible;
            SidebarRail?.SetMetroTubeActive(true);
        }
        else
        {
            MetroTubeHost.Visibility = Visibility.Collapsed;

            if (ContentScrollViewer != null) ContentScrollViewer.Visibility = Visibility.Visible;
            if (CustomWallpaperHost != null)
            {
                CustomWallpaperHost.Visibility = _wallpaperHostWasVisible ? Visibility.Visible : Visibility.Collapsed;
            }
            if (MediaControlOverlay != null)
            {
                MediaControlOverlay.Visibility = _mediaOverlayWasVisible ? Visibility.Visible : Visibility.Collapsed;
            }

            BackdropManager.ResumeVideo();
            SidebarRail?.SetMetroTubeActive(false);
        }
    }
}
