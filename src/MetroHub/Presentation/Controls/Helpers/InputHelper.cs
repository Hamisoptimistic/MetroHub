namespace MetroHub.Presentation.Controls;

using System.Windows;
using Wpf.Ui.Controls;

/// <summary>
/// Provides attached properties for standardizing MetroHub inputs (icons, layout helpers).
/// </summary>
public static class InputHelper
{
    public static readonly DependencyProperty IconProperty =
        DependencyProperty.RegisterAttached(
            "Icon",
            typeof(SymbolRegular?),
            typeof(InputHelper),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnIconChanged));

    public static readonly DependencyProperty HasIconProperty =
        DependencyProperty.RegisterAttached(
            "HasIcon",
            typeof(bool),
            typeof(InputHelper),
            new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty PlaceholderProperty =
        DependencyProperty.RegisterAttached(
            "Placeholder",
            typeof(string),
            typeof(InputHelper),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnPlaceholderChanged));

    public static readonly DependencyProperty HasPlaceholderProperty =
        DependencyProperty.RegisterAttached(
            "HasPlaceholder",
            typeof(bool),
            typeof(InputHelper),
            new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty IsBorderlessProperty =
        DependencyProperty.RegisterAttached(
            "IsBorderless",
            typeof(bool),
            typeof(InputHelper),
            new FrameworkPropertyMetadata(false));

    public static SymbolRegular? GetIcon(DependencyObject obj) =>
        (SymbolRegular?)obj.GetValue(IconProperty);

    public static void SetIcon(DependencyObject obj, SymbolRegular? value) =>
        obj.SetValue(IconProperty, value);

    public static bool GetHasIcon(DependencyObject obj) =>
        (bool)obj.GetValue(HasIconProperty);

    public static void SetHasIcon(DependencyObject obj, bool value) =>
        obj.SetValue(HasIconProperty, value);

    public static string? GetPlaceholder(DependencyObject obj) =>
        (string?)obj.GetValue(PlaceholderProperty);

    public static void SetPlaceholder(DependencyObject obj, string? value) =>
        obj.SetValue(PlaceholderProperty, value);

    public static bool GetHasPlaceholder(DependencyObject obj) =>
        (bool)obj.GetValue(HasPlaceholderProperty);

    public static void SetHasPlaceholder(DependencyObject obj, bool value) =>
        obj.SetValue(HasPlaceholderProperty, value);

    public static bool GetIsBorderless(DependencyObject obj) =>
        (bool)obj.GetValue(IsBorderlessProperty);

    public static void SetIsBorderless(DependencyObject obj, bool value) =>
        obj.SetValue(IsBorderlessProperty, value);

    private static void OnIconChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        SetHasIcon(d, e.NewValue is SymbolRegular);
    }

    private static void OnPlaceholderChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        SetHasPlaceholder(d, !string.IsNullOrEmpty(e.NewValue as string));
    }
}
