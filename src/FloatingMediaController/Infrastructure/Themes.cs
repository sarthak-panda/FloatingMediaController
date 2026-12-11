using System.Windows;
using System.Windows.Media;

namespace FloatingMediaController.Infrastructure;

/// <summary>A colour theme: a panel colour, two text colours and an accent. Everything else is derived.</summary>
public sealed record ThemeDefinition(string Name, Color Panel, Color Text, Color TextDim, Color Accent, bool IsLight = false)
{
    /// <summary>Accent as a WPF brush, for the theme swatches in Settings.</summary>
    public SolidColorBrush AccentSwatch => Frozen(Accent);

    public SolidColorBrush PanelSwatch => Frozen(Color.FromRgb(Panel.R, Panel.G, Panel.B));

    private static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}

/// <summary>
/// Applies colour themes by replacing the brushes every view references with DynamicResource, so a change
/// shows at once in the widget, its menus, tooltips and the settings panel.
/// </summary>
public static class ThemeService
{
    public const string DefaultTheme = "Midnight";

    public static IReadOnlyList<ThemeDefinition> All { get; } = new[]
    {
        new ThemeDefinition("Midnight", Rgb(0x18, 0x18, 0x1B), Rgb(0xF4, 0xF4, 0xF5), Rgb(0xA1, 0xA1, 0xAA), Rgb(0x60, 0xCD, 0xFF)),
        new ThemeDefinition("Ocean", Rgb(0x0B, 0x1E, 0x2D), Rgb(0xE6, 0xF1, 0xF8), Rgb(0x8F, 0xA9, 0xBC), Rgb(0x2D, 0xD4, 0xBF)),
        new ThemeDefinition("Forest", Rgb(0x10, 0x1F, 0x17), Rgb(0xEC, 0xF5, 0xEF), Rgb(0x94, 0xB0, 0xA0), Rgb(0x4A, 0xDE, 0x80)),
        new ThemeDefinition("Sunset", Rgb(0x22, 0x15, 0x10), Rgb(0xFB, 0xEF, 0xE9), Rgb(0xC2, 0xA2, 0x96), Rgb(0xFB, 0x92, 0x3C)),
        new ThemeDefinition("Rose", Rgb(0x22, 0x12, 0x1A), Rgb(0xFC, 0xEF, 0xF4), Rgb(0xC3, 0x9B, 0xAB), Rgb(0xF4, 0x72, 0xB6)),
        new ThemeDefinition("Violet", Rgb(0x17, 0x13, 0x2A), Rgb(0xF0, 0xED, 0xFB), Rgb(0xA5, 0x9C, 0xC7), Rgb(0xA7, 0x8B, 0xFA)),
        new ThemeDefinition("Light", Rgb(0xF4, 0xF4, 0xF5), Rgb(0x18, 0x18, 0x1B), Rgb(0x52, 0x52, 0x5B), Rgb(0x00, 0x67, 0xC0), IsLight: true),
    };

    public static ThemeDefinition Current { get; private set; } = All[0];

    /// <summary>Raised after a theme was applied (the acrylic window updates its DWM dark/light mode).</summary>
    public static event Action<ThemeDefinition>? Applied;

    public static ThemeDefinition Find(string? name) =>
        All.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)) ?? All[0];

    public static IReadOnlyDictionary<string, Color> BrushColors(ThemeDefinition t)
    {
        // Overlays are white on dark themes and black on the light one.
        var ink = t.IsLight ? Colors.Black : Colors.White;
        return new Dictionary<string, Color>
        {
            ["PanelBrush"] = WithAlpha(t.Panel, t.IsLight ? 0xE6 : 0xCC),
            ["AcrylicTintBrush"] = WithAlpha(t.Panel, t.IsLight ? 0x88 : 0x55),
            ["MenuBrush"] = WithAlpha(t.IsLight ? t.Panel : Lighten(t.Panel, 0.04), 0xF5),
            ["PanelBorderBrush"] = WithAlpha(ink, t.IsLight ? 0x26 : 0x33),
            ["DividerBrush"] = WithAlpha(ink, 0x1A),
            ["TextPrimaryBrush"] = t.Text,
            ["TextSecondaryBrush"] = t.TextDim,
            ["AccentBrush"] = t.Accent,
            ["AccentSoftBrush"] = WithAlpha(t.Accent, 0x26),
            ["AccentHoverBrush"] = WithAlpha(t.Accent, 0x40),
            ["AccentPressedBrush"] = WithAlpha(t.Accent, 0x20),
            ["HoverBrush"] = WithAlpha(ink, t.IsLight ? 0x14 : 0x1F),
            ["PressedBrush"] = WithAlpha(ink, t.IsLight ? 0x0A : 0x0F),
            ["RowHoverBrush"] = WithAlpha(ink, t.IsLight ? 0x0D : 0x12),
            ["TrackBrush"] = WithAlpha(ink, t.IsLight ? 0x30 : 0x33),
            ["ScrollThumbBrush"] = WithAlpha(ink, 0x4D),
            ["ScrollThumbHoverBrush"] = WithAlpha(ink, 0x99),
            ["KnobBrush"] = t.IsLight ? Colors.White : t.Text,
        };
    }

    public static void Apply(string? name)
    {
        var theme = Find(name);
        var resources = Application.Current?.Resources;
        if (resources is null)
        {
            return;
        }

        foreach (var (key, color) in BrushColors(theme))
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            resources[key] = brush;
        }

        Current = theme;
        Applied?.Invoke(theme);
    }

    private static Color Rgb(byte r, byte g, byte b) => Color.FromRgb(r, g, b);

    private static Color WithAlpha(Color c, int a) => Color.FromArgb((byte)a, c.R, c.G, c.B);

    private static Color Lighten(Color c, double amount) => Color.FromRgb(
        (byte)Math.Min(255, c.R + 255 * amount), (byte)Math.Min(255, c.G + 255 * amount), (byte)Math.Min(255, c.B + 255 * amount));
}
