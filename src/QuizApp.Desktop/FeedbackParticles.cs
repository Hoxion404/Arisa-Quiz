using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private (FrameworkElement Anchor, TextBlock? Label)? _correctEffectTarget;
    private (AdornerLayer Layer, FeedbackParticles Dots)? _feedbackParticles;
    private int _feedbackGeneration;

    private bool CanPlayFeedback => IsActive && WindowState != WindowState.Minimized &&
        !_closeAttemptRunning && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

    private void RequestParticleFeedback(string sessionId, int itemIndex, int streak)
    {
        if (!CanPlayFeedback || _correctEffectTarget is not { } target) return;
        var anchor = target.Anchor;
        var generation = _feedbackGeneration;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (generation != _feedbackGeneration || !CanPlayFeedback || _page != "练习" || _readOnlyHistory ||
                !ReferenceEquals(anchor, _correctEffectTarget?.Anchor) || _activeSession?.Session.SessionId != sessionId ||
                _activeSession.CurrentItem?.ItemIndex != itemIndex || !anchor.IsLoaded || !anchor.IsVisible)
                return;

            if (PageScroll.Template.FindName("PART_ScrollContentPresenter", PageScroll) is not FrameworkElement viewport) return;
            if (_settings.MilestoneFeedbackEnabled && MilestoneFeedback.IsMilestone(streak) && TryPlayMilestone(viewport)) return;
            if (!_settings.ParticleFeedbackEnabled) return;
            if (AdornerLayer.GetAdornerLayer(anchor) is not { } layer || GetParticleArea(anchor, viewport, target.Label) is not { } area)
                return;

            ClearParticleFeedback();
            var dots = new FeedbackParticles(anchor, area, _night, streak > 1);
            _feedbackParticles = (layer, dots);
            layer.Add(dots);
            dots.Play(() =>
            {
                if (ReferenceEquals(_feedbackParticles?.Dots, dots)) ClearParticleFeedback();
            });
        }));
    }

    private static Rect? GetParticleArea(FrameworkElement anchor, FrameworkElement viewport, TextBlock? optionLabel)
    {
        const double edgeInset = 8;
        var region = new Rect(anchor.ActualWidth - edgeInset - FeedbackParticles.AreaWidth, edgeInset,
            FeedbackParticles.AreaWidth, FeedbackParticles.AreaHeight);
        if (!new Rect(anchor.RenderSize).Contains(region) ||
            !viewport.IsAncestorOf(anchor) ||
            !new Rect(viewport.RenderSize).Contains(anchor.TransformToAncestor(viewport).TransformBounds(region)))
            return null;

        var clearance = region;
        clearance.Inflate(edgeInset, edgeInset);
        var labels = optionLabel is not null ? new UIElement[] { optionLabel }
            : anchor is Border { Child: Panel textPanel } ? textPanel.Children.OfType<UIElement>() : [];
        foreach (var text in labels)
            if (text.Visibility == Visibility.Visible && clearance.IntersectsWith(text.TransformToAncestor(anchor).TransformBounds(new Rect(text.RenderSize))))
                return null;
        return region;
    }

    private void ClearParticleFeedback()
    {
        _feedbackGeneration++;
        ClearMilestoneFeedback();
        if (_feedbackParticles is not { } current) return;
        _feedbackParticles = null;
        current.Dots.Stop();
        current.Layer.Remove(current.Dots);
    }

    private void SystemAnimationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(SystemParameters.ClientAreaAnimation) or nameof(SystemParameters.HighContrast))) return;
        void ApplyAnimationPreference()
        {
            if (!SystemAllowsMotion)
            {
                DismissStartupCheck();
                ClearParticleFeedback();
            }
            RefreshShellMotionPreference(SystemAllowsMotion);
            RefreshBackgroundMotion();
        }
        if (Dispatcher.CheckAccess()) ApplyAnimationPreference();
        else Dispatcher.BeginInvoke(new Action(ApplyAnimationPreference));
    }

    private void PageScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ViewportWidthChange != 0 || e.ViewportHeightChange != 0) UpdatePageDecoration();
        if ((_feedbackParticles is not null || _milestoneFeedback is not null) &&
            (e.HorizontalChange != 0 || e.VerticalChange != 0 || e.ViewportWidthChange != 0 || e.ViewportHeightChange != 0))
            ClearParticleFeedback();
    }
}

internal sealed class FeedbackParticles : Adorner
{
    public const double AreaWidth = 40;
    public const double AreaHeight = 24;
    private const double Lifetime = 420;
    private const double FadeIn = 40;
    private static readonly DependencyProperty ElapsedProperty = DependencyProperty.Register(
        "Elapsed", typeof(double), typeof(FeedbackParticles), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Dot[] Dots =
    [
        new(3, new Point(16, 17), new Vector(-7, -6), 0, 240),
        new(4, new Point(21, 16), new Vector(0, -11), 20, 260),
        new(3, new Point(26, 18), new Vector(7, -7), 40, 240)
    ];

    private static readonly Dot[] ComboDots =
    [
        new(3, new Point(20, 18), new Vector(-15, -8), 0, 330),
        new(4, new Point(20, 18), new Vector(-10, -13), 10, 350),
        new(3, new Point(20, 18), new Vector(-4, -15), 30, 360),
        new(5, new Point(20, 18), new Vector(2, -15), 0, 380),
        new(3, new Point(20, 18), new Vector(8, -12), 40, 370),
        new(4, new Point(20, 18), new Vector(14, -7), 30, 350)
    ];

    private readonly Rect _area;
    private readonly Dot[] _dots;
    private readonly SolidColorBrush _fill;
    private readonly double _peak;
    private readonly QuadraticEase _movement = new() { EasingMode = EasingMode.EaseOut };

    public FeedbackParticles(UIElement adornedElement, Rect area, bool night, bool combo) : base(adornedElement)
    {
        _area = area;
        _dots = combo ? ComboDots : Dots;
        _peak = combo ? 0.80 : night ? 0.42 : 0.52;
        var brush = combo
            ? (Brush)Application.Current.FindResource("SuccessBrush")
            : new SolidColorBrush(night ? Color.FromRgb(0x91, 0xBD, 0xE8) : Color.FromRgb(0x44, 0x7D, 0xB4));
        _fill = (SolidColorBrush)brush.CloneCurrentValue();
        _fill.Freeze();
        IsHitTestVisible = false;
        Focusable = false;
    }

    public void Play(Action completed)
    {
        var duration = _dots == ComboDots ? Lifetime : 280;
        var clock = new DoubleAnimation(0, duration, TimeSpan.FromMilliseconds(duration));
        clock.Completed += (_, _) => completed();
        BeginAnimation(ElapsedProperty, clock);
    }

    public void Stop() => BeginAnimation(ElapsedProperty, null);

    protected override void OnRender(DrawingContext drawingContext)
    {
        var elapsed = (double)GetValue(ElapsedProperty);
        drawingContext.PushClip(new RectangleGeometry(_area));
        foreach (var dot in _dots)
        {
            var time = elapsed - dot.Delay;
            if (time <= 0 || time >= dot.Duration) continue;
            var opacity = (time < FadeIn ? time / FadeIn : (dot.Duration - time) / (dot.Duration - FadeIn)) * _peak;
            var center = _area.TopLeft + (Vector)dot.Start + dot.Distance * _movement.Ease(time / dot.Duration);
            drawingContext.PushOpacity(opacity);
            drawingContext.DrawEllipse(_fill, null, center, dot.Diameter / 2, dot.Diameter / 2);
            drawingContext.Pop();
        }
        drawingContext.Pop();
    }

    private readonly record struct Dot(double Diameter, Point Start, Vector Distance, double Delay, double Duration);
}
