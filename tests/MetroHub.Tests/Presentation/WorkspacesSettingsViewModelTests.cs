using MetroHub.Core.Services;
using MetroHub.Presentation.Views.Settings.ViewModels;
using Xunit;

namespace MetroHub.Tests;

public class WorkspacesSettingsViewModelTests
{
    [Fact]
    public void WorkspacesSettingsViewModel_InitializesAndUpdatesShowTopWorkspaceIndicator()
    {
        var vm = new WorkspacesSettingsViewModel();
        bool initial = SettingsService.Instance.Current.ShowTopWorkspaceIndicator;
        Assert.Equal(initial, vm.ShowTopWorkspaceIndicator);

        try
        {
            vm.ShowTopWorkspaceIndicator = !initial;
            Assert.Equal(!initial, SettingsService.Instance.Current.ShowTopWorkspaceIndicator);
        }
        finally
        {
            vm.ShowTopWorkspaceIndicator = initial;
        }
    }
}
