using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using QuizApp.Contracts;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private readonly Dictionary<string, DateTimeOffset> _activeExams = [];
    private readonly Dictionary<string, DateTimeOffset> _examRetry = [];
    private readonly List<(Button Button, string Id)> _examSingleButtons = [];
    private DispatcherTimer? _examTimer;
    private TextBlock? _examCountdown;
    private bool _examTickRunning;

    private string ExamLabel => L("模拟考", "Mock exam", "模擬試験");
    private static bool ExamHasExpired(SessionView session) =>
        session.ExamDeadlineUtc is { } deadline && DateTimeOffset.UtcNow >= deadline;

    private UIElement BuildExamSetup(LibraryTree tree)
    {
        var page = new StackPanel();
        var card = NewCard(page);
        if (_banks.Count == 0)
        {
            card.Children.Add(Notice(UiStrings.Text("还没有题库"), UiStrings.Text("先到“题库管理”导入原生 .quizbank.json 文件。"), "empty"));
            return page;
        }
        var bank = BankPicker(new Thickness(0));
        card.Children.Add(Labeled(UiStrings.Text("题库"), bank));
        var (range, byChapter) = Segments(UiStrings.Text("整本题库"), UiStrings.Text("选择章节"));
        card.Children.Add(Labeled(L("抽题范围", "Question scope", "出題範囲"), range));
        var chapters = new ListBox { SelectionMode = SelectionMode.Multiple, MaxHeight = 304 };
        var chapterField = Labeled(UiStrings.Text("章节"), chapters);
        chapterField.Visibility = Visibility.Collapsed;
        card.Children.Add(chapterField);
        var minutes = new TextBox { Text = "60", MaxLength = 3 };
        card.Children.Add(Labeled(L("考试时长（分钟）", "Exam length (minutes)", "試験時間（分）"), minutes));

        var counts = new Dictionary<QuestionType, (TextBox Entry, TextBlock Availability)>();
        foreach (var (kind, label) in TypeNames())
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var count = new TextBox { Text = "0", Width = 78, MaxLength = 5 };
            var availability = new TextBlock { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(count);
            row.Children.Add(availability);
            card.Children.Add(Labeled(label, row));
            counts.Add(kind, (count, availability));
        }
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        var start = new Button { Content = L("开始模拟考", "Start mock exam", "模擬試験を開始"), IsEnabled = false,
            Style = (Style)FindResource("PrimaryButton"), HorizontalAlignment = HorizontalAlignment.Left };
        card.Children.Add(status);
        card.Children.Add(start);
        var available = new Dictionary<QuestionType, int>();
        var ready = false;
        var generation = 0;
        SessionScope Scope() => byChapter.IsChecked == true
            ? new(SelectionScope.Chapters, chapters.SelectedItems.OfType<ListBoxItem>().Select(item => (string)item.Tag).ToArray())
            : new(SelectionScope.All);
        bool ReadCounts(out Dictionary<QuestionType, int> requested)
        {
            requested = [];
            var valid = ready;
            foreach (var (kind, fields) in counts)
            {
                var max = available.GetValueOrDefault(kind);
                var inRange = int.TryParse(fields.Entry.Text, out var count) && count >= 0 && count <= max;
                fields.Availability.Text = L($"可抽 {max}", $"{max} available", $"出題可能 {max} 問")
                    + (count > max ? L($" · 缺 {count - max}", $" · {count - max} short", $" · {count - max} 問不足") : "");
                valid &= inRange;
                requested.Add(kind, count);
            }
            return valid && requested.Values.Any(count => count > 0);
        }
        void Validate()
        {
            var countsValid = ReadCounts(out _);
            start.IsEnabled = countsValid && int.TryParse(minutes.Text, out var value) && value is >= 1 and <= 600;
        }
        async Task ReloadAvailability()
        {
            var request = ++generation;
            ready = false;
            available.Clear();
            Validate();
            status.Text = "";
            if (bank.SelectedItem is not BankDto selected) return;
            try
            {
                var result = await _services.Practice.GetExamAvailabilityAsync(selected.Id, Scope());
                if (request != generation || _closeAttemptRunning) return;
                if (result.IsSuccess)
                {
                    available = result.Data!.ToDictionary();
                    ready = true;
                }
                else status.Text = result.Error!.Message;
            }
            catch (Exception error) when (error is System.IO.IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                if (request == generation) status.Text = error.Message;
            }
            Validate();
        }
        void ReloadChapters()
        {
            chapters.Items.Clear();
            if (bank.SelectedItem is not BankDto selected) return;
            foreach (var chapter in tree.Chapters.Where(chapter => tree.ChapterBankIds?.GetValueOrDefault(chapter.Id) == selected.Id))
                chapters.Items.Add(new ListBoxItem { Content = ChapterPath(chapter, tree.Chapters.ToList()), Tag = chapter.Id });
        }
        bank.SelectionChanged += async (_, _) => { ReloadChapters(); await ReloadAvailability(); };
        byChapter.Checked += async (_, _) => { chapterField.Visibility = Visibility.Visible; await ReloadAvailability(); };
        byChapter.Unchecked += async (_, _) => { chapterField.Visibility = Visibility.Collapsed; await ReloadAvailability(); };
        chapters.SelectionChanged += async (_, _) => await ReloadAvailability();
        foreach (var pair in counts.Values) pair.Entry.TextChanged += (_, _) => Validate();
        minutes.TextChanged += (_, _) => Validate();
        page.Loaded += async (_, _) => { ReloadChapters(); await ReloadAvailability(); };
        start.Click += async (_, _) =>
        {
            if (!start.IsEnabled || bank.SelectedItem is not BankDto selected || !ReadCounts(out var requested)) return;
            var request = new StartRequest(Guid.NewGuid().ToString("D"), selected.Id, Scope())
                { Exam = new(int.Parse(minutes.Text), requested) };
            start.IsEnabled = false;
            await _practiceTransitionGate.WaitAsync();
            try
            {
                if (_page != "开始刷题" || _closeAttemptRunning) return;
                var result = await _services.Practice.StartAsync(request);
                if (!result.IsSuccess) { status.Text = result.Error!.Message; return; }
                _practiceNavigationPage = "开始刷题";
                await OpenSessionAsync(result.Data!.SessionId);
            }
            finally { _practiceTransitionGate.Release(); Validate(); }
        };
        return page;
    }

    private Task SaveExamChoiceAsync(UIElement page, string sessionId, int index, string id) =>
        RunPracticeActionAsync(sessionId, index, async _ =>
        {
            if (!await UpdatePracticeAsync(PracticeAction.SaveDraft, new AnswerInput(OptionIds: [id]), refresh: false)) return;
            foreach (var (button, option) in _examSingleButtons)
            {
                if (option == id)
                {
                    button.Background = (Brush)FindResource("AccentSoftBrush");
                    button.BorderBrush = (Brush)FindResource("AccentBrush");
                }
                else
                {
                    button.ClearValue(Control.BackgroundProperty);
                    button.ClearValue(Control.BorderBrushProperty);
                }
                System.Windows.Automation.AutomationProperties.SetItemStatus(button,
                    option == id ? UiStrings.Text("已保存的草稿选项") : "");
            }
        }, page);

    private void AddExamCountdown(Panel page, SessionView session)
    {
        _examCountdown = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) };
        page.Children.Add(_examCountdown);
        UpdateExamCountdown(session.ExamDeadlineUtc!.Value);
    }

    private void UpdateExamCountdown(DateTimeOffset deadline)
    {
        if (_examCountdown is null) return;
        var seconds = Math.Max(0, (long)Math.Ceiling((deadline - DateTimeOffset.UtcNow).TotalSeconds));
        _examCountdown.Text = $"{ExamLabel} · {seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}";
    }

    private async Task InitializeExamsAsync()
    {
        try
        {
            foreach (var session in await _services.Practice.GetActiveExamsAsync()) TrackExam(session);
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning(error.Message);
        }
    }

    private void TrackExam(SessionView session)
    {
        if (session is not { State: SessionState.InProgress, ExamDeadlineUtc: { } deadline }) return;
        _activeExams[session.SessionId] = deadline;
        if (_examTimer is null)
        {
            _examTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _examTimer.Tick += async (_, _) => await ExamTickAsync();
        }
        _examTimer.Start();
    }

    private async Task ExamTickAsync()
    {
        if (_examTickRunning || _closeAttemptRunning) return;
        _examTickRunning = true;
        try
        {
            if (_page == "练习" && _activeSession?.Session is { State: SessionState.InProgress, ExamDeadlineUtc: { } deadline })
                UpdateExamCountdown(deadline);
            foreach (var (id, end) in _activeExams.ToArray())
            {
                var now = DateTimeOffset.UtcNow;
                if (end > now || _examRetry.GetValueOrDefault(id) > now) continue;
                if (_page == "练习" && _activeSession?.Session.SessionId == id && _activeSession.CurrentItem is { } item)
                {
                    await FinishPracticeAsync(id, item.ItemIndex);
                    continue;
                }
                if (!await _practiceTransitionGate.WaitAsync(0)) continue;
                try
                {
                    if (_closeAttemptRunning) return;
                    var opened = await _services.Practice.OpenAsync(id);
                    if (!opened.IsSuccess)
                    {
                        _examRetry[id] = now.AddSeconds(5);
                        continue;
                    }
                    var session = opened.Data!.Session;
                    if (session.State == SessionState.InProgress)
                    {
                        var result = await _services.Practice.UpdateAsync(new(id, Guid.NewGuid().ToString("D"), session.Version,
                            session.CurrentIndex, PracticeAction.Finish));
                        if (!result.IsSuccess)
                        {
                            _examRetry[id] = now.AddSeconds(5);
                            continue;
                        }
                    }
                    _activeExams.Remove(id);
                    _examRetry.Remove(id);
                    if (_page == "存档" && !_closeAttemptRunning) await ShowPageAsync(_page, focusContent: false);
                }
                finally { _practiceTransitionGate.Release(); }
            }
            if (_activeExams.Count == 0) _examTimer?.Stop();
        }
        finally { _examTickRunning = false; }
    }

    private void AddExamSelfReview(Panel card, SessionView session, PracticeItemView item)
    {
        var points = (item.Feedback?.Answer?.Points ?? []).Select(point => (point.Id, Choice: AnswerOption(point.Id, point.Text))).ToArray();
        foreach (var point in points) card.Children.Add(point.Choice);
        var actions = new WrapPanel();
        async Task Review(Verdict verdict)
        {
            await _practiceTransitionGate.WaitAsync();
            try
            {
                if (_closeAttemptRunning || !_readOnlyHistory || _activeSession?.Session.SessionId != session.SessionId ||
                    _activeSession.CurrentItem?.ItemIndex != item.ItemIndex || _activeSession.CurrentItem.Feedback?.State != AnswerState.PendingSelfReview) return;
                var result = await _services.Practice.UpdateAsync(new(session.SessionId, Guid.NewGuid().ToString("D"),
                    _activeSession.Session.Version, item.ItemIndex, PracticeAction.SelfReview,
                    MetPointIds: points.Where(point => point.Choice.IsChecked == true).Select(point => point.Id).ToArray(), Verdict: verdict));
                if (!result.IsSuccess) { ShowError(result.Error!); return; }
                _activeSession = new(result.Data!.Session, item with { Feedback = result.Data.Feedback, State = AnswerState.Graded });
                ShowContent(await BuildHistoryPageAsync());
            }
            finally { _practiceTransitionGate.Release(); }
        }
        actions.Children.Add(PracticeButton(UiStrings.Text("自评正确"), () => Review(Verdict.Correct)));
        actions.Children.Add(PracticeButton(UiStrings.Text("自评错误"), () => Review(Verdict.Incorrect)));
        card.Children.Add(actions);
    }
}
