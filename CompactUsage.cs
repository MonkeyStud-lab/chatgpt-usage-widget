using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;

namespace UsageWidget;

internal sealed record Palette(Brush Background, Brush Border, Brush Track, Brush Foreground,
    Brush Secondary, SolidColorBrush Green, SolidColorBrush Yellow, SolidColorBrush Red)
{
    public static readonly Palette Dark = new(
        Make(0x151E2B), Make(0x324054), Make(0x39485C), Make(0xF1F6FC),
        Make(0xB5C2D3), Make(0x39D7A1), Make(0xFAC24C), Make(0xFF7B7B));
    public static readonly Palette Light = new(
        Make(0xFBFCFF), Make(0xD3DCE6), Make(0xDCE4EC), Make(0x132034),
        Make(0x52637A), Make(0x048568), Make(0x995800), Make(0xBE323C));

    public static readonly SolidColorBrush Neutral = Make(0x94A3B8);

    static SolidColorBrush Make(int rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    public SolidColorBrush Usage(int left) => left <= 10 ? Red : left <= 25 ? Yellow : Green;
}

// Draw at the monitor's native resolution. The gap starts at twelve o'clock
// and grows counterclockwise as the remaining allowance falls.
public sealed class UsageRing : FrameworkElement
{
    const double Radius = 12.6, Stroke = 3.2;
    static readonly Point Center = new(15, 15);
    static readonly Size ArcSize = new(Radius, Radius);
    Brush track = Palette.Dark.Track, ink = Palette.Dark.Green;
    public int? Remaining { get; private set; }

    public UsageRing() { Width = Height = 30; }

    internal void Update(int? remaining, Brush background, Brush accent)
    {
        if (Remaining == remaining && track == background && ink == accent) return;
        Remaining = remaining;
        track = background;
        ink = accent;
        InvalidateVisual();
    }

    static Point At(double angle) => new(Center.X + Radius * Math.Sin(angle), Center.Y - Radius * Math.Cos(angle));

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawEllipse(null, new Pen(track, Stroke), Center, Radius, Radius);
        if (Remaining is not int left || left <= 0) return;
        var pen = new Pen(ink, Stroke);
        if (left >= 100)
        {
            dc.DrawEllipse(null, pen, Center, Radius, Radius);
            return;
        }

        // Round caps occupy part of the arc. Use flat ends close to 0 and
        // 100 so a tiny remainder or gap is still visible.
        double sweep = Math.Tau * left / 100;
        double cap = Stroke / Radius;
        double inset = 0;
        if (sweep > cap && sweep < Math.Tau - cap)
        {
            pen.StartLineCap = pen.EndLineCap = PenLineCap.Round;
            inset = cap / 2;
        }
        var arc = new StreamGeometry();
        using (var path = arc.Open())
        {
            path.BeginFigure(At(inset), false, false);
            path.ArcTo(At(sweep - inset), ArcSize, 0, sweep - 2 * inset > Math.PI,
                SweepDirection.Clockwise, true, false);
        }
        arc.Freeze();
        dc.DrawGeometry(null, pen, arc);
    }
}

public sealed class Row
{
    public Grid Panel { get; } = new();
    readonly UsageRing ring = new() { Margin = new Thickness(0, 0, 9, 0) };
    readonly TextBlock value = new() { FontWeight = FontWeights.SemiBold };
    readonly Run number = new(), suffix = new() { FontSize = 13, FontWeight = FontWeights.Medium };
    readonly TextBlock reset = new() { FontSize = 11 };
    readonly string title;

    public Row(string title)
    {
        this.title = title;
        Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Panel.ColumnDefinitions.Add(new ColumnDefinition());
        Panel.Children.Add(ring);
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        value.Inlines.Add(number);
        value.Inlines.Add(suffix);
        // Fit the longest countdown and the optional period label at fractional DPI.
        labels.Children.Add(Fit(value));
        labels.Children.Add(Fit(reset));
        Grid.SetColumn(labels, 1);
        Panel.Children.Add(labels);
    }

    static Viewbox Fit(TextBlock text) => new() {
        Child = text, HorizontalAlignment = HorizontalAlignment.Left, StretchDirection = StretchDirection.DownOnly
    };

    internal void Update(UsageWindow? window, Palette palette, string? warning, bool rotating)
    {
        if (window?.Expired == true)
        {
            window = null;
            warning ??= "Awaiting reset";
        }
        int? left = window?.DisplayRemaining;
        var accent = left.HasValue && warning == null ? palette.Usage(left.Value) : palette.Secondary;
        ring.Update(left, palette.Track, accent);
        number.FontSize = left.HasValue ? 16 : 14;
        number.Text = left.HasValue ? $"{left}%" : title;
        number.Foreground = left <= 25 && warning == null ? accent : palette.Foreground;
        suffix.Foreground = palette.Foreground;
        suffix.Text = !left.HasValue ? "" : title == "5-hour" ? " left · 5h" : rotating ? " left · 7d" : " left";
        reset.Foreground = palette.Secondary;
        reset.Text = warning ?? (window?.Reset == null ? "Reset unknown" : window.Countdown);
    }
}

internal sealed class UsageDetails : ToolTip
{
    readonly TextBlock plan = new() { FontWeight = FontWeights.SemiBold };
    readonly TextBlock limit = new();
    readonly TextBlock balance = new() { FontSize = 16, FontWeight = FontWeights.SemiBold };
    readonly TextBlock used = new();
    readonly TextBlock info = new() { TextWrapping = TextWrapping.Wrap, LineHeight = 17, Margin = new Thickness(0, 3, 0, 0) };
    readonly Border card = new() {
        Width = 232, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1),
        Padding = new Thickness(13, 10, 13, 10)
    };
    readonly Border divider = new() { Height = 1, Margin = new Thickness(0, 8, 0, 6) };

    public UsageDetails()
    {
        Placement = PlacementMode.Top;
        Padding = BorderThickness = new Thickness(0);
        Background = Brushes.Transparent;
        FontSize = 12;
        var stack = new StackPanel();
        stack.Children.Add(Pair(plan, limit));
        stack.Children.Add(divider);
        stack.Children.Add(Pair(balance, used));
        stack.Children.Add(info);
        card.Child = stack;
        Content = card;
    }

    static DockPanel Pair(TextBlock left, TextBlock right)
    {
        var row = new DockPanel();
        right.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(right, Dock.Right);
        row.Children.Add(right);
        left.TextTrimming = TextTrimming.CharacterEllipsis;
        row.Children.Add(left);
        return row;
    }

    internal void ApplyTheme(Palette palette)
    {
        card.Background = palette.Background;
        card.BorderBrush = divider.Background = palette.Border;
        plan.Foreground = balance.Foreground = palette.Foreground;
        limit.Foreground = used.Foreground = info.Foreground = palette.Secondary;
    }

    internal void Update(string name, string period, string remaining, string consumed, string message)
    {
        plan.Text = name;
        limit.Text = period;
        balance.Text = remaining;
        used.Text = consumed;
        info.Text = message;
    }

    internal string Message { set => info.Text = value; }
}
