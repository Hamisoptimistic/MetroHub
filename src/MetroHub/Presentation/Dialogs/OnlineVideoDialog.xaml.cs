using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using MetroHub.Core.Services;

namespace MetroHub.Presentation.Dialogs;

/// <summary>
/// Single-pane modal dialog for resolving, previewing, switching, and removing online video wallpapers.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "WPF Window lifecycle disposes the ViewModel via OnClosed.")]
public sealed partial class OnlineVideoDialog : MetroDialog
{
    private readonly OnlineVideoDialogViewModel _viewModel;

    protected override IInputElement? InitialFocusedElement => UrlInputBox;

    public OnlineVideoDialog()
        : this(new OnlineVideoDialogViewModel())
    {
    }

    internal OnlineVideoDialog(OnlineVideoDialogViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = _viewModel;
        InitializeComponent();
    }

    public static void Show(Window? owner)
    {
        var dlg = new OnlineVideoDialog
        {
            Owner = owner ?? Application.Current?.MainWindow
        };
        dlg.ShowDialog();
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.Dispose();
        base.OnClosed(e);
    }

    private void OnSearchClick(object sender, RoutedEventArgs e)
    {
        _viewModel.SearchAsync().FireAndForget("OnlineVideoDialog.SearchClick");
    }

    private void OnUrlInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _viewModel.SearchAsync().FireAndForget("OnlineVideoDialog.SearchEnter");
    }

    private void OnAddPreviewClick(object sender, RoutedEventArgs e)
    {
        _viewModel.AddPreview();
    }

    private void OnCancelPreviewClick(object sender, RoutedEventArgs e)
    {
        _viewModel.CancelPreviewOrResolve();
    }

    private void OnHistoryCardClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: OnlineVideoCardItem card })
        {
            _viewModel.SelectCard(card);
        }
    }

    private void OnRemoveCardClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: OnlineVideoCardItem card })
        {
            _viewModel.RemoveCard(card);
        }
    }

    private void OnPlayingIndicatorLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Border capsule || capsule.Child is not StackPanel panel)
        {
            return;
        }

        if (capsule.Tag is Storyboard existing)
        {
            existing.Stop(capsule);
            existing.Remove(capsule);
        }

        var storyboard = new Storyboard();
        int refreshRate = NativeMethods.GetScreenRefreshRate();
        Timeline.SetDesiredFrameRate(storyboard, refreshRate > 0 ? refreshRate : 60);

        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        ease.Freeze();

        for (int i = 0; i < panel.Children.Count; i++)
        {
            if (panel.Children[i] is not Path chevron)
            {
                continue;
            }

            chevron.RenderTransform = new TransformGroup
            {
                Children =
                {
                    new ScaleTransform(0.85, 0.85),
                    new TranslateTransform(-1.0, 0)
                }
            };

            TimeSpan begin = TimeSpan.FromMilliseconds(i * 240);
            AddChevronKeyFrames(storyboard, chevron, nameof(Opacity), 0.18, 1.0, begin, ease);
            AddChevronKeyFrames(storyboard, chevron, "(UIElement.RenderTransform).(TransformGroup.Children)[0].(ScaleTransform.ScaleX)", 0.85, 1.0, begin, ease);
            AddChevronKeyFrames(storyboard, chevron, "(UIElement.RenderTransform).(TransformGroup.Children)[0].(ScaleTransform.ScaleY)", 0.85, 1.0, begin, ease);
            AddChevronKeyFrames(storyboard, chevron, "(UIElement.RenderTransform).(TransformGroup.Children)[1].(TranslateTransform.X)", -1.0, 1.5, begin, ease);
        }

        capsule.Tag = storyboard;
        storyboard.Begin(capsule, isControllable: true);
    }

    private void OnPlayingIndicatorUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border capsule && capsule.Tag is Storyboard storyboard)
        {
            storyboard.Stop(capsule);
            storyboard.Remove(capsule);
            capsule.Tag = null;
        }
    }

    private static void AddChevronKeyFrames(
        Storyboard storyboard,
        DependencyObject target,
        string propertyPath,
        double rest,
        double peak,
        TimeSpan beginTime,
        IEasingFunction ease)
    {
        var anim = new DoubleAnimationUsingKeyFrames
        {
            BeginTime = beginTime,
            Duration = TimeSpan.FromMilliseconds(1733),
            RepeatBehavior = RepeatBehavior.Forever
        };
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(rest, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(peak, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(693)), ease));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(rest, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1733)), ease));

        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, new PropertyPath(propertyPath));
        storyboard.Children.Add(anim);
    }
}
