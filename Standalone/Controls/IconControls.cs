using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using FluentAvalonia.UI.Controls;

namespace ClassIsland.RandomPicker.Standalone.Controls;

/// <summary>图标字体。Windows 11 有 Segoe Fluent Icons，Windows 10 退回 Segoe MDL2 Assets，码位相同。</summary>
internal static class SymbolFont
{
    public static readonly FontFamily Family = new("Segoe Fluent Icons, Segoe MDL2 Assets");
}

/// <summary>
/// ClassIsland <c>ci:IconText</c> 的替身：左边一个字体图标，右边一段文字。
/// </summary>
public class IconText : StackPanel
{
    public static readonly StyledProperty<string?> GlyphProperty =
        AvaloniaProperty.Register<IconText, string?>(nameof(Glyph));

    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<IconText, string?>(nameof(Text));

    private readonly TextBlock _glyph = new()
    {
        FontFamily = SymbolFont.Family,
        VerticalAlignment = VerticalAlignment.Center
    };

    private readonly TextBlock _text = new() { VerticalAlignment = VerticalAlignment.Center };

    public IconText()
    {
        Orientation = Orientation.Horizontal;
        Spacing = 6;
        Children.Add(_glyph);
        Children.Add(_text);
    }

    protected override Type StyleKeyOverride => typeof(StackPanel);

    public string? Glyph
    {
        get => GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == GlyphProperty)
        {
            _glyph.Text = Glyph;
        }
        else if (change.Property == TextProperty)
        {
            _text.Text = Text;
        }
    }
}

/// <summary>
/// ClassIsland <c>{ci:FluentIconSource}</c> 的替身：按码位生成 FluentAvalonia 的字体图标源，
/// 给 <c>SettingsExpander.IconSource</c> 用。
/// </summary>
public class FluentIconSourceExtension : MarkupExtension
{
    public FluentIconSourceExtension()
    {
    }

    public FluentIconSourceExtension(string glyph) => Glyph = glyph;

    public string Glyph { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new FontIconSource { Glyph = Glyph, FontFamily = SymbolFont.Family };
}
