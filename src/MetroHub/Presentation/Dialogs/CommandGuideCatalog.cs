using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using MetroHub.Core.Models;
using MetroHub.Core.Search;
using Wpf.Ui.Controls;

namespace MetroHub.Presentation.Dialogs;

/// <summary>
/// Single clickable command, utility, tile, or bang entry in the Command Guide.
/// </summary>
public sealed record CommandGuideEntry(
    string Verb,
    string Prefix,
    string Arg,
    string InsertText,
    SymbolRegular Icon = SymbolRegular.Empty);

/// <summary>
/// Labeled section containing command entries.
/// </summary>
public sealed record CommandGuideSection(
    string Title,
    IReadOnlyList<CommandGuideEntry> Entries);

/// <summary>
/// Complete structured payload driving the Command Guide layout.
/// </summary>
public sealed record CommandGuideDocument(
    IReadOnlyList<CommandGuideSection> PrimarySections,
    IReadOnlyList<CommandGuideEntry> PowerTiles,
    IReadOnlyList<CommandGuideEntry> WebBangs);

/// <summary>
/// Builds the Command Guide document from live <see cref="SearchSettings"/> and <see cref="PureMemoryData"/>.
/// </summary>
public static class CommandGuideCatalog
{
    private static readonly FrozenDictionary<string, string> BangExamples =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["g"] = "fluent ui",
            ["yt"] = "lofi",
            ["gh"] = "metrohub",
            ["ddg"] = "privacy",
            ["w"] = "cosmos",
            ["r"] = "wpf",
            ["so"] = "binding",
            ["npm"] = "vite",
            ["nuget"] = "mvvm",
            ["crates"] = "tokio",
            ["maps"] = "tokyo",
            ["amz"] = "usb-c",
            ["ai"] = "explain"
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyList<CommandGuideEntry> DefaultPowerTiles =
    [
        new("Lock", string.Empty, string.Empty, "lock", SymbolRegular.LockClosed24),
        new("Sleep", string.Empty, string.Empty, "sleep", SymbolRegular.WeatherMoon24),
        new("Restart", string.Empty, string.Empty, "restart", SymbolRegular.ArrowCounterclockwise24),
        new("Shutdown", string.Empty, string.Empty, "shutdown", SymbolRegular.Power24),
        new("Sign out", string.Empty, string.Empty, "sign out", SymbolRegular.SignOut24),
        new("Empty Bin", string.Empty, string.Empty, "empty recycle bin", SymbolRegular.Delete24),
        new("Flush DNS", string.Empty, string.Empty, "flush dns", SymbolRegular.ArrowSync24),
        new("Copy IP", string.Empty, string.Empty, "copy ip", SymbolRegular.Wifi124),
        new("Hosts", string.Empty, string.Empty, "hosts", SymbolRegular.Document24),
        new("Hidden Files", string.Empty, string.Empty, "hidden files", SymbolRegular.EyeOff24),
        new("Explorer", string.Empty, string.Empty, "restart explorer", SymbolRegular.ArrowCounterclockwise24),
        new("Device Manager", string.Empty, string.Empty, "devmgmt.msc", SymbolRegular.Desktop24),
        new("Services", string.Empty, string.Empty, "services.msc", SymbolRegular.Settings24),
        new("Resource Monitor", string.Empty, string.Empty, "resmon", SymbolRegular.Desktop24),
        new("Registry Editor", string.Empty, string.Empty, "regedit", SymbolRegular.Settings24)
    ];

    public static CommandGuideDocument Build(SearchSettings? settings = null)
    {
        var s = settings ?? new SearchSettings();

        string term = SafePrefix(s.TerminalPrefix, ">");
        string set = SafePrefix(s.SettingsPrefix, "set ");
        string cp = SafePrefix(s.ControlPanelPrefix, "cp ");
        string kill = SafePrefix(s.ProcessKillerPrefix, "kill ");
        string win = SafePrefix(s.WindowWalkerPrefix, "win ");
        string vol = SafePrefix(s.VolumePrefix, "vol ");
        string audio = SafePrefix(s.AudioTrigger, "audio").Trim();
        string time = SafePrefix(s.WorldClockPrefix, "time ");
        string cb = SafePrefix(s.ClipboardPrefix, "cb ");
        string textCase = SafePrefix(s.TextTransformPrefix, "case ");

        var systemSection = new CommandGuideSection(
            "System & Commands",
            [
                PrefixEntry("Run command", term, "ping 1.1.1.1"),
                PrefixEntry("Windows setting", set, "bluetooth"),
                PrefixEntry("Control Panel", cp, "mouse"),
                PrefixEntry("Close app", kill, "notepad"),
                PrefixEntry("Switch window", win, "chrome"),
                PrefixEntry("Master volume", vol, "50"),
                new CommandGuideEntry("Audio output", audio, string.Empty, audio),
                PrefixEntry("World clock", time, "tokyo"),
                PrefixEntry("Clipboard", cb, "token")
            ]);

        var devSection = new CommandGuideSection(
            "Developer & Text",
            [
                PrefixEntry("Text case", textCase, "myVar"),
                new("Slugify text", "slug", " my post", "slug "),
                new("Char count", "len", " hello", "len "),
                new("New UUID", "guid", string.Empty, "guid"),
                new("Base64", "b64", " hello", "b64 "),
                new("URL escape", "url", " hello", "url "),
                new("Hash text", "sha256", " pass", "sha256 "),
                new("Unix epoch", "unix", string.Empty, "unix"),
                new("Color formats", "#0078D7", string.Empty, "#0078D7")
            ]);

        var mathSection = new CommandGuideSection(
            "Math, Units & Paths",
            [
                new("Calculator", "150 + 18%", string.Empty, "150 + 18%"),
                new("Number base", "255", " to hex", "255 to hex"),
                new("Convert units", "100 f", " to c", "100 f to c"),
                new("Currency", "10 usd", " to inr", "10 usd to inr"),
                new("System folders", "%appdata%", string.Empty, "%appdata%"),
                new("Direct URL", "localhost:3000", string.Empty, "localhost:3000"),
                new("Open path", @"C:\Windows", string.Empty, @"C:\Windows")
            ]);

        var webBangs = new List<CommandGuideEntry>(PureMemoryData.WebBangs.Length);
        foreach (var bang in PureMemoryData.WebBangs)
        {
            string configuredPrefix = bang.Prefix switch
            {
                "g" => SafePrefix(s.GoogleBang, "g "),
                "yt" => SafePrefix(s.YouTubeBang, "yt "),
                "gh" => SafePrefix(s.GitHubBang, "gh "),
                "ddg" => SafePrefix(s.DuckDuckGoBang, "ddg "),
                _ => bang.Prefix + " "
            };

            string sample = BangExamples.GetValueOrDefault(bang.Prefix, "query");
            webBangs.Add(PrefixEntry(bang.Name, configuredPrefix, sample, bang.Icon));
        }

        return new CommandGuideDocument(
            PrimarySections: [systemSection, devSection, mathSection],
            PowerTiles: DefaultPowerTiles,
            WebBangs: webBangs);
    }

    private static CommandGuideEntry PrefixEntry(
        string verb,
        string prefix,
        string sampleArg,
        SymbolRegular icon = SymbolRegular.Empty)
    {
        string trimmed = prefix.Trim();
        string arg = string.IsNullOrEmpty(sampleArg) ? string.Empty : " " + sampleArg;
        return new CommandGuideEntry(verb, trimmed, arg, EnsureTrailingSpace(prefix), icon);
    }

    private static string SafePrefix(string? configured, string fallback)
        => string.IsNullOrWhiteSpace(configured) ? fallback : configured;

    private static string EnsureTrailingSpace(string prefix)
        => prefix.EndsWith(' ') ? prefix : prefix + " ";
}
