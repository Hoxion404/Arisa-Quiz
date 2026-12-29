using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Automation;
using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;
using QuizApp.Contracts;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private readonly SemaphoreSlim _practiceTransitionGate = new(1, 1);
    private readonly List<CheckBox> _answerChecks = [];
    private readonly List<TextBox> _blankInputs = [];
    private readonly List<CheckBox> _reviewChecks = [];
    private TextBox? _shortInput;
    private StackPanel? _practiceInputs;
    private FrameworkElement? _practiceFeedbackNotice;
    private List<BankDto> _banks = [];
    private bool _importInProgress;

    private async Task<UIElement> BuildStartPageAsync()
    {
        var tree = await _services.Library.ListTreeAsync();
        if (!tree.IsSuccess) return ErrorPage(tree.Error!);
        _banks = tree.Data!.Banks.ToList();
        var tabs = new TabControl { Style = (Style)FindResource("StartModeTabs") };
        var page = new StackPanel();
        tabs.Items.Add(new TabItem { Header = L("练习", "Practice", "練習"), Content = page });
        tabs.Items.Add(new TabItem { Header = L("模拟考", "Mock exam", "模擬試験"), Content = BuildExamSetup(tree.Data) });
        tabs.SelectedIndex = 0;
        if (_banks.Count == 0) { page.Children.Add(Notice(UiStrings.Text("还没有题库"), UiStrings.Text("先到“题库管理”导入原生 .quizbank.json 文件。"), "empty")); return tabs; }
        var card = new StackPanel();
        NewCard(page, padding: 24).Children.Add(WithArisaPortrait(card, "ready", 72, 730));
        AddSectionHeading(card, UiStrings.Text("练习配置"));
        var bank = BankPicker(new Thickness(0, 12, 0, 0));
        card.Children.Add(Labeled(UiStrings.Text("题库"), bank));
        var (scopePanel, byChapter) = Segments(UiStrings.Text("整本题库"), UiStrings.Text("选择章节"));
        card.Children.Add(Labeled(UiStrings.Text("范围"), scopePanel));
        var chapterIds = tree.Data.Chapters.ToList(); var chapters = new ListBox { SelectionMode = SelectionMode.Multiple, MaxHeight = 304 };
        void RefreshChapters() { chapters.Items.Clear(); if (bank.SelectedItem is not BankDto selected) return; foreach (var c in chapterIds.Where(c => tree.Data.ChapterBankIds?.GetValueOrDefault(c.Id) == selected.Id)) chapters.Items.Add(new ListBoxItem { Content = ChapterPath(c, chapterIds), Tag = c.Id }); }
        RefreshChapters(); bank.SelectionChanged += (_, _) => RefreshChapters();
        var scopeDetails = new StackPanel { Margin = new Thickness(0, 2, 0, 3) };
        scopeDetails.Children.Add(new Separator { Margin = new Thickness(0, 2, 0, 8) });
        var chapterRow = Labeled(UiStrings.Text("章节"), chapters);
        chapterRow.Visibility = Visibility.Collapsed;
        byChapter.Checked += (_, _) => chapterRow.Visibility = Visibility.Visible;
        byChapter.Unchecked += (_, _) => chapterRow.Visibility = Visibility.Collapsed;
        scopeDetails.Children.Add(chapterRow);
        var (order, rnd) = Segments(UiStrings.Text("按题库顺序"), UiStrings.Text("随机"));
        card.Children.Add(Labeled(UiStrings.Text("顺序"), order));
        var types = new WrapPanel(); var filters = new List<CheckBox>();
        foreach (var (type, text) in TypeNames()) { var cb = new CheckBox { Content = text, Tag = type, Margin = new Thickness(0, 0, 8, 4) }; filters.Add(cb); types.Children.Add(cb); }
        scopeDetails.Children.Add(Labeled(UiStrings.Text("题型筛选"), types));
        card.Children.Add(scopeDetails);
        card.Children.Add(new Separator { Margin = new Thickness(0, 10, 0, 6) });
        var start = new Button { Content = UiStrings.Text("开始练习"), Style = (Style)FindResource("PrimaryButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 16, 0, 0), MinWidth = 128 };
        start.Click += async (_, _) =>
        {
            var selectedBank = (BankDto)bank.SelectedItem;
            var selectedChapters = chapters.SelectedItems.OfType<ListBoxItem>().Select(x => (string)x.Tag!).ToArray();
            if (byChapter.IsChecked == true && selectedChapters.Length == 0) { ShowMessage(UiStrings.Text("请选择至少一个章节。"), UiStrings.Text("练习范围为空")); return; }
            var selectedTypes = filters.Where(x => x.IsChecked == true).Select(x => (QuestionType)x.Tag!).ToArray();
            var request = new StartRequest(Guid.NewGuid().ToString("D"), selectedBank.Id,
                new SessionScope(byChapter.IsChecked == true ? SelectionScope.Chapters : SelectionScope.All, selectedChapters),
                selectedTypes.Length == 0 ? null : selectedTypes, rnd.IsChecked == true ? OrderMode.Random : OrderMode.Sequential);
            await _practiceTransitionGate.WaitAsync();
            try
            {
                if (_closeAttemptRunning || _page != "开始刷题") return;
                var result = await _services.Practice.StartAsync(request);
                if (!result.IsSuccess) { ShowError(result.Error!); return; }
                _practiceNavigationPage = "开始刷题";
                await OpenSessionAsync(result.Data!.SessionId);
            }
            finally { _practiceTransitionGate.Release(); }
        };
        card.Children.Add(start); return tabs;
    }

    private UIElement BuildManualConversionGuidePage()
    {
        var page = new StackPanel();
        var card = NewCard(page);
        AddSectionHeading(card, UiStrings.Text("整理与导入步骤"), UiStrings.Text("应用在本机预览和保存整理后的题库。"));
        var steps = new[]
        {
            UiStrings.Text("复制下方完整提示词。"),
            UiStrings.Text("将原题和提示词交给你自己选用的 AI。"),
            UiStrings.Text("核对 AI 列出的待确认项；只把 JSON 对象保存为 UTF-8 .quizbank.json 文件。"),
            UiStrings.Text("使用导入入口选择文件，检查应用预览和校验结果，再确认入库。")
        };
        for (var i = 0; i < steps.Length; i++)
            card.Children.Add(new TextBlock { Text = $"{i + 1}. {steps[i]}", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 8, 2, 0) });

        var language = new ComboBox
        {
            ItemsSource = new[] { "简体中文", "日本語", "English" },
            SelectedIndex = _settings.Language switch { "ja" => 1, "en" => 2, _ => 0 },
            MinWidth = 150,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var languageLabel = L("提示词语言", "Prompt language", "プロンプトの言語");
        AutomationProperties.SetName(language, languageLabel);
        card.Children.Add(Labeled(languageLabel, language));

        var actions = new WrapPanel { Margin = new Thickness(0, 16, 0, 10) };
        var copy = new Button { Content = UiStrings.Text("复制提示词"), Style = (Style)FindResource("PrimaryButton"), Margin = new Thickness(0, 0, 8, 6), MinWidth = 118 };
        AutomationProperties.SetName(copy, UiStrings.Text("复制完整题库转换提示词"));
        var import = new Button { Content = UiStrings.Text("导入题库"), Margin = new Thickness(0, 0, 8, 6), MinWidth = 100 };
        var back = new Button { Content = UiStrings.Text("返回题库管理"), Margin = new Thickness(0, 0, 8, 6), MinWidth = 118 };
        var copyStatus = new TextBlock { Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetName(copyStatus, UiStrings.Text("复制提示词状态"));
        AutomationProperties.SetLiveSetting(copyStatus, AutomationLiveSetting.Polite);
        import.Click += Import_Click;
        back.Click += async (_, _) => await ReturnToLibraryAsync();
        actions.Children.Add(copy); actions.Children.Add(import); actions.Children.Add(back); actions.Children.Add(copyStatus);
        card.Children.Add(actions);

        var promptText = new TextBox
        {
            IsReadOnly = true,
            IsTabStop = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MinHeight = 320,
            MaxHeight = 520,
            FontSize = 13,
            Padding = new Thickness(10),
            Margin = new Thickness(0, 6, 0, 2)
        };
        AutomationProperties.SetName(promptText, UiStrings.Text("完整题库格式规则与外部 AI 转换提示词；可滚动阅读和选择文本"));
        card.Children.Add(promptText);

        void LoadSelectedPrompt()
        {
            var suffix = language.SelectedIndex switch { 1 => ".ja", 2 => ".en", _ => "" };
            copyStatus.Text = "";
            try
            {
                using var stream = typeof(MainWindow).Assembly.GetManifestResourceStream(
                    $"QuizApp.Desktop.Resources.ManualConversionPrompt{suffix}.md")
                    ?? throw new InvalidDataException(L("提示词资源缺失。", "The prompt resource is missing.", "プロンプトのリソースが見つかりません。"));
                using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                promptText.Text = reader.ReadToEnd();
                promptText.ScrollToHome();
                copy.IsEnabled = true;
            }
            catch (Exception error) when (error is InvalidDataException or IOException)
            {
                promptText.Clear();
                copy.IsEnabled = false;
                copyStatus.Text = error.Message;
                copyStatus.Foreground = (Brush)FindResource("ErrorBrush");
            }
        }

        language.SelectionChanged += (_, _) => LoadSelectedPrompt();
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(promptText.Text, TextDataFormat.UnicodeText);
                copyStatus.Text = UiStrings.Text("已复制提示词");
                copyStatus.Foreground = (Brush)FindResource("SuccessBrush");
            }
            catch (Exception ex)
            {
                copyStatus.Text = UiStrings.Text("复制失败：") + ex.Message;
                copyStatus.Foreground = (Brush)FindResource("ErrorBrush");
            }
        };
        LoadSelectedPrompt();
        return page;
    }

    private async Task ShowManualConversionGuideAsync()
    {
        await _practiceTransitionGate.WaitAsync();
        try
        {
            if (_closeAttemptRunning || _allowClose) return;
            _conversionGuideOpen = true;
            await ShowPageAsync("题库管理");
        }
        finally { _practiceTransitionGate.Release(); }
    }

    private async Task ReturnToLibraryAsync()
    {
        await _practiceTransitionGate.WaitAsync();
        try
        {
            if (_closeAttemptRunning || _allowClose) return;
            _conversionGuideOpen = false;
            await ShowPageAsync("题库管理");
        }
        finally { _practiceTransitionGate.Release(); }
    }

    private async Task OpenSessionFromPageAsync(string sessionId, string sourcePage)
    {
        await _practiceTransitionGate.WaitAsync();
        try
        {
            if (_closeAttemptRunning) return;
            _practiceNavigationPage = sourcePage;
            await OpenSessionAsync(sessionId);
        }
        finally { _practiceTransitionGate.Release(); }
    }

    private UIElement BuildSettingsPageIntegrated()
    {
        var page = new StackPanel();
        var card = NewCard(page);
        AddSectionHeading(card, UiStrings.Text("外观"), UiStrings.Text("日间蓝白与夜间蓝黑。"));
        var row = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        var theme = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 18, 0) };
        theme.SetResourceReference(TextBlock.TextProperty, "ThemeName");
        row.Children.Add(theme);
        var toggle = new Button { Content = UiStrings.Text("切换主题"), IsEnabled = _settingsAvailable };
        toggle.Click += Theme_Click;
        row.Children.Add(toggle);
        card.Children.Add(row);
        AddMotionSetting(L("主题切换动效", "Theme transition", "テーマ切り替えのアニメーション"),
            _settings.ThemeTransitionEnabled, FeedbackSetting.ThemeTransition);
        AddMotionSetting(L("题库拖放动效", "Question bank drag-and-drop effects", "問題集のドラッグ＆ドロップ効果"),
            _settings.ImportDragMotionEnabled, FeedbackSetting.ImportDragMotion);

        void AddMotionSetting(string label, bool enabled, FeedbackSetting setting)
        {
            var checkBox = new CheckBox
            {
                Content = label, IsChecked = enabled, IsEnabled = _settingsAvailable,
                HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0)
            };
            checkBox.Checked += async (_, _) => await SaveFeedbackSettingAsync(checkBox, setting);
            checkBox.Unchecked += async (_, _) => await SaveFeedbackSettingAsync(checkBox, setting);
            card.Children.Add(checkBox);
        }

        var particles = new CheckBox
        {
            Content = UiStrings.Text("粒子反馈"), IsChecked = _settings.ParticleFeedbackEnabled, IsEnabled = _settingsAvailable,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0)
        };
        particles.Checked += async (_, _) => await SaveFeedbackSettingAsync(particles, FeedbackSetting.Particles);
        particles.Unchecked += async (_, _) => await SaveFeedbackSettingAsync(particles, FeedbackSetting.Particles);
        card.Children.Add(particles);
        var milestone = new CheckBox
        {
            Content = L("连对进度条扫光", "Streak milestone sweep", "連続正解時の光"),
            IsChecked = _settings.MilestoneFeedbackEnabled, IsEnabled = _settingsAvailable,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0)
        };
        milestone.Checked += async (_, _) => await SaveFeedbackSettingAsync(milestone, FeedbackSetting.Milestone);
        milestone.Unchecked += async (_, _) => await SaveFeedbackSettingAsync(milestone, FeedbackSetting.Milestone);
        card.Children.Add(milestone);
        card.Children.Add(new TextBlock
        {
            Text = UiStrings.Text("答对时显示粒子，连对两题起效果增强。系统停用动画时保留文字提示。"),
            Foreground = (Brush)FindResource("MutedBrush"), FontSize = 13, LineHeight = 20
        });
        var sound = new CheckBox
        {
            Content = UiStrings.Text("答对音效"), IsChecked = _settings.CorrectSoundEnabled, IsEnabled = _settingsAvailable,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0)
        };
        sound.Checked += async (_, _) => await SaveFeedbackSettingAsync(sound, FeedbackSetting.CorrectSound);
        sound.Unchecked += async (_, _) => await SaveFeedbackSettingAsync(sound, FeedbackSetting.CorrectSound);
        card.Children.Add(sound);
        var backgroundGlow = new CheckBox
        {
            Content = L("背景流光", "Background glow", "背景の光"), IsChecked = _settings.BackgroundGlow,
            IsEnabled = _settingsAvailable, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0)
        };
        backgroundGlow.Checked += async (_, _) => await SaveFeedbackSettingAsync(backgroundGlow, FeedbackSetting.BackgroundGlow);
        backgroundGlow.Unchecked += async (_, _) => await SaveFeedbackSettingAsync(backgroundGlow, FeedbackSetting.BackgroundGlow);
        card.Children.Add(backgroundGlow);
        var data = NewCard(page);
        AddSectionHeading(data, UiStrings.Text("数据位置"), UiStrings.Text("启动参数 --data-dir <目录> 可指定隔离目录。"));
        data.Children.Add(new TextBlock { Text = _services.DataRoot, Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 10, 0, 0) });
        var exportData = new Button
        {
            Content = L("导出全部数据", "Export all data", "すべてのデータをエクスポート"),
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0)
        };
        exportData.Click += async (_, _) => await ExportAllDataAsync(exportData);
        data.Children.Add(exportData);
        return page;
    }

    private async Task<UIElement> BuildSessionsPageAsync(string? justFinishedSessionId = null)
    {
        _archiveHasForegroundArisa = justFinishedSessionId is not null;
        var page = new StackPanel(); var r = await _services.Practice.ListAsync(new PageRequest(300)); if (!r.IsSuccess) return ErrorPage(r.Error!);
        CollectStudyTime();
        await SaveStudyTimeAsync();
        var savedTimes = await _services.Records.GetPracticeTimesAsync();
        var studyTimes = (savedTimes.Data ?? []).GroupBy(row => row.SessionId)
            .ToDictionary(group => group.Key, group => group.Sum(row => row.Milliseconds));
        var sessions = r.Data!.Items;
        if (justFinishedSessionId is not null && _activeSession?.Session is { State: SessionState.Finished } finished &&
            finished.SessionId == justFinishedSessionId)
            sessions = sessions.Where(session => session.SessionId != justFinishedSessionId).Prepend(finished).ToArray();
        if (sessions.Count == 0) { page.Children.Add(Notice(UiStrings.Text("还没有练习存档"), UiStrings.Text("开始一轮练习后，存档会显示在这里。"), "empty")); return page; }
        var bankTitles = sessions.Any(session => session.BankId is not null && string.IsNullOrWhiteSpace(session.BankTitle))
            ? (await _services.Library.ListTreeAsync()).Data?.Banks.ToDictionary(bank => bank.Id, bank => bank.Title)
            : null;
        foreach (var s in sessions)
        {
            var card = NewCard(page); var info = new StackPanel { MinWidth = 0 };
            info.Children.Add(new TextBlock { Text = s.State == SessionState.Corrupt ? UiStrings.Text("⚠ 存档异常") : FormatArchiveTitle(s, bankTitles), FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource(s.State == SessionState.Corrupt ? "ErrorBrush" : "TextBrush"), TextWrapping = TextWrapping.Wrap });
            if (s.State != SessionState.Corrupt) info.Children.Add(new TextBlock
            {
                Text = L($"{s.Answered}/{s.Total} 已判 · 对 {s.Correct} · 错 {s.Wrong} · 跳过 {s.Skipped} · 待自评 {s.PendingSelfReview}",
                    $"{s.Answered}/{s.Total} graded · {s.Correct} correct · {s.Wrong} wrong · {s.Skipped} skipped · {s.PendingSelfReview} pending",
                    $"採点済み {s.Answered}/{s.Total} · 正解 {s.Correct} · 不正解 {s.Wrong} · スキップ {s.Skipped} · 自己採点待ち {s.PendingSelfReview}"),
                Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 5, 12, 0), TextWrapping = TextWrapping.Wrap
            });
            if (s.ExamSubmittedUtc is { } submitted && DateTimeOffset.TryParse(s.CreatedUtc, out var began))
                info.Children.Add(FeedbackText(L("考试用时", "Exam time", "試験時間") + "  " +
                    ClockDuration((long)(submitted - began).TotalMilliseconds)));
            else if (studyTimes.TryGetValue(s.SessionId, out var duration))
                info.Children.Add(FeedbackText(L("刷题用时", "Practice time", "練習時間") + "  " + ClockDuration(duration)));
            card.Children.Add(info);
            if (s.SessionId == justFinishedSessionId && s.State == SessionState.Finished)
                card.Children.Add(BuildFinishScene(s, s.BestCorrectStreak));
            var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            if (s.State == SessionState.Corrupt) info.Children.Add(new TextBlock { Text = UiStrings.Text("此文件无法恢复，已禁用继续练习和错题入本。文件：") + s.FilePath, Foreground = (Brush)FindResource("ErrorBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 8, 0) });
            else
            {
                var open = new Button { Content = s.State == SessionState.Finished ? UiStrings.Text("查看结果") : UiStrings.Text("继续练习"), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center }; open.Click += async (_, _) => await OpenSessionFromPageAsync(s.SessionId, "存档"); actions.Children.Add(open);
                var wrong = new Button { Content = UiStrings.Text("整轮错题入本"), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center }; wrong.Click += async (_, _) => { var a = await _services.Records.AddWrongAsync(s.SessionId); if (!a.IsSuccess) ShowError(a.Error!); else ShowMessage($"新增 {a.Data!.NewQuestions} 道题，{a.Data.NewDetails} 条作答记录。", "已加入错题本"); }; actions.Children.Add(wrong);
            }
            if (s.State != SessionState.Corrupt) card.Children.Add(actions);

        }
        return page;
    }

    private async Task<UIElement> BuildPracticePageAsync(int streak = 0)
    {
        _correctEffectTarget = null;
        _practiceFeedbackNotice = null;
        _practiceInputs = null;
        if (_activeSession?.CurrentItem is null)
            return Notice(UiStrings.Text("本轮已完成"), UiStrings.Text("本轮结果已存档。可在存档页查看并将错题加入错题本。"), "empty");
        if (_readOnlyHistory) return await BuildHistoryPageAsync();

        var current = _activeSession;
        var session = current.Session;
        var examActive = session.ExamDeadlineUtc is not null && session.State == SessionState.InProgress;
        var item = current.CurrentItem;
        var prompt = item.Prompt;
        var sessionId = session.SessionId;
        var index = item.ItemIndex;
        _answerChecks.Clear();
        _blankInputs.Clear();
        _reviewChecks.Clear();
        _examSingleButtons.Clear();
        _shortInput = null;

        var page = PracticePageStack(session.Title, L(
            $"题号 {index + 1} / {session.Total}　·　{TypeText(prompt.Type)}　·　已完成 {session.Answered + session.Skipped}　·　待自评 {session.PendingSelfReview}",
            $"Question {index + 1} / {session.Total} · {TypeText(prompt.Type)} · {session.Answered + session.Skipped} completed · {session.PendingSelfReview} pending",
            $"第 {index + 1} 問 / {session.Total} · {TypeText(prompt.Type)} · 完了 {session.Answered + session.Skipped} · 自己採点待ち {session.PendingSelfReview}"));
        page.Children.Add(ProgressFor(session, index));
        if (examActive) AddExamCountdown(page, session);

        var navigation = new WrapPanel();
        var previous = PracticeButton(UiStrings.Text("上一题"), () => MoveAsync(-1, sessionId, index));
        previous.IsEnabled = index > 0;
        navigation.Children.Add(previous);
        var next = PracticeButton(UiStrings.Text("下一题"), () => MoveAsync(1, sessionId, index));
        next.IsEnabled = index + 1 < session.Total;
        navigation.Children.Add(next);
        page.Children.Add(navigation);

        var card = NewCard(page);
        AddPrompt(card, prompt);
        if (item.Feedback is null)
        {
            var inputs = _practiceInputs = new StackPanel();
            card.Children.Add(inputs);
            if (prompt.Type is QuestionType.Single or QuestionType.Multiple or QuestionType.Indefinite)
            {
                KeyboardNavigation.SetDirectionalNavigation(inputs, KeyboardNavigationMode.Contained);
                foreach (var option in prompt.Options)
                {
                    var text = DisplayOption(option);
                    var selected = item.Draft?.OptionIds?.Contains(option.Id) == true;
                    if (prompt.Type == QuestionType.Single)
                    {
                        var choice = new Button
                        {
                            Style = (Style)FindResource("SingleAnswerOption"), Content = OptionText(text)
                        };
                        AutomationProperties.SetName(choice, text);
                        if (selected)
                        {
                            choice.Background = (Brush)FindResource("AccentSoftBrush");
                            choice.BorderBrush = (Brush)FindResource("AccentBrush");
                            AutomationProperties.SetItemStatus(choice, UiStrings.Text("已保存的草稿选项"));
                        }
                        if (examActive)
                        {
                            _examSingleButtons.Add((choice, option.Id));
                            choice.Click += async (_, _) => await SaveExamChoiceAsync(page, sessionId, index, option.Id);
                        }
                        else choice.Click += async (_, _) => await SubmitSingleAsync(page, sessionId, index, option.Id);
                        AddOptionRow(inputs, prompt, option, choice);
                    }
                    else
                    {
                        var choice = AnswerOption(option.Id, text);
                        choice.IsChecked = selected;
                        choice.Checked += (_, _) => ScheduleDraftSave();
                        choice.Unchecked += (_, _) => ScheduleDraftSave();
                        _answerChecks.Add(choice);
                        AddOptionRow(inputs, prompt, option, choice);
                    }
                }
            }
            else if (prompt.Type == QuestionType.Fill)
            {
                foreach (var id in prompt.BlankIds)
                {
                    var input = new TextBox
                    {
                        MaxWidth = 700, Margin = new Thickness(0, 6, 0, 6),
                        Text = item.Draft?.Blanks?.GetValueOrDefault(id) ?? ""
                    };
                    input.TextChanged += (_, _) => ScheduleDraftSave();
                    _blankInputs.Add(input);
                    inputs.Children.Add(Labeled(UiStrings.Text("填空 ") + id, input));
                }
            }
            else
            {
                _shortInput = new TextBox
                {
                    AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 140,
                    Text = item.Draft?.Text ?? "", Margin = new Thickness(0, 6, 0, 10)
                };
                _shortInput.TextChanged += (_, _) => ScheduleDraftSave();
                inputs.Children.Add(Labeled(UiStrings.Text("你的答案"), _shortInput));
            }
        }
        else
        {
            var feedback = item.Feedback;
            var single = prompt.Type == QuestionType.Single && feedback.IsCorrect is not null;
            var correctOption = AddReadOnlyOptions(card, prompt, item.Draft, feedback, single ? streak : 0);
            _practiceFeedbackNotice = AddFeedback(card, prompt, feedback, item.Draft,
                feedback.State != AnswerState.PendingSelfReview, streak, showVerdict: !single);
            if (feedback.IsCorrect == true)
            {
                if (single && correctOption is { } option) _practiceFeedbackNotice = option.Row;
                _correctEffectTarget = (_practiceFeedbackNotice, single ? correctOption?.Label : null);
            }
            if (prompt.Type == QuestionType.Short && feedback.State == AnswerState.PendingSelfReview)
            {
                card.Children.Add(SectionLabel(UiStrings.Text("逐项自评得分点")));
                var inputs = _practiceInputs = new StackPanel();
                card.Children.Add(inputs);
                foreach (var point in feedback.Answer?.Points ?? [])
                {
                    var choice = AnswerOption(point.Id, point.Text);
                    _reviewChecks.Add(choice);
                    inputs.Children.Add(choice);
                }
                Task ReviewAsync(Verdict verdict) => RunPracticeActionAsync(sessionId, index, _ =>
                    UpdatePracticeAsync(PracticeAction.SelfReview, met: _reviewChecks.Where(choice => choice.IsChecked == true)
                        .Select(choice => (string)choice.Tag!).ToArray(), verdict: verdict));
                var row = new WrapPanel();
                row.Children.Add(PracticeButton(UiStrings.Text("自评正确"), () => ReviewAsync(Verdict.Correct)));
                row.Children.Add(PracticeButton(UiStrings.Text("自评错误"), () => ReviewAsync(Verdict.Incorrect)));
                card.Children.Add(row);
            }
        }
        card.Children.Add(await BuildFavoriteButtonAsync(prompt.QuestionId, sessionId));
        if (item.Feedback?.IsCorrect == false)
            card.Children.Add(BuildAddSingleWrongButton(sessionId, prompt.QuestionId));

        var actions = new WrapPanel();
        if (item.Feedback is null && !examActive)
        {
            if (prompt.Type != QuestionType.Single)
                actions.Children.Add(PracticeButton(UiStrings.Text("保存草稿"), () => RunPracticeActionAsync(sessionId, index, _ => FlushDraftAsync())));
            actions.Children.Add(PracticeButton(UiStrings.Text("跳过"), () => SkipCurrentAsync(sessionId, index)));
            if (prompt.Type != QuestionType.Single)
                actions.Children.Add(PracticeButton(UiStrings.Text("提交并查看反馈"), () => SubmitCurrentAsync(sessionId, index), true));
        }
        actions.Children.Add(PracticeButton(examActive ? L("交卷", "Submit exam", "提出する") : UiStrings.Text("结束本轮"),
            () => FinishPracticeAsync(sessionId, index), examActive || item.Feedback is not null && index + 1 == session.Total));
        page.Children.Add(actions);
        return page;
    }

    private ProgressBar ProgressFor(SessionView session, int itemIndex)
    {
        var completed = session.Answered + session.Skipped;
        var bar = new ProgressBar { Minimum = 0, Maximum = Math.Max(1, session.Total), Value = Math.Min(completed, session.Total), Height = 8, Foreground = (Brush)FindResource("AccentBrush"), Background = (Brush)FindResource("LineBrush"), Margin = new Thickness(2, -8, 2, 12), ToolTip = L($"已完成 {completed} / {session.Total}", $"{completed} / {session.Total} completed", $"完了 {completed} / {session.Total}") };
        AutomationProperties.SetName(bar, L($"已完成 {completed} / {session.Total}，当前第 {itemIndex + 1} 题",
            $"{completed} / {session.Total} completed, current question {itemIndex + 1}",
            $"完了 {completed} / {session.Total}、現在は第 {itemIndex + 1} 問"));
        return bar;
    }

    private async Task<UIElement> BuildHistoryPageAsync()
    {
        var active = _activeSession!; var session = active.Session; var item = active.CurrentItem!; var prompt = item.Prompt;
        var completed = session.Answered + session.Skipped;
        var page = PracticePageStack(FormatArchiveTitle(session) + UiStrings.Text(" · 只读回看"), L(
            $"第 {item.ItemIndex + 1} / {session.Total} 题　·　已完成 {completed}　·　正确 {session.Correct}　·　错误 {session.Wrong}　·　跳过 {session.Skipped}　·　待自评 {session.PendingSelfReview}",
            $"Question {item.ItemIndex + 1} / {session.Total} · {completed} completed · {session.Correct} correct · {session.Wrong} wrong · {session.Skipped} skipped · {session.PendingSelfReview} pending",
            $"第 {item.ItemIndex + 1} 問 / {session.Total} · 完了 {completed} · 正解 {session.Correct} · 不正解 {session.Wrong} · スキップ {session.Skipped} · 自己採点待ち {session.PendingSelfReview}"));
        page.Children.Add(ProgressFor(session, item.ItemIndex));
        var card = NewCard(page);
        AddPrompt(card, prompt);
        AddReadOnlyOptions(card, prompt, item.Draft, item.Feedback);
        if (item.Feedback is { } feedback)
        {
            var examPending = session.ExamDeadlineUtc is not null && feedback.State == AnswerState.PendingSelfReview;
            AddFeedback(card, prompt, feedback, item.Draft, showReviewedPoints: !examPending);
            if (examPending) AddExamSelfReview(card, session, item);
        }
        else
        {
            var title = item.State switch
            {
                AnswerState.Skipped => UiStrings.Text("↷ 已跳过"),
                AnswerState.PendingSelfReview => UiStrings.Text("◷ 待自评"),
                AnswerState.Graded => UiStrings.Text("已判定"),
                _ => UiStrings.Text("未作答")
            };
            var detail = item.Draft is null ? UiStrings.Text("本题没有可显示的作答内容。") : UiStrings.Text("本题有已保存的作答草稿。");
            card.Children.Add(Notice(title, detail, "pending"));
            if (item.Draft is not null)
                card.Children.Add(FeedbackText(UiStrings.Text("保存的作答　") + SubmittedAnswerText(prompt, item.Draft), topMargin: 10));
        }

        card.Children.Add(await BuildFavoriteButtonAsync(prompt.QuestionId, session.SessionId));
        if (item.Feedback?.IsCorrect == false)
            card.Children.Add(BuildAddSingleWrongButton(session.SessionId, prompt.QuestionId));

        var actions = new WrapPanel();
        var previous = PracticeButton(UiStrings.Text("上一题"), async () => await BrowseHistoryAsync(-1, session.SessionId, item.ItemIndex)); previous.IsEnabled = item.ItemIndex > 0; actions.Children.Add(previous);
        var next = PracticeButton(UiStrings.Text("下一题"), async () => await BrowseHistoryAsync(1, session.SessionId, item.ItemIndex)); next.IsEnabled = item.ItemIndex + 1 < session.Total; actions.Children.Add(next);
        actions.Children.Add(PracticeButton(UiStrings.Text("返回存档"), async () => { _readOnlyHistory = false; _page = "存档"; await ShowPageAsync(_page); }));
        page.Children.Add(actions);
        return page;
    }

    private async Task<Button> BuildFavoriteButtonAsync(string questionId, string sessionId)
    {
        Result<Page<FavoriteDto>> favorites;
        try { favorites = await _services.Records.ListFavoritesAsync(new PageRequest(1000)); }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return new Button { Content = UiStrings.Text("暂时无法读取收藏"), IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Left };
        }
        var isFavorite = favorites.IsSuccess && favorites.Data!.Items.Any(x => x.QuestionId == questionId && x.IsFavorite);
        var favorite = new Button { Content = isFavorite ? UiStrings.Text("★ 已收藏") : UiStrings.Text("☆ 收藏此题"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 15, 0, 0) };
        favorite.Click += async (_, _) =>
        {
            var result = await _services.Records.SetFavoriteAsync(questionId, !isFavorite, new FavoriteSource(FavoriteSourceKind.Session, sessionId));
            if (!result.IsSuccess) ShowError(result.Error!);
            else { isFavorite = !isFavorite; favorite.Content = isFavorite ? UiStrings.Text("★ 已收藏") : UiStrings.Text("☆ 收藏此题"); }
        };
        return favorite;
    }

    private Button BuildAddSingleWrongButton(string sessionId, string questionId)
    {
        var addWrong = new Button { Content = UiStrings.Text("将本题加入错题本"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(8, 15, 0, 0) };
        addWrong.Click += async (_, _) =>
        {
            var added = await _services.Records.AddWrongAsync(sessionId, [questionId]);
            if (!added.IsSuccess) ShowError(added.Error!);
            else ShowMessage($"新增 {added.Data!.NewQuestions} 道题，{added.Data.NewDetails} 条错题记录。", "已加入错题本");
        };
        return addWrong;
    }

    private async Task BrowseHistoryAsync(int delta, string sessionId, int itemIndex)
    {
        ClearParticleFeedback();
        await _practiceTransitionGate.WaitAsync();
        try
        {
            var active = _activeSession;
            if (_closeAttemptRunning || _page != "练习" || active?.CurrentItem is null || !_readOnlyHistory || active.Session.SessionId != sessionId || active.CurrentItem.ItemIndex != itemIndex) return;
            var target = itemIndex + delta;
            if (target < 0 || target >= active.Session.Total) return;
            var result = await _services.Practice.GetItemAsync(sessionId, target);
            if (!result.IsSuccess) { ShowError(result.Error!); return; }
            if (_activeSession?.Session.SessionId != sessionId || _activeSession.CurrentItem?.ItemIndex != itemIndex) return;
            _activeSession = _activeSession with { CurrentItem = result.Data };
            ShowContent(await BuildPracticePageAsync());
        }
        finally { _practiceTransitionGate.Release(); }
    }

    private Task SubmitSingleAsync(UIElement page, string sessionId, int itemIndex, string optionId) =>
        RunPracticeActionAsync(sessionId, itemIndex, async item =>
        {
            if (item.Feedback is not null || item.Prompt.Type != QuestionType.Single) return;
            CancelPendingDraftSave();
            await UpdatePracticeAsync(PracticeAction.Submit, new AnswerInput(OptionIds: [optionId]));
        }, page);

    private async Task RenderPracticePageAsync(bool focusFeedback = false, int streak = 0)
    {
        var content = await BuildPracticePageAsync(streak);
        ShowContent(content, focusTarget: focusFeedback ? _practiceFeedbackNotice : null);
    }

    private Task SubmitCurrentAsync(string sessionId, int itemIndex) =>
        RunPracticeActionAsync(sessionId, itemIndex, async item =>
        {
            if (item.Feedback is not null) return;
            var answer = CurrentAnswer(item.Prompt.Type);
            if ((item.Prompt.Type is QuestionType.Multiple or QuestionType.Indefinite) && (answer.OptionIds?.Count ?? 0) == 0)
            {
                ShowMessage(UiStrings.Text("请至少选择一个选项。此题仍未判定，可以继续作答。"), UiStrings.Text("尚未选择答案"));
                return;
            }
            CancelPendingDraftSave();
            await UpdatePracticeAsync(PracticeAction.Submit, answer);
        });

    private Task SkipCurrentAsync(string sessionId, int itemIndex) =>
        RunPracticeActionAsync(sessionId, itemIndex, async item =>
        {
            if (item.Feedback is not null || !await FlushDraftAsync()) return;
            await UpdatePracticeAsync(PracticeAction.Skip);
        });

    private Task FinishPracticeAsync(string sessionId, int itemIndex) =>
        RunPracticeActionAsync(sessionId, itemIndex, async item =>
        {
            if (item.Feedback is null && !ExamHasExpired(_activeSession!.Session) && !await FlushDraftAsync()) return;
            if (!await UpdatePracticeAsync(PracticeAction.Finish, refresh: false)) return;
            _activeExams.Remove(sessionId);
            _readOnlyHistory = false;
            _page = "存档";
            UpdateNavigation(_page);
            ShowContent(await BuildSessionsPageAsync(_activeSession!.Session.ExamDeadlineUtc is null ? sessionId : null));
        });

    private AnswerInput CurrentAnswer(QuestionType t) => t switch
    {
        QuestionType.Single => _activeSession?.CurrentItem?.Draft ?? new AnswerInput(),
        QuestionType.Multiple or QuestionType.Indefinite => new AnswerInput(OptionIds: _answerChecks.Where(x => x.IsChecked == true).Select(x => (string)x.Tag!).ToArray()),
        QuestionType.Fill => new AnswerInput(Blanks: _activeSession!.CurrentItem!.Prompt.BlankIds.Select((id, i) => (id, text: _blankInputs.ElementAtOrDefault(i)?.Text ?? "")).ToDictionary(x => x.id, x => x.text)),
        _ => new AnswerInput(Text: _shortInput?.Text)
    };

    private async void ScheduleDraftSave()
    {
        if (_readOnlyHistory || _activeSession?.CurrentItem is null || _activeSession.CurrentItem.Feedback is not null) return;
        _draftSaveCancellation?.Cancel();
        var cts = _draftSaveCancellation = new CancellationTokenSource();
        var sessionId = _activeSession.Session.SessionId; var index = _activeSession.CurrentItem.ItemIndex; var type = _activeSession.CurrentItem.Prompt.Type;
        try
        {
                if (_activeSession?.Session.ExamDeadlineUtc is null) await Task.Delay(650, cts.Token);
            await _practiceTransitionGate.WaitAsync(cts.Token);
            try
            {
                if (!cts.IsCancellationRequested && _page == "练习" && !_readOnlyHistory && !_closeAttemptRunning &&
                    _activeSession?.Session.SessionId == sessionId && _activeSession.CurrentItem?.ItemIndex == index &&
                    _activeSession.CurrentItem.Feedback is null)
                    await UpdatePracticeAsync(PracticeAction.SaveDraft, CurrentAnswer(type), refresh: false);
            }
            finally { _practiceTransitionGate.Release(); }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_draftSaveCancellation, cts)) _draftSaveCancellation = null;
            cts.Dispose();
        }
    }

    private void CancelPendingDraftSave()
    {
        _draftSaveCancellation?.Cancel();
        _draftSaveCancellation = null;
    }

    private async Task<bool> FlushDraftAsync()
    {
        CancelPendingDraftSave();
        if (_activeSession?.CurrentItem is not { Feedback: null } item || item.Prompt.Type == QuestionType.Single || _activeSession.Session.State != SessionState.InProgress) return true;
        return await UpdatePracticeAsync(PracticeAction.SaveDraft, CurrentAnswer(item.Prompt.Type), refresh: false);
    }

    private Task MoveAsync(int delta, string sessionId, int itemIndex)
    {
        ClearParticleFeedback();
        return RunPracticeActionAsync(sessionId, itemIndex, async _ =>
        {
            ClearParticleFeedback();
            var target = itemIndex + delta;
            if (target < 0 || target >= _activeSession!.Session.Total || !await FlushDraftAsync()) return;
            if (await MoveToPracticeItemAsync(target))
                await RenderPracticePageAsync();
        });
    }

    private async Task<bool> MoveToPracticeItemAsync(int targetIndex)
    {
        // Read the destination before changing the stored index, so a read failure leaves the current item open.
        var next = await _services.Practice.GetItemAsync(_activeSession!.Session.SessionId, targetIndex);
        if (next.IsSuccess)
            return await UpdatePracticeAsync(PracticeAction.Navigate, destination: next.Data!, refresh: false);

        ShowError(next.Error!);
        return false;
    }

    private async Task RunPracticeActionAsync(string sessionId, int itemIndex, Func<PracticeItemView, Task> action, UIElement? sourcePage = null)
    {
        if (sourcePage is null) await _practiceTransitionGate.WaitAsync();
        else if (!await _practiceTransitionGate.WaitAsync(0)) return;

        var hostDisabled = false;
        try
        {
            if (_closeAttemptRunning || _page != "练习" || _readOnlyHistory || _activeSession?.Session is not { State: SessionState.InProgress } session ||
                session.SessionId != sessionId || _activeSession.CurrentItem is not { } item || item.ItemIndex != itemIndex ||
                (sourcePage is not null && !ReferenceEquals(sourcePage, PageHost.Content))) return;
            PageHost.IsEnabled = false;
            hostDisabled = true;
            await action(item);
        }
        finally
        {
            if (hostDisabled) PageHost.IsEnabled = true;
            _practiceTransitionGate.Release();
        }
    }

    private async Task<bool> UpdatePracticeAsync(PracticeAction action, AnswerInput? answer = null,
        PracticeItemView? destination = null, IReadOnlyList<string>? met = null, Verdict? verdict = null,
        bool refresh = true)
    {
        var requestedSessionId = _activeSession?.Session.SessionId;
        var requestedItemIndex = _activeSession?.CurrentItem?.ItemIndex;
        if (requestedSessionId is null || requestedItemIndex is null || _readOnlyHistory) return false;
        await _practiceGate.WaitAsync();
        try
        {
            var active = _activeSession;
            if (active?.CurrentItem is not { } item || active.Session.SessionId != requestedSessionId ||
                item.ItemIndex != requestedItemIndex || active.Session.State != SessionState.InProgress) return false;
            var command = new PracticeCommand(active.Session.SessionId, Guid.NewGuid().ToString("D"), active.Session.Version,
                item.ItemIndex, action, answer, destination?.ItemIndex, met, verdict);
            var result = await _services.Practice.UpdateAsync(command);
            if (!result.IsSuccess && result.Error?.Code == "STALE_VERSION")
            {
                var latest = await _services.Practice.OpenAsync(requestedSessionId);
                if (latest.IsSuccess && latest.Data!.Session.State == SessionState.InProgress &&
                    latest.Data.CurrentItem is { } fresh && fresh.ItemIndex == requestedItemIndex &&
                    (action != PracticeAction.Submit || fresh.Feedback is null))
                {
                    active = latest.Data;
                    item = fresh;
                    _activeSession = active;
                    result = await _services.Practice.UpdateAsync(command with { OperationId = Guid.NewGuid().ToString("D"), ExpectedVersion = active.Session.Version });
                }
                else if (latest.IsSuccess)
                {
                    await OpenSessionAsync(requestedSessionId);
                    ReportPracticeFailure(UiStrings.Text("练习状态已更新，请核对当前题目后继续。"), UiStrings.Text("练习状态已更新"));
                    return false;
                }
            }
            if (!result.IsSuccess)
            {
                if (result.Error?.Code == "EXAM_EXPIRED") return false;
                if (_closeAttemptRunning) _closingOperationError = result.Error!.Message;
                else ShowError(result.Error!);
                return false;
            }

            var receipt = result.Data!;
            var updatedItem = action switch
            {
                PracticeAction.Navigate => destination!,
                PracticeAction.SaveDraft => item with { Draft = answer },
                PracticeAction.Submit => item with { Draft = answer, Feedback = receipt.Feedback, State = receipt.Feedback!.State },
                PracticeAction.SelfReview => item with { Feedback = receipt.Feedback, State = receipt.Feedback!.State },
                PracticeAction.Skip => item with { State = AnswerState.Skipped },
                _ => item
            };
            _activeSession = active with { Session = receipt.Session, CurrentItem = updatedItem };
            var streak = receipt.Feedback?.IsCorrect == true && action is (PracticeAction.Submit or PracticeAction.SelfReview)
                ? receipt.Session.CorrectStreak : 0;

            if (refresh)
            {
                if (action == PracticeAction.Skip && receipt.Session.CurrentIndex != item.ItemIndex)
                    await OpenSessionAsync(requestedSessionId);
                else
                    await RenderPracticePageAsync(focusFeedback: receipt.Feedback is not null, streak: streak);
                if (streak > 0)
                {
                    PlayCorrectSound();
                    RequestParticleFeedback(requestedSessionId, requestedItemIndex.Value, streak);
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or SqliteException or UnauthorizedAccessException)
        {
            ReportPracticeFailure(ex.Message, UiStrings.Text("练习操作失败"));
            return false;
        }
        finally { _practiceGate.Release(); }
    }

    private void ReportPracticeFailure(string message, string title)
    {
        if (_closeAttemptRunning) _closingOperationError = message;
        else ShowMessage(message, title);
    }

    private async Task OpenSessionAsync(string id)
    {
        var r = await _services.Practice.OpenAsync(id); if (!r.IsSuccess) { ShowError(r.Error!); return; }
        var opened = r.Data!;
        if (opened.Session.BankId is { } bankId && string.IsNullOrWhiteSpace(opened.Session.BankTitle))
        {
            var tree = await _services.Library.ListTreeAsync();
            var title = tree.Data?.Banks.FirstOrDefault(bank => bank.Id == bankId)?.Title;
            opened = opened with { Session = opened.Session with { BankTitle = title } };
        }
        TrackExam(opened.Session);
        if (opened.Session.State == SessionState.InProgress && ExamHasExpired(opened.Session))
        {
            var session = opened.Session;
            var submitted = await _services.Practice.UpdateAsync(new(id, Guid.NewGuid().ToString("D"), session.Version,
                session.CurrentIndex, PracticeAction.Finish));
            if (!submitted.IsSuccess) { ShowError(submitted.Error!); return; }
            _activeExams.Remove(id);
            opened = new(submitted.Data!.Session with { BankTitle = opened.Session.BankTitle }, opened.CurrentItem);
        }
        _readOnlyHistory = opened.Session.State == SessionState.Finished;
        if (_readOnlyHistory)
        {
            var index = Math.Clamp(opened.Session.CurrentIndex, 0, opened.Session.Total - 1);
            var item = await _services.Practice.GetItemAsync(id, index);
            if (!item.IsSuccess) { ShowError(item.Error!); return; }
            opened = opened with { CurrentItem = item.Data };
        }
        _activeSession = opened;
        _page = "练习";
        UpdateNavigation(_page);
        ShowContent(await BuildPracticePageAsync());
    }

    private string FormatArchiveTitle(SessionView session, IReadOnlyDictionary<string, string>? bankTitles = null)
    {
        var bankTitle = session.BankTitle;
        if (string.IsNullOrWhiteSpace(bankTitle) && session.BankId is { } id)
            bankTitle = bankTitles?.GetValueOrDefault(id);
        var title = string.IsNullOrWhiteSpace(bankTitle) ? session.Title : $"{session.Title} · {bankTitle}";
        return session.ExamDeadlineUtc is null ? title : $"{ExamLabel} · {title}";
    }

    private async Task<UIElement> BuildWrongPageAsync()
    {
        var page = new StackPanel(); var r = await _services.Records.ListWrongAsync(new PageRequest(500)); if (!r.IsSuccess) return ErrorPage(r.Error!);
        if (r.Data!.Items.Count == 0) { page.Children.Add(Notice(UiStrings.Text("错题本还是空的"), UiStrings.Text("到存档中选择“整轮错题入本”。"), "empty")); return page; }


        var favoritesResult = await _services.Records.ListFavoritesAsync(new PageRequest(500)); var favoriteIds = favoritesResult.IsSuccess ? favoritesResult.Data!.Items.Where(x => x.IsFavorite).Select(x => x.QuestionId).ToHashSet() : new HashSet<string>();
        foreach (var group in r.Data.Items.GroupBy(x => x.QuestionId))
        {
            var d = group.First(); var card = NewCard(page); card.Children.Add(new TextBlock { Text = d.Snapshot.Stem, FontSize = 17, FontWeight = FontWeights.SemiBold });
            card.Children.Add(new TextBlock { Text = $"{TypeText(d.Snapshot.Type)} · {group.Count()} 次错题记录", Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 5, 0, 0) });
            var favorite = new Button { Content = favoriteIds.Contains(d.QuestionId) ? UiStrings.Text("★ 已收藏") : UiStrings.Text("☆ 收藏此题"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
            favorite.Click += async (_, _) => { var isFavorite = !favoriteIds.Contains(d.QuestionId); var changed = await _services.Records.SetFavoriteAsync(d.QuestionId, isFavorite, new FavoriteSource(FavoriteSourceKind.Session, d.SessionId)); if (!changed.IsSuccess) ShowError(changed.Error!); else { if (isFavorite) favoriteIds.Add(d.QuestionId); else favoriteIds.Remove(d.QuestionId); favorite.Content = isFavorite ? UiStrings.Text("★ 已收藏") : UiStrings.Text("☆ 收藏此题"); } }; card.Children.Add(favorite);
            var details = new Expander { Header = UiStrings.Text("展开各轮题目快照与作答"), Margin = new Thickness(0, 8, 0, 0) }; var detailPanel = new StackPanel();
            var attempts = group.OrderByDescending(attempt => attempt.AddedUtc).ToArray();
            details.Expanded += async (_, e) =>
            {
                if (!ReferenceEquals(e.Source, details) || detailPanel.Children.Count != 0) return;
                foreach (var attempt in attempts)
                {
                    var box = NewCard(detailPanel, inset: true);
                    box.Children.Add(SectionLabel($"{attempt.SessionTitle ?? attempt.SessionId} · {attempt.AddedUtc.ToLocalTime():yyyy-MM-dd HH:mm} · 版本 {attempt.RevisionId}"));
                    var saved = attempt.Snapshot;
                    var prompt = new PromptView(saved.Id, saved.RevisionId, saved.Type, saved.Stem,
                        saved.Options, saved.StemMedia ?? [], [], attempt.Assets);
                    var feedback = new FeedbackView(AnswerState.Graded,
                        attempt.IsCorrect, saved.Answer, saved.Explanation, saved.ExplanationMedia ?? [], []);
                    AddPrompt(box, prompt);
                    AddReadOnlyOptions(box, prompt, attempt.SubmittedAnswer, feedback);
                    var showReviewedPoints = false;
                    if (saved.Type == QuestionType.Short && attempt.ItemIndex is int index)
                    {
                        var item = await _services.Practice.GetItemAsync(attempt.SessionId, index);
                        if (item.IsSuccess && item.Data is { Feedback: { } review } stored &&
                            stored.Prompt.QuestionId == attempt.QuestionId && stored.Prompt.RevisionId == attempt.RevisionId)
                        {
                            feedback = feedback with { MetPointIds = review.MetPointIds };
                            showReviewedPoints = true;
                        }
                    }
                    AddFeedback(box, prompt, feedback, attempt.SubmittedAnswer, showReviewedPoints);
                }
            };

            details.Content = detailPanel; card.Children.Add(details);
        }
        return page;
    }

    private async Task<UIElement> BuildFavoritesPageAsync()
    {
        var page = new StackPanel(); var r = await _services.Records.ListFavoritesAsync(new PageRequest(500)); if (!r.IsSuccess) return ErrorPage(r.Error!);
        var favorites = r.Data!.Items.Where(x => x.IsFavorite).ToList(); if (favorites.Count == 0) { page.Children.Add(Notice(UiStrings.Text("还没有收藏题目"), UiStrings.Text("练习中点击“收藏此题”即可保存。"), "empty")); return page; }
        foreach (var f in favorites)
        {
            var card = NewCard(page); card.Children.Add(new TextBlock { Text = f.Snapshot.Stem, FontSize = 17, FontWeight = FontWeights.SemiBold });
            card.Children.Add(new TextBlock { Text = $"{f.BankTitle ?? UiStrings.Text("已保存快照")} · {TypeText(f.Snapshot.Type)}", Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 5, 0, 8) });
            var remove = new Button { Content = UiStrings.Text("取消收藏") }; remove.Click += async (_, _) => { var x = await _services.Records.SetFavoriteAsync(f.QuestionId, false, new FavoriteSource(FavoriteSourceKind.Catalog, f.Snapshot.Id)); if (!x.IsSuccess) ShowError(x.Error!); else await ShowPageAsync("收藏集"); }; card.Children.Add(remove);
        }
        return page;
    }

    private async void Import_Click(object sender, RoutedEventArgs e) =>
        await ImportBankAsync(launcher: sender as Control);

    private static string? DroppedBankPath(IDataObject data) =>
        data.GetData(DataFormats.FileDrop, autoConvert: false) is string[] { Length: 1 } files &&
        string.Equals(Path.GetExtension(files[0]), ".json", StringComparison.OrdinalIgnoreCase)
            ? files[0]
            : null;

    private string? CopyableBankPath(DragEventArgs e) =>
        !_importInProgress && !_closeAttemptRunning && !_allowClose && _services is not null &&
        (e.AllowedEffects & DragDropEffects.Copy) != 0 ? DroppedBankPath(e.Data) : null;

    private void Bank_PreviewDragOver(object sender, DragEventArgs e)
    {
        var path = CopyableBankPath(e);
        SetBankDropOutline(path is not null);
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false)) return;
        e.Effects = path is not null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Bank_PreviewDragLeave(object sender, DragEventArgs e) => SetBankDropOutline(false);

    private async void Bank_PreviewDrop(object sender, DragEventArgs e)
    {
        SetBankDropOutline(false);
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false)) return;
        var path = CopyableBankPath(e);
        e.Effects = path is not null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        if (path is not null)
            await ImportBankAsync(path);
    }

    private async Task ImportBankAsync(string? path = null, Control? launcher = null)
    {
        if (_importInProgress || _closeAttemptRunning) return;
        var dragged = path is not null;
        ClearImportMotion();
        _importInProgress = true;
        await _practiceTransitionGate.WaitAsync();
        try
        {
            if (_closeAttemptRunning) return;
            if (path is null)
            {
                var dialog = new OpenFileDialog { Title = UiStrings.Text("选择原生题库 JSON"), Filter = UiStrings.Text("本地题库 (*.quizbank.json)|*.quizbank.json|JSON 文件 (*.json)|*.json"), CheckFileExists = true };
                if (dialog.ShowDialog(this) != true) return;
                path = dialog.FileName;
            }
            var result = await _services.Import.StageAsync([new ImportSource(path)], new ImportOptions("local-quiz-bank"));
            if (!result.IsSuccess) { ShowError(result.Error!); return; }
            await ShowImportPreviewAsync(result.Data!, dragged);
        }
        finally
        {
            _importInProgress = false;
            _practiceTransitionGate.Release();
            if (launcher is { IsVisible: true, IsEnabled: true }) launcher.Focus();
        }
    }

    private async Task ShowImportPreviewAsync(ImportPreview p, bool dragged)
    {
        ImportReceipt? receipt = null;
        var window = CreateImportPreviewWindow(p, value => receipt = value, dragged);
        window.ShowDialog();
        if (receipt is null) return;
        _catalogSelection = new CatalogNodeRef(CatalogKind.Bank, receipt.BankId);
        ShowImportReceipt(receipt, dragged);
        if (_page is "题库管理" or "开始刷题")
        {
            _conversionGuideOpen = false;
            await ShowPageAsync(_page);
        }
    }

    private void ShowImportReceipt(ImportReceipt receipt, bool dragged)
    {
        var title = UiStrings.Text("导入完成");
        var text = ImportReceiptText(receipt);
        if (!dragged || !CanPlayImportMotion)
        {
            ShowMessage(text, title);
            return;
        }

        var window = new Window
        {
            Title = title, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            Background = (Brush)FindResource("SurfaceBrush"), Foreground = (Brush)FindResource("TextBrush"),
            FontFamily = FontFamily, FontSize = FontSize, UseLayoutRounding = true, MinWidth = 340
        };
        var root = new DockPanel { Margin = new Thickness(20) };
        var ok = new Button
        {
            Content = L("确定", "OK", "OK"), IsDefault = true, IsCancel = true,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0)
        };
        ok.Click += (_, _) => window.Close();
        DockPanel.SetDock(ok, Dock.Bottom);
        root.Children.Add(ok);
        var row = new DockPanel();
        var motion = CreateImportLightSheets(closing: true);
        DockPanel.SetDock(motion, Dock.Left);
        row.Children.Add(motion);
        row.Children.Add(new TextBlock
        {
            Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 380,
            VerticalAlignment = VerticalAlignment.Center
        });
        root.Children.Add(row);
        window.Content = root;
        window.Loaded += (_, _) =>
        {
            ok.Focus();
            if (CanPlayImportMotion) PlayImportSuccess(motion);
        };
        window.Closed += (_, _) => ClearImportSuccessMotion();
        window.ShowDialog();
    }

    private Window CreateImportPreviewWindow(ImportPreview p, Action<ImportReceipt> committed, bool dragged)
    {
        var window = new Window
        {
            Title = UiStrings.Text("导入预览 · ") + p.CandidateBank.Title,
            Owner = this,
            Width = 900, Height = 660, MinWidth = 700, MinHeight = 500,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)FindResource("CanvasBrush"),
            Foreground = (Brush)FindResource("TextBrush"),
            FontFamily = FontFamily, FontSize = FontSize, UseLayoutRounding = true
        };
        var root = new Grid { Margin = new Thickness(20) };
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = UiStrings.Text("取消"), Margin = new Thickness(0, 0, 8, 0) };
        var confirm = new Button { Content = UiStrings.Text("确认导入"), Style = (Style)FindResource("PrimaryButton"), IsEnabled = p.CanCommit };
        var clone = new Button { Content = UiStrings.Text("另存为新题库"), Style = (Style)FindResource("PrimaryButton"), Visibility = Visibility.Collapsed };
        var conflict = new TextBlock
        {
            Text = L("标识已被题库或回收站占用。可取消后到回收站恢复原项目，或另存为新题库。",
                "ID already in use. Cancel to restore the original if it is in the recycle bin, or save as a new bank.",
                "ID は使用中です。ごみ箱にある場合はキャンセルして復元するか、新しい問題集として保存してください。"),
            Foreground = (Brush)FindResource("ErrorBrush"), Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed
        };
        var allowClose = false;
        var busy = false;

        void SetBusy(bool active)
        {
            busy = active;
            cancel.IsEnabled = !active;
            confirm.IsEnabled = !active && p.CanCommit && confirm.Visibility == Visibility.Visible;
            clone.IsEnabled = !active && p.CanCommit && clone.Visibility == Visibility.Visible;
        }

        window.Closing += async (_, e) =>
        {
            if (allowClose) return;
            e.Cancel = true;
            if (busy) return;
            ClearImportPreviewMotion();
            SetBusy(true);

            // Give WPF time to finish the initial Closing event before trying again.
            await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            Result<bool> result;
            try { result = await _services.Import.CancelAsync(p.StageId); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result = Result<bool>.Fail("无法清理预览", ex.Message, p.StageId);
            }
            if (!result.IsSuccess)
            {
                ShowError(result.Error!, window);
                SetBusy(false);
                cancel.Focus();
                return;
            }

            allowClose = true;
            window.Close();
        };
        window.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            window.Close();
        };
        cancel.Click += (_, _) => window.Close();
        async Task CommitAsync(ImportMode mode, Button button)
        {
            if (busy || !button.IsEnabled) return;
            ClearImportPreviewMotion();
            SetBusy(true);
            var warnings = p.Issues.Where(x => x.Severity == ErrorSeverity.Warning).Select(x => x.Id).ToArray();
            Result<ImportReceipt> result;
            try { result = await _services.Import.CommitAsync(p.StageId, p.Revision, new ImportCommitAction(mode, warnings)); }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                result = Result<ImportReceipt>.Fail("无法确认导入", ex.Message, p.StageId);
            }
            if (!result.IsSuccess)
            {
                if (mode == ImportMode.Create && result.Error!.Code == "IMPORT_CONFLICT")
                {
                    conflict.Visibility = clone.Visibility = Visibility.Visible;
                    confirm.Visibility = Visibility.Collapsed;
                    SetBusy(false);
                    cancel.Focus();
                    return;
                }
                ShowError(result.Error!, window);
                SetBusy(false);
                button.Focus();
                return;
            }

            committed(result.Data!);
            allowClose = true;
            window.Close();
        }
        confirm.Click += async (_, _) => await CommitAsync(ImportMode.Create, confirm);
        clone.Click += async (_, _) => await CommitAsync(ImportMode.Clone, clone);
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        buttons.Children.Add(clone);
        Grid.SetRow(conflict, 1);
        Grid.SetRow(buttons, 2);
        var motion = dragged && CanPlayImportMotion ? CreateImportLightSheets(closing: false) : null;
        root.Children.Add(new ScrollViewer
        {
            Content = BuildImportPreviewBody(p, motion), Focusable = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        root.Children.Add(conflict);
        root.Children.Add(buttons);
        window.Content = root;
        window.Loaded += (_, _) => cancel.Focus();
        if (motion is not null)
        {
            window.Loaded += (_, _) =>
            {
                if (!CanPlayImportMotion) return;
                _importPreviewMotion = motion;
                motion.Play(TimeSpan.FromMilliseconds(330));
            };
            window.Closed += (_, _) => ClearImportPreviewMotion();
        }
        return window;
    }

    private static string ImportReceiptText(ImportReceipt receipt) => receipt.AlreadyCommitted
        ? UiStrings.Text("已有相同题库，本次未新增题目。")
        : $"已导入 {receipt.QuestionCount} 道题。";

    private StackPanel BuildImportPreviewBody(ImportPreview p, ImportLightSheets? motion)
    {
        var body = new StackPanel();
        var title = new TextBlock
        {
            Text = p.CandidateBank.Title, FontSize = 24, FontWeight = FontWeights.Bold,
            TextWrapping = motion is null ? TextWrapping.NoWrap : TextWrapping.Wrap
        };
        var summary = new TextBlock
        {
            Text = $"章节 {p.Chapters.Count} · 题目 {p.Questions.Count} · 资源 {p.Assets.Count}",
            Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 5, 0, 12)
        };
        var heading = new StackPanel();
        heading.Children.Add(title);
        heading.Children.Add(summary);
        if (motion is null) body.Children.Add(heading);
        else
        {
            var header = new DockPanel();
            motion.Margin = new Thickness(12, 0, 8, 0);
            motion.VerticalAlignment = VerticalAlignment.Top;
            DockPanel.SetDock(motion, Dock.Right);
            header.Children.Add(motion);
            header.Children.Add(heading);
            body.Children.Add(header);
        }
        foreach (var issue in p.Issues)
        {
            var message = FeedbackText($"{issue.Severity} · {issue.Location ?? UiStrings.Text("文件")} · {issue.Message}", topMargin: 4);
            message.Foreground = (Brush)FindResource(issue.Severity == ErrorSeverity.Error ? "TextBrush" : "MutedBrush");
            body.Children.Add(message);
        }
        if (p.Issues.Count == 0)
            body.Children.Add(new TextBlock { Text = UiStrings.Text("校验通过"), Foreground = (Brush)FindResource("SuccessBrush") });
        var chapterPaths = new Dictionary<string, string>();
        if (p.Chapters.Count != 0)
        {
            body.Children.Add(new TextBlock { Text = UiStrings.Text("章节"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 4) });
            foreach (var chapter in p.Chapters.OrderBy(chapter => chapter.Order))
            {
                var path = ChapterPath(chapter, p.Chapters);
                if (chapterPaths.TryAdd(chapter.Id, path))
                    body.Children.Add(FeedbackText(path));
            }
        }

        var list = NewCard(body);
        foreach (var draft in p.Questions)
        {
            var question = draft.Question;
            var cell = NewCard(list, inset: true);
            cell.Children.Add(new TextBlock
            {
                Text = question is null ? UiStrings.Text("无法读取题目") : $"{TypeText(question.Type)} · {question.Stem}",
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            if (question is not null)
            {
                var chapter = question.ChapterId is null ? UiStrings.Text("题库根目录") :
                    chapterPaths.GetValueOrDefault(question.ChapterId, question.ChapterId);
                cell.Children.Add(FeedbackText(UiStrings.Text("归属　") + chapter, topMargin: 2));
                if (question.Answer is not null && !draft.Issues.Any(issue => issue.Severity == ErrorSeverity.Error))
                    cell.Children.Add(FeedbackText(UiStrings.Text("参考答案　") + AnswerText(question.Type, question.Answer), topMargin: 2));
            }
            foreach (var issue in draft.Issues)
                cell.Children.Add(new TextBlock { Text = issue.Message, Foreground = (Brush)FindResource(issue.Severity == ErrorSeverity.Error ? "ErrorBrush" : "MutedBrush"), TextWrapping = TextWrapping.Wrap });
        }
        return body;
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var tree = await _services.Library.ListTreeAsync(); if (!tree.IsSuccess) { ShowError(tree.Error!); return; } _banks = tree.Data!.Banks.ToList();
        if (_banks.Count == 0) { ShowMessage(UiStrings.Text("还没有可导出的题库。"), UiStrings.Text("导出题库")); return; }
        var bank = _banks[0];
        if (_banks.Count > 1)
        {
            var chooser = new Window { Title = UiStrings.Text("选择要导出的题库"), Owner = this, Width = 440, MinHeight = 180, SizeToContent = SizeToContent.Height, MaxHeight = SystemParameters.WorkArea.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = (Brush)FindResource("CanvasBrush") };
            var choices = BankPicker(new Thickness(18));
            var choose = new Button { Content = UiStrings.Text("继续"), Style = (Style)FindResource("PrimaryButton"), Margin = new Thickness(18), HorizontalAlignment = HorizontalAlignment.Right };
            var layout = new DockPanel(); DockPanel.SetDock(choose, Dock.Bottom); layout.Children.Add(choose); layout.Children.Add(new ScrollViewer { Content = choices, Focusable = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }); chooser.Content = layout;
            choose.Click += (_, _) => chooser.DialogResult = true; if (chooser.ShowDialog() != true || choices.SelectedItem is not BankDto selected) return; bank = selected;
        }
        var save = new SaveFileDialog { Title = UiStrings.Text("导出题库"), Filter = UiStrings.Text("本地题库 (*.quizbank.json)|*.quizbank.json"), FileName = bank.Title + ".quizbank.json", DefaultExt = ".quizbank.json" };
        if (save.ShowDialog(this) != true) return; var result = await _services.Export.ExportBankAsync(bank.Id, save.FileName); if (!result.IsSuccess) ShowError(result.Error!); else ShowMessage(UiStrings.Text("已导出到所选位置。"), UiStrings.Text("导出完成"));
    }

    private Button PracticeButton(string text, Func<Task> action, bool primary = false) { var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 8) }; if (primary) b.Style = (Style)FindResource("PrimaryButton"); b.Click += async (_, _) => await action(); return b; }
    private Button ActionButton(string text, RoutedEventHandler action, bool primary = false) { var b = new Button { Content = text, Margin = new Thickness(0, 0, 10, 8) }; if (primary) b.Style = (Style)FindResource("PrimaryButton"); b.Click += action; return b; }
    private StackPanel NewCard(Panel parent, bool inset = false, double? padding = null)
    {
        var content = new StackPanel();
        var border = new Border
        {
            Child = content,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(inset ? 12 : 16),
            Padding = new Thickness(padding ?? (inset ? 14 : 20)),
            Margin = inset ? new Thickness(0, 6, 0, 8) : new Thickness(0, 0, 0, 16),
            Background = (Brush)FindResource(inset ? "CanvasBrush" : "SurfaceBrush"),
            BorderBrush = (Brush)FindResource("LineBrush")
        };
        parent.Children.Add(border);
        return content;
    }

    private (WrapPanel Panel, RadioButton Alternate) Segments(string firstLabel, string secondLabel)
    {
        var style = (Style)FindResource("SegmentRadioButton");
        var first = new RadioButton { Content = firstLabel, Style = style, IsChecked = true };
        var second = new RadioButton { Content = secondLabel, Style = style };
        var panel = new WrapPanel();
        KeyboardNavigation.SetTabNavigation(panel, KeyboardNavigationMode.Once);
        panel.Children.Add(first);
        panel.Children.Add(second);
        panel.PreviewKeyDown += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.None || e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return;
            if (Keyboard.FocusedElement is not RadioButton current) return;
            var next = current == first ? second : first;
            if (!next.IsEnabled) return;
            e.Handled = true;
            next.Focus();
            next.IsChecked = true;
        };
        return (panel, second);
    }

    private ComboBox BankPicker(Thickness margin)
    {
        var picker = new ComboBox
        {
            ItemsSource = _banks,
            ItemTemplate = (DataTemplate)FindResource("BankTitleTemplate"),
            SelectedIndex = 0,
            Margin = margin
        };
        TextSearch.SetTextPath(picker, nameof(BankDto.Title));
        picker.SetBinding(ToolTipProperty, new Binding("SelectedItem.Title") { Source = picker });
        return picker;
    }

    private static FrameworkElement Labeled(string label, FrameworkElement control)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var name = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 5, 12, 5) };
        AutomationProperties.SetLabeledBy(control, name);
        Grid.SetColumn(control, 1);
        grid.Children.Add(name);
        grid.Children.Add(control);
        return grid;
    }

    private CheckBox AnswerOption(string id, string text)
    {
        var choice = new CheckBox
        {
            Style = (Style)FindResource("AnswerOption"),
            Content = OptionText(text),
            Tag = id
        };
        AutomationProperties.SetName(choice, text);
        return choice;
    }

    private static TextBlock FeedbackText(string text, double topMargin = 0) => new()
    {
        Text = text,
        FontSize = 15,
        LineHeight = 23,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        Margin = new Thickness(0, topMargin, 0, 0)
    };

    private static string ChapterPath(ChapterDto chapter, IReadOnlyList<ChapterDto> all) { var path = new Stack<string>(); var current = chapter; var guard = 0; while (true) { path.Push(current.Title); if (current.ParentId is null || guard++ > all.Count) break; var parent = all.FirstOrDefault(x => x.Id == current.ParentId); if (parent is null) break; current = parent; } return string.Join(" / ", path); }
    private static IEnumerable<(QuestionType,string)> TypeNames() { yield return (QuestionType.Single,UiStrings.Text("单选")); yield return (QuestionType.Multiple,UiStrings.Text("多选")); yield return (QuestionType.Indefinite,UiStrings.Text("不定项")); yield return (QuestionType.Fill,UiStrings.Text("填空")); yield return (QuestionType.Short,UiStrings.Text("简答")); }
    private static string TypeText(QuestionType type) => TypeNames().FirstOrDefault(x => x.Item1 == type).Item2 ?? UiStrings.Text("未知题型");
    private static string PromptAnswerText(PromptView prompt, QuestionAnswerDto? answer) => prompt.Type switch
    {
        QuestionType.Single or QuestionType.Multiple or QuestionType.Indefinite => string.Join("、", prompt.Options.Where(x => answer?.OptionIds?.Contains(x.Id) == true).Select(DisplayOption)),
        QuestionType.Fill => string.Join("；", answer?.Blanks?.OfType<BlankAnswerDto>().Select(x => $"{x.Id}: {string.Join(" / ", x.Accepted ?? [])}") ?? []),
        QuestionType.Short => answer?.Reference ?? "",
        _ => ""
    };
    private static string AnswerText(QuestionType type, QuestionAnswerDto? answer) => type switch { QuestionType.Single or QuestionType.Multiple or QuestionType.Indefinite => string.Join("、", answer?.OptionIds ?? []), QuestionType.Fill => string.Join("；", answer?.Blanks?.OfType<BlankAnswerDto>().Select(x => $"{x.Id}: {string.Join(" / ", x.Accepted ?? [])}") ?? []), QuestionType.Short => answer?.Reference ?? "", _ => "" };

    private static string SubmittedAnswerText(PromptView prompt, AnswerInput? answer)
    {
        var text = prompt.Type switch
        {
            QuestionType.Single or QuestionType.Multiple or QuestionType.Indefinite =>
                string.Join("、", prompt.Options.Where(option => answer?.OptionIds?.Contains(option.Id) == true).Select(DisplayOption)),
            QuestionType.Fill => string.Join("；", answer?.Blanks?.Select(blank => $"{blank.Key}: {blank.Value}") ?? []),
            _ => answer?.Text
        };
        return string.IsNullOrWhiteSpace(text) ? UiStrings.Text("（无作答）") : text;
    }

    private static string DisplayOption(OptionDto option) =>
        string.IsNullOrWhiteSpace(option.Text) ? option.Id : option.Text;

    private UIElement ErrorPage(AppError e) => Notice(e.Code, e.Message + (e.Location is null ? "" : "\n" + e.Location), "error");
    private void ShowError(AppError e, Window? owner = null) => MessageBox.Show(owner ?? this, e.Message + (e.Location is null ? "" : UiStrings.Text("\n位置：") + e.Location), e.Code, MessageBoxButton.OK, MessageBoxImage.Warning);
    private void ShowMessage(string message, string title) => MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Information);
}
