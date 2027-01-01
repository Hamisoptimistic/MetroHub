using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using MetroHub.Presentation.Dialogs;
using MetroHub.Presentation.Views.Settings.ViewModels;
using Microsoft.Win32;

namespace MetroHub.Presentation.Views.Settings.Pages;

/// <summary>
/// Interaction logic for PersonalizePage.xaml.
/// Represents Pillar 2: Personalize settings.
/// </summary>
public sealed partial class PersonalizePage : UserControl
{
    private PersonalizeSettingsViewModel? _subscribedVm;

    public PersonalizePage()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_subscribedVm is not null)
        {
            _subscribedVm.OnlineVideoPickerRequested -= OnOnlineVideoPickerRequested;
        }

        _subscribedVm = e.NewValue as PersonalizeSettingsViewModel;
        if (_subscribedVm is not null)
        {
            _subscribedVm.OnlineVideoPickerRequested += OnOnlineVideoPickerRequested;
        }
    }

    private void OnOnlineVideoPickerRequested()
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (_subscribedVm is not { } vm || !IsLoaded) return;
            OnlineVideoDialog.Show(Window.GetWindow(this));
            vm.RefreshOnlineVideoSummary();
            vm.SyncBackdropModeFromSettings();
        });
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

    private void OnManageOnlineVideoClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PersonalizeSettingsViewModel vm) return;

        OnlineVideoDialog.Show(Window.GetWindow(this));
        vm.RefreshOnlineVideoSummary();
    }

    private void OnEnableWebmClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PersonalizeSettingsViewModel vm) return;
        vm.EnableWebmPlayback();
    }
}
