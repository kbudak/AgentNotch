using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace AgentNotch.App.UI;

/// <summary>The Minimal notch's full-bleed scene and state-driven Buddy.</summary>
public sealed class BuddyScene : FrameworkElement
{
    public const double CompactHeight = 40;
    public const double OpenHeight = 94;
    internal const int OpenDuration = 260;
    internal const int CloseDuration = 210;
    internal static readonly IEasingFunction MorphEase = Freeze(new CubicEase { EasingMode = EasingMode.EaseInOut });

    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
        nameof(State), typeof(string), typeof(BuddyScene),
        new FrameworkPropertyMetadata("idle", FrameworkPropertyMetadataOptions.AffectsRender, OnStateChanged));
    public static readonly DependencyProperty AgentProperty = CaptionProperty(nameof(Agent));
    public static readonly DependencyProperty ProjectProperty = CaptionProperty(nameof(Project));
    public static readonly DependencyProperty ActivityProperty = CaptionProperty(nameof(Activity));
    public static readonly DependencyProperty UsageProperty = CaptionProperty(nameof(Usage));
    public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register(
        nameof(IsExpanded), typeof(bool), typeof(BuddyScene),
        new PropertyMetadata(false, OnExpansionChanged));
    private static readonly DependencyProperty ExpansionProperty = DependencyProperty.Register(
        "Expansion", typeof(double), typeof(BuddyScene),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public string State { get => (string)GetValue(StateProperty); set => SetValue(StateProperty, value); }
    public string Agent { get => (string)GetValue(AgentProperty); set => SetValue(AgentProperty, value); }
    public string Project { get => (string)GetValue(ProjectProperty); set => SetValue(ProjectProperty, value); }
    public string Activity { get => (string)GetValue(ActivityProperty); set => SetValue(ActivityProperty, value); }
    public string Usage { get => (string)GetValue(UsageProperty); set => SetValue(UsageProperty, value); }
    public bool IsExpanded { get => (bool)GetValue(IsExpandedProperty); set => SetValue(IsExpandedProperty, value); }

    private static DependencyProperty CaptionProperty(string name) => DependencyProperty.Register(
        name, typeof(string), typeof(BuddyScene),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender,
            (obj, _) => ((BuddyScene)obj)._caption = null));

    private static readonly Brush BodyFill = Freeze(new LinearGradientBrush(
        new GradientStopCollection
        {
            new(ParseColor("#FAFCFF"), 0),
            new(ParseColor("#E5EFFF"), .55),
            new(ParseColor("#AEC6EC"), 1),
        }, new Point(.38, 0), new Point(.63, 1)));
    private static readonly Brush Reflection = Freeze(new LinearGradientBrush(
        ParseColor("#D8FFFFFF"), Colors.Transparent, new Point(.5, 0), new Point(.5, 1)));
    private static readonly Brush Shadow = Ink("#42030815");
    private static readonly Brush Eye = Ink("#1B2B46");
    private static readonly Brush EyeLight = Ink("#E5F0FF");
    private static readonly Brush Cream = Ink("#F3F8FF");
    private static readonly Brush Blush = Ink("#E9AEC4");
    private static readonly Brush TitleInk = Ink("#F1F5FF");
    private static readonly Brush DetailInk = Ink("#A8B5CE");
    private static readonly Brush JumpSurface = Ink("#15B7CDFF");
    private static readonly Brush JumpHover = Ink("#32B7CDFF");
    private static readonly Pen FaceOutline = Line(Ink("#CFDEF7"), .65);
    private static readonly Pen FaceLine = Line(Eye, 1.7);
    private static readonly Pen WhiteLine = Line(Cream, 1.4);
    private static readonly Pen BadgeInk = Line(Ink("#172239"), 1.8);
    private static readonly Pen Rim = Line(Ink("#2AC7D8FF"), 1);
    private static readonly Geometry Body = Shape("M-26,-2 C-26,-14 -19,-18 0,-18 C19,-18 26,-14 26,-2 C26,11 21,17 0,17 C-21,17 -26,11 -26,-2Z");
    private static readonly Geometry Highlight = Shape("M-20,-9 Q-19,-15 0,-15 Q17,-15 20,-10 Q9,-13 -1,-12 Q-14,-12 -20,-9Z");
    private static readonly Geometry Smile = Shape("M-3,8 Q0,11 3,8");
    private static readonly Geometry HappyFace = Shape("M-14,2 Q-10,-3 -6,2 M6,2 Q10,-3 14,2 M-4,7 Q0,11 4,7");
    private static readonly Geometry ThoughtBadge = Shape("M-5,-8 H5 A5,5 0 0 1 10,-3 V2 A5,5 0 0 1 5,7 H2 L-2,10 L-1,7 H-5 A5,5 0 0 1 -10,2 V-3 A5,5 0 0 1 -5,-8Z");
    private static readonly Geometry WorkArc = Shape("M0,-4.6 A4.6,4.6 0 1 1 -4.25,1.76");
    private static readonly Geometry Question = Shape("M-2.7,-2.6 C-2.7,-6 3.4,-6 3.4,-2.6 C3.4,-.5 0,-.5 0,2 M0,5 H.1");
    private static readonly Geometry Approval = Shape("M0,-4.7 V1.2 M0,4.6 H.1");
    private static readonly Geometry Check = Shape("M-4,0 L-1.1,3 L4.5,-3.6");
    private static readonly Geometry Jump = Shape("M-3.5,3.5 L3.5,-3.5 M-1,-3.5 H3.5 V1");
    private static readonly Typeface TitleTypeface = MakeTypeface(FontWeights.SemiBold);
    private static readonly Typeface DetailTypeface = MakeTypeface(FontWeights.Normal);

    private static readonly Tone Idle = new("#A2B1CF");
    private static readonly Tone Thinking = new("#79A9FF");
    private static readonly Tone Working = new("#62C7FF");
    private static readonly Tone Waiting = new("#FFC583");
    private static readonly Tone Permission = new("#CFACFF");
    private static readonly Tone Finished = new("#80E5B9");
    private static readonly Brush BlueBadge = Ink("#285FAF");

    private readonly DispatcherTimer _clock;
    private readonly Stopwatch _watch = Stopwatch.StartNew();
    private double _stateAt = double.NegativeInfinity;
    private Tone _previousTone = Idle;
    private bool _motion;
    private Sky? _sky;
    private Caption? _caption;

    private double Time => _watch.Elapsed.TotalSeconds;
    private double Expansion => (double)GetValue(ExpansionProperty);

    public BuddyScene()
    {
        _clock = new DispatcherTimer(DispatcherPriority.Background);
        _clock.Tick += (_, _) =>
        {
            UpdateCadence();
            InvalidateVisual();
        };
        Loaded += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged += OnSystemPreferenceChanged;
            SyncMotion();
        };
        Unloaded += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged -= OnSystemPreferenceChanged;
            _clock.Stop();
        };
        IsVisibleChanged += (_, _) => SyncMotion();
        ClipToBounds = true;
    }

    private void OnSystemPreferenceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation))
            Dispatcher.InvokeAsync(SyncMotion);
    }

    private void SyncMotion()
    {
        _motion = IsLoaded && IsVisible && SystemParameters.ClientAreaAnimation;
        if (_motion)
        {
            UpdateCadence();
            _clock.Start();
        }
        else
        {
            _clock.Stop();
            BeginAnimation(HeightProperty, null);
            BeginAnimation(ExpansionProperty, null);
        }
        InvalidateVisual();
    }

    private void UpdateCadence()
    {
        // Most of the day the small notch is calm. Raise the cadence only for
        // meaningful motion, then settle back down after the completion burst.
        int interval = State switch
        {
            "thinking" or "working" => 33,
            "needsyou" or "prompt" => 50,
            "finished" when Time - _stateAt < 1.5 => 33,
            _ => IsExpanded ? 80 : 125,
        };
        var cadence = TimeSpan.FromMilliseconds(interval);
        if (_clock.Interval != cadence) _clock.Interval = cadence;
    }

    private static void OnStateChanged(DependencyObject obj, DependencyPropertyChangedEventArgs e)
    {
        var scene = (BuddyScene)obj;
        scene._previousTone = GetTone(e.OldValue as string);
        scene._stateAt = scene.Time;
        scene._caption = null;
        if (scene._motion) scene.UpdateCadence();
    }

    private static void OnExpansionChanged(DependencyObject obj, DependencyPropertyChangedEventArgs e)
    {
        var scene = (BuddyScene)obj;
        bool expanded = (bool)e.NewValue;
        double from = scene.Expansion;
        double to = expanded ? 1 : 0;
        scene.SetValue(ExpansionProperty, to);
        if (!scene._motion) return;
        int duration = expanded ? OpenDuration : CloseDuration;
        scene.BeginAnimation(ExpansionProperty, Morph(from, to, duration));
        scene.BeginAnimation(HeightProperty, Morph(scene.ActualHeight, expanded ? OpenHeight : CompactHeight, duration));
        scene.UpdateCadence();
    }

    private static DoubleAnimation Morph(double from, double to, int ms) =>
        new(from, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = MorphEase, FillBehavior = FillBehavior.Stop };

    private static Tone GetTone(string? state) => state switch
    {
        "thinking" => Thinking,
        "working" => Working,
        "needsyou" => Waiting,
        "prompt" => Permission,
        "finished" => Finished,
        _ => Idle,
    };

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (width < 60 || height < 20) return;

        double open = Expansion;
        double t = _motion ? Time : 0;
        double age = _motion ? Time - _stateAt : double.PositiveInfinity;
        Tone tone = GetTone(State);
        var center = new Point(Lerp(width / 2, 57, open), height / 2 + 2);

        DrawSky(dc, width, height, center, tone, t, age);
        DrawBuddy(dc, center, tone, open, t, age);
        if (open > .08) DrawCaption(dc, height, open, tone);
    }

    private void DrawSky(DrawingContext dc, double width, double height, Point center, Tone tone, double t, double age)
    {
        // Retained star layers are rebuilt only when the notch changes size.
        // A running frame just translates and fades the already-built drawings.
        int w = (int)Math.Ceiling(width);
        int h = (int)Math.Ceiling(height);
        if (_sky is null || _sky.Width != w || _sky.Height != h)
            _sky = new Sky(w, h);

        dc.PushClip(_sky.Clip);
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));
        var glow = new Point(center.X, center.Y + 4);
        double fade = Math.Clamp(age / .32, 0, 1);
        if (fade < 1)
        {
            dc.PushOpacity(1 - fade);
            dc.DrawEllipse(_previousTone.Glow, null, glow, 112, height * .78);
            dc.Pop();
        }
        dc.PushOpacity(fade);
        dc.DrawEllipse(tone.Glow, null, glow, 112, height * .78);
        dc.Pop();
        dc.DrawLine(Rim, new Point(0, .5), new Point(width, .5));

        for (int i = 0; i < _sky.Layers.Length; i++)
        {
            double phase = t * (.54 + i * .12) + i * 2.1;
            dc.PushOpacity(.38 + .24 * (.5 + .5 * Math.Sin(phase)));
            dc.PushTransform(new TranslateTransform(Math.Sin(phase * .72) * 3, Math.Cos(phase) * 1.1));
            dc.DrawDrawing(_sky.Layers[i]);
            dc.Pop();
            dc.Pop();
        }
        dc.Pop();
    }

    private void DrawBuddy(DrawingContext dc, Point center, Tone tone, double open, double t, double age)
    {
        bool waiting = State is "needsyou" or "prompt";
        bool done = State == "finished";
        double wave = State switch
        {
            "thinking" => Math.Sin(t * 2.3),
            "working" => Math.Sin(t * 4.6),
            "needsyou" or "prompt" => Math.Sin(t * 2.4),
            _ => Math.Sin(t * 1.5),
        };
        double entrance = age < .55 ? Math.Sin(age * 11) * Math.Exp(-age * 6) : 0;
        double hop = done && age < .66 ? -8 * Math.Sin(Math.PI * age / .66) : 0;
        double bob = wave * (State == "working" ? 1.6 : 1) + hop;
        double scale = Lerp(.67, 1.17, open);
        double squash = wave * .012 + entrance * .075;
        double tilt = State switch
        {
            "thinking" => -4 + wave * 1.6,
            "working" => wave * 3,
            "needsyou" or "prompt" => wave * 3.4,
            _ => wave * 1.3,
        };

        dc.DrawEllipse(Shadow, null, new Point(center.X, center.Y + 17 * scale), 23 * scale, 3 * scale);
        dc.PushTransform(new TranslateTransform(center.X, center.Y + bob * scale));
        dc.PushTransform(new ScaleTransform(scale, scale));
        if (done && age < 1.35) DrawCelebration(dc, tone, age);

        dc.PushTransform(new RotateTransform(tilt));
        dc.PushTransform(new ScaleTransform(1 + squash, 1 - squash));
        dc.DrawGeometry(BodyFill, FaceOutline, Body);
        dc.DrawGeometry(Reflection, null, Highlight);
        dc.PushOpacity(waiting || done ? .56 : .32);
        dc.DrawEllipse(Blush, null, new Point(-15, 7), 3, 1.35);
        dc.DrawEllipse(Blush, null, new Point(15, 7), 3, 1.35);
        dc.Pop();

        if (done) dc.DrawGeometry(null, FaceLine, HappyFace);
        else
        {
            double glance = Math.Sin(t * (State == "working" ? 2.6 : 1.05)) * (State == "thinking" ? 2.2 : 1.4);
            double eyeY = State == "thinking" ? -.8 : 1.3;
            double blink = Math.Clamp(1 - (1 - Math.Abs((t % 4.6 - 4.31) / .16)) * .94, .12, 1);
            double eyeHeight = (waiting ? 4.3 : 3.55) * blink;
            DrawEye(dc, -9 + glance, eyeY, eyeHeight);
            DrawEye(dc, 9 + glance, eyeY, eyeHeight);
            if (waiting) dc.DrawEllipse(Eye, null, new Point(0, 8), 1.8, 1.7);
            else dc.DrawGeometry(null, FaceLine, Smile);
        }
        dc.Pop();
        dc.Pop();

        // Keep the badge legible while Buddy tilts and squashes beneath it.
        if (State != "idle")
        {
            dc.PushTransform(new TranslateTransform(-23, -16 + wave * .85 - entrance * 3));
            DrawBadge(dc, tone, t, age);
            dc.Pop();
        }
        dc.Pop();
        dc.Pop();
    }

    private static void DrawEye(DrawingContext dc, double x, double y, double height)
    {
        dc.DrawEllipse(Eye, null, new Point(x, y), 2.4, height);
        if (height > 2.6) dc.DrawEllipse(EyeLight, null, new Point(x - .5, y - 1.35), .58, .72);
    }

    private void DrawBadge(DrawingContext dc, Tone tone, double t, double age)
    {
        if (State == "thinking")
        {
            dc.DrawGeometry(BlueBadge, tone.Ring, ThoughtBadge);
            for (int i = 0; i < 3; i++)
            {
                double lift = Math.Max(0, Math.Sin(t * 5.4 - i * 1.12));
                dc.PushOpacity(.62 + .38 * lift);
                dc.DrawEllipse(Cream, null, new Point(-4.4 + i * 4.4, -lift * 1.9), 1.25, 1.25);
                dc.Pop();
            }
            return;
        }

        if (State is "needsyou" or "prompt")
        {
            double pulse = (Math.Sin(t * 3) + 1) / 2;
            dc.PushOpacity(.18 + .16 * (1 - pulse));
            dc.DrawEllipse(null, tone.Ring, new Point(), 10.2 + 2.6 * pulse, 10.2 + 2.6 * pulse);
            dc.Pop();
        }

        if (State == "working")
        {
            dc.DrawEllipse(BlueBadge, tone.Ring, new Point(), 8.6, 8.6);
            dc.PushTransform(new RotateTransform(t * 230));
            dc.DrawGeometry(null, WhiteLine, WorkArc);
            dc.Pop();
            dc.DrawEllipse(Cream, null, new Point(), 1, 1);
            return;
        }

        dc.DrawEllipse(tone.Ink, null, new Point(), 8.6, 8.6);
        Geometry mark = State switch
        {
            "needsyou" => Question,
            "prompt" => Approval,
            _ => Check,
        };
        dc.PushOpacity(State == "finished" ? Math.Clamp(.42 + age * 4, .42, 1) : 1);
        dc.DrawGeometry(null, BadgeInk, mark);
        dc.Pop();
    }

    private static void DrawCelebration(DrawingContext dc, Tone tone, double age)
    {
        double flight = 1 - Math.Pow(1 - age / 1.35, 2);
        for (int i = 0; i < 6; i++)
        {
            double angle = i * Math.Tau / 6 + .3;
            var point = new Point(Math.Cos(angle) * (22 + 31 * flight),
                Math.Sin(angle) * (13 + 13 * flight) + 17 * flight * flight);
            dc.PushOpacity(.84 * (1 - flight));
            dc.DrawEllipse(i % 2 == 0 ? tone.Ink : Cream, null, point, 1.65, 1.05);
            dc.Pop();
        }
    }

    private void DrawCaption(DrawingContext dc, double height, double open, Tone tone)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (_caption is null || _caption.Dpi != dpi) _caption = BuildCaption(tone, dpi);
        double x = Lerp(118, 110, open);
        double y = height / 2 - (_caption.Usage is null ? 25 : 33);
        double fade = Math.Clamp((open - .33) / .53, 0, 1);
        dc.PushOpacity(fade);
        dc.DrawText(_caption.Title, new Point(x, y));
        dc.DrawEllipse(tone.Ink, null, new Point(x + 3, y + 35.5), 2.75, 2.75);
        dc.DrawText(_caption.Detail, new Point(x + 12, y + 27));
        if (_caption.Usage is { } usage) dc.DrawText(usage, new Point(x, y + 48));

        if (!string.IsNullOrWhiteSpace(Project))
        {
            double right = ActualWidth - 35;
            dc.DrawRoundedRectangle(IsMouseOver ? JumpHover : JumpSurface, null, new Rect(right - 12, height / 2 - 12, 24, 24), 7, 7);
            dc.PushTransform(new TranslateTransform(right, height / 2));
            dc.DrawGeometry(null, WhiteLine, Jump);
            dc.Pop();
        }
        dc.Pop();
    }

    private Caption BuildCaption(Tone tone, double dpi)
    {
        string name = Agent switch
        {
            "codex" => "Codex",
            "claude" => "Claude",
            "cursor" => "Cursor",
            "antigravity" => "Gemini",
            "opencode" => "OpenCode",
            _ => "Buddy",
        };
        string status = State switch
        {
            "thinking" => $"{name} düşünüyor",
            "working" => $"{name} çalışıyor",
            "needsyou" => $"{name} yanıt bekliyor",
            "prompt" => $"{name} onay bekliyor",
            "finished" => $"{name} tamamladı",
            _ => "Oturum bekleniyor",
        };
        bool hasActivity = State == "working" && !string.IsNullOrWhiteSpace(Activity);
        string detail = hasActivity ? status + "  ·  " + Activity : status;
        var detailText = Text(detail, DetailTypeface, 12, DetailInk, 384, dpi);
        detailText.SetForegroundBrush(tone.Ink, 0, status.Length);
        return new Caption(dpi,
            Text(string.IsNullOrWhiteSpace(Project) ? name : Project, TitleTypeface, 20, TitleInk, 386, dpi),
            detailText,
            string.IsNullOrWhiteSpace(Usage) ? null : Text(Usage, DetailTypeface, 11, DetailInk, 386, dpi));
    }

    private static FormattedText Text(string value, Typeface face, double size, Brush ink, double width, double dpi) =>
        new(value, CultureInfo.GetCultureInfo("tr-TR"), FlowDirection.LeftToRight, face, size, ink, dpi)
        { MaxTextWidth = width, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };

    private static Typeface MakeTypeface(FontWeight weight) =>
        new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, weight, FontStretches.Normal);

    private static double Lerp(double a, double b, double p) => a + (b - a) * p;
    private static Color ParseColor(string value) => (Color)ColorConverter.ConvertFromString(value);
    private static Brush Ink(string value) => Freeze(new SolidColorBrush(ParseColor(value)));
    private static Geometry Shape(string data) => Freeze(Geometry.Parse(data));
    private static Pen Line(Brush ink, double width) =>
        Freeze(new Pen(ink, width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round });
    private static T Freeze<T>(T value) where T : Freezable { value.Freeze(); return value; }

    private sealed record Caption(double Dpi, FormattedText Title, FormattedText Detail, FormattedText? Usage);

    private sealed class Tone
    {
        public Brush Ink { get; }
        public Pen Ring { get; }
        public Brush Glow { get; }

        public Tone(string value)
        {
            Color color = ParseColor(value);
            Ink = Freeze(new SolidColorBrush(color));
            Ring = Line(Ink, 1);
            color.A = 38;
            Glow = Freeze(new RadialGradientBrush(color, Colors.Transparent));
        }
    }

    private sealed class Sky
    {
        private static readonly Brush Star = Ink("#BBD2FA");
        private static readonly Brush BlueStar = Ink("#80ABF1");
        private static readonly Pen Glint = Line(Star, .55);
        public int Width { get; }
        public int Height { get; }
        public Geometry Clip { get; }
        public DrawingGroup[] Layers { get; } = new DrawingGroup[3];

        public Sky(int width, int height)
        {
            Width = width;
            Height = height;
            var clip = new StreamGeometry();
            var radius = new Size(17, 17);
            using (var dc = clip.Open())
            {
                dc.BeginFigure(new Point(0, 0), true, true);
                dc.LineTo(new Point(width, 0), true, false);
                dc.LineTo(new Point(width, height - 17), true, false);
                dc.ArcTo(new Point(width - 17, height), radius, 0, false, SweepDirection.Clockwise, true, false);
                dc.LineTo(new Point(17, height), true, false);
                dc.ArcTo(new Point(0, height - 17), radius, 0, false, SweepDirection.Clockwise, true, false);
            }
            Clip = Freeze(clip);

            for (int layer = 0; layer < Layers.Length; layer++)
            {
                var group = new DrawingGroup();
                using (var dc = group.Open())
                {
                    for (int i = layer; i < 27; i += Layers.Length)
                    {
                        double u = (i * .61803398875 + .07) % 1;
                        double v = (i * .41421356237 + .41) % 1;
                        var p = new Point(3 + u * (width - 6), 3 + v * (height - 6));
                        double size = i % 7 == 0 ? .95 : i % 3 == 0 ? .73 : .52;
                        dc.DrawEllipse(i % 4 == 0 ? BlueStar : Star, null, p, size, size);
                        if (i % 13 != 0) continue;
                        dc.DrawLine(Glint, p - new Vector(1.9, 0), p + new Vector(1.9, 0));
                        dc.DrawLine(Glint, p - new Vector(0, 1.4), p + new Vector(0, 1.4));
                    }
                }
                Layers[layer] = Freeze(group);
            }
        }
    }
}
