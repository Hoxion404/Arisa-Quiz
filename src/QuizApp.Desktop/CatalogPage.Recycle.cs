using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using QuizApp.Contracts;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private sealed partial class CatalogPage
    {
        private readonly Grid _directoryLayout = new();
        private readonly StackPanel _review = new() { Visibility = Visibility.Collapsed };
        private readonly CheckBox _multi = new() { Margin = new Thickness(0, 0, 0, 10) };
        private readonly Button _binButton, _removeNode, _removeQuestions;
        private Button? _returnFocus;
        private bool _confirming;
        private bool _returnToBinOnCancel;
        private string BinTitle => _owner.L("回收站", "Recycle bin", "ごみ箱");
        private string RemoveTitle => _owner.L("移入回收站", "Move to bin", "ごみ箱に移動");
        private string PurgeTitle => _owner.L("永久删除", "Delete permanently", "完全に削除");
        private string EmptyBinTitle => _owner.L("清空回收站", "Empty recycle bin", "ごみ箱を空にする");
        private string Unavailable => _owner.L("回收站服务暂不可用。请稍后重试。",
            "Recycle bin unavailable. Try again later.", "ごみ箱を利用できません。後でもう一度お試しください。");
        private Button? _backToDirectory;
        private Button? _emptyBinButton;
        private TrashView? _binView;

        private void UpdateRecycleControls(bool writable, bool inBank, CatalogKind? kind)
        {
            var count = _questions.SelectedItems.Count;
            _binButton.IsEnabled = _transfers.IsEnabled && !_previewing;
            _multi.Visibility = inBank ? Visibility.Visible : Visibility.Collapsed;
            _multi.IsEnabled = _questions.IsEnabled && !_loadingEditor;
            _multi.Content = _owner.L($"多选题目 · 已选 {count} 道", $"Multiple selection · {count} selected", $"複数選択 · {count} 問選択中");
            _removeQuestions.IsEnabled = writable && !_loadingQuestions && inBank && count > 0;
            _removeNode.IsEnabled = writable && !_loadingQuestions &&
                kind is CatalogKind.Group or CatalogKind.Bank or CatalogKind.Chapter;
        }

        private StackPanel StartReview(string title, Button origin, bool confirming)
        {
            _returnFocus = origin;
            _confirming = confirming;
            KeyboardNavigation.SetTabNavigation(_review, confirming ? KeyboardNavigationMode.Cycle : KeyboardNavigationMode.Continue);
            _review.Children.Clear();
            _transfers.Visibility = _directoryLayout.Visibility = Visibility.Collapsed;
            _binButton.Visibility = _status.Visibility = Visibility.Collapsed;
            _review.Visibility = Visibility.Visible;
            var card = _owner.NewCard(_review, padding: 16);
            card.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold });
            return card;
        }

        private static TextBlock Line(Panel parent, string text)
        {
            var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
            parent.Children.Add(block);
            return block;
        }

        private static void FocusAction(Button button)
        {
            button.Dispatcher.InvokeAsync(() =>
            {
                if (!button.IsVisible || !button.IsEnabled) return;
                button.BringIntoView();
                button.Focus();
            }, System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private Task CloseReviewAsync()
        {
            if (_mutating) return Task.CompletedTask;
            if (_returnToBinOnCancel)
            {
                _returnToBinOnCancel = false;
                return OpenBinAsync();
            }
            ExitReview();
            return Task.CompletedTask;
        }

        private void ExitReview()
        {
            ++_binRequest;
            _returnToBinOnCancel = false;
            _backToDirectory = null;
            _emptyBinButton = null;
            _binView = null;
            _binStatus = null;
            _batches = null;
            _review.Visibility = Visibility.Collapsed;
            _review.Children.Clear();
            _transfers.Visibility = _directoryLayout.Visibility = _binButton.Visibility = Visibility.Visible;
            _status.Visibility = _status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            _confirming = false;
            SetControls();
            FocusAction(_returnFocus is { IsEnabled: true } ? _returnFocus : _binButton);
        }

        private async void ReviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_review.Visibility != Visibility.Visible) return;
            if (_confirming && e.IsRepeat && e.Key is Key.Enter or Key.Space)
                e.Handled = true;
            if (e.Key != Key.Escape && !(_confirming && e.Key == Key.Enter && e.OriginalSource is not Button)) return;
            e.Handled = true;
            if (!_mutating) await CloseReviewAsync();
        }

        private int _binRequest;
        private bool _previewing;
        private TextBlock? _binStatus;
        private StackPanel? _batches;

        private Task OpenBinAsync() => OpenBinAsync("", false);

        private async Task OpenBinAsync(string notice, bool error = false)
        {
            if (!IsCurrent || _mutating || _previewing || _refreshing || _loadingEditor) return;
            _returnToBinOnCancel = false;
            var card = StartReview(BinTitle, _binButton, false);
            var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            card.Children.Add(actions);
            _backToDirectory = AddAction(actions, _owner.L("返回题库目录", "Back to catalog", "一覧に戻る"), CloseReviewAsync);
            FocusAction(_backToDirectory);
            AddAction(actions, _owner.L("刷新", "Refresh", "更新"), () => ReadBinAsync());
            _emptyBinButton = AddAction(actions, EmptyBinTitle, () =>
            {
                if (_binView is { Entries.Count: > 0 } current && !_mutating && IsCurrent)
                    ConfirmEmptyBin(current);
                return Task.CompletedTask;
            });
            _emptyBinButton.Name = "EmptyBinButton";
            _emptyBinButton.IsEnabled = false;
            PreventDoubleClick(_emptyBinButton);
            Line(card, _owner.L("整批恢复到原位置。若上级目录缺失，请先恢复上级。遇到冲突时不会覆盖现有内容。永久删除或清空题库回收站不可恢复，且不影响活动题库、已有存档、错题本、收藏集、统计和外部源文件。",
                "Batches return to their original location. Restore missing parents first. Existing items will not be overwritten. Permanent deletion or emptying the catalog recycle bin cannot be undone, and leaves active banks, saves, mistakes, favorites, statistics and external files untouched.",
                "一括で元の場所に復元します。親がない場合は先に親を復元してください。既存の項目は上書きしません。完全削除や問題集ごみ箱を空にする操作は取り消せず、有効な問題集・履歴・間違いノート・お気に入り・統計・外部ファイルには影響しません。"));
            _binStatus = Line(card, "");
            AutomationProperties.SetLiveSetting(_binStatus, AutomationLiveSetting.Polite);
            _batches = new StackPanel();
            card.Children.Add(_batches);
            await ReadBinAsync(notice, error);
        }

        private void ReportBin(string text, bool error)
        {
            if (_binStatus is null)
            {
                SetStatus(text, error);
                if (error) _status.BringIntoView();
                return;
            }
            _binStatus.Text = text;
            _binStatus.SetResourceReference(TextBlock.ForegroundProperty, error ? "ErrorBrush" : "MutedBrush");
            if (UIElementAutomationPeer.FromElement(_binStatus) is { } peer)
                peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            _binStatus.BringIntoView();
        }

        private async Task ReadBinAsync(string notice = "", bool error = false)
        {
            var request = ++_binRequest;
            if (_editor is null) { ReportBin(Unavailable, true); return; }
            if (_binStatus is not null) ReportBin(_owner.L("正在读取回收站…", "Loading recycle bin…", "ごみ箱を読み込み中…"), false);
            if (_batches is not null) _batches.IsEnabled = false;
            if (_emptyBinButton is not null) _emptyBinButton.IsEnabled = false;
            var token = _lifetime.Token;
            try
            {
                var result = await Task.Run(() => _editor.ListTrashAsync(token), token);
                if (!IsCurrent || request != _binRequest) return;
                if (!result.IsSuccess) { ReportBin(notice + " " + BinError(result.Error!), true); return; }
                if (_batches is null) return;
                _batches.Children.Clear();
                var view = result.Data!;
                _binView = view;
                foreach (var entry in view.Entries)
                {
                    var row = _owner.NewCard(_batches, inset: true, padding: 12);
                    var time = entry.DeletedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                    Line(row, _owner.L($"删除于 {time}", $"Deleted {time}", $"削除日時 {time}")).FontWeight = FontWeights.SemiBold;
                    DescribeScope(row, entry.Scope);
                    var actions = new WrapPanel();
                    row.Children.Add(actions);
                    var restore = AddAction(actions, _owner.L("整批恢复", "Restore batch", "一括復元"), async () =>
                    {
                        if (request != _binRequest || _mutating || !IsCurrent) return;
                        var command = new RestoreCatalogCommand(new(Guid.NewGuid().ToString("D"), view.Revision), entry.BatchId);
                        await WriteTrashAsync(ct => _editor.RestoreAsync(command, ct), true);
                    });
                    AutomationProperties.SetName(restore, $"{restore.Content} · {time} · {entry.Scope.Objects.FirstOrDefault()?.Title}");
                    PreventDoubleClick(restore);
                    var purge = AddAction(actions, PurgeTitle, () =>
                    {
                        if (request != _binRequest || _mutating || !IsCurrent) return Task.CompletedTask;
                        ConfirmPurgeBatch(view, entry);
                        return Task.CompletedTask;
                    });
                    purge.Name = "PurgeBatchButton";
                    purge.Tag = entry.BatchId;
                    AutomationProperties.SetName(purge, $"{purge.Content} · {time} · {entry.Scope.Objects.FirstOrDefault()?.Title}");
                    PreventDoubleClick(purge);
                }
                _batches.IsEnabled = true;
                if (_emptyBinButton is not null) _emptyBinButton.IsEnabled = view.Entries.Count > 0 && !_mutating;
                ReportBin((notice + (view.Entries.Count == 0
                    ? " " + _owner.L("回收站为空。", "Recycle bin is empty.", "ごみ箱は空です。") : "")).Trim(), error);
            }
            catch (OperationCanceledException) when (!IsCurrent) { }
            catch (Exception ex) when (IsCatalogAccessFailure(ex))
            {
                if (IsCurrent && request == _binRequest) ReportBin(notice + " " + BinError(new("READ_FAILED", "")), true);
            }
        }

        private void ConfirmPurgeBatch(TrashView view, TrashEntry entry)
        {
            if (!IsCurrent || _mutating || _editor is null) return;
            _returnToBinOnCancel = true;
            var card = StartReview(_owner.L("确认永久删除此回收站项？", "Permanently delete this recycle bin item?", "このごみ箱項目を完全に削除しますか？"),
                _binButton, true);
            var time = entry.DeletedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            Line(card, _owner.L($"删除于 {time} · 批次 {entry.BatchId}",
                $"Deleted {time} · Batch {entry.BatchId}",
                $"削除日時 {time} · バッチ {entry.BatchId}")).FontWeight = FontWeights.SemiBold;
            DescribeScope(card, entry.Scope, true);
            var warning = Line(card, _owner.L("此操作不可撤销，删除后无法恢复！仅永久移除回收站中的这一批次，不影响活动题库、存档回收站、已有存档、错题本、收藏集、统计数据及外部源文件。",
                "This cannot be undone and the deleted items cannot be recovered. Only this recycle bin batch is permanently removed; active banks, archive trash, saves, mistakes, favorites, statistics and external source files are untouched.",
                "この操作は取り消せず、復元できません。ごみ箱内のこの一括データのみを完全削除し、有効な問題集・履歴ごみ箱・練習履歴・間違いノート・お気に入り・統計・外部ファイルには影響しません。"));
            warning.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
            warning.FontWeight = FontWeights.SemiBold;
            var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            card.Children.Add(actions);
            var cancel = AddAction(actions, _owner.L("取消", "Cancel", "キャンセル"), CloseReviewAsync);
            cancel.IsDefault = true;
            var confirm = AddAction(actions, _owner.L("确认永久删除", "Delete permanently", "完全に削除する"), async () =>
            {
                if (!IsCurrent || !_confirming || _mutating || !actions.IsEnabled || _editor is null ||
                    !_review.IsAncestorOf(actions)) return;
                var command = new PurgeTrashCommand(new(Guid.NewGuid().ToString("D"), view.Revision), entry.BatchId);
                await WritePurgeAsync(ct => _editor.PurgeTrashAsync(command, ct), false);
            });
            confirm.Name = "ConfirmPurgeButton";
            PreventDoubleClick(confirm);
            FocusAction(cancel);
        }

        private void ConfirmEmptyBin(TrashView view)
        {
            if (!IsCurrent || _mutating || _editor is null || view.Entries.Count == 0) return;
            _returnToBinOnCancel = true;
            var card = StartReview(_owner.L("确认清空题库回收站？", "Empty the catalog recycle bin?", "問題集のごみ箱を空にしますか？"),
                _binButton, true);
            var totalG = view.Entries.Sum(x => x.Scope.GroupCount);
            var totalB = view.Entries.Sum(x => x.Scope.BankCount);
            var totalC = view.Entries.Sum(x => x.Scope.ChapterCount);
            var totalQ = view.Entries.Sum(x => x.Scope.QuestionCount);
            Line(card, _owner.L($"将永久删除题库回收站全部 {view.Entries.Count} 个批次：组 {totalG} · 题库 {totalB} · 章节 {totalC} · 共 {totalQ} 道题。",
                $"This will permanently delete all {view.Entries.Count} batches in the catalog recycle bin: Groups {totalG} · Banks {totalB} · Chapters {totalC} · Questions {totalQ}.",
                $"問題集のごみ箱にある全 {view.Entries.Count} 件（グループ {totalG} · 問題集 {totalB} · 章 {totalC} · 計 {totalQ} 問）を完全に削除します。")).FontWeight = FontWeights.SemiBold;
            var list = new StackPanel();
            foreach (var entry in view.Entries)
            {
                var itemCard = _owner.NewCard(list, inset: true, padding: 10);
                var time = entry.DeletedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                var first = entry.Scope.Objects.FirstOrDefault();
                var kind = first is null ? "" : first.Node.Kind == CatalogKind.Group ? _owner.L("组", "Group", "グループ") : ContainerLabel(first.Node.Kind);
                var headline = first is null ? entry.BatchId : $"【{kind}】{first.Title}" + (entry.Scope.Objects.Count > 1 ? _owner.L($" 等 {entry.Scope.Objects.Count} 项", $" and {entry.Scope.Objects.Count - 1} more", $" ほか {entry.Scope.Objects.Count - 1} 件") : "");
                Line(itemCard, $"{headline} · {time}").Margin = new Thickness(0, 0, 0, 4);
                var s = entry.Scope;
                var summary = Line(itemCard, _owner.L($"组 {s.GroupCount} · 题库 {s.BankCount} · 章节 {s.ChapterCount} · 题目 {s.QuestionCount}",
                    $"Groups {s.GroupCount} · Banks {s.BankCount} · Chapters {s.ChapterCount} · Questions {s.QuestionCount}",
                    $"グループ {s.GroupCount} · 問題集 {s.BankCount} · 章 {s.ChapterCount} · 問題 {s.QuestionCount}"));
                summary.Margin = new Thickness(0);
                summary.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            }
            card.Children.Add(new ScrollViewer
            {
                Content = list,
                MaxHeight = 220,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            });
            var warning = Line(card, _owner.L("此操作不可撤销，清空后题库回收站内所有项目均无法恢复！仅清空题库回收站，不影响活动题库、存档回收站、已有存档、错题本、收藏集、统计数据及外部源文件。",
                "This cannot be undone and nothing in the catalog recycle bin can be recovered. Only the catalog recycle bin is emptied; active banks, archive trash, saves, mistakes, favorites, statistics and external source files are untouched.",
                "この操作は取り消せず、復元できません。問題集のごみ箱のみを空にし、有効な問題集・履歴ごみ箱・練習履歴・間違いノート・お気に入り・統計・外部ファイルには影響しません。"));
            warning.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
            warning.FontWeight = FontWeights.SemiBold;
            var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            card.Children.Add(actions);
            var cancel = AddAction(actions, _owner.L("取消", "Cancel", "キャンセル"), CloseReviewAsync);
            cancel.IsDefault = true;
            var expectedIds = view.Entries.Select(x => x.BatchId).ToArray();
            var confirm = AddAction(actions, _owner.L("确认清空回收站", "Empty recycle bin", "ごみ箱を空にする"), async () =>
            {
                if (!IsCurrent || !_confirming || _mutating || !actions.IsEnabled || _editor is null ||
                    !_review.IsAncestorOf(actions)) return;
                var command = new EmptyTrashCommand(new(Guid.NewGuid().ToString("D"), view.Revision), expectedIds);
                await WritePurgeAsync(ct => _editor.EmptyTrashAsync(command, ct), true);
            });
            confirm.Name = "ConfirmEmptyButton";
            PreventDoubleClick(confirm);
            FocusAction(cancel);
        }

        private async Task WritePurgeAsync(Func<CancellationToken, Task<Result<TrashPurgeResult>>> write, bool emptied)
        {
            if (_mutating || !IsCurrent || _owner._closeAttemptRunning) return;
            _mutating = true;
            _review.IsEnabled = false;
            SetControls();
            await _owner._practiceTransitionGate.WaitAsync();
            try
            {
                if (!IsCurrent || _owner._closeAttemptRunning) return;
                var token = _lifetime.Token;
                Result<TrashPurgeResult> result;
                try { result = await Task.Run(() => write(token), token); }
                catch (Exception ex) when (IsCatalogAccessFailure(ex))
                {
                    result = Result<TrashPurgeResult>.Fail("SAVE_FAILED", "");
                }
                if (!IsCurrent) return;
                var data = result.Data;
                var notice = !result.IsSuccess ? BinError(result.Error!) : emptied
                    ? _owner.L($"已清空回收站，永久删除 {data!.BatchCount} 个批次（共 {data.QuestionCount} 道题）。",
                        $"Recycle bin emptied · permanently deleted {data!.BatchCount} batches ({data.QuestionCount} questions).",
                        $"ごみ箱を空にしました（{data!.BatchCount} 件・{data.QuestionCount} 問を完全削除）。")
                    : _owner.L($"已永久删除回收站项（组 {data!.GroupCount} · 题库 {data.BankCount} · 章节 {data.ChapterCount} · 共 {data.QuestionCount} 道题）。",
                        $"Permanently deleted recycle bin item (Groups {data!.GroupCount} · Banks {data.BankCount} · Chapters {data.ChapterCount} · Questions {data.QuestionCount}).",
                        $"ごみ箱項目を完全削除しました（グループ {data!.GroupCount} · 問題集 {data.BankCount} · 章 {data.ChapterCount} · {data.QuestionCount} 問）。");
                var failed = !result.IsSuccess;
                if (result.IsSuccess || NeedsRefresh(result.Error!))
                {
                    await RefreshAsync(_selected?.Node, notice);
                    if (!IsCurrent) return;
                    _status.Visibility = Visibility.Collapsed;
                }
                _mutating = false;
                _review.IsEnabled = true;
                await OpenBinAsync(notice, failed);
            }
            catch (OperationCanceledException) when (!IsCurrent) { }
            finally
            {
                _mutating = false;
                _owner._practiceTransitionGate.Release();
                if (IsCurrent)
                {
                    _review.IsEnabled = true;
                    SetControls();
                    if (_backToDirectory is not null) FocusAction(_backToDirectory);
                    else if (_review.Visibility == Visibility.Collapsed) FocusAction(_binButton);
                }
            }
        }

        private static void PreventDoubleClick(Button button) =>
            button.PreviewMouseLeftButtonDown += (_, e) => { if (e.ClickCount > 1) e.Handled = true; };

        private void DescribeScope(Panel card, TrashScope scope, bool preview = false)
        {
            var questions = scope.Objects.All(x => x.Node.Kind == CatalogKind.Question);
            Line(card, questions
                ? _owner.L("仅以下题目", "Only these questions", "以下の問題のみ")
                : _owner.L("含该目录项、所有下级目录及题目", "Includes this item, all descendants and their questions",
                    "この項目と配下のすべての項目・問題を含みます"));
            var list = new StackPanel();
            var duplicates = scope.Objects.GroupBy(x => x.Title).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
            var first = scope.Objects.FirstOrDefault();
            string PathOf(TrashObject obj) => string.Join(" / ", obj.ParentTitles.Prepend(UiStrings.Text("根目录")));
            if (first is not null) Line(card, PathOf(first)).FontWeight = FontWeights.SemiBold;
            foreach (var obj in scope.Objects)
            {
                var id = duplicates.Contains(obj.Title) ? $"\nID  {obj.Node.Id}" : "";
                if (questions && preview)
                {
                    var item = _owner.NewCard(list, inset: true, padding: 12);
                    Line(item, obj.Title + id).Margin = new Thickness(0);
                }
                else
                {
                    var kind = obj.Node.Kind == CatalogKind.Group ? _owner.L("组", "Group", "グループ") : ContainerLabel(obj.Node.Kind);
                    Line(list, $"【{kind}】{obj.Title}{id}");
                }
            }
            card.Children.Add(new ScrollViewer { Content = list, MaxHeight = preview ? 204 : 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
            var (g, b, c, q) = (scope.GroupCount, scope.BankCount, scope.ChapterCount, scope.QuestionCount);
            Line(card, _owner.L($"组 {g} · 题库 {b} · 章节 {c} · 共 {q} 道题（已去重）",
                $"Groups {g} · Banks {b} · Chapters {c} · Distinct questions {q}",
                $"グループ {g} · 問題集 {b} · 章 {c} · 重複を除き {q} 問")).FontWeight = FontWeights.SemiBold;
        }

        private async Task PreviewRemovalAsync(bool questions)
        {
            if (!IsCurrent || _editor is null || _catalog is null || _previewing || _mutating ||
                !(questions ? _removeQuestions : _removeNode).IsEnabled || _selected?.Node is not { } node) return;
            DeleteTarget[] targets = questions
                ? _questions.SelectedItems.Cast<ListBoxItem>().Select(x => (QuestionDto)x.Tag)
                    .Select(q => new DeleteTarget(new(CatalogKind.Question, q.Id), q.RevisionId)).Distinct().ToArray()
                : [new(node)];
            if (targets.Length == 0 || targets.DistinctBy(x => x.Node).Count() != targets.Length) return;
            var selection = new DeleteSelection(_catalog.Revision, targets);
            var request = _editRequest;
            _previewing = true;
            SetControls();
            SetStatus(_owner.L("正在核对影响范围…", "Checking affected items…", "対象を確認中…"));
            try
            {
                var token = _lifetime.Token;
                var result = await Task.Run(() => _editor.PreviewDeleteAsync(selection, token), token);
                if (!IsCurrent || _owner._closeAttemptRunning) return;
                if (request != _editRequest) { SetStatus(BinError(new("STALE_VERSION", "")), true); return; }
                if (!result.IsSuccess)
                {
                    var message = BinError(result.Error!);
                    if (NeedsRefresh(result.Error!)) await RefreshAsync(node, message);
                    SetStatus(message, true);
                    _status.BringIntoView();
                    return;
                }
                SetStatus("");
                ConfirmRemoval(questions, selection, result.Data!, request);
            }
            catch (OperationCanceledException) when (!IsCurrent) { }
            catch (Exception ex) when (IsCatalogAccessFailure(ex))
            {
                if (IsCurrent) SetStatus(BinError(new("READ_FAILED", "")), true);
            }
            finally
            {
                _previewing = false;
                if (IsCurrent) SetControls();
            }
        }

        private void ConfirmRemoval(bool questions, DeleteSelection selection, DeletePreview preview, int request)
        {
            var card = StartReview(_owner.L("确认移入回收站？", "Move to recycle bin?", "ごみ箱に移動しますか？"),
                questions ? _removeQuestions : _removeNode, true);
            DescribeScope(card, preview.Scope, true);
            Line(card, _owner.L("可从回收站恢复。存档、错题、收藏和统计保留。", "You can restore these items. Saves, mistakes, favorites and statistics are kept.",
                "ごみ箱から復元できます。セーブ、誤答、お気に入り、統計は保持されます。"));
            var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            card.Children.Add(actions);
            var cancel = AddAction(actions, _owner.L("取消", "Cancel", "キャンセル"), CloseReviewAsync);
            cancel.IsDefault = true;
            var confirm = AddAction(actions, RemoveTitle, async () =>
            {
                if (!IsCurrent || !_confirming || _mutating || !actions.IsEnabled || _editor is null ||
                    !_review.IsAncestorOf(actions)) return;
                if (request != _editRequest)
                {
                    await CloseReviewAsync();
                    SetStatus(BinError(new("STALE_VERSION", "")), true);
                    return;
                }
                var command = new DeleteCatalogCommand(new(Guid.NewGuid().ToString("D"), preview.Revision), selection, preview.PreviewToken);
                await WriteTrashAsync(ct => _editor.DeleteAsync(command, ct), false);
            });
            PreventDoubleClick(confirm);
            FocusAction(cancel);
        }

        private static bool NeedsRefresh(AppError error) =>
            error.Code is "STALE_VERSION" or "NOT_FOUND" or "OPERATION_CONFLICT" or "SAVE_FAILED" or "READ_FAILED";

        private async Task WriteTrashAsync(Func<CancellationToken, Task<Result<TrashWriteResult>>> write, bool restore)
        {
            if (_mutating || !IsCurrent || _owner._closeAttemptRunning) return;
            _mutating = true;
            _review.IsEnabled = false;
            SetControls();
            await _owner._practiceTransitionGate.WaitAsync();
            try
            {
                if (!IsCurrent || _owner._closeAttemptRunning) return;
                var token = _lifetime.Token;
                Result<TrashWriteResult> result;
                try { result = await Task.Run(() => write(token), token); }
                catch (Exception ex) when (IsCatalogAccessFailure(ex))
                {
                    result = Result<TrashWriteResult>.Fail("SAVE_FAILED", "");
                }
                if (!IsCurrent) return;
                if (!restore) ExitReview();
                var count = result.Data?.QuestionCount;
                var notice = !result.IsSuccess ? BinError(result.Error!) : restore
                    ? _owner.L($"已整批恢复，含 {count} 道题。", $"Batch restored · {count} questions.", $"一括復元しました（{count} 問）。")
                    : _owner.L($"已移入回收站，含 {count} 道题。", $"Moved to bin · {count} questions.", $"ごみ箱に移動しました（{count} 問）。");
                if (result.IsSuccess || NeedsRefresh(result.Error!))
                {
                    await RefreshAsync(_selected?.Node, notice);
                    if (!IsCurrent) return;
                    var message = _status.Text;
                    var failed = !result.IsSuccess || message != notice;
                    if (restore) _status.Visibility = Visibility.Collapsed;
                    else ReportBin(message, failed);
                    await ReadBinAsync(message, failed);
                }
                else ReportBin(notice, true);
            }
            catch (OperationCanceledException) when (!IsCurrent) { }
            finally
            {
                _mutating = false;
                _owner._practiceTransitionGate.Release();
                if (IsCurrent)
                {
                    _review.IsEnabled = true;
                    SetControls();
                    if (_backToDirectory is not null) FocusAction(_backToDirectory);
                    else if (_review.Visibility == Visibility.Collapsed) FocusAction(_binButton);
                }
            }
        }

        private string BinError(AppError error) => error.Code switch
        {
            "VALIDATION_FAILED" => _owner.L("选择无效，请重新选择。", "Invalid selection. Select again.", "選択が無効です。選び直してください。"),
            "STALE_VERSION" => _owner.L("目录或题目已变更，请重新选择并核对范围。", "Catalog or questions changed. Select again and review the scope.", "一覧または問題が変更されました。選び直して範囲を確認してください。"),
            "NOT_FOUND" => _owner.L("对象或批次已不存在，请核对最新列表。", "Item or batch no longer exists. Check the updated list.", "項目または一括データがありません。最新の一覧を確認してください。"),
            "OPERATION_CONFLICT" => _owner.L("操作编号冲突，已停止操作。请核对列表。", "Operation ID conflict. Stopped. Check the list.", "操作 ID が競合したため中止しました。一覧を確認してください。"),
            "TRASH_PARENT_MISSING" => _owner.L("原上级目录缺失，请先恢复上级再试。", "Original parent missing. Restore it first.", "元の親がありません。先に親を復元してください。"),
            "TRASH_DEPENDENT_EXISTS" => _owner.L("回收站中仍有依赖此项的下级批次，请先永久删除对应下级批次，或使用「清空回收站」。",
                "Other batches in the recycle bin still depend on this item. Permanently delete those dependent batches first, or empty the recycle bin.",
                "ごみ箱内にこの項目へ依存する下位バッチが残っています。先に下位バッチを完全削除するか、ごみ箱を空にしてください。"),
            "TRASH_CONFLICT" when error.Field == "title" => _owner.L("组名已占用。请先为现有组改名。本批保留，未覆盖。", "Group name taken. Rename the active group first. Batch kept. Nothing overwritten.", "グループ名は使用中です。既存のグループ名を変更してください。上書きせず一括データを保持しました。"),
            "TRASH_CONFLICT" => _owner.L("标识、归属、资源或题量限制冲突。整批保留，未覆盖，请解决后重试。", "ID, parent, asset or size conflict. Batch kept. Nothing overwritten. Resolve and retry.", "ID・所属・素材・問題数の競合を解決して再試行してください。上書きせず一括データを保持しました。"),
            "IMPORT_CONFLICT" => _owner.L("标识已占用，请先恢复原项目或另存为新题库。", "ID in use. Restore the original or import as a copy.", "ID は使用中です。復元するか別の問題集として保存してください。"),
            "DATA_CORRUPT" => _owner.L("数据异常。请停止操作并保留原件。", "Data damaged. Stop and keep the originals.", "データに異常があります。操作を中止し原本を保管してください。"),
            "READ_FAILED" => _owner.L("读取失败，请刷新核实。", "Read failed. Refresh to verify.", "読み込めません。更新して確認してください。"),
            "SAVE_FAILED" => _owner.L("保存失败，请刷新核实结果。", "Save failed. Refresh to verify.", "保存できません。更新して確認してください。"),
            _ => Unavailable
        };
    }
}
