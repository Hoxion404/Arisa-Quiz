using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using QuizApp.Contracts;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private DispatcherTimer? _pomodoroTimer;
    private Popup? _timerPanel;
    private TextBlock? _timerReadout;
    private TextBlock? _focusTotal;
    private Button? _timerStart;
    private bool _breakPhase;
    private bool _timerFinished;
    private DateTimeOffset? _timerDeadline;
    private TimeSpan? _timerRemaining;
    private PomodoroPreset? _runningPreset;
    private Popup? _tomatoNotice;
    private DispatcherTimer? _tomatoDismiss;
    private long _pendingFocusMilliseconds;

    private TimeSpan PresetDuration() => TimeSpan.FromMinutes(Math.Clamp(_breakPhase
        ? _runningPreset?.BreakMinutes ?? _settings.BreakMinutes
        : _runningPreset?.FocusMinutes ?? _settings.FocusMinutes, 1, 180));

    private TimeSpan TimerRemaining(DateTimeOffset now) =>
        _timerDeadline is { } deadline ? deadline - now : _timerRemaining ?? PresetDuration();

    private void TimerButton_Click(object sender, RoutedEventArgs e)
    {
        if (_timerPanel?.IsOpen == true) { _timerPanel.IsOpen = false; return; }
        var body = new StackPanel { Width = 250 };
        body.Children.Add(new TextBlock { Text = L("番茄钟", "Pomodoro"), FontSize = 17, FontWeight = FontWeights.SemiBold });
        var presets = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        body.Children.Add(presets);
        _focusTotal = new TextBlock();
        body.Children.Add(_focusTotal);
        _timerReadout = new TextBlock { FontSize = 30, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 7) };
        body.Children.Add(_timerReadout);
        var actions = new WrapPanel();
        _timerStart = new Button { Margin = new Thickness(0, 0, 6, 0) };
        _timerStart.Click += (_, _) => ToggleTimer();
        actions.Children.Add(_timerStart);
        var reset = new Button { Content = L("重置", "Reset") };
        reset.Click += (_, _) => ResetPomodoro();
        actions.Children.Add(reset);
        body.Children.Add(actions);
        var presetName = new TextBox { MaxLength = 60 };
        var focus = new TextBox { Text = _settings.FocusMinutes.ToString(CultureInfo.CurrentCulture), MaxLength = 3 };
        var rest = new TextBox { Text = _settings.BreakMinutes.ToString(CultureInfo.CurrentCulture), MaxLength = 3 };
        body.Children.Add(Labeled(L("方案名称", "Preset name", "プラン名"), presetName));
        body.Children.Add(Labeled(L("专注时长（分钟）", "Focus length (minutes)"), focus));
        body.Children.Add(Labeled(L("休息时长（分钟）", "Break length (minutes)"), rest));
        var save = new Button { Content = L("保存方案", "Save preset", "プランを保存"), Margin = new Thickness(0, 8, 0, 0) };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("ErrorBrush") };
        save.Click += async (_, _) =>
        {
            var name = presetName.Text.Trim();
            if (name.Length == 0)
            {
                error.Text = L("请输入方案名称。", "Enter a preset name.", "プラン名を入力してください。");
                return;
            }
            if (!int.TryParse(focus.Text, out var focusMinutes) || focusMinutes is < 1 or > 180 ||
                !int.TryParse(rest.Text, out var breakMinutes) || breakMinutes is < 1 or > 180)
            {
                error.Text = L("请输入 1 到 180 之间的整数。", "Enter whole minutes from 1 to 180.");
                return;
            }
            await _practiceTransitionGate.WaitAsync();
            try
            {
                if (_closeAttemptRunning) return;
                var items = _settings.PomodoroPresets.ToList();
                var item = new PomodoroPreset(name, focusMinutes, breakMinutes);
                var existing = items.FindIndex(preset => string.Equals(preset.Name, name, StringComparison.OrdinalIgnoreCase));
                if (existing < 0) items.Add(item);
                else items[existing] = item;
                var result = await SaveSettingsAsync(_settings with { PomodoroPresets = items });
                if (!result.IsSuccess) { error.Text = result.Error!.Message; return; }
                _settings = result.Data!;
                error.Text = "";
                RenderPresets();
                if (_timerDeadline is null && _timerRemaining is null) UpdatePomodoroDisplay();
            }
            finally { _practiceTransitionGate.Release(); }
        };
        body.Children.Add(save);
        body.Children.Add(error);
        void RenderPresets()
        {
            presets.Children.Clear();
            var configured = _settings.PomodoroPresets.Count > 0 ? _settings.PomodoroPresets :
                [new PomodoroPreset(L("默认", "Default", "標準"), _settings.FocusMinutes, _settings.BreakMinutes)];
            foreach (var preset in configured)
            {
                var button = new Button { Content = $"{preset.Name} · {preset.FocusMinutes}/{preset.BreakMinutes}",
                    HorizontalContentAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 4) };
                button.Click += (_, _) =>
                {
                    presetName.Text = preset.Name;
                    focus.Text = preset.FocusMinutes.ToString(CultureInfo.CurrentCulture);
                    rest.Text = preset.BreakMinutes.ToString(CultureInfo.CurrentCulture);
                    StartPomodoroPreset(preset);
                };
                presets.Children.Add(button);
            }
            UpdateFocusTotal();
        }
        RenderPresets();
        var frame = new Border
        {
            Child = body, Background = (Brush)FindResource("SurfaceBrush"), BorderBrush = (Brush)FindResource("LineBrush"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(16)
        };
        var panel = new Popup
        {
            PlacementTarget = TimerButton, Placement = PlacementMode.Bottom, StaysOpen = false,
            AllowsTransparency = true, Child = new ScrollViewer { Content = frame, MaxHeight = 510, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        panel.Closed += (_, _) =>
        {
            _timerPanel = null;
            _timerReadout = null;
            _focusTotal = null;
            _timerStart = null;
        };
        _timerPanel = panel;
        UpdatePomodoroDisplay();
        panel.IsOpen = true;
    }

    private void ToggleTimer()
    {
        var now = DateTimeOffset.UtcNow;
        if (_timerDeadline is not null)
        {
            TickPomodoro(now);
            if (_timerDeadline is not null)
            {
                _timerRemaining = TimerRemaining(now);
                _timerDeadline = null;
                _pomodoroTimer?.Stop();
            }
        }
        else
        {
            _timerDeadline = now + TimerRemaining(now);
            _timerFinished = false;
            StartPomodoroClock();
        }
        UpdatePomodoroDisplay();
    }

    private void TickPomodoro(DateTimeOffset now)
    {
        if (_timerDeadline is { } deadline && now >= deadline)
        {
            var wasBreak = _breakPhase;
            var focus = PresetDuration();
            if (wasBreak)
            {
                ResetPomodoro();
                _timerFinished = true;
            }
            else
            {
                _breakPhase = true;
                _timerRemaining = null;
                _timerDeadline = deadline + PresetDuration();
                _pendingFocusMilliseconds += (long)focus.TotalMilliseconds;
                _ = SaveCompletedFocusAsync();
                if (now >= _timerDeadline.Value)
                {
                    ResetPomodoro();
                    _timerFinished = true;
                    wasBreak = true;
                }
            }
            ShowTomatoNotice(wasBreak);
        }
        UpdatePomodoroDisplay();
    }

    private void ResetPomodoro()
    {
        _timerDeadline = null;
        _timerRemaining = null;
        _timerFinished = false;
        _breakPhase = false;
        _pomodoroTimer?.Stop();
        UpdatePomodoroDisplay();
    }

    private void StartPomodoroPreset(PomodoroPreset preset)
    {
        ResetPomodoro();
        _runningPreset = preset;
        ToggleTimer();
    }

    private void StartPomodoroClock()
    {
        if (_pomodoroTimer is null)
        {
            _pomodoroTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
            _pomodoroTimer.Tick += (_, _) => TickPomodoro(DateTimeOffset.UtcNow);
        }
        _pomodoroTimer.Start();
    }

    private async Task SaveCompletedFocusAsync()
    {
        await _practiceTransitionGate.WaitAsync();
        try
        {
            if (!_closeAttemptRunning) await FlushCompletedFocusAsync();
        }
        finally { _practiceTransitionGate.Release(); }
    }

    private async Task<bool> FlushCompletedFocusAsync()
    {
        var pending = _pendingFocusMilliseconds;
        if (pending == 0) return true;
        var result = await SaveSettingsAsync(_settings with
        {
            CompletedFocusMilliseconds = _settings.CompletedFocusMilliseconds + pending
        });
        if (!result.IsSuccess) return false;
        _settings = result.Data!;
        _pendingFocusMilliseconds -= pending;
        UpdateFocusTotal();
        return true;
    }

    private void UpdateFocusTotal()
    {
        if (_focusTotal is not null)
            _focusTotal.Text = L("已完成的专注时长", "Completed focus time", "集中時間の合計") +
                "  " + ClockDuration(_settings.CompletedFocusMilliseconds);
    }

    private void ShowTomatoNotice(bool breakFinished)
    {
        if (!IsVisible || WindowState == WindowState.Minimized) return;
        if (_tomatoNotice is not null) _tomatoNotice.IsOpen = false;
        _tomatoDismiss?.Stop();
        var line = breakFinished ? L("休息结束", "Break complete", "休憩終了")
            : L("专注结束，开始休息", "Focus complete. Time for a break.", "集中時間終了。休憩を開始します");
        _tomatoNotice = new Popup
        {
            PlacementTarget = TimerButton, Placement = PlacementMode.Bottom, StaysOpen = true,
            AllowsTransparency = true, IsHitTestVisible = false,
            Child = new Border
            {
                Background = (Brush)FindResource("SurfaceBrush"), BorderBrush = (Brush)FindResource("LineBrush"),
                BorderThickness = new Thickness(1), Padding = new Thickness(10), CornerRadius = new CornerRadius(8),
                Child = new TextBlock { Text = "🍅  " + line }
            }
        };
        _tomatoNotice.IsOpen = true;
        _tomatoDismiss = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _tomatoDismiss.Tick += (_, _) => CloseTomatoNotice();
        _tomatoDismiss.Start();
    }

    private void CloseTomatoNotice()
    {
        _tomatoDismiss?.Stop();
        if (_tomatoNotice is not null) _tomatoNotice.IsOpen = false;
        _tomatoNotice = null;
    }

    private void UpdatePomodoroDisplay()
    {
        var seconds = (int)Math.Max(0, Math.Ceiling(TimerRemaining(DateTimeOffset.UtcNow).TotalSeconds));
        var duration = $"{seconds / 60:00}:{seconds % 60:00}";
        var label = _breakPhase ? L("休息", "Break") : L("专注", "Focus");
        var finished = L("休息结束", "Break complete");
        var title = _timerFinished ? finished : _timerDeadline is not null || _timerRemaining is not null
            ? $"{label} {duration}" : L("番茄钟", "Pomodoro");
        TimerButton.Content = title;
        if (_timerReadout is not null) _timerReadout.Text = _timerFinished ? finished : duration;
        if (_timerStart is not null) _timerStart.Content = _timerDeadline is not null ? L("暂停", "Pause")
            : _timerRemaining is not null ? L("继续", "Resume", "再開") : L("开始", "Start");
    }
}
