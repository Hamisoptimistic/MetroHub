using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MetroHub.Core.Services;
using MetroHub.Presentation.Views.Settings.ViewModels;
using Microsoft.Win32;

namespace MetroHub.Presentation.Views.Settings.Pages;

/// <summary>
/// Interaction logic for PersonalizePage.xaml.
/// Represents Pillar 2: Personalize settings.
/// </summary>
public sealed partial class PersonalizePage : UserControl
{
    public PersonalizePage()
    {
        InitializeComponent();
        Unloaded += OnUnloaded;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is PersonalizeSettingsViewModel vm)
        {
            vm.CancelPendingOnlineVideoResolve();
        }
    }

    private void OnBrowseWallpaperClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PersonalizeSettingsViewModel vm) return;

        var dialog = new OpenFileDialog
        {
            Title = "Select Custom Picture or Video",
            Filter = "Media Files (*.jpg;*.jpeg;*.png;*.bmp;*.webp;*.mp4;*.webm;*.mkv;*.mov)|*.jpg;*.jpeg;*.png;*.bmp;*.webp;*.mp4;*.webm;*.mkv;*.mov|All Files (*.*)|*.*"
        };

        var owner = Window.GetWindow(this);
        bool? picked = owner != null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        if (picked == true)
        {
            vm.SetCustomWallpaperPath(dialog.FileName);
        }
    }

    private void OnBrowseSlideshowFolderClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PersonalizeSettingsViewModel vm) return;

        var dialog = new OpenFolderDialog
        {
            Title = "Select Picture Folder for Slideshow",
            InitialDirectory = !string.IsNullOrWhiteSpace(vm.SlideshowFolderPath) && Directory.Exists(vm.SlideshowFolderPath)
                ? vm.SlideshowFolderPath
                : null
        };

        var owner = Window.GetWindow(this);
        bool? picked = owner != null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        if (picked == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            vm.SetSlideshowFolderPath(dialog.FolderName);
        }
    }

    private void OnNextSlideshowClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PersonalizeSettingsViewModel vm) return;
        vm.NextSlideshowWallpaper();
    }

    private async void OnOnlineVideoInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not PersonalizeSettingsViewModel vm) return;
        e.Handled = true;
        await RunOnlineVideoSearchAsync(vm);
    }

    private async void OnSearchOnlineVideoClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PersonalizeSettingsViewModel vm) return;
        await RunOnlineVideoSearchAsync(vm);
    }

    private void OnHistoryRowClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not PersonalizeSettingsViewModel vm) return;
        if (sender is FrameworkElement { DataContext: OnlineVideoHistoryRow row })
        {
            vm.SelectHistoryItem(row);
        }
    }

    private void OnRemoveHistoryItemClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (DataContext is not PersonalizeSettingsViewModel vm) return;
        if (sender is FrameworkElement { DataContext: OnlineVideoHistoryRow row })
        {
            vm.RemoveHistoryItem(row);
        }
    }

    private static async Task RunOnlineVideoSearchAsync(PersonalizeSettingsViewModel vm)
    {
        try
        {
            await vm.SearchOnlineVideoAsync();
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "PersonalizePage.SearchOnlineVideo");
        }
    }
}
