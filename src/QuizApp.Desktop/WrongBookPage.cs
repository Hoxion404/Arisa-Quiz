using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using QuizApp.Contracts;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private async Task<UIElement> BuildWrongPageAsync()
    {
        var result = await _services.Practice.GetWrongBookAsync();
        if (!result.IsSuccess) return ErrorPage(result.Error!);
        var book = result.Data!;
        var rows = book.Questions;
        var page = new StackPanel();
        if (book.Unavailable > 0)
            page.Children.Add(FeedbackText(L($"有 {book.Unavailable} 条错题记录无法复练，已保留原记录。",
                $"{book.Unavailable} attempts are unavailable for practice. Original records kept.",
                $"{book.Unavailable} 件は再練習できません。元の記録は残っています。")));
        if (rows.Count == 0)
        {
            if (book.Unavailable == 0) page.Children.Add(Notice(UiStrings.Text("错题本还是空的"),
                L("可在练习中点击“加入错题本”，或在存档中选择“整轮错题入本”。",
                    "Use “Add to mistake notebook” during practice, or “Save all mistakes” in Archives.",
                    "練習中に「間違いノートに追加」を押すか、練習履歴で「間違いをまとめて保存」を選んでください。"), "empty"));
            return page;
        }
        var favoritesResult = await _services.Records.ListFavoritesAsync(new PageRequest(500));
        var favoriteIds = favoritesResult.Data?.Items.Where(x => x.IsFavorite).Select(x => x.QuestionId).ToHashSet() ?? [];
        var paths = new Dictionary<WrongFolder,string>();
        var labels = new Dictionary<WrongKey,string>();
        var tree = WrongDirectory(book.Root,paths,labels);
        var location = new TextBlock { FontWeight = FontWeights.SemiBold, FontSize = 16,
            Margin = new Thickness(0,0,0,12), TextWrapping = TextWrapping.Wrap };
        var controls = new WrapPanel();
        var results = new StackPanel();
        var buttonMargin = new Thickness(0,0,10,8);
        var picked = new HashSet<WrongKey>();
        var list = new StackPanel();
        var status = FeedbackText("");
        status.Margin = new Thickness(0,0,0,12);
        status.Foreground = (Brush)FindResource("MutedBrush");
        var current = rows.ToArray();
        var select = new Button { Margin = buttonMargin };
        var reset = new Button { Content = L("清空选择","Clear selection","選択を解除"), Margin = buttonMargin };
        var orderRow = new WrapPanel { Name = "WrongOrderPanel", Margin = new Thickness(0, 0, 0, 8) };
        var orderLabel = new TextBlock
        {
            Text = L("练习顺序", "Practice order", "出題順"),
            Foreground = (Brush)FindResource("MutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 4)
        };
        var (orderSegments, randomOrder) = Segments(
            L("原顺序", "Original order", "元の順序"),
            L("乱序", "Shuffled", "シャッフル"));
        var sequentialOrder = (RadioButton)orderSegments.Children[0];
        sequentialOrder.Name = "WrongOrderSequential";
        randomOrder.Name = "WrongOrderRandom";
        AutomationProperties.SetName(sequentialOrder, L("原顺序（按题库目录、章节和题目原序）", "Original order (bank, chapter, and question order)", "元の順序（問題集・章・問題の順）"));
        AutomationProperties.SetName(randomOrder, L("乱序（只打乱本轮题序，不变选项）", "Shuffled (shuffles question order only, keeps option order)", "シャッフル（出題順のみランダム、選択肢順は維持）"));
        sequentialOrder.ToolTip = L("按题库目录、章节和题目原序出题", "Follows bank directory, chapter, and question order", "問題集・章・問題の元の順で出題");
        randomOrder.ToolTip = L("只打乱本轮题序，不变选项，续练保持", "Shuffles question order only; options stay fixed and resume keeps the order", "出題順のみシャッフルし、選択肢順と再開時の順序は維持");
        var orderHint = new TextBlock
        {
            Name = "WrongOrderHint",
            Foreground = (Brush)FindResource("MutedBrush"),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(8, 0, 0, 4)
        };
        void UpdateOrderHint()
        {
            orderHint.Text = randomOrder.IsChecked == true
                ? L("只打乱本轮题序，不变选项，续练保持", "Shuffles question order only; options stay fixed on resume", "出題順のみシャッフル（選択肢順維持・再開時も保持）")
                : L("按题库目录、章节和题目原序", "Bank directory, chapter, and question order", "問題集・章・問題の元の順");
        }
        sequentialOrder.Checked += (_, _) => UpdateOrderHint();
        randomOrder.Checked += (_, _) => UpdateOrderHint();
        UpdateOrderHint();
        orderRow.Children.Add(orderLabel);
        orderRow.Children.Add(orderSegments);
        orderRow.Children.Add(orderHint);

        var start = ActionButton(L("所选错题练一遍","Practice selected once","選択した問題を一周"), async (_, _) =>
        {
            if (picked.Count == 0 || !_practiceTransitionGate.Wait(0)) return;
            page.IsEnabled = false;
            try
            {
                if (_closeAttemptRunning || _page != "错题本") return;
                var selected = rows.Where(x => picked.Contains(x.Key)).Select(x => x.Key).ToArray();
                var orderMode = randomOrder.IsChecked == true ? OrderMode.Random : OrderMode.Sequential;
                var round = await _services.Practice.StartWrongAsync(Guid.NewGuid().ToString(),selected,
                    L("错题专练","Mistake review","間違いの復習"), orderMode);
                if (!round.IsSuccess)
                {
                    if (round.Error?.Code == "STALE_WRONG")
                        ShowMessage(L("错题已变化，请重新打开错题本。","Reopen Mistakes to refresh the selection.","間違いノートを開き直してください。"), UiStrings.Text("错题本"));
                    else ShowError(round.Error!);
                    return;
                }
                _practiceNavigationPage = "错题本";
                await OpenSessionAsync(round.Data!.SessionId);
            }
            finally { page.IsEnabled = true; _practiceTransitionGate.Release(); }
        }, true);
        start.Name = "PracticeSelected";
        select.Click += (_, _) =>
        {
            bool clear = current.All(x => picked.Contains(x.Key));
            foreach (var row in current)
                if (clear) picked.Remove(row.Key); else picked.Add(row.Key);
            Render();
        };
        select.Name = "SelectFiltered";
        controls.Children.Add(select);
        reset.Click += (_, _) => { picked.Clear(); Render(); };
        controls.Children.Add(reset);
        controls.Children.Add(start);
        results.Children.Add(location);
        results.Children.Add(orderRow);
        results.Children.Add(controls);
        results.Children.Add(status);
        var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false, MaxHeight = 510 };
        results.Children.Add(scroll);
        var layout = new WrongLayout(tree, results);
        page.Children.Add(layout);
        tree.SelectedItemChanged += (_, _) => { Render(); scroll.ScrollToTop(); };

        void UpdateCount()
        {
            var n = picked.Count;
            var visible = current.Count(x => picked.Contains(x.Key));
            select.Content = visible == current.Length ? L("取消当前全选","Deselect filtered","表示中の選択を解除") :
                L("全选当前结果","Select all filtered","表示中を全選択");
            reset.IsEnabled = start.IsEnabled = n > 0;
            status.Text = L($"已选 {n} 题 · 当前结果 {visible}/{current.Length} 题 · 切换目录保留选择",
                $"{n} selected · {visible}/{current.Length} in this filter · Selection spans folders",
                $"選択済み {n} 問 · 表示中 {visible}/{current.Length} 問 · フォルダーを切り替えても選択は残ります");
        }
        void Render()
        {
            var folder = (tree.SelectedItem as TreeViewItem)?.Tag as WrongFolder ?? book.Root;
            current = folder.Questions.ToArray();
            location.Text = paths[folder];
            list.Children.Clear();
            int shown = 0;
            void More()
            {
                foreach (var row in current.Skip(shown).Take(50)) AddRow(row);
                shown += 50;
                if (shown < current.Length) list.Children.Add(ActionButton(L("显示更多","Show more","もっと見る"), (sender, _) =>
                {
                    list.Children.Remove((Button)sender);
                    More();
                }));
            }
            More();
            UpdateCount();
        }
        void AddRow(WrongQuestion row)
        {
            var d = row.Attempts[0];
            var card = NewCard(list);
            var pick = new CheckBox { IsChecked = picked.Contains(row.Key), Name = "PickWrong",
                Content = new TextBlock { Text = d.Snapshot.Stem, FontSize = 17, FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap }, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(pick,d.Snapshot.Stem);
            pick.Click += (_, _) =>
            {
                if (pick.IsChecked == true) picked.Add(row.Key); else picked.Remove(row.Key);
                UpdateCount();
            };
            card.Children.Add(pick);
            var mistakes = row.MistakeCount;
            var history = row.IsManuallyAdded
                ? (mistakes == 0
                    ? L("手动加入 · 0 次答错", "Added manually · 0 mistakes", "手動追加 · 不正解 0 回")
                    : L($"{mistakes} 次错题记录 · 含手动加入", $"Mistakes: {mistakes} · Added manually", $"間違い {mistakes} 回 · 手動追加あり"))
                : L($"{mistakes} 次错题记录", $"Mistakes: {mistakes}", $"間違い {mistakes} 回");
            card.Children.Add(FeedbackText($"{labels[row.Key]} · {TypeText(d.Snapshot.Type)} · {history}"));
            var favorite = new Button { Content = favoriteIds.Contains(d.QuestionId) ? UiStrings.Text("★ 已收藏") : UiStrings.Text("☆ 收藏此题"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
            favorite.Click += async (_, _) => { var isFavorite = !favoriteIds.Contains(d.QuestionId); var changed = await _services.Records.SetFavoriteAsync(d.QuestionId, isFavorite, new FavoriteSource(FavoriteSourceKind.Session, d.SessionId)); if (!changed.IsSuccess) ShowError(changed.Error!); else { if (isFavorite) favoriteIds.Add(d.QuestionId); else favoriteIds.Remove(d.QuestionId); favorite.Content = isFavorite ? UiStrings.Text("★ 已收藏") : UiStrings.Text("☆ 收藏此题"); } }; card.Children.Add(favorite);
            var details = new Expander { Header = UiStrings.Text("展开各轮题目快照与作答"), Margin = new Thickness(0, 8, 0, 0) }; var detailPanel = new StackPanel();
            var attempts = row.History;
            details.Expanded += async (_, e) =>
            {
                if (!ReferenceEquals(e.Source, details) || detailPanel.Children.Count != 0) return;
                foreach (var attempt in attempts)
                {
                    var box = NewCard(detailPanel, inset: true);
                    var prefix = attempt.IsManual ? L("手动加入", "Added manually", "手動追加") + " · " : "";
                    box.Children.Add(SectionLabel($"{prefix}{attempt.SessionTitle ?? attempt.SessionId} · {attempt.AddedUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {L("版本","Revision","版")} {attempt.RevisionId}"));
                    var saved = attempt.Snapshot;
                    var prompt = new PromptView(saved.Id, saved.RevisionId, saved.Type, saved.Stem,
                        saved.Options, saved.StemMedia ?? [], [], attempt.Assets);
                    var manualUngraded = attempt.IsManual && attempt.IsCorrect is null;
                    var feedback = new FeedbackView(manualUngraded ? AnswerState.Unanswered : AnswerState.Graded,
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
                            showReviewedPoints = review.State == AnswerState.Graded;
                        }
                    }
                    AddFeedback(box, prompt, feedback, attempt.SubmittedAnswer, showReviewedPoints, showVerdict: !manualUngraded);
                }
            };

            details.Content = detailPanel; card.Children.Add(details);
        }
        Render();
        return page;
    }

}
