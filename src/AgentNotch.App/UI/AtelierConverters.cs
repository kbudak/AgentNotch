using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using AgentNotch.App.Sessions;
using AgentNotch.App.Usage;

namespace AgentNotch.App.UI;

/// <summary>
/// Converters dedicated to the Atelier editorial theme: soft tinted status pills,
/// compact primary usage extraction, and thin proportional progress bars.
/// All converters are null-tolerant and return frozen brushes.
/// </summary>
internal static class AtelierPalette
{
    public static readonly Brush WorkingPillBg = Freeze(0xE6, 0xEF, 0xFB);
    public static readonly Brush WorkingPillFg = Freeze(0x1D, 0x5B, 0xD6);
    public static readonly Brush NeedsPillBg   = Freeze(0xFB, 0xEC, 0xD2);
    public static readonly Brush NeedsPillFg   = Freeze(0xB4, 0x53, 0x09);
    public static readonly Brush DonePillBg    = Freeze(0xE1, 0xF3, 0xE8);
    public static readonly Brush DonePillFg    = Freeze(0x15, 0x7A, 0x42);

    public static readonly Brush BarGood    = Freeze(0x1E, 0x9E, 0x56);
    public static readonly Brush BarCaution = Freeze(0xD9, 0x77, 0x06);
    public static readonly Brush BarAlert   = Freeze(0xEA, 0x58, 0x0C);
    public static readonly Brush BarDanger  = Freeze(0xDC, 0x26, 0x26);

    private static SolidColorBrush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

/// <summary>AgentSession → human editorial status label ("Working" | "Needs you" | "Finished").</summary>
public sealed class AtelierStatusLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is AgentSession s ? s.Status switch
        {
            SessionStatus.Working => "Working",
            SessionStatus.NeedsYou => "Needs you",
            _ => "Finished",
        } : "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>AgentSession → soft tinted status pill background for Atelier session rows.</summary>
public sealed class AtelierStatusPillBgConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is AgentSession s ? s.Status switch
        {
            SessionStatus.Working => AtelierPalette.WorkingPillBg,
            SessionStatus.NeedsYou => AtelierPalette.NeedsPillBg,
            _ => AtelierPalette.DonePillBg,
        } : Brushes.Transparent;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>AgentSession → crisp status pill text/dot ink for Atelier session rows.</summary>
public sealed class AtelierStatusPillFgConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is AgentSession s ? s.Status switch
        {
            SessionStatus.Working => AtelierPalette.WorkingPillFg,
            SessionStatus.NeedsYou => AtelierPalette.NeedsPillFg,
            _ => AtelierPalette.DonePillFg,
        } : StatusBrushes.Idle;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>AgentSession → its primary usage window (first window), or null if none.</summary>
public sealed class AtelierPrimaryUsageConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is AgentSession { Usage.Count: > 0 } s ? s.Usage[0] : null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>UsageWindow → compact label + percent ("5h 20%", "Auto 12%", "ctx 24%").</summary>
public sealed class AtelierUsageLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is UsageWindow w ? $"{w.Label} {w.PercentText}" : "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>UsageWindow or percent double → bar fill width in pixels (track width from parameter, default 64).</summary>
public sealed class AtelierProgressWidthConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        try
        {
            double pct = value is UsageWindow w
                ? w.UsedPct
                : System.Convert.ToDouble(value, CultureInfo.InvariantCulture);
            double track = 64;
            if (parameter is string ps && double.TryParse(ps, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                track = parsed;
            pct = Math.Clamp(pct, 0, 100);
            if (pct <= 0) return 0.0;
            return Math.Max(3.0, Math.Round(track * (pct / 100.0), 1));
        }
        catch { return 0.0; }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>UsageWindow or percent double → crisp bar colour on warm stone background.</summary>
public sealed class AtelierUsageBarBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        try
        {
            double used = value is UsageWindow w
                ? w.UsedPct
                : System.Convert.ToDouble(value, CultureInfo.InvariantCulture);
            double remaining = 100 - used;
            if (remaining <= 10) return AtelierPalette.BarDanger;
            if (remaining <= 25) return AtelierPalette.BarAlert;
            if (remaining <= 50) return AtelierPalette.BarCaution;
            return AtelierPalette.BarGood;
        }
        catch { return AtelierPalette.BarGood; }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}
