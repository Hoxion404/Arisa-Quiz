using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;
using QuizApp.Contracts;
using QuizApp.Core;

namespace QuizApp.Desktop;

public partial class MainWindow : Window
{
    private readonly string _dataDir;
    private AppSettings _settings = new();
    private bool _settingsAvailable;
    private bool _restoringFeedbackSetting;
    private enum FeedbackSetting { Particles, CorrectSound, BackgroundGlow, Milestone, ImportDragMotion, ThemeTransition }
    private bool _night => _settings.Theme == "Dark";
    private string _page = "开始刷题";
    private QuizServices _services = null!;
    private SessionOpenView? _activeSession;
    private bool _readOnlyHistory;
    private readonly SemaphoreSlim _practiceGate = new(1, 1);
    private CancellationTokenSource? _draftSaveCancellation;
    private bool _allowClose;
    private bool _closeAttemptRunning;
    private string? _closingOperationError;
    private string _practiceNavigationPage = "开始刷题";
    private bool _conversionGuideOpen;

    public MainWindow()
    {
        InitializeComponent();
        _dataDir = ReadDataDirectory();
        try
        {
            _services = QuizApplication.Open(_dataDir);
        }
        catch (InvalidDataException ex)
        {
            MessageBox.Show(ex.Message, UiStrings.Text("无法读取数据目录"), MessageBoxButton.OK, MessageBoxImage.Error);
            Application.Current.Shutdown(2);
            return;
        }
        catch (SqliteException ex)
        {
            MessageBox.Show("无法打开或升级题库目录。请保留该目录及备份，再检查目录权限、可用空间或使用已知可读的副本。\n\n" + ex.Message,
                UiStrings.Text("数据目录升级或读取失败"), MessageBoxButton.OK, MessageBoxImage.Error);
            Application.Current.Shutdown(4);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show("无法打开数据目录。它可能正被另一实例占用，或当前账户没有访问权限。\n\n" + ex.Message,
                UiStrings.Text("数据目录不可用"), MessageBoxButton.OK, MessageBoxImage.Error);
            Application.Current.Shutdown(3);
            return;
        }
        Closing += MainWindow_Closing;
        Deactivated += (_, _) => ClearParticleFeedback();
        Activated += (_, _) => RefreshStudyClock();
        Deactivated += async (_, _) => { RefreshStudyClock(); await SaveStudyTimeAsync(); };
        StateChanged += async (_, _) => { RefreshStudyClock(); await SaveStudyTimeAsync(); };
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) ClearParticleFeedback(); };
        StateChanged += (_, _) => RefreshBackgroundMotion();
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) ClearShellMotion(); };
        ShellLayout.SizeChanged += (_, _) => ClearThemeTransition();
        DpiChanged += (_, _) => ClearThemeTransition();
        SystemParameters.StaticPropertyChanged += SystemAnimationChanged;
        Closed += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged -= SystemAnimationChanged;
            DismissStartupCheck();
            ClearParticleFeedback();
            ClearShellMotion();
            StopBackgroundMotion();
            _correctSound?.Dispose();
            _pomodoroTimer?.Stop();
            CloseTomatoNotice();
            _examTimer?.Stop();
            _studyTimer?.Stop();
            _services.Dispose();
        };
        InitializePageDecoration();
        ApplyTheme();
        InitializeStartupCheck();
        Loaded += async (_, _) =>
        {
            await _practiceTransitionGate.WaitAsync();
            try
            {
                if (_closeAttemptRunning) return;
                var loaded = await _services.Settings.GetAsync();
                _settingsAvailable = loaded.IsSuccess;
                ThemeButton.IsEnabled = _settingsAvailable;
                if (loaded.IsSuccess) _settings = loaded.Data!;
                else ShowError(loaded.Error!);
                ApplyTheme();
                ApplyShellControls();
                await ShowPageAsync(_page, focusContent: false);
            }
            finally { _practiceTransitionGate.Release(); }
            await InitializeExamsAsync();
        };
    }

    private async void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (_closeAttemptRunning) return;
        _closeAttemptRunning = true;
        RefreshStudyClock();
        ClearParticleFeedback();
        ClearShellMotion();
        IsEnabled = false;
        var transitionAcquired = false;
        try
        {
            await _practiceTransitionGate.WaitAsync();
            transitionAcquired = true;
            _closingOperationError = null;
            await SaveStudyTimeAsync();
            if (_studyPending.Count != 0 || !await FlushCompletedFocusAsync())
            {
                IsEnabled = true;
                ShowMessage(L("刷题用时还未保存，请检查数据目录后重试。", "Practice time could not be saved. Check the data folder and try again.",
                    "練習時間を保存できませんでした。データフォルダーを確認してください。"), UiStrings.Text("关闭失败"));
                return;
            }
            if (_page == "练习" && !_readOnlyHistory && _activeSession?.CurrentItem is not null && _activeSession.Session.State == SessionState.InProgress &&
                !ExamHasExpired(_activeSession.Session) && !await FlushDraftAsync())
            {
                IsEnabled = true;
                var detail = _closingOperationError ?? UiStrings.Text("请检查数据目录后重试。");
                ShowMessage(UiStrings.Text("草稿没有写入，练习仍保持在当前题目和原页面。\n\n") + detail, UiStrings.Text("无法保存草稿"));
                return;
            }
            await _practiceGate.WaitAsync();
            _practiceGate.Release();
            // Let the current WPF Closing event return before requesting Close again.
            await Dispatcher.InvokeAsync(() =>
            {
                _allowClose = true;
                Close();
            }, DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            _allowClose = false;
            IsEnabled = true;
            ShowMessage(UiStrings.Text("无法关闭窗口。\n\n") + ex.Message, UiStrings.Text("关闭失败"));
        }
        finally
        {
            if (transitionAcquired) _practiceTransitionGate.Release();
            if (!_allowClose) { IsEnabled = true; _closeAttemptRunning = false; RefreshStudyClock(); }
        }
    }

    private static string ReadDataDirectory()
    {
        var args = Environment.GetCommandLineArgs();
        for (var i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], "--data-dir", StringComparison.OrdinalIgnoreCase))
                return Path.GetFullPath(args[i + 1]);
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalQuizApp");
    }

    private void ApplyTheme()
    {
        var palette = new ResourceDictionary { Source = new Uri(_night ? "/QuizApp;component/Themes/Night.xaml" : "/QuizApp;component/Themes/Day.xaml", UriKind.Relative) };
        var resources = Application.Current.Resources;
        foreach (var key in palette.Keys)
        {
            if (palette[key] is not SolidColorBrush color) continue;
            // A bound brush stays mutable and updates controls already using it.
            var existing = resources[key] as SolidColorBrush;
            var brush = existing ?? new SolidColorBrush();
            BindingOperations.SetBinding(brush, SolidColorBrush.ColorProperty,
                new Binding(nameof(SolidColorBrush.Color)) { Source = color, Mode = BindingMode.OneWay });
            if (existing is null) resources[key] = brush;
        }
        resources["ThemeName"] = _night ? L("夜间 · 蓝黑", "Dark theme") : L("日间 · 蓝白", "Light theme");
        ThemeButton.Content = _night ? L("☼　切换日间", "☼  Light theme") : L("◐　切换夜间", "◐  Dark theme");
        UpdatePageDecoration();
    }

    private async void Theme_Click(object sender, RoutedEventArgs e)
    {
        ClearParticleFeedback();
        await _practiceTransitionGate.WaitAsync();
        try
        {
            if (_closeAttemptRunning || !_settingsAvailable || sender is FrameworkElement { IsLoaded: false }) return;
            ClearParticleFeedback();
            var result = await SaveSettingsAsync(_settings with { Theme = _night ? "Light" : "Dark" });
            if (!result.IsSuccess) { ShowError(result.Error!); return; }
            _settings = result.Data!;
        }
        finally { _practiceTransitionGate.Release(); }
        RevealSavedTheme();
    }

    private async Task SaveFeedbackSettingAsync(CheckBox toggle, FeedbackSetting setting)
    {
        if (_restoringFeedbackSetting) return;
        var enabled = toggle.IsChecked == true;
        if (!enabled && setting is FeedbackSetting.Particles or FeedbackSetting.Milestone) ClearParticleFeedback();
        if (!enabled && setting == FeedbackSetting.ImportDragMotion) ClearImportMotion();
        if (!enabled && setting == FeedbackSetting.ThemeTransition) ClearThemeTransition();
        await _practiceTransitionGate.WaitAsync();
        try
        {
            if (_closeAttemptRunning || !_settingsAvailable || !toggle.IsLoaded) return;
            var updated = setting switch
            {
                FeedbackSetting.CorrectSound => _settings with { CorrectSoundEnabled = enabled },
                FeedbackSetting.BackgroundGlow => _settings with { BackgroundGlow = enabled },
                FeedbackSetting.Milestone => _settings with { MilestoneFeedbackEnabled = enabled },
                FeedbackSetting.ImportDragMotion => _settings with { ImportDragMotionEnabled = enabled },
                FeedbackSetting.ThemeTransition => _settings with { ThemeTransitionEnabled = enabled },
                _ => _settings with { ParticleFeedbackEnabled = enabled }
            };
            var result = await SaveSettingsAsync(updated);
            if (!result.IsSuccess)
            {
                if (toggle.IsChecked == enabled)
                {
                    _restoringFeedbackSetting = true;
                    toggle.IsChecked = setting switch
                    {
                        FeedbackSetting.CorrectSound => _settings.CorrectSoundEnabled,
                        FeedbackSetting.BackgroundGlow => _settings.BackgroundGlow,
                        FeedbackSetting.Milestone => _settings.MilestoneFeedbackEnabled,
                        FeedbackSetting.ImportDragMotion => _settings.ImportDragMotionEnabled,
                        FeedbackSetting.ThemeTransition => _settings.ThemeTransitionEnabled,
                        _ => _settings.ParticleFeedbackEnabled
                    };
                    _restoringFeedbackSetting = false;
                }
                ShowError(result.Error!);
                return;
            }
            _settings = result.Data!;
            if (!enabled && setting == FeedbackSetting.ImportDragMotion) ClearImportMotion();
            if (!enabled && setting == FeedbackSetting.ThemeTransition) ClearThemeTransition();
            if (setting == FeedbackSetting.BackgroundGlow) UpdatePageDecoration();
        }
        finally { _practiceTransitionGate.Release(); }
    }

    private async Task<Result<AppSettings>> SaveSettingsAsync(AppSettings settings)
    {
        try { return await _services.Settings.SaveAsync(settings); }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return Result<AppSettings>.Fail(UiStrings.Text("设置未保存"), ex.Message);
        }
    }

    private async void Navigate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string page }) return;
        ClearParticleFeedback();
        await _practiceTransitionGate.WaitAsync();
        StackPanel? inputs = null;
        try
        {
            if (_closeAttemptRunning || _allowClose) return;
            ClearParticleFeedback();
            if (_page == "练习" && !_readOnlyHistory && _activeSession?.CurrentItem is not null && _activeSession.Session.State == SessionState.InProgress)
            {
                inputs = _practiceInputs;
                if (inputs is not null) inputs.IsEnabled = false;
                if (!await FlushDraftAsync() || _closeAttemptRunning) return;
            }
            if (page != "题库管理") _conversionGuideOpen = false;
            _page = page;
            await ShowPageAsync(page, focusContent: false);
            _practiceInputs = null;
            _correctEffectTarget = null;
        }
        finally
        {
            if (inputs is not null) inputs.IsEnabled = true;
            _practiceTransitionGate.Release();
        }
    }

    private async Task ShowPageAsync(string page, bool focusContent = true)
    {
        UpdateNavigation(page);
        var content = page switch
        {
            "开始刷题" => await BuildStartPageAsync(),
            "题库管理" => await BuildLibraryPageAsync(),
            "存档" => await BuildSessionsPageAsync(),
            "错题本" => await BuildWrongPageAsync(),
            "收藏集" => await BuildFavoritesPageAsync(),
            "数据统计" => await BuildStatsPageAsync(),
            "设置" => BuildSettingsPageIntegrated(),
            _ => await BuildPracticePageAsync()
        };
        ShowContent(content, focusContent);
    }

    private void UpdateNavigation(string page)
    {
        Breadcrumb.Text = _conversionGuideOpen && page == "题库管理"
            ? L("题库规则转换", "Convert a question bank") : InterfaceText(page);
        var selectedPage = page == "练习" ? _practiceNavigationPage : page;
        foreach (var button in Navigation.Children.OfType<Button>())
            Selector.SetIsSelected(button, Equals(button.Tag, selectedPage));
    }

    private void ShowContent(UIElement content, bool focusContent = true, FrameworkElement? focusTarget = null)
    {
        ClearParticleFeedback();
        UpdateArisaSidebar();
        PageHost.Content = content;
        RefreshStudyClock();
        UpdatePageDecoration();
        PageScroll.ScrollToTop();
        if (!focusContent) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_closeAttemptRunning || !ReferenceEquals(PageHost.Content, content)) return;
            if (focusTarget is not null)
            {
                focusTarget.Focusable = true;
                focusTarget.Focus();
                focusTarget.BringIntoView();
                return;
            }
            FindFirstFocusableControl(content)?.Focus();
        }));
    }

    private static Control? FindFirstFocusableControl(DependencyObject root)
    {
        if (root is UIElement { IsVisible: false }) return null;
        if (root is Control { IsEnabled: true, IsTabStop: true, Focusable: true } control) return control;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var found = FindFirstFocusableControl(VisualTreeHelper.GetChild(root, i));
            if (found is not null) return found;
        }
        return null;
    }

    private void PageScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var horizontalInset = e.NewSize.Width < 760 ? 24 : 30;
        PageHost.Margin = new Thickness(horizontalInset, 26, horizontalInset, 30);
    }

    private UIElement BuildStartPage()
    {
        var stack = PageStack(UiStrings.Text("从一份题库开始"), "选择题库、练习范围和出题顺序。设置好后即可开始一轮练习。");
        var panel = Card();
        AddSectionHeading(panel, UiStrings.Text("练习配置"), "Core 服务接入后，这些选项将由本地题库目录提供。");
        var form = new Grid { Margin = new Thickness(0, 18, 0, 0) };
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) }); form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        AddFormLabel(form, UiStrings.Text("题库"), 0); var bank = new ComboBox { IsEnabled = false, ItemsSource = new[] { "尚未连接题库服务" }, SelectedIndex = 0 }; Grid.SetColumn(bank, 1); Grid.SetRow(bank, 0); form.Children.Add(bank);
        AddFormLabel(form, UiStrings.Text("范围"), 1); var scope = new StackPanel { Orientation = Orientation.Horizontal }; scope.Children.Add(new RadioButton { Content = UiStrings.Text("整本题库"), IsChecked = true, Margin = new Thickness(0, 8, 24, 8), IsEnabled = false }); scope.Children.Add(new RadioButton { Content = UiStrings.Text("选择章节"), Margin = new Thickness(0, 8, 0, 8), IsEnabled = false }); Grid.SetColumn(scope, 1); Grid.SetRow(scope, 1); form.Children.Add(scope);
        AddFormLabel(form, "出题顺序", 2); var order = new StackPanel { Orientation = Orientation.Horizontal }; order.Children.Add(new RadioButton { Content = UiStrings.Text("按题库顺序"), IsChecked = true, Margin = new Thickness(0, 8, 24, 8), IsEnabled = false }); order.Children.Add(new RadioButton { Content = UiStrings.Text("随机"), Margin = new Thickness(0, 8, 0, 8), IsEnabled = false }); Grid.SetColumn(order, 1); Grid.SetRow(order, 2); form.Children.Add(order);
        for (var i = 0; i < 3; i++) form.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); panel.Children.Add(form);
        var info = Notice("练习服务尚未接入", "题库读取、章节与题型筛选、会话创建和逐题反馈将在接入 QuizApp.Core 后启用。", "info"); info.Margin = new Thickness(0, 20, 0, 0); panel.Children.Add(info);
        var start = new Button { Content = UiStrings.Text("开始练习"), Style = (Style)FindResource("PrimaryButton"), IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 18, 0, 0), MinWidth = 130 }; panel.Children.Add(start);
        stack.Children.Add(panel);
        var footer = new TextBlock { Text = "题库管理提供题目编辑、原生 JSON 导入与导出入口。", Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(4, 14, 0, 0) }; stack.Children.Add(footer);
        return stack;
    }

    private UIElement BuildLibraryPage()
    {
        var stack = PageStack(UiStrings.Text("题库管理"), "管理本地题库与题目。导入时先检查预览，再确认写入。");
        var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 18) };
        actions.Children.Add(ActionButtonOld(UiStrings.Text("导入题库"), "Import_Click", true));
        actions.Children.Add(ActionButtonOld("新建题库", null)); actions.Children.Add(ActionButtonOld(UiStrings.Text("新建题目"), null)); actions.Children.Add(ActionButtonOld(UiStrings.Text("导出题库"), null)); actions.Children.Add(ActionButtonOld("题库规则转换", null));
        stack.Children.Add(actions);
        var card = Card(); AddSectionHeading(card, UiStrings.Text("题库目录"), "题库列表与编辑功能将在数据服务接入后启用。");
        var notice = Notice("还没有可显示的题库", "导入原生 .quizbank.json 后，题库会显示在这里。当前版本尚未连接导入与目录服务。", "empty"); notice.Margin = new Thickness(0, 18, 0, 0); card.Children.Add(notice); stack.Children.Add(card);
        return stack;
    }

    private UIElement BuildSettingsPage()
    {
        var stack = PageStack(UiStrings.Text("设置"), "主题偏好保存在当前数据目录中。");
        var card = Card(); AddSectionHeading(card, UiStrings.Text("外观"), "选择适合当前环境的显示方式。");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0) };
        row.Children.Add(new TextBlock { Text = _night ? "夜间 · 蓝黑" : "日间 · 蓝白", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 18, 0) });
        var toggle = new Button { Content = UiStrings.Text("切换主题") }; toggle.Click += Theme_Click; row.Children.Add(toggle); card.Children.Add(row); stack.Children.Add(card);
        var data = Card(); AddSectionHeading(data, UiStrings.Text("数据位置"), "应用数据与程序目录分开保存。"); data.Children.Add(new TextBlock { Text = _dataDir, Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 12, 0, 0) }); stack.Children.Add(data);
        return stack;
    }

    private UIElement BuildStatusPage(string page)
    {
        var stack = PageStack(page, page switch { "存档" => "查看并恢复之前的练习。", "错题本" => "整理从练习存档中加入的错题。", "收藏集" => "查看跨练习保存的星标题目。", "数据统计" => "按存档结果查看练习表现。", _ => "" });
        var card = Card();
        var copy = page switch
        {
            "存档" => (UiStrings.Text("还没有练习存档"), "练习会在创建后保存在本地。接入会话服务后，可在这里恢复未完成的练习。"),
            "错题本" => (UiStrings.Text("错题本还是空的"), "完成练习后，可从存档将单题或整轮错题加入错题本。"),
            "收藏集" => (UiStrings.Text("还没有收藏题目"), "练习中点亮星标后，题目会出现在这里。"),
            _ => ("统计服务尚未接入", "统计页面会依据练习存档展示已判、正确、错误、待自评和跳过数量。")
        };
        card.Children.Add(Notice(copy.Item1, copy.Item2, "empty")); stack.Children.Add(card); return stack;
    }

    private Button ActionButtonOld(string label, string? handler, bool primary = false)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 0, 10, 8) };
        if (primary) button.Style = (Style)FindResource("PrimaryButton");
        if (handler == "Import_Click") button.Click += Import_Click;
        return button;
    }

    private void Import_Click_Disconnected(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "选择原生题库文件", Filter = UiStrings.Text("本地题库 (*.quizbank.json)|*.quizbank.json|JSON 文件 (*.json)|*.json"), CheckFileExists = true, Multiselect = false };
        if (dialog.ShowDialog(this) != true) return;
        MessageBox.Show("已选择文件：\n" + dialog.FileName + "\n\n导入预览与确认需要 QuizApp.Core 的导入服务。当前不会写入题库。", "导入服务尚未接入", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private StackPanel PageStack(string title, string subtitle)
    {
        var stack = new StackPanel();
        var heading = new TextBlock { Text = title, FontSize = 28, FontWeight = FontWeights.Bold, Margin = new Thickness(2, 0, 0, 5) };
        var description = new TextBlock { Text = subtitle, FontSize = 13, LineHeight = 20, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(3, 0, 0, 20) };
        stack.Children.Add(heading);
        stack.Children.Add(description);
        return stack;
    }

    private StackPanel PracticePageStack(string sessionTitle, string progress)
    {
        var stack = new StackPanel();
        var summary = new TextBlock
        {
            FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 2, 18),
            Foreground = (Brush)FindResource("MutedBrush")
        };
        summary.Inlines.Add(new System.Windows.Documents.Run(sessionTitle) { FontWeight = FontWeights.SemiBold });
        summary.Inlines.Add(new System.Windows.Documents.Run("　·　" + progress));
        stack.Children.Add(summary);
        return stack;
    }

    private DockPanel WithArisaPortrait(UIElement content, string pose, int size, double minimumWidth)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.UriSource = new Uri($"pack://application:,,,/QuizApp;component/Assets/Arisa/{pose}.png");
        bitmap.DecodePixelWidth = size * 2;
        bitmap.EndInit();
        bitmap.Freeze();

        var row = new DockPanel();
        var portrait = new Image
        {
            Source = bitmap,
            Width = size,
            Height = size,
            Margin = new Thickness(12, 0, 0, 6),
            Stretch = Stretch.Uniform,
            Focusable = false,
            IsHitTestVisible = false
        };
        var condition = new Style(typeof(Image));
        condition.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        var visible = new DataTrigger
        {
            Binding = new Binding(nameof(ToggleButton.IsChecked)) { Source = ArisaToggle },
            Value = true
        };
        visible.Setters.Add(new Setter(VisibilityProperty, Visibility.Visible));
        condition.Triggers.Add(visible);
        portrait.Style = condition;
        var slot = new Border { Child = portrait, Visibility = Visibility.Collapsed };
        DockPanel.SetDock(slot, Dock.Right);
        row.Children.Add(slot);
        row.Children.Add(content);
        row.SizeChanged += (_, e) =>
            slot.Visibility = e.NewSize.Width >= minimumWidth ? Visibility.Visible : Visibility.Collapsed;
        return row;
    }

    private StackPanel Card() => new() { Background = (Brush)FindResource("SurfaceBrush"), Margin = new Thickness(0, 0, 0, 14) };
    private void AddSectionHeading(Panel panel, string title, string? subtitle = null)
    {
        panel.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold });
        if (!string.IsNullOrEmpty(subtitle))
            panel.Children.Add(new TextBlock { Text = subtitle, Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 5, 0, 0) });
    }
    private static void AddFormLabel(Grid grid, string label, int row) { var tb = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 10, 12, 10) }; Grid.SetRow(tb, row); grid.Children.Add(tb); }

    private Border Notice(string title, string body, string kind)
    {
        var brushKey = kind switch { "info" => "AccentSoftBrush", "correct" => "SuccessSoftBrush", "error" => "ErrorSoftBrush", "pending" => "PendingSoftBrush", _ => "CanvasBrush" };
        var lineKey = kind switch { "correct" => "SuccessBrush", "error" => "ErrorBrush", "pending" => "PendingBrush", _ => "LineBrush" };
        var border = new Border { Background = (Brush)FindResource(brushKey), BorderBrush = (Brush)FindResource(lineKey), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(16) };
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Left,
            Foreground = (Brush)FindResource(kind switch { "correct" => "SuccessBrush", "error" => "ErrorBrush", "pending" => "PendingBrush", _ => "TextBrush" })
        });
        panel.Children.Add(new TextBlock
        {
            Text = body, FontSize = 14, LineHeight = 21, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            HorizontalAlignment = HorizontalAlignment.Left,
            Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 6, 0, 0)
        });
        border.Child = panel;
        return border;
    }
}


