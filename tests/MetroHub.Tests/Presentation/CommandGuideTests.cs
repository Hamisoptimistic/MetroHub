using System.Linq;
using MetroHub.Core.Models;
using MetroHub.Core.Search;
using MetroHub.Presentation.Dialogs;
using Xunit;

namespace MetroHub.Tests;

public sealed class CommandGuideTests
{
    [Fact]
    public void Build_WithCustomSearchSettings_ReflectsConfiguredPrefixesAndWebBangs()
    {
        var settings = new SearchSettings
        {
            TerminalPrefix = "$",
            SettingsPrefix = "cfg ",
            AudioTrigger = "sound",
            TextTransformPrefix = "txt ",
            GoogleBang = "gg ",
            YouTubeBang = "tube ",
            GitHubBang = "git ",
            DuckDuckGoBang = "duck "
        };

        CommandGuideDocument doc = CommandGuideCatalog.Build(settings);

        var systemEntries = doc.PrimarySections.First(s => s.Title == "System & Commands").Entries;
        Assert.Contains(systemEntries, e => e.Verb == "Run command" && e.Prefix == "$" && e.Arg == " ping 1.1.1.1" && e.InsertText == "$ ");
        Assert.Contains(systemEntries, e => e.Verb == "Windows setting" && e.Prefix == "cfg" && e.Arg == " bluetooth" && e.InsertText == "cfg ");
        Assert.Contains(systemEntries, e => e.Verb == "Audio output" && e.Prefix == "sound" && e.Arg == string.Empty && e.InsertText == "sound");

        var devEntries = doc.PrimarySections.First(s => s.Title == "Developer & Text").Entries;
        Assert.Contains(devEntries, e => e.Verb == "Text case" && e.Prefix == "txt" && e.Arg == " myVar" && e.InsertText == "txt ");
        Assert.Contains(devEntries, e => e.Verb == "New UUID" && e.Prefix == "guid" && e.Arg == string.Empty && e.InsertText == "guid");

        var mathEntries = doc.PrimarySections.First(s => s.Title == "Math, Units & Paths").Entries;
        Assert.Contains(mathEntries, e => e.Verb == "Number base" && e.Prefix == "255" && e.Arg == " to hex" && e.InsertText == "255 to hex");

        Assert.Contains(doc.PowerTiles, t => t.Verb == "Lock" && t.Prefix == string.Empty && t.Arg == string.Empty && t.InsertText == "lock");
        Assert.Contains(doc.PowerTiles, t => t.Verb == "Registry Editor" && t.Prefix == string.Empty && t.Arg == string.Empty && t.InsertText == "regedit");

        Assert.Contains(doc.WebBangs, b => b.Verb == "Google" && b.Prefix == "gg" && b.Arg == " fluent ui" && b.InsertText == "gg ");
        Assert.Contains(doc.WebBangs, b => b.Verb == "YouTube" && b.Prefix == "tube" && b.Arg == " lofi" && b.InsertText == "tube ");
        Assert.Contains(doc.WebBangs, b => b.Verb == "GitHub" && b.Prefix == "git" && b.Arg == " metrohub" && b.InsertText == "git ");
        Assert.Contains(doc.WebBangs, b => b.Verb == "DuckDuckGo" && b.Prefix == "duck" && b.Arg == " privacy" && b.InsertText == "duck ");

        foreach (var bang in PureMemoryData.WebBangs)
        {
            string expectedPrefix = bang.Prefix switch
            {
                "g" => "gg",
                "yt" => "tube",
                "gh" => "git",
                "ddg" => "duck",
                _ => bang.Prefix
            };
            Assert.Contains(doc.WebBangs, b => b.Verb == bang.Name && b.Prefix == expectedPrefix);
        }
    }

    [Fact]
    public void CommandGuideWindow_InstantiatesAndDismissesOnSta()
    {
        WpfTestHost.RunSta(() =>
        {
            var window = new CommandGuideWindow(new SearchSettings { TerminalPrefix = "$" });
            Assert.IsType<CommandGuideDocument>(window.DataContext);
            Assert.Null(window.SelectedInsertText);
            window.Dismiss();
        });
    }
}
