using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private readonly Ellipse _firstGlow = new();
    private readonly Ellipse _secondGlow = new();
    private readonly Rectangle _arisaSilhouette = new();
    private bool _backgroundReady;
    private bool _archiveHasForegroundArisa;
    private bool? _backgroundPaletteIsDark;
    private double _motionScale = 1;
    private double _runningMotionScale;

    private void InitializePageDecoration()
    {
        _firstGlow.RenderTransform = new TranslateTransform();
        _secondGlow.RenderTransform = new TranslateTransform();
        var mask = new ImageBrush(new BitmapImage(new Uri("pack://application:,,,/QuizApp;component/Assets/Arisa/silhouette.png")))
            { Stretch = Stretch.Uniform };
        mask.Freeze();
        _arisaSilhouette.OpacityMask = mask;
        PageDecoration.Children.Add(_firstGlow);
        PageDecoration.Children.Add(_secondGlow);
        PageDecoration.Children.Add(_arisaSilhouette);
        _backgroundReady = true;
    }

    private void PageDecoration_SizeChanged(object sender, SizeChangedEventArgs args) => UpdatePageDecoration();

    private void PageDecoration_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs args) => RefreshBackgroundMotion();

    private void UpdatePageDecoration()
    {
        if (!_backgroundReady) return;
        var viewport = PageScroll.Template?.FindName("PART_ScrollContentPresenter", PageScroll) as FrameworkElement;
        var width = viewport is { ActualWidth: > 0 } ? viewport.ActualWidth : PageDecoration.ActualWidth;
        var height = viewport is { ActualHeight: > 0 } ? viewport.ActualHeight : PageDecoration.ActualHeight;
        if (width <= 0 || height <= 0) return;
        var narrow = width < 784 || height < 440;
        _motionScale = narrow ? 0.5 : 1;

        if (_backgroundPaletteIsDark != _night)
        {
            _backgroundPaletteIsDark = _night;
            _firstGlow.Fill = GlowBrush(_night ? Color.FromRgb(0x47, 0x68, 0x9F) : Color.FromRgb(0x81, 0xCE, 0xDA));
            _secondGlow.Fill = GlowBrush(_night ? Color.FromRgb(0x60, 0x56, 0x8D) : Color.FromRgb(0x9C, 0xBF, 0xEA));
            _arisaSilhouette.Fill = new SolidColorBrush(_night ? Color.FromRgb(0x84, 0x95, 0xC6) : Color.FromRgb(0x52, 0x7E, 0x9C));
        }

        var practice = _page == "练习";
        var statistics = _page == "数据统计";
        var weight = _page switch { "练习" => 0.72, "数据统计" or "开始刷题" or "存档" => 0.85, _ => 1.0 };
        if (narrow) weight *= 0.65;
        _firstGlow.Visibility = _secondGlow.Visibility = _settings.BackgroundGlow ? Visibility.Visible : Visibility.Collapsed;
        _firstGlow.Opacity = (_night ? 0.22 : 0.24) * weight;
        _secondGlow.Opacity = (_night ? 0.19 : 0.20) * weight;
        PlaceGlow(_firstGlow, Math.Min(640, 0.78 * width), Math.Min(354, 0.56 * height),
            (statistics ? 0.17 : 0.26) * width, (practice ? 0.32 : statistics ? 0.30 : 0.24) * height);
        PlaceGlow(_secondGlow, Math.Min(510, 0.62 * width), Math.Min(328, 0.52 * height), 0.80 * width, 0.77 * height);

        var foreground = _page == "开始刷题" || _page == "存档" && _archiveHasForegroundArisa;
        _arisaSilhouette.Visibility = _settings.ShowArisa && !narrow && !foreground ? Visibility.Visible : Visibility.Collapsed;
        _arisaSilhouette.Height = practice ? 144 : 172;
        _arisaSilhouette.Width = _arisaSilhouette.Height * 338 / 512;
        _arisaSilhouette.Opacity = practice ? (_night ? 0.065 : 0.080) : (_night ? 0.085 : 0.105);
        Canvas.SetLeft(_arisaSilhouette, width - _arisaSilhouette.Width - (practice ? 6 : 8));
        Canvas.SetTop(_arisaSilhouette, height - _arisaSilhouette.Height - 8);
        RefreshBackgroundMotion();
    }

    private static void PlaceGlow(Ellipse glow, double width, double height, double x, double y)
    {
        glow.Width = width;
        glow.Height = height;
        Canvas.SetLeft(glow, x - width / 2);
        Canvas.SetTop(glow, y - height / 2);
    }

    private static RadialGradientBrush GlowBrush(Color color)
    {
        var brush = new RadialGradientBrush();
        brush.GradientStops.Add(new GradientStop(color, 0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(107, color.R, color.G, color.B), 0.55));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1));
        brush.Freeze();
        return brush;
    }

    private void RefreshBackgroundMotion()
    {
        if (!_backgroundReady) return;
        if (!PageDecoration.IsVisible || WindowState == WindowState.Minimized ||
            !_settings.BackgroundGlow || !SystemParameters.ClientAreaAnimation)
        {
            StopBackgroundMotion();
            return;
        }
        if (_runningMotionScale == _motionScale) return;
        _runningMotionScale = _motionScale;
        AnimateGlow((TranslateTransform)_firstGlow.RenderTransform, 32 * _motionScale, 10 * _motionScale, 19);
        AnimateGlow((TranslateTransform)_secondGlow.RenderTransform, -24 * _motionScale, -12 * _motionScale, 23);
    }

    private static void AnimateGlow(TranslateTransform transform, double x, double y, double seconds)
    {
        DoubleAnimation Track(double end) => new(0, end, TimeSpan.FromSeconds(seconds))
        {
            AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        transform.BeginAnimation(TranslateTransform.XProperty, Track(x));
        transform.BeginAnimation(TranslateTransform.YProperty, Track(y));
    }

    private void StopBackgroundMotion()
    {
        if (_runningMotionScale == 0) return;
        _runningMotionScale = 0;
        foreach (var glow in new[] { _firstGlow, _secondGlow })
        {
            var transform = (TranslateTransform)glow.RenderTransform;
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.BeginAnimation(TranslateTransform.YProperty, null);
        }
    }
}
