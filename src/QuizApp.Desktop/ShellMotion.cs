using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private ThemeReveal? _themeReveal;
    private ImportLightSheets? _importPreviewMotion;
    private ImportLightSheets? _importSuccessMotion;

    private static bool SystemAllowsMotion => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
    private bool CanPlayShellMotion => SystemAllowsMotion && !_closeAttemptRunning && !_allowClose &&
        WindowState != WindowState.Minimized && IsVisible;
    private bool CanPlayImportMotion => CanPlayShellMotion && _settings.ImportDragMotionEnabled;

    private void RefreshShellMotionPreference(bool allowed)
    {
        if (!allowed) ClearShellMotion();
    }

    private void ClearShellMotion()
    {
        ClearThemeTransition();
        ClearImportMotion();
    }

    private void RevealSavedTheme()
    {
        ClearThemeTransition();
        BitmapSource? oldView = null;
        if (CanPlayShellMotion && _settings.ThemeTransitionEnabled)
        {
            try { oldView = ThemeReveal.Capture(ShellLayout); }
            catch (Exception ex) when (ThemeReveal.CanFallBack(ex)) { }
        }

        ApplyTheme();
        if (oldView is null) return;
        try
        {
            void ClearIfCurrent(ThemeReveal effect)
            {
                if (ReferenceEquals(_themeReveal, effect)) ClearThemeTransition();
            }
            var reveal = new ThemeReveal(oldView, _night, ClearIfCurrent);
            _themeReveal = reveal;
            ThemeMotionLayer.Children.Add(reveal);
            reveal.Play(TimeSpan.FromMilliseconds(600), () => ClearIfCurrent(reveal));
        }
        catch (Exception ex) when (ThemeReveal.CanFallBack(ex)) { ClearThemeTransition(); }
    }

    private void ClearThemeTransition()
    {
        if (_themeReveal is not { } reveal) return;
        _themeReveal = null;
        reveal.Stop();
        ThemeMotionLayer.Children.Remove(reveal);
    }

    private void SetBankDropOutline(bool eligible) =>
        BankDropOutline.Visibility = eligible && CanPlayImportMotion ? Visibility.Visible : Visibility.Hidden;

    private ImportLightSheets CreateImportLightSheets(bool closing) =>
        new(((SolidColorBrush)FindResource("AccentBrush")).Color, closing);

    private void PlayImportSuccess(ImportLightSheets motion)
    {
        ClearImportSuccessMotion();
        _importSuccessMotion = motion;
        motion.Play(TimeSpan.FromMilliseconds(150), () =>
        {
            if (ReferenceEquals(_importSuccessMotion, motion)) ClearImportSuccessMotion();
        });
    }

    private void ClearImportMotion()
    {
        SetBankDropOutline(false);
        ClearImportPreviewMotion();
        ClearImportSuccessMotion();
    }

    private void ClearImportPreviewMotion()
    {
        if (_importPreviewMotion is not { } motion) return;
        _importPreviewMotion = null;
        motion.Visibility = Visibility.Hidden;
        motion.Stop();
    }

    private void ClearImportSuccessMotion()
    {
        if (_importSuccessMotion is not { } motion) return;
        _importSuccessMotion = null;
        motion.Visibility = Visibility.Hidden;
        motion.Stop();
    }
}

internal abstract class ShellMotionSurface : FrameworkElement
{
    internal static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(ShellMotionSurface),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    protected ShellMotionSurface()
    {
        IsHitTestVisible = false;
        Focusable = false;
        ClipToBounds = true;
    }

    protected double Progress => (double)GetValue(ProgressProperty);

    internal void Play(TimeSpan duration, Action? completed = null)
    {
        var animation = new DoubleAnimation(0, 1, new Duration(duration));
        animation.Completed += (_, _) =>
        {
            SetValue(ProgressProperty, 1.0);
            Stop();
            completed?.Invoke();
        };
        BeginAnimation(ProgressProperty, animation);
    }

    internal void Stop() => BeginAnimation(ProgressProperty, null);
}

internal sealed class ThemeReveal(BitmapSource oldView, bool toNight, Action<ThemeReveal> renderFailed) : ShellMotionSurface
{
    private const int MaxFramePixels = 2_073_600;
    private const int MaxFrameSide = 2048;

    internal static BitmapSource? Capture(FrameworkElement source)
    {
        var size = source.RenderSize;
        if (size.Width < 1 || size.Height < 1 || !source.IsArrangeValid) return null;
        var dpi = VisualTreeHelper.GetDpi(source);
        var width = size.Width * dpi.DpiScaleX;
        var height = size.Height * dpi.DpiScaleY;
        var scale = Math.Min(1, Math.Sqrt(MaxFramePixels / (width * height)));
        scale = Math.Min(scale, MaxFrameSide / Math.Max(width, height));
        var pixelsX = Math.Max(1, (int)Math.Floor(width * scale));
        var pixelsY = Math.Max(1, (int)Math.Floor(height * scale));
        var frame = new RenderTargetBitmap(pixelsX, pixelsY, pixelsX * 96.0 / size.Width,
            pixelsY * 96.0 / size.Height, PixelFormats.Pbgra32);
        frame.Render(source);
        frame.Freeze();
        return frame;
    }

    internal static bool CanFallBack(Exception ex) =>
        ex is ArgumentException or InvalidOperationException or ExternalException or OutOfMemoryException;

    protected override void OnRender(DrawingContext dc)
    {
        try { DrawOldView(dc); }
        catch (Exception ex) when (CanFallBack(ex))
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => renderFailed(this)));
        }
    }

    private void DrawOldView(DrawingContext dc)
    {
        var bounds = new Rect(RenderSize);
        var slant = Math.Min(bounds.Width * 0.32, bounds.Height * 0.47);
        var edge = -2 + (bounds.Width + slant + 4) * Progress;
        var far = bounds.Width + slant + 4;

        // Rotating the clip by 180 degrees reverses the reveal without rotating the snapshot.
        Point Map(double x, double y) => toNight ? new(x, y) : new(bounds.Width - x, bounds.Height - y);
        var clip = new StreamGeometry();
        using (var shape = clip.Open())
        {
            shape.BeginFigure(Map(edge, 0), isFilled: true, isClosed: true);
            shape.LineTo(Map(far, 0), isStroked: false, isSmoothJoin: false);
            shape.LineTo(Map(far, bounds.Height), isStroked: false, isSmoothJoin: false);
            shape.LineTo(Map(edge - slant, bounds.Height), isStroked: false, isSmoothJoin: false);
        }
        clip.Freeze();
        dc.PushClip(clip);
        try { dc.DrawImage(oldView, bounds); }
        finally { dc.Pop(); }
    }
}

internal sealed class ImportLightSheets : ShellMotionSurface
{
    private readonly bool _closing;
    private readonly SolidColorBrush[] _fills;
    private readonly Pen[] _edges;
    private readonly Pen _detail;

    internal ImportLightSheets(Color accent, bool closing)
    {
        _closing = closing;
        Width = closing ? 112 : 104;
        Height = closing ? 54 : 48;
        _fills = [Tint(accent, 30), Tint(accent, 42), Tint(accent, 55)];
        _edges = [new Pen(Tint(accent, 104), 1), new Pen(Tint(accent, 145), 1),
            new Pen(Tint(accent, 220), 1.25)];
        _detail = new Pen(Tint(accent, 155), 1);
    }

    private static SolidColorBrush Tint(Color accent, byte alpha)
    {
        accent.A = alpha;
        var brush = new SolidColorBrush(accent);
        brush.Freeze();
        return brush;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var progress = Progress;
        var spread = _closing ? 1 - progress : Math.Max(0, 1 - progress / 0.47);
        var opening = _closing ? 1 - progress : Math.Clamp((progress - 0.38) / 0.62, 0, 1);
        opening = opening * (2 - opening);
        var opacity = _closing ? 1 - progress * progress : Math.Min(1, progress * 5);
        if (opacity <= 0) return;
        dc.PushOpacity(opacity);
        var center = new Point(RenderSize.Width / 2, RenderSize.Height / 2);
        for (var layer = 0; layer < 3; layer++)
        {
            var offset = 2 - layer;
            var x = center.X + offset * (2 + 9 * spread + opening * 4);
            var y = center.Y - offset * (2 + 4 * spread);
            var width = 37 + 8 * opening;
            var sheet = new Rect(x - width / 2, y - 12, width, 24);
            dc.PushTransform(new RotateTransform(offset * (2 + 9 * spread + 4 * opening), x, y));
            dc.DrawRoundedRectangle(_fills[layer], _edges[layer], sheet, 3, 3);
            if (layer == 2)
            {
                dc.DrawLine(_detail, new Point(sheet.Left + 8, y - 8), new Point(sheet.Left + 8, y + 8));
                dc.DrawLine(_detail, new Point(sheet.Left + 14, y - 3), new Point(sheet.Right - 6, y - 3));
                dc.DrawLine(_detail, new Point(sheet.Left + 14, y + 2), new Point(sheet.Right - 12, y + 2));
            }
            dc.Pop();
        }
        dc.Pop();
    }
}
