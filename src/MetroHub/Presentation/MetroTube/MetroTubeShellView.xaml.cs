using System.Windows.Automation.Peers;
using System.Windows.Controls;
using MetroHub.Presentation.MetroTube.Views;

namespace MetroHub.Presentation.MetroTube;

/// <summary>
/// Standalone pitch-black MetroTube shell hosting replaceable TopNav, MainContent, and BottomBar slots.
/// </summary>
public sealed partial class MetroTubeShellView : UserControl
{
    public MetroTubeShellView()
    {
        InitializeComponent();
        MainContentSlot.Content = new MetroTubeHomeView();
    }

    public void SetTopNav(object? content) => TopNavSlot.Content = content;
    public void SetMainContent(object? content) => MainContentSlot.Content = content;
    public void SetBottomBar(object? content) => BottomBarSlot.Content = content;

    protected override AutomationPeer? OnCreateAutomationPeer() => null;
}
