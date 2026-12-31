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
            if (book.Unavailable == 0) page.Children.Add(Notice(UiStrings.Text("错题本还是空的"), UiStrings.Text("到存档中选择“整轮错题入本”。"), "empty"));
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
        var start = ActionButton(L("所选错题练一遍","Practice selected once","選択した問題を一周"), async (_, _) =>
        {
            if (picked.Count == 0 || !_practiceTransitionGate.Wait(0)) return;
            page.IsEnabled = false;
            try
            {
                if (_closeAttemptRunning || _page != "错题本") return;
                var selected = rows.Where(x => picked.Contains(x.Key)).Select(x => x.Key).ToArray();
                var round = await _services.Practice.StartWrongAsync(Guid.NewGuid().ToString(),selected,
                    L("错题专练","Mistake review","間違いの復習"));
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
            var count = row.History.Count;
            var history = L($"{count} 次错题记录",$"Mistakes: {count}",$"間違い {count} 回");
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
                    box.Children.Add(SectionLabel($"{attempt.SessionTitle ?? attempt.SessionId} · {attempt.AddedUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {L("版本","Revision","版")} {attempt.RevisionId}"));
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
        Render();
        return page;
    }

}
