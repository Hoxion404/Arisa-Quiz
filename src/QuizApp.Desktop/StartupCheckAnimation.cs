using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private StartupCheckAnimation? _startupCheck;

    private void InitializeStartupCheck()
    {
        if (_startupCheck != null || !StartupCheckAnimation.ShouldPlay(SystemParameters.ClientAreaAnimation, SystemParameters.HighContrast)) return;
        _startupCheck = new StartupCheckAnimation { IsHitTestVisible = false, Focusable = false };
        Grid.SetColumnSpan(_startupCheck, ShellLayout.ColumnDefinitions.Count);
        ShellLayout.Children.Add(_startupCheck);
        ContentRendered += StartStartupCheck;
        PreviewMouseDown += SkipStartupCheck;
        PreviewTouchDown += SkipStartupCheck;
        PreviewKeyDown += SkipStartupCheck;
        PreviewDragEnter += SkipStartupCheckOnDrag;
    }

    private void StartStartupCheck(object? sender, EventArgs e)
    {
        ContentRendered -= StartStartupCheck;
        _startupCheck?.Play(DismissStartupCheck);
    }

    private void SkipStartupCheck(object? sender, InputEventArgs e) => DismissStartupCheck();
    private void SkipStartupCheckOnDrag(object sender, DragEventArgs e) => DismissStartupCheck();

    private void DismissStartupCheck()
    {
        if (_startupCheck is null) return;
        ContentRendered -= StartStartupCheck;
        PreviewMouseDown -= SkipStartupCheck;
        PreviewTouchDown -= SkipStartupCheck;
        PreviewKeyDown -= SkipStartupCheck;
        PreviewDragEnter -= SkipStartupCheckOnDrag;
        var layer = _startupCheck;
        _startupCheck = null;
        layer.Stop();
        ShellLayout.Children.Remove(layer);
    }
}

internal sealed class StartupCheckAnimation : FrameworkElement
{
    private const double DurationMs = 2200;
    private static readonly DependencyProperty ElapsedProperty = DependencyProperty.Register(
        "Elapsed", typeof(double), typeof(StartupCheckAnimation),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    private AnimationClock? _clock;
    private Action? _completed;

    internal static bool ShouldPlay(bool animations, bool highContrast) => animations && !highContrast;

    internal void Play(Action completed)
    {
        if (_clock != null) return;
        _completed = completed;
        _clock = new DoubleAnimation(0, DurationMs, TimeSpan.FromMilliseconds(DurationMs)).CreateClock();
        _clock.Completed += OnCompleted;
        ApplyAnimationClock(ElapsedProperty, _clock);
    }

    private void OnCompleted(object? sender, EventArgs args) => _completed?.Invoke();

    internal void Stop()
    {
        if (_clock is not { } clock) return;
        _clock = null;
        _completed = null;
        clock.Completed -= OnCompleted;
        clock.Controller?.Remove();
        ApplyAnimationClock(ElapsedProperty, null);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ShouldPlay(SystemParameters.ClientAreaAnimation, SystemParameters.HighContrast))
            RenderFrame(dc, RenderSize, (double)GetValue(ElapsedProperty), VisualTreeHelper.GetDpi(this).PixelsPerDip);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }

    // The shell underneath supplies the theme. Standalone drawings use the standard 96 DIP basis.
    internal static void DrawFrame(DrawingContext drawing, Size size, double elapsedMs, SolidColorBrush background) =>
        RenderFrame(drawing, size, elapsedMs, 1);

    private static double Smooth(double x)
    {
        x = Math.Clamp(x, 0, 1);
        return x * x * (3 - 2 * x);
    }

    private static T Freeze<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }

    private static Color Rgb(int hex) => Color.FromRgb((byte)(hex >> 16), (byte)(hex >> 8), (byte)hex);
    private static SolidColorBrush Solid(int hex, double alpha = 1) =>
        Freeze(new SolidColorBrush(Rgb(hex)) { Opacity = alpha });

    private static RadialGradientBrush Halo(int hex, double opacity)
    {
        var edge = Rgb(hex);
        edge.A = 0;
        return Freeze(new RadialGradientBrush(Rgb(hex), edge) { Opacity = opacity });
    }

    private static Pen Line(int hex, double width, double alpha = 1) =>
        Freeze(new Pen(Solid(hex, alpha), width)
        {
            StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
        });

    private static readonly Brush Sky = Freeze(new LinearGradientBrush(Rgb(0x050B22), Rgb(0x11183C), 90));
    private static readonly Brush[] Clouds = [Halo(0x164CAB, .56), Halo(0x6843B3, .23), Halo(0x278CFF, .22)];
    private static readonly Brush Spark = Solid(0xADF8FF), Core = Solid(0xF4FCFF), Bloom = Halo(0xADF8FF, .42);
    private static readonly Brush Title = Solid(0xC9DEFF), Shine = Halo(0xFFFFFF, .94), Dust = Solid(0xE0FDFF);
    private static readonly Geometry Flare = Freeze(Geometry.Parse(
        "M0,-1.32 Q.055,-.08 1,0 Q.055,.08 0,1.32 Q-.055,.08 -1,0 Q-.055,-.08 0,-1.32 Z"));
    private static readonly Pen Separator = Line(0x092363, 11, .68);

    private readonly record struct Star(double X, double Y, double Radius, Brush Color);
    private static readonly Star[] Stars = MakeStars();

    private static Star[] MakeStars()
    {
        var random = new Random(21);
        return Enumerable.Range(0, 164).Select(i => new Star(random.NextDouble(), random.NextDouble(),
            i < 9 ? 4 : .55 + .95 * random.NextDouble(),
            Solid(i % 3 == 0 ? 0xB3A4FF : 0xBAE6FF, .2 + .65 * random.NextDouble()))).ToArray();
    }

    private static void DrawStar(DrawingContext dc, Point point, double radius, Brush color)
    {
        dc.PushTransform(new MatrixTransform(radius, 0, 0, radius, point.X, point.Y));
        dc.DrawEllipse(Bloom, null, default, 3, 3);
        dc.DrawGeometry(color, null, Flare);
        dc.DrawEllipse(Core, null, default, .2, .2);
        dc.Pop();
    }

    private static void DrawSky(DrawingContext dc, Size size, double s, double t)
    {
        double w = size.Width, h = size.Height;
        dc.DrawRectangle(Sky, null, new Rect(size));
        dc.PushOpacity(.18 + .82 * Smooth(t / 400));
        dc.DrawEllipse(Clouds[0], null, new(553 * w / 1240, 375 * h / 820), 604*s, 468*s);
        dc.DrawEllipse(Clouds[1], null, new(817 * w / 1240, 411 * h / 820), 385*s, 342*s);
        dc.DrawEllipse(Clouds[2], null, new(604 * w / 1240, 335 * h / 820), 248*s, 218*s);
        dc.Pop();
        double fade = 1 - Smooth((t - 1510) / 510);
        for (int i = 0; i < Stars.Length && fade > 0; i++)
        {
            var star = Stars[i];
            double a = fade * Smooth((t - i % 7 * 52) / 340);
            if (a == 0) continue;
            var p = new Point(star.X*w, star.Y*h);
            if (Math.Abs(p.X - w/2) < 161*s && p.Y - h/2 > -190*s && p.Y - h/2 < 147*s) a *= .18;
            if (a < 1) dc.PushOpacity(a);
            if (star.Radius == 4) DrawStar(dc, p, 4*s, star.Color);
            else dc.DrawEllipse(star.Color, null, p, star.Radius*s, star.Radius*s);
            if (a < 1) dc.Pop();
        }
    }

    private readonly record struct Sample(Point Center, Vector Tangent, Vector Offset);
    private readonly record struct Fragment(Point Origin, Vector Direction, double Delay, double Range, double Length, Pen Pen);

    private sealed class Stroke
    {
        private const int Count = 240;
        private readonly Sample[] _samples = new Sample[Count + 1];
        private readonly Fragment[] _pieces;
        private readonly Pen[] _glow;
        private readonly Pen _rim;
        private readonly Brush _ink;
        private readonly bool _front;
        private readonly int _start, _end;
        private readonly DrawingGroup _full;

        public Stroke(int index, int start, int end, int color, Point[] path, Func<double, double> width)
        {
            _start = start;
            _end = end;
            _front = index == 3;
            double k = index == 0 ? .32 : 1;
            _glow = [Line(color, 42, .07*k), Line(color, 24, .125*k), Line(color, 11, .27*k)];
            _rim = index == 0 ? Line(0xECFCFF, .6, .38) : Line(0xECFCFF, 1.25, .86);
            _ink = Freeze(new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute, StartPoint = new(-153, 0), EndPoint = new(153, 0),
                GradientStops = { new(Rgb(0x8876FF), 0), new(Rgb(_front ? 0xA2F6FF : 0x42BFFF), .4),
                    new(Rgb(index == 2 ? 0x7483FF : 0xBEF6FF), .6), new(Rgb(_front ? 0x92BDFF : 0xCA87FF), 1) }
            });

            for (int i = 0; i <= Count; i++)
            {
                double u = (double)i / Count;
                double v = path.Length == 7 ? 2*u : u;
                int j = v > 1 ? 3 : 0;
                if (j > 0) v--;
                double q = 1 - v;
                Vector a = path[j+1] - path[j], b = path[j+2] - path[j+1], c = path[j+3] - path[j+2];
                var center = path[j] + a*(1-q*q*q) + b*(3*q*v*v+v*v*v) + c*(v*v*v);
                var tangent = a*(q*q) + b*(2*q*v) + c*(v*v);
                tangent.Normalize();
                _samples[i] = new(center, tangent, new Vector(tangent.Y, -tangent.X)*(width(u)/2));
            }

            _full = new DrawingGroup();
            using (var dc = _full.Open()) Paint(dc, Count);
            _full.Freeze();
            var rng = new Random(50 + index);
            _pieces = new Fragment[22];
            for (int i = 0; i < _pieces.Length; i++)
            {
                var p = _samples[rng.Next(Count + 1)];
                var angle = Math.Atan2(p.Tangent.Y, p.Tangent.X) + 1.4*rng.NextDouble() - .7;
                _pieces[i] = new(p.Center, new(Math.Cos(angle), Math.Sin(angle)), .24*rng.NextDouble(),
                    18 + 90*rng.NextDouble(), 3 + 10*rng.NextDouble(), Line(color, 1 + 2*rng.NextDouble()));
            }
        }

        private void Paint(DrawingContext dc, int n)
        {
            var spine = new StreamGeometry();
            var band = new StreamGeometry();
            using (var line = spine.Open())
            using (var edges = band.Open())
            {
                line.BeginFigure(_samples[0].Center, false, false);
                edges.BeginFigure(_samples[0].Center + _samples[0].Offset, true, true);
                for (int i = 1; i <= n; i++)
                {
                    var p = _samples[i];
                    line.LineTo(p.Center, true, true);
                    edges.LineTo(p.Center + p.Offset, true, true);
                }
                for (int i = n; i >= 0; i--)
                    edges.LineTo(_samples[i].Center - _samples[i].Offset, false, false);
            }
            spine.Freeze();
            band.Freeze();
            foreach (var pen in _glow) dc.DrawGeometry(null, pen, spine);
            if (_front) dc.DrawGeometry(null, Separator, spine);
            dc.DrawGeometry(_ink, _rim, band);
        }

        public void Write(DrawingContext dc, double t)
        {
            if (t <= _start) return;
            if (t >= _end) { dc.DrawDrawing(_full); return; }
            int n = (int)Math.Round(Count * Smooth((t - _start) / (_end - _start)));
            if (n > 0) Paint(dc, n);
            dc.PushOpacity(Smooth((_end - t) / 45));
            DrawStar(dc, _samples[n].Center, 9, Spark);
            dc.Pop();
        }

        public void Scatter(DrawingContext dc, double b)
        {
            foreach (var piece in _pieces)
            {
                double h = (b - piece.Delay) / .76;
                if (h <= 0 || h >= 1) continue;
                var head = piece.Origin + piece.Direction * (piece.Range*h*(2-h));
                dc.PushOpacity(Smooth(5*h) * (1 - Smooth((h-.38)/.62)));
                dc.DrawLine(piece.Pen, head - piece.Direction*(piece.Length*(1-h)), head);
                dc.DrawEllipse(Dust, null, head, 1.1, 1.1);
                dc.Pop();
            }
        }
    }

    private static readonly Stroke[] Strokes =
    [
        new(0, 190, 680, 0x8873FA, [new(138,-29), new(126,-70), new(-155,-5), new(-132,46)], _ => 1.35),
        new(1, 265, 605, 0x52CBFF, [new(-149,85), new(-77,142), new(-44,-40), new(9,-108),
            new(12,-112), new(15,-114), new(17,-112)],
            u => .6 + 12*Math.Pow(Math.Sin(Math.PI*Math.Min(1,1.35*u)),1.45) + 4*u),
        new(2, 560, 950, 0xA381FF, [new(17,-112), new(44,-77), new(42,136), new(135,80)],
            u => .6 + 4*(1-u) + 19*Math.Pow(Math.Sin(Math.PI*u),1.4)),
        new(3, 680, 1050, 0x88EFFF, [new(-132,46), new(-110,87), new(68,-4), new(138,-29)],
            u => 1.25 + 6*Math.Sin(Math.PI*u))
    ];

    [ThreadStatic] private static Geometry? _letters;
    [ThreadStatic] private static double _dpi;

    private static void Wordmark(DrawingContext dc, double t, double dpi)
    {
        if (t <= 845 || t >= 1735) return;
        if (_letters == null || dpi != _dpi)
        {
            var text = new FormattedText("Arisa Quiz", System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, new Typeface("Segoe UI"), 56, Title, dpi);
            var shape = text.BuildGeometry(default);
            var box = shape.Bounds;
            _letters = Freeze(new GeometryGroup { Children = { shape },
                Transform = new TranslateTransform(-box.X-box.Width/2, 159-box.Y) });
            _dpi = dpi;
        }
        dc.PushOpacity(Smooth((t-845)/245) * (1-Smooth((t-1480)/255)));
        dc.DrawGeometry(Title, null, _letters);
        if (t > 1090 && t < 1470)
        {
            dc.PushClip(_letters);
            dc.DrawEllipse(Shine, null, new(-200 + 400*(t-1090)/380,184), 60, 122);
            dc.Pop();
        }
        dc.Pop();
    }

    private static void RenderFrame(DrawingContext dc, Size size, double t, double dpi)
    {
        if (t >= DurationMs || size.Width <= 0 || size.Height <= 0) return;
        double s = Math.Min(size.Width/1240, size.Height/820);
        dc.PushClip(new RectangleGeometry(new Rect(size)));
        if (t > 1560) dc.PushOpacity(1 - Smooth((t-1560)/640));
        DrawSky(dc, size, s, t);
        dc.PushTransform(new MatrixTransform(s, 0, 0, s, size.Width/2, size.Height/2 - 70*s));
        double b = (t-1460)/480;
        if (b < 1)
        {
            if (b > 0) dc.PushOpacity(1-Smooth(b));
            foreach (var stroke in Strokes) stroke.Write(dc, t);
            if (t > 955)
            {
                dc.PushOpacity(Smooth((t-955)/105));
                DrawStar(dc, new(138,-29), 13, Spark);
                dc.Pop();
            }
            if (b > 0)
            {
                dc.Pop();
                foreach (var stroke in Strokes) stroke.Scatter(dc, b);
            }
        }
        Wordmark(dc, t, dpi);
        dc.Pop();
        if (t > 1560) dc.Pop();
        dc.Pop();
    }
}
