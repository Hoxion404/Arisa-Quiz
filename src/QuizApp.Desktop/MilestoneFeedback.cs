using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private (AdornerLayer Layer, MilestoneFeedback Effect)? _milestoneFeedback;

    private bool TryPlayMilestone(FrameworkElement viewport)
    {
        if (PageHost.Content is not StackPanel page ||
            page.Children.OfType<ProgressBar>().FirstOrDefault() is not { IsVisible: true } bar ||
            !viewport.IsAncestorOf(page) || AdornerLayer.GetAdornerLayer(page) is not { } layer ||
            viewport.TransformToDescendant(page) is not { } toPage)
            return false;

        var visible = Rect.Intersect(new Rect(page.RenderSize), toPage.TransformBounds(new Rect(viewport.RenderSize)));
        var completed = MilestoneFeedback.CompletedBounds(bar, page);
        if (completed.IsEmpty || completed.Width <= 0 || completed.Height <= 0 || !visible.IntersectsWith(completed))
            return false;

        ClearParticleFeedback();
        var effect = new MilestoneFeedback(page, completed, visible, _night);
        _milestoneFeedback = (layer, effect);
        layer.Add(effect);
        effect.Play(() =>
        {
            if (ReferenceEquals(_milestoneFeedback?.Effect, effect)) ClearMilestoneFeedback();
        });
        return true;
    }

    private void ClearMilestoneFeedback()
    {
        if (_milestoneFeedback is not { } current) return;
        _milestoneFeedback = null;
        current.Effect.Stop();
        current.Layer.Remove(current.Effect);
    }
}

internal sealed class MilestoneFeedback : Adorner
{
    private const double SweepMs = 460;
    private const double BurstMs = 380;
    private static readonly DependencyProperty ElapsedProperty = DependencyProperty.Register(
        "Elapsed", typeof(double), typeof(MilestoneFeedback),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly LinearGradientBrush Sweep = CreateSweep();
    private static readonly Geometry Star = CreateStar();
    private static readonly (Vector Offset, double Radius)[] Sparks =
    [
        (new(-13, -5), 1.9), (new(-5, -9), 2.8), (new(6, -10), 1.8),
        (new(14, -3), 3.0), (new(10, 7), 1.8), (new(-4, 9), 2.3)
    ];

    private readonly Rect _completed;
    private readonly Rect _visible;
    private readonly bool _night;

    internal MilestoneFeedback(UIElement page, Rect completed, Rect visible, bool night) : base(page)
    {
        _completed = completed;
        _visible = visible;
        _night = night;
        IsHitTestVisible = false;
        Focusable = false;
    }

    internal static bool IsMilestone(int streak) => streak is 5 or 10 or 20;

    internal static Rect CompletedBounds(ProgressBar bar, FrameworkElement page)
    {
        if (bar.Value <= bar.Minimum || bar.Maximum <= bar.Minimum) return Rect.Empty;
        if (bar.Template?.FindName("PART_Indicator", bar) is FrameworkElement { ActualWidth: > 0, ActualHeight: > 0 } fill)
            return fill.TransformToAncestor(page).TransformBounds(new Rect(fill.RenderSize));

        var fraction = (bar.Value - bar.Minimum) / (bar.Maximum - bar.Minimum);
        return bar.TransformToAncestor(page).TransformBounds(new Rect(0, 0, bar.ActualWidth * fraction, bar.ActualHeight));
    }

    internal void Play(Action completed)
    {
        var duration = SweepMs + BurstMs;
        var animation = new DoubleAnimation(0, duration, TimeSpan.FromMilliseconds(duration));
        animation.Completed += (_, _) => completed();
        BeginAnimation(ElapsedProperty, animation);
    }

    internal void Stop() => BeginAnimation(ElapsedProperty, null);

    protected override void OnRender(DrawingContext drawing) =>
        DrawFrame(drawing, _completed, _visible, (double)GetValue(ElapsedProperty), _night);

    internal static void DrawFrame(DrawingContext drawing, Rect completed, Rect visible, double elapsedMs, bool night)
    {
        if (elapsedMs <= 0 || elapsedMs >= SweepMs + BurstMs || completed.Width <= 0 || completed.Height <= 0 ||
            !visible.IntersectsWith(completed)) return;

        drawing.PushClip(new RectangleGeometry(visible));
        double centerY = completed.Top + completed.Height / 2;
        if (elapsedMs <= SweepMs + 100)
        {
            var time = Math.Min(elapsedMs / SweepMs, 1);
            var head = completed.Left + completed.Width * time * (2 - time);
            var width = Math.Clamp(completed.Width * 0.24, 8, 80);
            var opacity = 1 - Math.Max(0, elapsedMs - SweepMs) / 100;
            drawing.PushClip(new RectangleGeometry(completed, 2, 2));
            drawing.PushOpacity(opacity);
            drawing.DrawRectangle(Sweep, null, new Rect(head - width, completed.Top, width, completed.Height));
            drawing.Pop();
            drawing.Pop();
        }

        if (elapsedMs >= SweepMs)
        {
            var time = (elapsedMs - SweepMs) / BurstMs;
            var distance = time * (2 - time);
            var end = new Point(completed.Right, centerY);
            var violet = night ? Brushes.Plum : Brushes.SlateBlue;
            var blue = night ? Brushes.LightSkyBlue : Brushes.CornflowerBlue;
            drawing.PushOpacity(1 - time);
            DrawStar(drawing, end, 4.5 * (1 - time), night ? Brushes.White : Brushes.MediumSlateBlue);
            for (var i = 0; i < Sparks.Length; i++)
            {
                var (offset, radius) = Sparks[i];
                DrawStar(drawing, end + offset * distance, radius * (1 - time * 0.3), i % 2 == 0 ? violet : blue);
            }
            drawing.Pop();
        }
        drawing.Pop();
    }

    private static void DrawStar(DrawingContext drawing, Point center, double radius, Brush fill)
    {
        drawing.PushTransform(new MatrixTransform(radius, 0, 0, radius, center.X, center.Y));
        drawing.DrawGeometry(fill, null, Star);
        drawing.Pop();
    }

    private static Geometry CreateStar()
    {
        var shape = Geometry.Parse("M0,-1 L0.24,-0.24 1,0 0.24,0.24 0,1 -0.24,0.24 -1,0 -0.24,-0.24 Z");
        shape.Freeze();
        return shape;
    }

    private static LinearGradientBrush CreateSweep()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5),
            GradientStops =
            [
                new(Color.FromArgb(0, 100, 143, 255), 0),
                new(Color.FromRgb(113, 147, 255), 0.50),
                new(Color.FromRgb(185, 154, 254), 0.78),
                new(Color.FromRgb(223, 246, 255), 1)
            ]
        };
        brush.Freeze();
        return brush;
    }
}
