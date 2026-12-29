using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QuizApp.Contracts;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private void AddPrompt(Panel card, PromptView prompt)
    {
        card.Children.Add(new TextBlock
        {
            Text = prompt.Stem, FontSize = 21, LineHeight = 30, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            FontWeight = FontWeights.Medium, Margin = new Thickness(0, 2, 0, 16)
        });
        AddMedia(card, prompt.StemMedia, prompt.Assets);
    }

    private void AddOptionRow(Panel target, PromptView prompt, OptionDto option, FrameworkElement selector)
    {
        if (option.Media is not { Count: > 0 })
        {
            target.Children.Add(selector);
            return;
        }

        // The selector covers the row. Its label and the preview buttons are laid out in a separate
        // layer so only the preview buttons intercept input over the selector.
        var row = new Grid { Margin = selector.Margin };
        var content = new StackPanel();
        TextBlock label;
        Thickness padding;
        if (selector is ContentControl choice)
        {
            label = (TextBlock)choice.Content;
            choice.Content = null;
            padding = choice.Padding;
            label.SetBinding(TextBlock.FontWeightProperty, new Binding(nameof(Control.FontWeight)) { Source = choice });
            label.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(Control.Foreground)) { Source = choice });
        }
        else
        {
            var display = (Border)selector;
            label = (TextBlock)display.Child;
            display.Child = null;
            padding = display.Padding;
        }
        content.Margin = new Thickness(padding.Left + 1, padding.Top + 1, padding.Right + 1, padding.Bottom + 1);
        selector.Margin = new Thickness(0);
        content.Children.Add(label);
        AddMedia(content, option.Media, prompt.Assets, UiStrings.Text("选项 ") + option.Id);
        foreach (var text in content.Children.OfType<TextBlock>())
            text.IsHitTestVisible = false;

        row.Children.Add(selector);
        row.Children.Add(content);
        target.Children.Add(row);
    }

    private (FrameworkElement Row, TextBlock Label)? AddReadOnlyOptions(Panel card, PromptView prompt,
        AnswerInput? submitted, FeedbackView? feedback, int streak = 0)
    {
        (FrameworkElement Row, TextBlock Label)? correctOption = null;
        foreach (var option in prompt.Options)
        {
            var selected = submitted?.OptionIds?.Contains(option.Id) == true;
            var correct = feedback?.Answer?.OptionIds?.Contains(option.Id) == true;
            var incorrect = selected && !correct && feedback?.IsCorrect == false;
            var state = correct ? UiStrings.Text("正确选项") : incorrect ? UiStrings.Text("选错") : "";
            if (selected) state = state.Length == 0 ? UiStrings.Text("已选") : UiStrings.Text("已选 · ") + state;
            var tone = correct ? "Success" : incorrect ? "Error" : selected ? "Accent" : null;
            if (selected && correct && streak > 1)
                state += L($" · 连对 {streak} 题", $" · {streak} in a row", $" · {streak} 問連続正解");
            var label = OptionText(state.Length == 0 ? DisplayOption(option) : $"{DisplayOption(option)}　〔{state}〕");
            label.HorizontalAlignment = HorizontalAlignment.Left;
            label.TextWrapping = TextWrapping.Wrap;
            var row = new Border
            {
                Child = label,
                MinHeight = 44, CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1), Padding = new Thickness(14, 8, 14, 8),
                Margin = new Thickness(0, 0, 0, 8),
                Background = (Brush)FindResource(tone is null ? "SurfaceBrush" : tone + "SoftBrush"),
                BorderBrush = (Brush)FindResource(tone is null ? "LineBrush" : tone + "Brush")
            };
            AddOptionRow(card, prompt, option, row);
            if (selected && correct) correctOption = ((FrameworkElement)card.Children[^1], label);
        }
        return correctOption;
    }

    private static TextBlock OptionText(string text) => new()
    {
        Text = text, FontSize = 16, LineHeight = 24, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        VerticalAlignment = VerticalAlignment.Center
    };

    private static (string Title, string Tone) FeedbackStatus(FeedbackView feedback) => feedback.State switch
    {
        AnswerState.Skipped => (UiStrings.Text("↷ 已跳过"), "pending"),
        AnswerState.PendingSelfReview => (UiStrings.Text("◷ 等待自评"), "pending"),
        AnswerState.Graded when feedback.IsCorrect is null => (UiStrings.Text("裁定不详"), "pending"),
        _ => feedback.IsCorrect switch
        {
            true => (UiStrings.Text("✓ 回答正确"), "correct"),
            false => (UiStrings.Text("× 回答错误"), "error"),
            _ => (UiStrings.Text("已提交"), "pending")
        }
    };

    private FrameworkElement AddFeedback(Panel card, PromptView prompt, FeedbackView feedback, AnswerInput? submitted,
        bool showReviewedPoints, int streak = 0, bool showVerdict = true)
    {
        var answer = FeedbackText(UiStrings.Text("你的作答　") + SubmittedAnswerText(prompt, submitted), topMargin: 12);
        FrameworkElement focus = answer;
        if (showVerdict)
        {
            var (title, tone) = FeedbackStatus(feedback);
            if (streak > 1) title += L($" · 连对 {streak} 题", $" · {streak} in a row", $" · {streak} 問連続正解");
            focus = Notice(title, UiStrings.Text("已保存本轮作答。"), tone);
            card.Children.Add(focus);
        }
        card.Children.Add(answer);
        card.Children.Add(SectionLabel(UiStrings.Text("参考答案")));
        card.Children.Add(FeedbackText(PromptAnswerText(prompt, feedback.Answer)));
        if (!string.IsNullOrWhiteSpace(feedback.Explanation) || feedback.ExplanationMedia.Count > 0)
        {
            card.Children.Add(SectionLabel(UiStrings.Text("解析")));
            if (!string.IsNullOrWhiteSpace(feedback.Explanation))
                card.Children.Add(FeedbackText(feedback.Explanation));
            AddMedia(card, feedback.ExplanationMedia, prompt.Assets);
        }
        if (showReviewedPoints && prompt.Type == QuestionType.Short && feedback.Answer?.Points is { Count: > 0 } points)
        {
            card.Children.Add(SectionLabel(UiStrings.Text("自评得分点")));
            foreach (var point in points)
            {
                var met = feedback.MetPointIds.Contains(point.Id);
                var line = FeedbackText($"{(met ? UiStrings.Text("✓ 已勾选") : UiStrings.Text("○ 未勾选"))}　{point.Text}", topMargin: 4);
                line.Foreground = (Brush)FindResource(met ? "SuccessBrush" : "MutedBrush");
                card.Children.Add(line);
            }
        }

        return focus;
    }

    private static TextBlock SectionLabel(string text) => new()
    {
        Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 4)
    };

    private void AddMedia(Panel target, IReadOnlyList<MediaRef>? refs, IReadOnlyList<AssetDto>? assets, string context = "", Window? previewOwner = null)
    {
        foreach (var media in refs ?? [])
        {
            var caption = string.IsNullOrWhiteSpace(media.Alt) ? UiStrings.Text("图片") : media.Alt;
            var asset = assets?.FirstOrDefault(candidate => candidate.Id == media.AssetId);
            if (asset is null)
            {
                AddMediaError(target, L($"图片资源缺失　{caption}", $"Missing image: {caption}", $"画像が見つかりません：{caption}"));
                continue;
            }
            BitmapImage bitmap;
            try
            {
                using var stream = new MemoryStream(Convert.FromBase64String(asset.DataBase64));
                bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
            }
            catch (Exception ex) when (ex is FormatException or IOException or NotSupportedException or ArgumentException or InvalidOperationException)
            {
                AddMediaError(target, L($"图片无法解码　{caption}", $"Could not decode image: {caption}", $"画像を読み込めません：{caption}"));
                continue;
            }

            var preview = new Button
            {
                Content = new Image
                {
                    Source = bitmap, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
                    MaxWidth = Math.Min(360, bitmap.PixelWidth), MaxHeight = Math.Min(220, bitmap.PixelHeight),
                    IsHitTestVisible = false
                },
                HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(5), MinHeight = 32,
                Margin = new Thickness(0, 4, 0, 4), ToolTip = UiStrings.Text("查看原图")
            };

            var accessibleCaption = string.IsNullOrEmpty(context) ? caption : $"{context} {caption}";
            AutomationProperties.SetName(preview, UiStrings.Text("查看图片　") + accessibleCaption);
            preview.Click += (_, _) => ShowImagePreview(preview, bitmap, caption, previewOwner);
            target.Children.Add(preview);
            if (!string.IsNullOrWhiteSpace(media.Alt))
            {
                var alt = FeedbackText(media.Alt);
                alt.FontSize = 13;
                alt.Foreground = (Brush)FindResource("MutedBrush");
                alt.Margin = new Thickness(0, 0, 0, 8);
                target.Children.Add(alt);
            }
        }
    }

    private void AddMediaError(Panel target, string text)
    {
        var error = FeedbackText(text, topMargin: 4);
        error.Foreground = (Brush)FindResource("ErrorBrush");
        target.Children.Add(error);
    }

    private void ShowImagePreview(Button launcher, BitmapSource bitmap, string caption, Window? previewOwner = null)
    {
        var owner = previewOwner ?? this;
        var horizontal = PageScroll.HorizontalOffset;
        var vertical = PageScroll.VerticalOffset;
        var window = new Window
        {
            Title = caption, Owner = owner, Width = Math.Min(940, owner.ActualWidth), Height = Math.Min(700, owner.ActualHeight),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)FindResource("CanvasBrush"), Foreground = (Brush)FindResource("TextBrush"),
            FontFamily = FontFamily, FontSize = FontSize, UseLayoutRounding = true
        };
        var image = new Image { Source = bitmap, Stretch = Stretch.Uniform };
        var viewport = new ScrollViewer
        {
            Content = image, HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(viewport, UiStrings.Text("图片查看区域"));
        var (modes, original) = Segments(UiStrings.Text("适应窗口"), UiStrings.Text("原始尺寸"));
        var toolbar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var close = new Button { Content = UiStrings.Text("关闭"), VerticalAlignment = VerticalAlignment.Top, IsCancel = true };
        DockPanel.SetDock(close, Dock.Right);
        toolbar.Children.Add(close);
        toolbar.Children.Add(modes);

        void ApplyImageSize(DpiScale dpi)
        {
            var atOriginalSize = original.IsChecked == true;
            // At original size, one source pixel occupies one display pixel.
            image.Width = atOriginalSize ? bitmap.PixelWidth / dpi.DpiScaleX : double.NaN;
            image.Height = atOriginalSize ? bitmap.PixelHeight / dpi.DpiScaleY : double.NaN;
            viewport.HorizontalScrollBarVisibility = atOriginalSize ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            viewport.VerticalScrollBarVisibility = atOriginalSize ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            viewport.ScrollToHorizontalOffset(0);
            viewport.ScrollToVerticalOffset(0);
        }

        original.Checked += (_, _) => ApplyImageSize(VisualTreeHelper.GetDpi(window));
        original.Unchecked += (_, _) => ApplyImageSize(VisualTreeHelper.GetDpi(window));
        window.DpiChanged += (_, e) => ApplyImageSize(e.NewDpi);
        ApplyImageSize(VisualTreeHelper.GetDpi(window));
        var layout = new DockPanel { Margin = new Thickness(18) };
        DockPanel.SetDock(toolbar, Dock.Top);
        layout.Children.Add(toolbar);
        layout.Children.Add(viewport);
        window.Content = layout;
        window.Loaded += (_, _) => modes.Children[0].Focus();
        window.ShowDialog();

        if (!launcher.IsLoaded || !launcher.IsEnabled) return;
        launcher.Focus();
        if (previewOwner is not null) return;
        // Keyboard focus can scroll its target into view. Restore the saved offsets after that request.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (!launcher.IsLoaded) return;
            PageScroll.ScrollToHorizontalOffset(horizontal);
            PageScroll.ScrollToVerticalOffset(vertical);
        }));
    }
}
