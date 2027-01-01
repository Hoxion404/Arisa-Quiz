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

    private void AddPracticePrompt(Panel card, PromptView prompt)
    {
        card.Children.Add(new TextBlock
        {
            Text = TypeText(prompt.Type), FontSize = 14, FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("AccentBrush"), Margin = new Thickness(0, 0, 0, 5),
            HorizontalAlignment = HorizontalAlignment.Left, Name = "QuestionTypeLabel"
        });
        AddPrompt(card, prompt);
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
            $"题号 {index + 1} / {session.Total}　·　已完成 {session.Answered + session.Skipped}　·　待自评 {session.PendingSelfReview}",
            $"Question {index + 1} / {session.Total} · {session.Answered + session.Skipped} completed · {session.PendingSelfReview} pending",
            $"第 {index + 1} 問 / {session.Total} · 完了 {session.Answered + session.Skipped} · 自己採点待ち {session.PendingSelfReview}"));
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
        AddPracticePrompt(card, prompt);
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
        var questionTools = new WrapPanel { Margin = new Thickness(0, 15, 0, 0) };
        questionTools.Children.Add(await BuildFavoriteButtonAsync(prompt.QuestionId, sessionId));
        if (!examActive)
        {
            var (addWrongControl, _) = await BuildAddWrongControlAsync(sessionId, prompt.QuestionId);
            questionTools.Children.Add(addWrongControl);
        }
        card.Children.Add(questionTools);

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
        Func<Task>? refreshAddWrong = null;
        if (session.IsWrongPractice && session.State == SessionState.Finished)
            page.Children.Add(await BuildWrongCleanupAsync(session, () => refreshAddWrong?.Invoke() ?? Task.CompletedTask));
        var card = NewCard(page);
        AddPracticePrompt(card, prompt);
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

        var questionTools = new WrapPanel { Margin = new Thickness(0, 15, 0, 0) };
        questionTools.Children.Add(await BuildFavoriteButtonAsync(prompt.QuestionId, session.SessionId));
        var (addWrongControl, refreshWrongState) = await BuildAddWrongControlAsync(session.SessionId, prompt.QuestionId);
        refreshAddWrong = refreshWrongState;
        questionTools.Children.Add(addWrongControl);
        card.Children.Add(questionTools);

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
            return new Button { Name = "FavoriteQuestionButton", Content = UiStrings.Text("暂时无法读取收藏"), IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 8, 6) };
        }
        var isFavorite = favorites.IsSuccess && favorites.Data!.Items.Any(x => x.QuestionId == questionId && x.IsFavorite);
        var favorite = new Button { Name = "FavoriteQuestionButton", Content = isFavorite ? UiStrings.Text("★ 已收藏") : UiStrings.Text("☆ 收藏此题"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 8, 6) };
        favorite.Click += async (_, _) =>
        {
            var result = await _services.Records.SetFavoriteAsync(questionId, !isFavorite, new FavoriteSource(FavoriteSourceKind.Session, sessionId));
            if (!result.IsSuccess) ShowError(result.Error!);
            else { isFavorite = !isFavorite; favorite.Content = isFavorite ? UiStrings.Text("★ 已收藏") : UiStrings.Text("☆ 收藏此题"); }
        };
        return favorite;
    }

    private async Task<(FrameworkElement Control, Func<Task> Refresh)> BuildAddWrongControlAsync(string sessionId, string questionId)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 6) };
        string AddedLabel() => L("✓ 已加入错题本", "✓ In mistake notebook", "✓ 間違いノートに追加済み");
        string AddLabel() => L("加入错题本", "Add to mistake notebook", "間違いノートに追加");
        var addWrong = new Button
        {
            Name = "AddWrongButton",
            HorizontalAlignment = HorizontalAlignment.Left
        };
        ToolTipService.SetShowOnDisabled(addWrong, true);
        var status = new TextBlock
        {
            Name = "AddWrongStatus",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Foreground = (Brush)FindResource("SuccessBrush"),
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var busy = false;

        async Task RefreshAsync()
        {
            Result<IReadOnlySet<string>> activeWrong;
            try { activeWrong = await _services.Records.GetActiveWrongQuestionIdsAsync(); }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                addWrong.Content = L("暂时无法读取错题本", "Mistakes unavailable", "間違いノートを読み込めません");
                addWrong.IsEnabled = false;
                addWrong.ToolTip = null;
                status.Visibility = Visibility.Collapsed;
                return;
            }
            var inWrongBook = activeWrong.IsSuccess && activeWrong.Data!.Contains(questionId);
            addWrong.Content = inWrongBook ? AddedLabel() : AddLabel();
            addWrong.IsEnabled = !inWrongBook;
            addWrong.ToolTip = inWrongBook
                ? L("该题已在错题本中，不会重复加入。", "This question is already in the mistake notebook.", "この問題はすでに間違いノートに追加されています。")
                : null;
            AutomationProperties.SetName(addWrong, inWrongBook ? AddedLabel() : AddLabel());
            if (!inWrongBook) status.Visibility = Visibility.Collapsed;
        }

        await RefreshAsync();
        addWrong.Click += async (_, _) =>
        {
            if (busy || !addWrong.IsEnabled || _closeAttemptRunning) return;
            busy = true;
            addWrong.IsEnabled = false;
            try
            {
                var added = await _services.Records.AddManualWrongAsync(sessionId, questionId);
                if (!added.IsSuccess)
                {
                    addWrong.IsEnabled = true;
                    ShowError(added.Error!);
                    return;
                }
                addWrong.Content = AddedLabel();
                addWrong.ToolTip = L("该题已在错题本中，不会重复加入。", "This question is already in the mistake notebook.", "この問題はすでに間違いノートに追加されています。");
                AutomationProperties.SetName(addWrong, AddedLabel());
                status.Text = L("已加入错题本", "Added to mistake notebook", "間違いノートに追加しました");
                status.Visibility = Visibility.Visible;
            }
            finally { busy = false; }
        };
        panel.Children.Add(addWrong);
        panel.Children.Add(status);
        return (panel, RefreshAsync);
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
            _trashView = false;
            _archiveCategory = null;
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

    private void Bank_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false)) return;
        e.Effects = !_importInProgress && !_closeAttemptRunning && _services is not null &&
            (e.AllowedEffects & DragDropEffects.Copy) != 0 && DroppedBankPath(e.Data) is not null
                ? DragDropEffects.Copy
                : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Bank_PreviewDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false)) return;
        Bank_PreviewDragOver(sender, e);
        if (e.Effects == DragDropEffects.Copy && DroppedBankPath(e.Data) is { } path)
            await ImportBankAsync(path);
    }

    private async Task ImportBankAsync(string? path = null, Control? launcher = null)
    {
        if (_importInProgress || _closeAttemptRunning) return;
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
            await ShowImportPreviewAsync(result.Data!);
        }
        finally
        {
            _importInProgress = false;
            _practiceTransitionGate.Release();
            if (launcher is { IsVisible: true, IsEnabled: true }) launcher.Focus();
        }
    }

    private async Task ShowImportPreviewAsync(ImportPreview p)
    {
        ImportReceipt? receipt = null;
        var purgedTrash = false;
        ImportConflictInfo? initialConflict = null;
        if (p.CanCommit)
        {
            try
            {
                var inspected = await _services.Import.InspectConflictAsync(p.StageId, p.Revision);
                if (inspected.IsSuccess) initialConflict = inspected.Data;
            }
            catch (Exception ex) when (IsCatalogAccessFailure(ex)) { }
        }
        var window = CreateImportPreviewWindow(p, (value, purged) => { receipt = value; purgedTrash = purged; }, initialConflict);
        window.ShowDialog();
        if (receipt is null) return;
        _catalogSelection = new CatalogNodeRef(CatalogKind.Bank, receipt.BankId);
        ShowMessage(purgedTrash
            ? L($"已永久删除回收站同名项，并导入 {receipt.QuestionCount} 道题。",
                $"Permanently deleted the matching recycle bin bank and imported {receipt.QuestionCount} questions.",
                $"ごみ箱の同名問題集を完全削除し、{receipt.QuestionCount} 問をインポートしました。")
            : ImportReceiptText(receipt), UiStrings.Text("导入完成"));
        if (_page is "题库管理" or "开始刷题")
        {
            _conversionGuideOpen = false;
            await ShowPageAsync(_page);
        }
    }

    private Window CreateImportPreviewWindow(ImportPreview p, Action<ImportReceipt, bool> committed, ImportConflictInfo? initialConflict = null)
    {
        var window = new Window
        {
            Title = UiStrings.Text("导入预览 · ") + p.CandidateBank.Title,
            Width = 900, Height = 680, MinWidth = 700, MinHeight = 520,
            WindowStartupLocation = IsVisible ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Background = (Brush)FindResource("CanvasBrush"),
            Foreground = (Brush)FindResource("TextBrush"),
            FontFamily = FontFamily, FontSize = FontSize, UseLayoutRounding = true
        };
        if (IsVisible) window.Owner = this;
        var root = new Grid { Margin = new Thickness(20) };
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Name = "ImportCancelButton", Content = UiStrings.Text("取消"), Margin = new Thickness(0, 0, 8, 0) };
        var confirm = new Button { Name = "ImportConfirmButton", Content = UiStrings.Text("确认导入"), Style = (Style)FindResource("PrimaryButton"), IsEnabled = p.CanCommit };
        var clone = new Button { Name = "ImportCloneButton", Content = UiStrings.Text("另存为新题库"), Margin = new Thickness(0, 0, 8, 0), Visibility = Visibility.Collapsed };
        var purgeImport = new Button
        {
            Name = "ImportPurgeTrashButton",
            Content = L("删除回收站同名项并导入", "Delete bin copy & import", "ごみ箱の同名項目を削除してインポート"),
            Style = (Style)FindResource("PrimaryButton"),
            Visibility = Visibility.Collapsed
        };

        var conflictBox = new Border
        {
            Name = "ImportConflictPanel",
            Margin = new Thickness(0, 10, 0, 0),
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed
        };
        conflictBox.SetResourceReference(Border.BackgroundProperty, "ErrorSoftBrush");
        conflictBox.SetResourceReference(Border.BorderBrushProperty, "ErrorBrush");
        var conflictStack = new StackPanel();
        var conflictHeading = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        conflictHeading.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        var conflictDetail = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        var conflictTarget = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        conflictTarget.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var purgeConfirmPanel = new StackPanel { Name = "ImportPurgeConfirmPanel", Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
        var purgeConfirmText = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
        purgeConfirmText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        var purgeConfirmButtons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var purgeBack = new Button { Name = "ImportPurgeBackButton", Content = L("返回", "Back", "戻る"), Margin = new Thickness(0, 0, 8, 0) };
        var purgeConfirmExecute = new Button
        {
            Name = "ImportPurgeConfirmButton",
            Content = L("确认永久删除并导入", "Confirm permanent delete & import", "完全削除してインポートを確定"),
            Style = (Style)FindResource("PrimaryButton")
        };
        purgeConfirmButtons.Children.Add(purgeBack);
        purgeConfirmButtons.Children.Add(purgeConfirmExecute);
        purgeConfirmPanel.Children.Add(purgeConfirmText);
        purgeConfirmPanel.Children.Add(purgeConfirmButtons);
        conflictStack.Children.Add(conflictHeading);
        conflictStack.Children.Add(conflictDetail);
        conflictStack.Children.Add(conflictTarget);
        conflictStack.Children.Add(purgeConfirmPanel);
        conflictBox.Child = conflictStack;

        var currentConflict = initialConflict ?? new ImportConflictInfo(ImportConflictKind.None, 0, [], null, []);
        var allowClose = false;
        var busy = false;
        var confirmingPurge = false;

        string AmbiguityText(string? reason) => reason switch
        {
            "TITLE_MISMATCH" => L("回收站中存在同标识但不同名称的题库，为避免误删不支持一键删除。请取消后前往「题库管理 → 回收站」核对处理，或另存为新题库。",
                "The recycle bin contains a bank with the same ID but a different title. One-click deletion is disabled to prevent accidental loss. Check the recycle bin or save as a new bank.",
                "ごみ箱に同じ ID で名前の異なる問題集があるため、誤削除防止のためワンクリック削除はできません。ごみ箱で確認するか、新しい問題集として保存してください。"),
            "GROUP_BATCH" => L("冲突题库位于回收站的整组删除批次中（包含分组或其他内容），为避免误删不支持一键删除。请取消后前往「题库管理 → 回收站」核对处理，或另存为新题库。",
                "The conflicting bank is part of a deleted group batch in the recycle bin. One-click deletion is disabled to avoid removing the group or sibling banks. Check the recycle bin or save as a new bank.",
                "競合する問題集はごみ箱のグループ一括削除に含まれています。誤削除防止のためワンクリック削除はできません。ごみ箱で確認するか、新しい問題集として保存してください。"),
            "PARTIAL_BATCH" => L("冲突标识属于回收站中的局部章节或题目批次，不支持一键删除。请取消后前往「题库管理 → 回收站」核对处理，或另存为新题库。",
                "The conflicting IDs belong to a partial chapter or question batch in the recycle bin. One-click deletion is disabled. Check the recycle bin or save as a new bank.",
                "競合する ID はごみ箱内の章または問題の部分削除に含まれています。ごみ箱で確認するか、新しい問題集として保存してください。"),
            "MULTIPLE_BATCHES" => L("冲突涉及回收站中的多个批次，为避免误删不支持一键删除。请取消后前往「题库管理 → 回收站」核对处理，或另存为新题库。",
                "The conflict spans multiple recycle bin batches. One-click deletion is disabled to prevent accidental loss. Check the recycle bin or save as a new bank.",
                "競合がごみ箱内の複数バッチにまたがっています。誤削除防止のためワンクリック削除はできません。ごみ箱で確認するか、新しい問題集として保存してください。"),
            "HAS_DEPENDENT_BATCHES" => L("回收站中仍有依赖此题库的其他删除批次，为避免误删不支持一键删除。请取消后前往「题库管理 → 回收站」核对处理，或另存为新题库。",
                "Other recycle bin batches still depend on this bank. One-click deletion is disabled. Check the recycle bin or save as a new bank.",
                "ごみ箱内にこの問題集へ依存する別バッチが残っています。ごみ箱で確認するか、新しい問題集として保存してください。"),
            "BANK_ID_MISMATCH" => L("冲突的章节或题目标识属于回收站中的另一本题库，为避免误删不支持一键删除。请取消后前往「题库管理 → 回收站」核对处理，或另存为新题库。",
                "Conflicting chapter or question IDs belong to a different bank in the recycle bin. One-click deletion is disabled. Check the recycle bin or save as a new bank.",
                "競合する章または問題の ID がごみ箱内の別の問題集に属しています。ごみ箱で確認するか、新しい問題集として保存してください。"),
            _ => L("回收站冲突目标存在歧义，为避免误删不支持一键删除。请取消后前往「题库管理 → 回收站」核对处理，或另存为新题库。",
                "The recycle bin conflict target is ambiguous. One-click deletion is disabled. Check the recycle bin or save as a new bank.",
                "ごみ箱の競合対象を一つに特定できないため、ワンクリック削除はできません。ごみ箱で確認するか、新しい問題集として保存してください。")
        };

        string FormatBatches(IReadOnlyList<ImportConflictBatch> batches)
        {
            if (batches.Count == 0) return "";
            var lines = batches.Take(4).Select(b =>
            {
                var time = b.DeletedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                return L($"· {b.SummaryTitle}（删除于 {time}，题库 {b.BankCount} · 章节 {b.ChapterCount} · 题目 {b.QuestionCount}）",
                    $"· {b.SummaryTitle} (deleted {time}, banks {b.BankCount} · chapters {b.ChapterCount} · questions {b.QuestionCount})",
                    $"· {b.SummaryTitle}（削除日時 {time}、問題集 {b.BankCount} · 章 {b.ChapterCount} · 問題 {b.QuestionCount}）");
            }).ToList();
            if (batches.Count > 4)
                lines.Add(L($"· 其余 {batches.Count - 4} 个冲突批次…", $"· {batches.Count - 4} more conflicting batches…", $"· ほか {batches.Count - 4} 件の競合バッチ…"));
            return string.Join(Environment.NewLine, lines);
        }

        void SetBusy(bool active)
        {
            busy = active;
            cancel.IsEnabled = !active;
            confirm.IsEnabled = !active && p.CanCommit && confirm.Visibility == Visibility.Visible;
            clone.IsEnabled = !active && p.CanCommit && clone.Visibility == Visibility.Visible;
            purgeImport.IsEnabled = !active && p.CanCommit && purgeImport.Visibility == Visibility.Visible && !confirmingPurge;
            purgeBack.IsEnabled = !active && confirmingPurge;
            purgeConfirmExecute.IsEnabled = !active && confirmingPurge;
        }

        void ApplyConflict(ImportConflictInfo info)
        {
            currentConflict = info;
            confirmingPurge = false;
            purgeConfirmPanel.Visibility = Visibility.Collapsed;
            conflictTarget.Visibility = Visibility.Collapsed;
            conflictTarget.Text = "";
            if (info.Kind == ImportConflictKind.None)
            {
                conflictBox.Visibility = Visibility.Collapsed;
                confirm.Visibility = Visibility.Visible;
                clone.Visibility = Visibility.Collapsed;
                purgeImport.Visibility = Visibility.Collapsed;
                SetBusy(busy);
                return;
            }

            conflictBox.Visibility = Visibility.Visible;
            confirm.Visibility = Visibility.Collapsed;
            clone.Visibility = Visibility.Visible;
            var canPurge = info.Kind == ImportConflictKind.TrashSameNameBank && info.PurgeTarget is not null;
            purgeImport.Visibility = canPurge ? Visibility.Visible : Visibility.Collapsed;
            clone.Style = (Style)FindResource(canPurge ? typeof(Button) : "PrimaryButton");

            var activeList = string.Join(L("、", ", ", "、"), info.ActiveBankTitles);
            switch (info.Kind)
            {
                case ImportConflictKind.Active:
                    conflictHeading.Text = L("与现有活动题库冲突", "Conflicts with an active question bank", "有効な問題集と競合しています");
                    conflictDetail.Text = L($"标识已被现有活动题库占用（{activeList}），且内容存在差异。不会删除活动题库；可取消，或另存为新题库。",
                        $"IDs are already used by active bank(s) ({activeList}) with different content. Active banks will not be deleted. Cancel or save as a new bank.",
                        $"ID は有効な問題集（{activeList}）で使用中で内容が異なります。有効な問題集は削除されません。キャンセルするか、新しい問題集として保存してください。");
                    break;
                case ImportConflictKind.ActiveAndTrash:
                    conflictHeading.Text = L("同时与活动题库和回收站冲突", "Conflicts with both active banks and the recycle bin", "有効な問題集とごみ箱の両方と競合しています");
                    conflictDetail.Text = L($"标识同时被活动题库（{activeList}）与回收站占用。为防误删活动题库，不支持一键删除；可取消，或另存为新题库。",
                        $"IDs are used by both active bank(s) ({activeList}) and the recycle bin. One-click deletion is disabled to protect active banks. Cancel or save as a new bank.",
                        $"ID が有効な問題集（{activeList}）とごみ箱の両方で使用されています。有効な問題集を保護するためワンクリック削除はできません。キャンセルするか、新しい問題集として保存してください。");
                    var bothSummary = FormatBatches(info.TrashBatches);
                    if (bothSummary.Length > 0) { conflictTarget.Text = bothSummary; conflictTarget.Visibility = Visibility.Visible; }
                    break;
                case ImportConflictKind.TrashSameNameBank when info.PurgeTarget is { } target:
                    var location = string.IsNullOrWhiteSpace(target.GroupTitle)
                        ? UiStrings.Text("根目录")
                        : UiStrings.Text("根目录") + " / " + target.GroupTitle;
                    var deletedTime = target.DeletedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                    conflictHeading.Text = L("与回收站中的同名题库冲突", "Conflicts with a same-name bank in the recycle bin", "ごみ箱内の同名問題集と競合しています");
                    conflictDetail.Text = L("标识仅被回收站中的以下同名题库占用。可一键永久删除该回收站项（不可恢复）并继续按原标识导入，也可取消（到回收站恢复）或另存为新题库。",
                        "IDs are only held by the matching bank below in the recycle bin. You can permanently delete this recycle bin entry (cannot be undone) and continue importing with the original IDs, or cancel / save as a new bank.",
                        "ID はごみ箱内の以下の同名問題集のみで使用されています。このごみ箱項目を完全削除（復元不可）して元の ID でインポートを続けるか、キャンセルまたは新しい問題集として保存できます。");
                    conflictTarget.Text = L(
                        $"目标题库：{target.Title}　｜　原位置：{location}\n删除时间：{deletedTime}　｜　范围：章节 {target.ChapterCount} · 题目 {target.QuestionCount}\n题库标识：{target.BankId}",
                        $"Target bank: {target.Title}  |  Original location: {location}\nDeleted: {deletedTime}  |  Scope: Chapters {target.ChapterCount} · Questions {target.QuestionCount}\nBank ID: {target.BankId}",
                        $"対象の問題集：{target.Title}　｜　元の場所：{location}\n削除日時：{deletedTime}　｜　範囲：章 {target.ChapterCount} · 問題 {target.QuestionCount}\n問題集 ID：{target.BankId}");
                    conflictTarget.Visibility = Visibility.Visible;
                    break;
                default:
                    conflictHeading.Text = L("与回收站冲突（存在歧义，不支持一键删除）", "Ambiguous recycle bin conflict (one-click delete disabled)", "ごみ箱と競合しています（特定できないためワンクリック削除不可）");
                    conflictDetail.Text = AmbiguityText(info.AmbiguityReason);
                    var batchSummary = FormatBatches(info.TrashBatches);
                    if (batchSummary.Length > 0) { conflictTarget.Text = batchSummary; conflictTarget.Visibility = Visibility.Visible; }
                    break;
            }
            SetBusy(busy);
        }

        async Task RefreshConflictAsync()
        {
            try
            {
                var inspected = await _services.Import.InspectConflictAsync(p.StageId, p.Revision);
                if (inspected.IsSuccess) ApplyConflict(inspected.Data!);
                else ApplyConflict(new ImportConflictInfo(ImportConflictKind.TrashAmbiguous, 0, [], null, []));
            }
            catch (Exception ex) when (IsCatalogAccessFailure(ex))
            {
                ApplyConflict(new ImportConflictInfo(ImportConflictKind.TrashAmbiguous, 0, [], null, []));
            }
        }

        window.Closing += async (_, e) =>
        {
            if (allowClose) return;
            e.Cancel = true;
            if (busy) return;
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
            if (confirmingPurge && !busy)
            {
                confirmingPurge = false;
                purgeConfirmPanel.Visibility = Visibility.Collapsed;
                SetBusy(false);
                cancel.Focus();
                return;
            }
            window.Close();
        };
        cancel.Click += (_, _) => window.Close();

        async Task CommitAsync(ImportMode mode, Button button, string? trashBatchId = null, long? expectedCatalogRevision = null)
        {
            if (busy || !button.IsEnabled) return;
            SetBusy(true);
            var warnings = p.Issues.Where(x => x.Severity == ErrorSeverity.Warning).Select(x => x.Id).ToArray();
            Result<ImportReceipt> result;
            try
            {
                result = await _services.Import.CommitAsync(p.StageId, p.Revision,
                    new ImportCommitAction(mode, warnings, trashBatchId, expectedCatalogRevision));
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                result = Result<ImportReceipt>.Fail("无法确认导入", ex.Message, p.StageId);
            }
            if (!result.IsSuccess)
            {
                if (mode == ImportMode.Create && result.Error!.Code == "IMPORT_CONFLICT")
                {
                    await RefreshConflictAsync();
                    SetBusy(false);
                    cancel.Focus();
                    return;
                }
                if (mode == ImportMode.PurgeTrashAndCreate && result.Error!.Code is "STALE_VERSION" or "IMPORT_CONFLICT")
                {
                    await RefreshConflictAsync();
                    ShowError(result.Error!, window);
                    SetBusy(false);
                    cancel.Focus();
                    return;
                }
                ShowError(result.Error!, window);
                SetBusy(false);
                button.Focus();
                return;
            }

            committed(result.Data!, mode == ImportMode.PurgeTrashAndCreate);
            allowClose = true;
            window.Close();
        }

        confirm.Click += async (_, _) => await CommitAsync(ImportMode.Create, confirm);
        clone.Click += async (_, _) => await CommitAsync(ImportMode.Clone, clone);
        purgeImport.PreviewMouseLeftButtonDown += (_, e) => { if (e.ClickCount > 1) e.Handled = true; };
        purgeConfirmExecute.PreviewMouseLeftButtonDown += (_, e) => { if (e.ClickCount > 1) e.Handled = true; };
        purgeImport.Click += (_, _) =>
        {
            if (busy || !purgeImport.IsEnabled || currentConflict.PurgeTarget is not { } target) return;
            var deletedTime = target.DeletedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            purgeConfirmText.Text = L(
                $"确认永久删除回收站同名题库「{target.Title}」（删除于 {deletedTime}，章节 {target.ChapterCount} · 题目 {target.QuestionCount}）并继续导入？此操作不可撤销；外部源文件及已有存档、错题、收藏和统计不受影响。",
                $"Permanently delete recycle bin bank \"{target.Title}\" (deleted {deletedTime}, {target.ChapterCount} chapters, {target.QuestionCount} questions) and continue importing? This cannot be undone. External source files, saves, mistakes, favorites and statistics remain untouched.",
                $"ごみ箱の同名問題集「{target.Title}」（削除日時 {deletedTime}、章 {target.ChapterCount} · 問題 {target.QuestionCount}）を完全削除してインポートを続けますか？この操作は取り消せません。外部ファイル・履歴・間違いノート・お気に入り・統計には影響しません。");
            confirmingPurge = true;
            purgeConfirmPanel.Visibility = Visibility.Visible;
            SetBusy(false);
            purgeBack.Focus();
        };
        purgeBack.Click += (_, _) =>
        {
            if (busy) return;
            confirmingPurge = false;
            purgeConfirmPanel.Visibility = Visibility.Collapsed;
            SetBusy(false);
            cancel.Focus();
        };
        purgeConfirmExecute.Click += async (_, _) =>
        {
            if (currentConflict.PurgeTarget is not { } target) return;
            await CommitAsync(ImportMode.PurgeTrashAndCreate, purgeConfirmExecute, target.BatchId, currentConflict.CatalogRevision);
        };

        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        buttons.Children.Add(clone);
        buttons.Children.Add(purgeImport);
        Grid.SetRow(conflictBox, 1);
        Grid.SetRow(buttons, 2);
        root.Children.Add(new ScrollViewer
        {
            Content = BuildImportPreviewBody(p), Focusable = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        root.Children.Add(conflictBox);
        root.Children.Add(buttons);
        window.Content = root;
        ApplyConflict(currentConflict);
        window.Loaded += (_, _) => cancel.Focus();
        return window;
    }

    private static string ImportReceiptText(ImportReceipt receipt) => receipt.AlreadyCommitted
        ? UiStrings.Text("已有相同题库，本次未新增题目。")
        : $"已导入 {receipt.QuestionCount} 道题。";

    private StackPanel BuildImportPreviewBody(ImportPreview p)
    {
        var body = new StackPanel(); body.Children.Add(new TextBlock { Text = p.CandidateBank.Title, FontSize = 24, FontWeight = FontWeights.Bold }); body.Children.Add(new TextBlock { Text = $"章节 {p.Chapters.Count} · 题目 {p.Questions.Count} · 资源 {p.Assets.Count}", Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 5, 0, 12) });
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
