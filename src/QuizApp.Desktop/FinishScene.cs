using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using QuizApp.Contracts;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private FrameworkElement BuildFinishScene(SessionView session, int bestCorrectStreak)
    {
        var graded = session.Correct + session.Wrong;
        var culture = CultureInfo.GetCultureInfo(L("zh-CN", "en-US", "ja-JP"));
        var accuracy = graded == 0 ? "—" : ((double)session.Correct / graded).ToString("0.#%", culture);
        return new FinishScene(ArisaToggle, _settings.ParticleFeedbackEnabled,
            L("本轮完成", "Session complete", "練習完了"),
            L("正确率", "Accuracy", "正答率"), accuracy,
            L("最高连对", "Best streak", "最多連続正解"), bestCorrectStreak.ToString(culture));
    }
}

internal sealed class FinishScene : Grid
{
    private readonly Grid _art = new() { Width = 148, Height = 148 };
    private readonly Rectangle _silhouette = new() { Opacity = 0 };
    private readonly Image _portrait = new() { Stretch = Stretch.Uniform };
    private readonly Border _card = new()
    {
        CornerRadius = new CornerRadius(13), BorderThickness = new Thickness(1),
        Padding = new Thickness(17, 10, 17, 13), VerticalAlignment = VerticalAlignment.Center,
        RenderTransformOrigin = new Point(0.5, 0.5)
    };
    private readonly Canvas _sparks = new();
    private readonly ScaleTransform _scale = new();
    private readonly TranslateTransform _offset = new();
    private readonly List<(TextBlock Text, string Brush)> _textColors = [];
    private readonly bool _particlesEnabled;
    private Storyboard? _entrance;
    private bool _shown;

    internal FinishScene(ToggleButton arisaToggle, bool particlesEnabled, string heading,
        string accuracyLabel, string accuracy, string streakLabel, string streak)
    {
        _particlesEnabled = particlesEnabled;
        IsHitTestVisible = false;
        Focusable = false;
        ClipToBounds = true;
        Margin = new Thickness(0, 10, 0, 2);
        AutomationProperties.SetAutomationId(this, "FinishScene");
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { MaxWidth = 348 });

        _art.SetBinding(VisibilityProperty, new Binding(nameof(ToggleButton.IsChecked))
            { Source = arisaToggle, Converter = new BooleanToVisibilityConverter() });
        _silhouette.SetResourceReference(Shape.FillProperty, "AccentBrush");
        _silhouette.OpacityMask = new ImageBrush(LoadArt("silhouette")) { Stretch = Stretch.Uniform };
        _portrait.Source = LoadArt("complete");
        _art.Children.Add(_silhouette);
        _art.Children.Add(_portrait);
        Children.Add(_art);
        SizeChanged += (_, args) =>
        {
            var side = Math.Min(148, args.NewSize.Width * 0.29);
            _art.Width = _art.Height = side;
        };

        var contents = new StackPanel();
        contents.Children.Add(Label(heading, 16, FontWeights.SemiBold, "TextBrush"));
        var metrics = new Grid { Margin = new Thickness(0, 9, 0, 0) };
        metrics.ColumnDefinitions.Add(new ColumnDefinition());
        metrics.ColumnDefinitions.Add(new ColumnDefinition());
        AddMetric(metrics, 0, accuracyLabel, accuracy);
        AddMetric(metrics, 1, streakLabel, streak);
        contents.Children.Add(metrics);
        _card.Child = contents;
        _card.RenderTransform = new TransformGroup { Children = { _scale, _offset } };
        SetColumn(_card, 1);
        Children.Add(_card);
        SetColumnSpan(_sparks, 2);
        Children.Add(_sparks);
        ApplyContrast();

        Loaded += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged += SystemPreferencesChanged;
            ApplyContrast();
            if (_shown) return;
            _shown = true;
            if (_art.IsVisible && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast)
                PlayEntrance();
        };
        _art.IsVisibleChanged += (_, _) => { if (!_art.IsVisible) EndEntrance(); };
        Unloaded += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged -= SystemPreferencesChanged;
            EndEntrance();
        };
    }

    private static BitmapImage LoadArt(string pose)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.UriSource = new Uri($"pack://application:,,,/QuizApp;component/Assets/Arisa/{pose}.png");
        bitmap.DecodePixelHeight = 384;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private void AddMetric(Grid grid, int column, string label, string value)
    {
        var metric = new StackPanel { Margin = new Thickness(column == 0 ? 0 : 8, 0, 0, 0) };
        metric.Children.Add(Label(label, 13, FontWeights.Normal, "MutedBrush"));
        metric.Children.Add(Label(value, 26, FontWeights.SemiBold, "AccentBrush"));
        SetColumn(metric, column);
        grid.Children.Add(metric);
    }

    private TextBlock Label(string text, double size, FontWeight weight, string brush)
    {
        var label = new TextBlock { Text = text, FontSize = size, FontWeight = weight, TextWrapping = TextWrapping.Wrap };
        _textColors.Add((label, brush));
        return label;
    }

    private void ApplyContrast()
    {
        var high = SystemParameters.HighContrast;
        _card.SetResourceReference(Border.BackgroundProperty, high ? SystemColors.WindowBrushKey : "AccentSoftBrush");
        _card.SetResourceReference(Border.BorderBrushProperty, high ? SystemColors.WindowTextBrushKey : "LineBrush");
        foreach (var (text, brush) in _textColors)
            text.SetResourceReference(TextBlock.ForegroundProperty, high ? SystemColors.WindowTextBrushKey : brush);
    }

    private void SystemPreferencesChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(SystemParameters.HighContrast) or nameof(SystemParameters.ClientAreaAnimation))) return;
        void Update()
        {
            ApplyContrast();
            if (SystemParameters.HighContrast || !SystemParameters.ClientAreaAnimation) EndEntrance();
        }
        if (Dispatcher.CheckAccess()) Update();
        else Dispatcher.BeginInvoke(new Action(Update));
    }

    private void PlayEntrance()
    {
        if (_card.ActualWidth <= 0 || _card.ActualHeight <= 0) return;
        // The check on complete.png is halfway across and three quarters down the square portrait.
        var hand = _portrait.TranslatePoint(new Point(_portrait.ActualWidth * 0.505, _portrait.ActualHeight * 0.77), this);
        var center = _card.TranslatePoint(new Point(_card.ActualWidth / 2, _card.ActualHeight / 2), this);
        var bookWidth = _portrait.ActualWidth * 0.20;
        var animation = new Storyboard { FillBehavior = FillBehavior.Stop };
        Track(animation, _silhouette, OpacityProperty, (0, .40), (95, .54), (420, 0));
        Track(animation, _portrait, OpacityProperty, (0, 0), (85, 0), (435, 1));
        Track(animation, _card, OpacityProperty, (0, 0), (330, 0), (476, 1));
        Track(animation, _scale, ScaleTransform.ScaleXProperty, (0, bookWidth / _card.ActualWidth),
            (330, bookWidth / _card.ActualWidth), (875, 1));
        Track(animation, _scale, ScaleTransform.ScaleYProperty, (0, bookWidth / _card.ActualHeight),
            (330, bookWidth / _card.ActualHeight), (810, 1));
        Track(animation, _offset, TranslateTransform.XProperty, (0, hand.X - center.X), (330, hand.X - center.X), (875, 0));
        Track(animation, _offset, TranslateTransform.YProperty, (0, hand.Y - center.Y), (330, hand.Y - center.Y), (810, 0));
        if (_particlesEnabled) AddSparks(animation, hand);
        _entrance = animation;
        animation.Completed += (_, _) => EndEntrance();
        animation.Begin(this, true);
    }

    private void AddSparks(Storyboard animation, Point hand)
    {
        var blue = new SolidColorBrush(Color.FromRgb(0x70, 0x94, 0xDF));
        var violet = new SolidColorBrush(Color.FromRgb(0xA2, 0x83, 0xCC));
        foreach (var (x, y, size, brush) in new[] { (-19, -18, 3, blue), (1, -25, 4, violet),
                     (18, -14, 3, blue), (17, 6, 2, violet) })
        {
            var move = new TranslateTransform();
            var dot = new Ellipse { Width = size, Height = size, Fill = brush, Opacity = 0, RenderTransform = move };
            Canvas.SetLeft(dot, hand.X - size / 2.0);
            Canvas.SetTop(dot, hand.Y - size / 2.0);
            _sparks.Children.Add(dot);
            Track(animation, move, TranslateTransform.XProperty, (0, 0), (340, 0), (720, x));
            Track(animation, move, TranslateTransform.YProperty, (0, 0), (340, 0), (720, y));
            Track(animation, dot, OpacityProperty, (0, 0), (340, 0), (420, .68), (720, 0));
        }
    }

    private static void Track(Storyboard scene, DependencyObject target, DependencyProperty property,
        params (int Milliseconds, double Value)[] frames)
    {
        var track = new DoubleAnimationUsingKeyFrames();
        var easing = new CubicEase { EasingMode = EasingMode.EaseInOut };
        foreach (var (milliseconds, value) in frames)
            track.KeyFrames.Add(new EasingDoubleKeyFrame(value, TimeSpan.FromMilliseconds(milliseconds), easing));
        Storyboard.SetTarget(track, target);
        Storyboard.SetTargetProperty(track, new PropertyPath(property));
        scene.Children.Add(track);
    }

    private void EndEntrance()
    {
        _entrance?.Remove(this);
        _entrance = null;
        _sparks.Children.Clear();
    }
}
