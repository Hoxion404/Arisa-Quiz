using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Automation;
using QuizApp.Contracts;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private bool _trashView;
    private string? _archiveCategory;
    private ArchiveOrder _archiveOrder;
    private string CategoryLabel => L("分类","Category","分類");
    private string Uncategorized => L("未分类","Uncategorized","未分類");
    private string TrashLabel => L("存档回收站","Archive trash","履歴のごみ箱");
    private string PurgeLabel => L("彻底删除","Delete permanently","完全に削除");

    private async Task<UIElement> BuildSessionsPageAsync(string? justFinishedSessionId = null)
    {
        _archiveHasForegroundArisa = justFinishedSessionId is not null;
        var page = new StackPanel(); var r = await _services.Practice.ArchivesAsync(); if (!r.IsSuccess) return ErrorPage(r.Error!);
        CollectStudyTime();
        await SaveStudyTimeAsync();
        var savedTimes = await _services.Records.GetPracticeTimesAsync();
        var studyTimes = (savedTimes.Data ?? []).GroupBy(row => row.SessionId)
            .ToDictionary(group => group.Key, group => group.Sum(row => row.Milliseconds));
        var sessions = r.Data!;
        var finishedReview = sessions.FirstOrDefault(s => s.SessionId == justFinishedSessionId &&
            s.State == SessionState.Finished && s.IsWrongPractice && s.TrashedUtc == null);
        var cleanup = finishedReview == null ? null : await BuildWrongCleanupAsync(finishedReview);
        if (sessions.Count == 0) _trashView = false;
        if (justFinishedSessionId != null) { _trashView = false; _archiveCategory = null; }
        if (sessions.Count == 0) { page.Children.Add(Notice(UiStrings.Text("还没有练习存档"), UiStrings.Text("开始一轮练习后，存档会显示在这里。"), "empty")); return page; }
        var bankTitles = sessions.Any(session => session.BankId is not null && string.IsNullOrWhiteSpace(session.BankTitle))
            ? (await _services.Library.ListTreeAsync()).Data?.Banks.ToDictionary(bank => bank.Id, bank => bank.Title)
            : null;
        var categories = sessions.Select(s => s.Category).Where(c => c.Length > 0).Distinct().Order().ToArray();
        if (_archiveCategory is { Length: > 0 } selected && !categories.Contains(selected)) _archiveCategory = null;
        string Title(SessionView row) => FormatArchiveTitle(row, bankTitles);
        var tools = new WrapPanel();
        var filter = new ComboBox { Width = 175, Margin = new Thickness(0,0,10,8) };
        filter.Items.Add(L("全部分类","All categories","すべての分類"));
        filter.Items.Add(Uncategorized);
        foreach (var category in categories) filter.Items.Add("· " + category);
        filter.SelectedIndex = _archiveCategory == null ? 0 : _archiveCategory == "" ? 1 : Array.IndexOf(categories, _archiveCategory) + 2;
        var sort = new ComboBox { Width = 180, Margin = filter.Margin, ItemsSource = new[] {
            L("存档时间 ↓","Newest first","保存日時の新しい順"), L("存档时间 ↑","Oldest first","保存日時の古い順"),
            L("名称 ↑","Name A–Z","名前の昇順"), L("名称 ↓","Name Z–A","名前の降順") }, SelectedIndex = (int)_archiveOrder };
        AutomationProperties.SetName(filter, CategoryLabel);
        AutomationProperties.SetName(sort, L("排序","Sort","並べ替え"));
        var list = new StackPanel();
        var toggle = new Button { Margin = filter.Margin };
        toggle.Click += (_, _) => {
            _trashView = !_trashView;
            _archiveCategory = null;
            filter.SelectedIndex = 0;
            Render();
        };
        tools.Children.Add(filter);
        tools.Children.Add(sort);
        tools.Children.Add(toggle);
        page.Children.Add(tools);
        page.Children.Add(list);
        filter.SelectionChanged += (_, _) => {
            _archiveCategory = filter.SelectedIndex switch { < 1 => null, 1 => "", var n => categories[n-2] };
            Render();
        };
        sort.SelectionChanged += (_, _) => { _archiveOrder = (ArchiveOrder)sort.SelectedIndex; Render(); };
        void Render(bool pinResult = false)
        {
            list.Children.Clear();
            toggle.Content = _trashView ? UiStrings.Text("返回存档") : TrashLabel + $" ({sessions.Count(x => x.TrashedUtc != null)})";
            if (_trashView) list.Children.Add(FeedbackText(TrashLabel));
            var rows = ArchiveQuery.Filter(sessions, _trashView, _archiveCategory, _archiveOrder, Title);
            if (pinResult && justFinishedSessionId != null) rows = rows.OrderByDescending(x => x.SessionId == justFinishedSessionId);
            var matches = rows.ToArray();
            if (matches.Length == 0)
                list.Children.Add(FeedbackText(_archiveCategory != null ? L("此分类下没有存档","No archives in this category","この分類に履歴はありません")
                    : _trashView ? L("回收站为空","Trash is empty","ごみ箱は空です") : UiStrings.Text("还没有练习存档")));
            int shown = 0;
            void More()
            {
                foreach (var row in matches.Skip(shown).Take(50)) AddRow(row);
                shown += 50;
                if (shown < matches.Length) list.Children.Add(ActionButton(L("显示更多","Show more","もっと見る"), (sender, _) =>
                {
                    list.Children.Remove((Button)sender);
                    More();
                }));
            }
            More();
        }
        void AddRow(SessionView s)
        {
            var card = NewCard(list); var info = new StackPanel { MinWidth = 0 };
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
            var label = s.Category.Length == 0 ? Uncategorized : "· " + s.Category;
            if (DateTimeOffset.TryParse(s.CreatedUtc, out var saved)) label += $"    {saved.ToLocalTime():g}";
            if (s.TrashedUtc is { } deleted) label += "    " + L("删除于","Deleted","削除日時") + $" {deleted.ToLocalTime():g}";
            info.Children.Add(FeedbackText(label));
            card.Children.Add(info);
            if (s.SessionId == justFinishedSessionId && s.State == SessionState.Finished)
            {
                card.Children.Add(BuildFinishScene(s, s.BestCorrectStreak));
                if (cleanup != null)
                {
                    (cleanup.Parent as Panel)?.Children.Remove(cleanup);
                    card.Children.Add(cleanup);
                }
            }
            var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            if (s.State == SessionState.Corrupt) info.Children.Add(new TextBlock { Text = UiStrings.Text("此文件无法恢复，已禁用继续练习和错题入本。文件：") + s.FilePath, Foreground = (Brush)FindResource("ErrorBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 8, 0) });
            else if (_trashView)
            {
                actions.Children.Add(ActionButton(L("恢复","Restore","復元"), async (_, _) => await Manage(ArchiveAction.Restore), true));
                actions.Children.Add(ActionButton(PurgeLabel, async (_, _) => await Manage(ArchiveAction.Purge)));
            }
            else
            {
                var open = new Button { Content = s.State == SessionState.Finished ? UiStrings.Text("查看结果") : UiStrings.Text("继续练习"), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center }; open.Click += async (_, _) => await OpenSessionFromPageAsync(s.SessionId, "存档"); actions.Children.Add(open);
                var wrong = new Button { Content = UiStrings.Text("整轮错题入本"), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center }; wrong.Click += async (_, _) => { var a = await _services.Records.AddWrongAsync(s.SessionId); if (!a.IsSuccess) ShowError(a.Error!); else ShowMessage(L($"新增 {a.Data!.NewQuestions} 道题，{a.Data.NewDetails} 条作答记录。", $"Added {a.Data!.NewQuestions} question(s) and {a.Data.NewDetails} mistake record(s).", $"{a.Data!.NewQuestions} 問・{a.Data.NewDetails} 件の記録を追加しました。"), UiStrings.Text("已加入错题本")); }; actions.Children.Add(wrong);
                actions.Children.Add(ActionButton(CategoryLabel, async (_, _) => await Manage(ArchiveAction.Categorize)));
                var remove = ActionButton(L("删除","Delete","削除"), async (_, _) => await Manage(ArchiveAction.Trash));
                if (s.ExamDeadlineUtc != null && s.ExamSubmittedUtc == null)
                {
                    remove.IsEnabled = false;
                    ToolTipService.SetShowOnDisabled(remove, true);
                    remove.ToolTip = L("请先交卷","Submit the exam first","まず試験を提出してください");
                }
                actions.Children.Add(remove);
            }
            if (s.State != SessionState.Corrupt) card.Children.Add(actions);

            async Task Manage(ArchiveAction action)
            {
                string? name = null;
                if (action == ArchiveAction.Categorize)
                {
                    var input = new StackPanel();
                    var text = new TextBox { Text = s.Category, MaxLength = 40, Margin = new Thickness(0,0,0,12) };
                    AutomationProperties.SetName(text, CategoryLabel);
                    var picker = new ComboBox { MaxDropDownHeight = 200, Margin = text.Margin };
                    AutomationProperties.SetName(picker, CategoryLabel);
                    picker.Items.Add(Uncategorized);
                    foreach (var value in categories) picker.Items.Add("· " + value);
                    picker.SelectedIndex = Array.IndexOf(categories, s.Category) + 1;
                    picker.SelectionChanged += (_, _) => {
                        if (picker.SelectedIndex >= 0)
                            text.Text = picker.SelectedIndex == 0 ? "" : categories[picker.SelectedIndex - 1];
                    };
                    text.TextChanged += (_, _) => {
                        if (picker.SelectedIndex >= 0 && text.Text != (picker.SelectedIndex == 0 ? "" : categories[picker.SelectedIndex - 1]))
                            picker.SelectedIndex = -1;
                    };
                    input.Children.Add(picker);
                    input.Children.Add(text);
                    if (!ConfirmCatalogInput(CategoryLabel, L("选择或输入分类，留空归为未分类（最多 40 字）",
                        "Choose or type a category, blank to clear (max 40)", "分類を選択・入力、空欄で未分類（40文字以内）"),
                        input, text, UiStrings.Text("保存"), () => !text.Text.Any(char.IsControl))) return;
                    name = text.Text.Trim();
                }
                bool Confirm(string title, string question) => MessageBox.Show(this, Title(s) + "\n\n" + question,
                    title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
                if (action == ArchiveAction.Trash && !Confirm(TrashLabel, L("移入存档回收站？可随时恢复。",
                    "Move to archive trash? You can restore it later.", "ごみ箱に移動しますか？後から復元できます。"))) return;
                if (action == ArchiveAction.Purge && (!Confirm(PurgeLabel, L("彻底删除本轮作答？统计和已收录的错题会保留。",
                    "Delete this session? Statistics and saved mistakes will remain.", "解答を削除しますか？統計と登録済みの間違いは残ります。"))
                    || !Confirm(PurgeLabel, L("此操作无法撤销。确认永久删除？","This cannot be undone. Delete permanently?","元に戻せません。完全に削除しますか？")))) return;
                page.IsEnabled = false;
                try
                {
                    var result = await _services.Practice.ManageArchiveAsync(s, action, name);
                    if (!result.IsSuccess) { ShowError(result.Error!); return; }
                    if (action == ArchiveAction.Trash && _activeSession?.Session.SessionId == s.SessionId)
                    {
                        _activeSession = null;
                        _readOnlyHistory = false;
                    }
                    if (_page == "存档" && page.IsLoaded) await ShowPageAsync(_page, focusContent: false);
                }
                finally { page.IsEnabled = true; }
            }
        }
        Render(pinResult: true);
        return page;
    }

}
