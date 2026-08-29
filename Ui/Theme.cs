using Reclaim.Safety;

namespace Reclaim.Ui;

/// <summary>
/// Every colour in one table, so a light theme is a table swap rather than a rewrite.
/// Semantic colour (safe / review / protected) is deliberately separate from the accent.
/// </summary>
public static class Theme
{
    public static readonly Color Ground   = Color.FromArgb(0x0C, 0x11, 0x17);
    public static readonly Color Surface  = Color.FromArgb(0x13, 0x1B, 0x24);
    public static readonly Color Surface2 = Color.FromArgb(0x1A, 0x24, 0x2F);
    public static readonly Color Line     = Color.FromArgb(0x26, 0x33, 0x41);
    public static readonly Color Ink      = Color.FromArgb(0xE7, 0xED, 0xF3);
    public static readonly Color InkDim   = Color.FromArgb(0x9B, 0xA9, 0xB9);
    public static readonly Color InkFaint = Color.FromArgb(0x74, 0x83, 0x8F);
    public static readonly Color Accent   = Color.FromArgb(0x43, 0xB4, 0xC2);

    public static readonly Color Safe      = Color.FromArgb(0x3E, 0x9E, 0x68);
    public static readonly Color Review    = Color.FromArgb(0xC2, 0x94, 0x33);
    public static readonly Color Protected = Color.FromArgb(0xC4, 0x5C, 0x48);

    public static readonly Font UiFont      = new("Segoe UI", 9f);
    public static readonly Font UiFontBold  = new("Segoe UI Semibold", 9f);
    public static readonly Font TitleFont   = new("Segoe UI Semibold", 11f);
    public static readonly Font MonoFont    = new("Consolas", 9f);
    public static readonly Font MapFont     = new("Segoe UI Semibold", 8.25f);
    public static readonly Font MapFontSmall= new("Segoe UI", 7.5f);

    public static Color Base(Tier t) => t switch
    {
        Tier.Safe => Safe,
        Tier.Protected => Protected,
        _ => Review,
    };

    /// <summary>Tier colour, lightened with depth so nesting is visible without extra chrome.</summary>
    public static Color TierColor(Tier t, int depth, bool leaf)
    {
        Color b = Base(t);
        double k = leaf ? 1.0 : 0.55;                 // containers sit back
        double lift = Math.Min(depth, 6) * 0.055;
        int R = Clamp((int)(b.R * k + 255 * lift * k));
        int G = Clamp((int)(b.G * k + 255 * lift * k));
        int B = Clamp((int)(b.B * k + 255 * lift * k));
        return Color.FromArgb(R, G, B);
    }

    public static Color OnTier(Color background)
    {
        double lum = (0.299 * background.R + 0.587 * background.G + 0.114 * background.B) / 255.0;
        return lum > 0.62 ? Color.FromArgb(0x10, 0x17, 0x20) : Color.White;
    }

    private static int Clamp(int v) => v < 0 ? 0 : v > 255 ? 255 : v;

    public static string Label(Tier t) => t switch
    {
        Tier.Safe => "SAFE TO DELETE",
        Tier.Protected => "PROTECTED",
        _ => "REVIEW FIRST",
    };
}
