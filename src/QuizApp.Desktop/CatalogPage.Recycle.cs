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
        private string BinTitle => _owner.L("回收站", "Recycle bin", "ごみ箱");
        private string RemoveTitle => _owner.L("移入回收站", "Move to bin", "ごみ箱に移動");
        private string Unavailable => _owner.L("回收站服务暂不可用。请稍后重试。",
            "Recycle bin unavailable. Try again later.", "ごみ箱を利用できません。後でもう一度お試しください。");
        private Button? _backToDirectory;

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
            ExitReview();
            return Task.CompletedTask;
        }

        private void ExitReview()
        {
            ++_binRequest;
            _backToDirectory = null;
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

        private async Task OpenBinAsync()
        {
            if (!IsCurrent || _mutating || _previewing || _refreshing || _loadingEditor) return;
            var card = StartReview(BinTitle, _binButton, false);
            var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            card.Children.Add(actions);
            _backToDirectory = AddAction(actions, _owner.L("返回题库目录", "Back to catalog", "一覧に戻る"), CloseReviewAsync);
            FocusAction(_backToDirectory);
            AddAction(actions, _owner.L("刷新", "Refresh", "更新"), () => ReadBinAsync());
            Line(card, _owner.L("整批恢复到原位置。若上级目录缺失，请先恢复上级。遇到冲突时不会覆盖现有内容。",
                "Batches return to their original location. Restore missing parents first. Existing items will not be overwritten.",
                "一括で元の場所に復元します。親がない場合は先に親を復元してください。既存の項目は上書きしません。"));
            _binStatus = Line(card, "");
            AutomationProperties.SetLiveSetting(_binStatus, AutomationLiveSetting.Polite);
            _batches = new StackPanel();
            card.Children.Add(_batches);
            await ReadBinAsync();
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
            var token = _lifetime.Token;
            try
            {
                var result = await Task.Run(() => _editor.ListTrashAsync(token), token);
                if (!IsCurrent || request != _binRequest) return;
                if (!result.IsSuccess) { ReportBin(notice + " " + BinError(result.Error!), true); return; }
                if (_batches is null) return;
                _batches.Children.Clear();
                var view = result.Data!;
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
                }
                _batches.IsEnabled = true;
                ReportBin(notice + (view.Entries.Count == 0
                    ? " " + _owner.L("回收站为空。", "Recycle bin is empty.", "ごみ箱は空です。") : ""), error);
            }
            catch (OperationCanceledException) when (!IsCurrent) { }
            catch (Exception ex) when (IsCatalogAccessFailure(ex))
            {
                if (IsCurrent && request == _binRequest) ReportBin(notice + " " + BinError(new("READ_FAILED", "")), true);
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
