using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private CatalogNodeRef? _catalogSelection;

    private async Task<UIElement> BuildLibraryPageAsync()
    {
        if (_conversionGuideOpen) return BuildManualConversionGuidePage();
        var page = new CatalogPage(this, _services.FirstRelease?.Catalog);
        await page.RefreshAsync(_catalogSelection);
        return page.View;
    }

    private void OpenBankFolder_Click(object sender, RoutedEventArgs e)
    {
        var directory = _services.DataRoot;
        var title = L("无法打开题库文件夹", "Could not open the bank folder", "問題集のフォルダーを開けません");
        if (!Directory.Exists(directory))
        {
            ShowMessage(L("找不到题库数据目录。", "The question bank data folder could not be found.",
                "問題集のデータフォルダーが見つかりません。") + Environment.NewLine + directory, title);
            return;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            ShowMessage(error.Message + Environment.NewLine + directory, title);
        }
    }

    private sealed partial class CatalogPage
    {
        private readonly MainWindow _owner;
        private readonly ICatalogEditor? _editor;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly TreeView _tree = new() { MinHeight = 190, MaxHeight = 470 };
        private readonly ListBox _questions = new() { Height = 300 };
        private readonly TextBlock _location = new() { FontSize = 19, FontWeight = FontWeights.SemiBold };
        private readonly TextBlock _status = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 10) };
        private readonly TextBlock _listStatus = new() { Margin = new Thickness(0, 8, 0, 10) };
        private readonly WrapPanel _transfers = new() { Margin = new Thickness(0, 0, 0, 8) };
        private readonly Button _addGroup, _addBank, _addChapter, _rename, _move, _create, _edit, _more, _refresh;
        private readonly Dictionary<CatalogNodeRef, TreeViewItem> _nodes = [];
        private CatalogView? _catalog;
        private Location? _selected;
        private string? _continuation;
        private int _listRequest, _editRequest;
        private bool _refreshing, _mutating, _loadingQuestions, _loadingEditor;

        private sealed record Location(CatalogNodeRef? Node, string Title, string Path, string? BankId = null)
        {
            public string? ChapterId => Node?.Kind == CatalogKind.Chapter ? Node.Id : null;
            public string QuestionLocation => ChapterId is null ? Path + UiStrings.Text(" / 库直属题") : Path + UiStrings.Text(" / 章直属题");
        }

        public StackPanel View { get; }

        public CatalogPage(MainWindow owner, ICatalogEditor? editor)
        {
            _owner = owner;
            _editor = editor;
            // Keep a scrollbar gutter so changes in page height cannot reflow the header above the directory.
            var pageStyle = new Style(typeof(StackPanel));
            var noScrollBar = new DataTrigger
            {
                Binding = new Binding(nameof(ScrollViewer.ComputedVerticalScrollBarVisibility))
                {
                    RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(ScrollViewer), 1)
                },
                Value = Visibility.Collapsed
            };
            noScrollBar.Setters.Add(new Setter(FrameworkElement.MarginProperty,
                new Thickness(0, 0, SystemParameters.VerticalScrollBarWidth, 0)));
            pageStyle.Triggers.Add(noScrollBar);
            View = new StackPanel { Style = pageStyle };
            _transfers.Children.Add(owner.ActionButton(UiStrings.Text("导入题库"), owner.Import_Click));
            _transfers.Children.Add(owner.ActionButton(UiStrings.Text("导出题库"), owner.Export_Click));
            var folder = owner.ActionButton(
                owner.L("打开题库文件夹", "Open bank folder", "問題集のフォルダーを開く"), owner.OpenBankFolder_Click);
            folder.ToolTip = owner._services.DataRoot;
            _transfers.Children.Add(folder);
            _transfers.Children.Add(owner.ActionButton(UiStrings.Text("题库规则转换"), async (_, _) => await owner.ShowManualConversionGuideAsync()));
            View.Children.Add(_transfers);
            var binRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            _binButton = AddAction(binRow, BinTitle, OpenBinAsync);
            View.Children.Add(binRow);
            View.Children.Add(_review);
            View.PreviewKeyDown += ReviewKeyDown;
            AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
            View.Children.Add(_status);

            var layout = _directoryLayout;
            // Reserve enough space for both command rows even when the page scrollbar appears.
            var directoryWidth = owner._settings.Language switch { "ja" => 432, "en" => 420, _ => 360 };
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star), MinWidth = directoryWidth });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
            var directory = new StackPanel();
            var details = new StackPanel();
            Grid.SetColumn(details, 2);
            layout.Children.Add(directory);
            layout.Children.Add(details);
            layout.SizeChanged += (_, e) =>
            {
                if (!e.WidthChanged) return;
                var stacked = e.NewSize.Width < directoryWidth + 216;
                if (stacked == (Grid.GetRow(details) == 1)) return;
                Grid.SetColumnSpan(directory, stacked ? 3 : 1);
                Grid.SetRow(details, stacked ? 1 : 0);
                Grid.SetColumn(details, stacked ? 0 : 2);
                Grid.SetColumnSpan(details, stacked ? 3 : 1);
            };
            View.Children.Add(layout);

            var directoryCard = owner.NewCard(directory, padding: 16);
            directoryCard.Children.Add(new TextBlock { Text = UiStrings.Text("题库目录"), FontSize = 19, FontWeight = FontWeights.SemiBold });
            var createRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            var manageRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 2) };
            Button DirectoryAction(StackPanel row, string text, Func<Task> action)
            {
                var button = new DirectoryButton
                {
                    Content = text,
                    Style = (Style)owner.FindResource(typeof(Button)),
                    Margin = new Thickness(row.Children.Count == 0 ? 0 : 8, 0, 0, 8)
                };
                button.Click += async (_, _) =>
                {
                    if (button.IsEnabled && IsCurrent) await action();
                };
                if (owner._settings.Language is "en" or "ja") button.Padding = new Thickness(7, 8, 7, 8);
                row.Children.Add(button);
                return button;
            }
            _addGroup = DirectoryAction(createRow, UiStrings.Text("新建组"), () => SaveContainerAsync(CatalogKind.Group));
            _addBank = DirectoryAction(createRow, UiStrings.Text("新建库"), () => SaveContainerAsync(CatalogKind.Bank, parent: _selected?.Node?.Kind == CatalogKind.Group ? _selected : null));
            _addChapter = DirectoryAction(createRow, UiStrings.Text("新建章"), () => SaveContainerAsync(CatalogKind.Chapter, parent: _selected));
            _rename = DirectoryAction(createRow, owner.L("重命名", "Rename", "名前変更"), () => _selected?.Node is { } node ? SaveContainerAsync(node.Kind, existing: _selected) : Task.CompletedTask);
            _move = DirectoryAction(manageRow, owner.L("移动题库到", "Move bank to", "問題集の移動先"), MoveBankAsync);
            _refresh = DirectoryAction(manageRow, UiStrings.Text("刷新目录"), () => RefreshAsync(_selected?.Node));
            _removeNode = DirectoryAction(manageRow, owner.L("删除", "Delete", "削除"), () => PreviewRemovalAsync(false));
            directoryCard.Children.Add(createRow);
            directoryCard.Children.Add(manageRow);
            AutomationProperties.SetName(_tree, UiStrings.Text("题库目录"));
            _tree.SetResourceReference(Control.BackgroundProperty, "SurfaceBrush");
            _tree.SetResourceReference(Control.BorderBrushProperty, "LineBrush");
            _tree.SetResourceReference(Control.ForegroundProperty, "TextBrush");
            _tree.SelectedItemChanged += async (_, _) =>
            {
                if (!_refreshing && _tree.SelectedItem is TreeViewItem { Tag: Location location })
                    await SelectAsync(location);
            };
            directoryCard.Children.Add(_tree);

            var detailCard = owner.NewCard(details, padding: 16);
            detailCard.Children.Add(_location);
            var questionActions = new WrapPanel { Margin = new Thickness(0, 10, 0, 2) };
            _create = AddAction(questionActions, UiStrings.Text("新建题目"), CreateQuestionAsync, true);
            _edit = AddAction(questionActions, UiStrings.Text("编辑题目"), EditQuestionAsync);
            _removeQuestions = AddAction(questionActions, RemoveTitle, () => PreviewRemovalAsync(true));
            PreventDoubleClick(_removeNode);
            PreventDoubleClick(_removeQuestions);
            detailCard.Children.Add(questionActions);

            _multi.Checked += (_, _) => _questions.SelectionMode = SelectionMode.Multiple;
            _multi.Unchecked += (_, _) =>
            {
                if (_questions.SelectedItems.Count > 1) _questions.UnselectAll();
                _questions.SelectionMode = SelectionMode.Single;
            };
            detailCard.Children.Add(_multi);
            AutomationProperties.SetName(_questions, UiStrings.Text("当前位置的题目"));
            ScrollViewer.SetHorizontalScrollBarVisibility(_questions, ScrollBarVisibility.Disabled);
            _questions.SelectionChanged += (_, _) => ResetEditorRequest();
            _questions.MouseDoubleClick += async (_, e) =>
            {
                if (_multi.IsChecked != true && _edit.IsEnabled && e.OriginalSource is DependencyObject source &&
                    ItemsControl.ContainerFromElement(_questions, source) is ListBoxItem)
                    await EditQuestionAsync();
            };
            detailCard.Children.Add(_questions);
            detailCard.Children.Add(_listStatus);
            var paging = new WrapPanel();
            _more = AddAction(paging, UiStrings.Text("加载更多题目"), () => LoadQuestionsAsync(append: true));
            detailCard.Children.Add(paging);
            View.Unloaded += (_, _) => { _lifetime.Cancel(); _lifetime.Dispose(); };
            SetControls();
        }

        private sealed class DirectoryButton : Button
        {
            protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
            {
                if (IsEnabled) base.OnKeyDown(e);
                else e.Handled = true;
            }

            protected override void OnKeyUp(System.Windows.Input.KeyEventArgs e)
            {
                if (IsEnabled) base.OnKeyUp(e);
                else e.Handled = true;
            }
        }

        private Button AddAction(Panel panel, string label, Func<Task> action, bool primary = false)
        {
            var button = _owner.ActionButton(label, async (_, _) => await action(), primary);
            panel.Children.Add(button);
            return button;
        }

        private bool IsCurrent => !_lifetime.IsCancellationRequested && _owner._page == "题库管理" && !_owner._conversionGuideOpen;

        public async Task RefreshAsync(CatalogNodeRef? select, string? notice = null, string? selectQuestion = null)
        {
            if (!IsCurrent || _refreshing) return;
            _refreshing = true;
            ++_listRequest;
            _loadingQuestions = false;
            ResetEditorRequest();
            SetStatus(notice ?? UiStrings.Text("正在读取目录…"));
            Location? selected = null;
            try
            {
                var token = _lifetime.Token;
                var result = _editor is null
                    ? await Task.Run(() => ReadLegacyCatalogAsync(token), token)
                    : await Task.Run(() => _editor.GetCatalogAsync(token), token);
                if (!IsCurrent) return;
                if (!result.IsSuccess)
                {
                    var message = CatalogError(result.Error!);
                    SetStatus(notice is null ? message : notice + UiStrings.Text(" 目录刷新失败。") + message, error: true);
                    return;
                }
                _catalog = result.Data!;
                selected = BuildTree(_catalog, select);
                SetStatus(notice ?? (_editor is null ? UiStrings.Text("当前服务支持浏览和编辑已有题目。") : ""));
            }
            catch (OperationCanceledException) when (!IsCurrent) { }
            catch (Exception ex) when (IsCatalogAccessFailure(ex))
            {
                if (IsCurrent) SetStatus((notice is null ? "" : notice + " ") + UiStrings.Text("目录读取失败。") + ex.Message, error: true);
            }
            finally
            {
                _refreshing = false;
                if (IsCurrent) SetControls();
            }
            if (selected is not null) await SelectAsync(selected, selectQuestion);
        }

        private async Task<Result<CatalogView>> ReadLegacyCatalogAsync(CancellationToken token)
        {
            var result = await _owner._services.Library.ListTreeAsync(token);
            if (!result.IsSuccess) return new Result<CatalogView>(null, result.Error);
            var tree = result.Data!;
            var groups = tree.Banks.Select(bank => bank.GroupTitle).OfType<string>()
                .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.Ordinal)
                .Select((name, index) => new CatalogGroup(name, name, index)).ToArray();
            var placements = tree.Banks.Select((bank, index) => new CatalogBankPlacement(
                bank.Id, string.IsNullOrWhiteSpace(bank.GroupTitle) ? null : bank.GroupTitle, index)).ToArray();
            return Result<CatalogView>.Ok(new CatalogView(0, tree, groups, placements));
        }

        private Location BuildTree(CatalogView catalog, CatalogNodeRef? select)
        {
            var expanded = _nodes.Where(entry => entry.Value.IsExpanded).Select(entry => entry.Key).ToHashSet();
            _tree.Items.Clear();
            _nodes.Clear();
            var root = new Location(null, UiStrings.Text("根目录"), UiStrings.Text("根目录"));
            var itemStyle = (Style)_owner.FindResource("CatalogTreeItem");
            var rootItem = new TreeViewItem { Header = root.Title, Tag = root, Style = itemStyle, IsExpanded = true };
            _tree.Items.Add(rootItem);
            var parentItems = new Dictionary<TreeViewItem, TreeViewItem>();
            var groups = catalog.Groups.OrderBy(group => group.Order).ThenBy(group => group.Id, StringComparer.Ordinal);
            var groupsById = new Dictionary<string, TreeViewItem>(StringComparer.Ordinal);
            foreach (var group in groups)
            {
                var location = new Location(new CatalogNodeRef(CatalogKind.Group, group.Id), group.Title, group.Title);
                groupsById.Add(group.Id, AddNode(rootItem, location));
            }

            var placements = catalog.BankPlacements.ToDictionary(entry => entry.BankId, StringComparer.Ordinal);
            var chaptersByBank = catalog.Tree.Chapters.ToLookup(
                chapter => catalog.Tree.ChapterBankIds?.GetValueOrDefault(chapter.Id) ??
                    (catalog.Tree.Banks.Count == 1 ? catalog.Tree.Banks[0].Id : null),
                StringComparer.Ordinal);
            var banks = catalog.Tree.Banks.OrderBy(bank => placements.GetValueOrDefault(bank.Id)?.Order ?? int.MaxValue)
                .ThenBy(bank => bank.Id, StringComparer.Ordinal);
            foreach (var bank in banks)
            {
                var groupId = placements.GetValueOrDefault(bank.Id)?.GroupId;
                var parent = groupId is not null ? groupsById.GetValueOrDefault(groupId) ?? rootItem : rootItem;
                var parentLocation = (Location)parent.Tag;
                var location = new Location(new CatalogNodeRef(CatalogKind.Bank, bank.Id), bank.Title,
                    parentLocation.Path + " / " + bank.Title, bank.Id);
                var bankItem = AddNode(parent, location);
                var children = chaptersByBank[bank.Id].OrderBy(chapter => chapter.Order)
                    .ThenBy(chapter => chapter.Id, StringComparer.Ordinal).ToLookup(chapter => chapter.ParentId, StringComparer.Ordinal);
                var pending = new Queue<(TreeViewItem Item, Location Parent, string? ChapterId)>();
                pending.Enqueue((bankItem, location, null));
                while (pending.TryDequeue(out var branch))
                {
                    foreach (var chapter in children[branch.ChapterId])
                    {
                        var chapterLocation = new Location(new CatalogNodeRef(CatalogKind.Chapter, chapter.Id), chapter.Title,
                            branch.Parent.Path + " / " + chapter.Title, bank.Id);
                        var item = AddNode(branch.Item, chapterLocation);
                        pending.Enqueue((item, chapterLocation, chapter.Id));
                    }
                }
            }

            var selected = select is null ? rootItem : _nodes.GetValueOrDefault(select) ?? rootItem;
            for (var parent = parentItems.GetValueOrDefault(selected);
                 parent is not null; parent = parentItems.GetValueOrDefault(parent))
                parent.IsExpanded = true;
            selected.IsSelected = true;
            if (selected.IsLoaded) selected.BringIntoView();
            else selected.Loaded += (_, _) => { if (selected.IsSelected) selected.BringIntoView(); };
            return (Location)selected.Tag;

            TreeViewItem AddNode(TreeViewItem parent, Location location)
            {
                var node = location.Node!;
                var kind = node.Kind switch { CatalogKind.Group => _owner.L("组", "Group", "グループ"), CatalogKind.Bank => _owner.L("库", "Bank", "問題集"), _ => _owner.L("章", "Chapter", "章") };
                var item = new TreeViewItem
                {
                    Header = new TextBlock { Text = kind + "　" + location.Title, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap },
                    Tag = location,
                    Style = itemStyle,
                    IsExpanded = expanded.Contains(node),
                    ToolTip = location.Path
                };
                AutomationProperties.SetName(item, location.Title);
                AutomationProperties.SetHelpText(item, ContainerLabel(node.Kind) + " · " + location.Path);
                _nodes.Add(node, item);
                parentItems.Add(item, parent);
                parent.Items.Add(item);
                return item;
            }
        }

        private async Task SelectAsync(Location location, string? questionId = null)
        {
            _selected = location;
            _owner._catalogSelection = location.Node;
            _location.Text = location.BankId is null ? location.Path : location.QuestionLocation;
            await LoadQuestionsAsync(selectQuestion: questionId);
        }

        private async Task LoadQuestionsAsync(bool append = false, string? selectQuestion = null)
        {
            var location = _selected;
            var continuation = append ? _continuation : null;
            if (append && (_loadingQuestions || continuation is null)) return;
            var request = ++_listRequest;
            _loadingQuestions = location?.BankId is not null;
            if (!append)
            {
                _multi.IsChecked = false;
                _questions.Items.Clear();
                _continuation = null;
                ResetEditorRequest();
            }
            SetControls();
            if (location?.BankId is not { } bankId)
            {
                if (location?.Node is not null)
                    _listStatus.Text = _editor is null ? UiStrings.Text("展开组并选择一本题库。") : UiStrings.Text("展开组并选择一本题库，或在此组新建题库。");
                else if (_catalog?.Tree.Banks.Count == 0)
                    _listStatus.Text = _editor is null ? UiStrings.Text("还没有题库。请选择原生 JSON 文件导入。")
                        : UiStrings.Text("还没有题库。可以新建题库，或导入已有题库。");
                else
                    _listStatus.Text = UiStrings.Text("选择题库查看库直属题，展开题库可查看章节。未分组题库位于根目录。");
                return;
            }

            var filter = location.ChapterId is { } chapterId
                ? new QuestionFilter(bankId, [chapterId])
                : new QuestionFilter(bankId) { RootOnly = true };
            _listStatus.Text = UiStrings.Text("正在读取题目…");
            try
            {
                var token = _lifetime.Token;
                // M1 substitutes may ignore RootOnly. Keep their paging cursor and display only exact matches.
                do
                {
                    var pageRequest = new PageRequest(100, continuation);
                    var result = await Task.Run(() => _owner._services.Library.ListQuestionsAsync(filter, pageRequest, token), token);
                    if (!IsCurrent || request != _listRequest) return;
                    if (!result.IsSuccess)
                    {
                        _listStatus.Text = CatalogError(result.Error!);
                        if (append && result.Error!.Code == "STALE_CURSOR")
                            await LoadQuestionsAsync();
                        return;
                    }
                    var page = result.Data!;
                    continuation = page.Continuation;
                    _continuation = continuation;
                    foreach (var question in page.Items.Where(question => question.ChapterId == location.ChapterId))
                    {
                        var text = question.Stem.Replace('\r', ' ').Replace('\n', ' ');
                        if (text.Length > 132) text = text[..132] + "…";
                        var row = new ListBoxItem
                        {
                            Content = new TextBlock { Text = $"【{TypeText(question.Type)}】{text}" },
                            Tag = question, ToolTip = question.Stem
                        };
                        AutomationProperties.SetName(row, $"{TypeText(question.Type)} {text}");
                        _questions.Items.Add(row);
                        if (question.Id == selectQuestion) _questions.SelectedItem = row;
                    }
                }
                while (_editor is null && _questions.Items.Count == 0 && continuation is not null);

                _listStatus.Text = _questions.Items.Count == 0 ? UiStrings.Text("当前位置还没有题目。")
                    : _continuation is null
                        ? _owner.L($"共 {_questions.Items.Count} 道题。", $"{_questions.Items.Count} questions", $"全 {_questions.Items.Count} 問")
                        : _owner.L($"已显示 {_questions.Items.Count} 道题。", $"{_questions.Items.Count} questions shown", $"{_questions.Items.Count} 問を表示中");
            }
            catch (OperationCanceledException) when (!IsCurrent) { }
            catch (Exception ex) when (IsCatalogAccessFailure(ex))
            {
                if (IsCurrent && request == _listRequest) _listStatus.Text = UiStrings.Text("题目读取失败。") + ex.Message;
            }
            finally
            {
                if (IsCurrent && request == _listRequest)
                {
                    _loadingQuestions = false;
                    SetControls();
                }
            }
        }

        private void ResetEditorRequest()
        {
            ++_editRequest;
            _loadingEditor = false;
            SetControls();
        }

        private void SetControls()
        {
            var available = !_refreshing && !_mutating && !_previewing;
            var canWriteCatalog = available && !_loadingEditor && _editor is not null && _catalog is not null;
            var kind = _selected?.Node?.Kind;
            var inBank = _selected?.BankId is not null;
            _tree.IsEnabled = available;
            _transfers.IsEnabled = available && !_loadingEditor;
            _questions.IsEnabled = available && inBank;
            _questions.Visibility = inBank ? Visibility.Visible : Visibility.Collapsed;
            _create.Visibility = _editor is null ? Visibility.Collapsed : Visibility.Visible;
            _addGroup.IsEnabled = _addBank.IsEnabled = canWriteCatalog;
            _addChapter.IsEnabled = _create.IsEnabled = canWriteCatalog && inBank;
            _rename.IsEnabled = canWriteCatalog && kind is not null;
            _move.IsEnabled = canWriteCatalog && kind == CatalogKind.Bank;
            _refresh.IsEnabled = available;
            _edit.IsEnabled = available && inBank && !_loadingEditor && _questions.SelectedItems.Count == 1;
            UpdateRecycleControls(canWriteCatalog, inBank, kind);
            _more.Visibility = _continuation is null ? Visibility.Collapsed : Visibility.Visible;
            _more.IsEnabled = available && !_loadingQuestions;
        }

        private void SetStatus(string message, bool error = false)
        {
            _status.Foreground = (Brush)_owner.FindResource(error ? "ErrorBrush" : "MutedBrush");
            _status.Text = message;
            _status.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
            if (UIElementAutomationPeer.FromElement(_status) is { } peer)
                peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        private CatalogWrite NewWrite() => new(Guid.NewGuid().ToString("D"), _catalog!.Revision);

        private async Task SaveContainerAsync(CatalogKind kind, Location? existing = null, Location? parent = null)
        {
            if (_editor is null || _catalog is null || _mutating || _refreshing) return;
            var title = ContainerLabel(kind);
            var input = new TextBox { Text = existing?.Title ?? "", MinWidth = 260 };
            var context = existing?.Path ?? parent?.Path ?? UiStrings.Text("根目录");
            if (!_owner.ConfirmCatalogInput(existing is null ? UiStrings.Text("新建") + title : title + UiStrings.Text("改名"), context,
                Labeled(UiStrings.Text("名称"), input), input, existing is null ? UiStrings.Text("创建") : UiStrings.Text("保存"), () => !string.IsNullOrWhiteSpace(input.Text)))
                return;
            var command = new SaveContainerCommand(NewWrite(), kind, existing?.Node?.Id, input.Text, parent?.Node);
            await WriteStructureAsync(() => _editor.SaveContainerAsync(command), existing is null ? $"已新建{title}。" : $"已保存{title}名称。");
        }

        private async Task MoveBankAsync()
        {
            if (_editor is null || _catalog is null || _mutating || _refreshing ||
                _selected is not { Node: { Kind: CatalogKind.Bank } bank } location) return;
            var currentGroup = _catalog.BankPlacements.FirstOrDefault(placement => placement.BankId == bank.Id)?.GroupId;
            var destinations = new List<(string? Id, string Title)> { (null, UiStrings.Text("根目录（未分组）")) };
            destinations.AddRange(_catalog.Groups.OrderBy(group => group.Order).ThenBy(group => group.Id, StringComparer.Ordinal)
                .Select(group => ((string?)group.Id, group.Title)));
            ComboBox picker = new() { ItemsSource = destinations.Select(destination => destination.Title), SelectedIndex = destinations.FindIndex(destination => destination.Id == currentGroup) };
            if (!_owner.ConfirmCatalogInput(UiStrings.Text("移动题库"), location.Path, Labeled(UiStrings.Text("目标位置"), picker), picker,
                UiStrings.Text("移动"), () => picker.SelectedIndex >= 0 && destinations[picker.SelectedIndex].Id != currentGroup))
                return;
            var destination = destinations[picker.SelectedIndex].Id;
            var command = new MoveNodesCommand(NewWrite(), [bank],
                destination is null ? null : new CatalogNodeRef(CatalogKind.Group, destination), new Placement());
            await WriteStructureAsync(() => _editor.MoveNodesAsync(command), UiStrings.Text("题库已移到所选位置。"));
        }

        private async Task WriteStructureAsync(Func<Task<Result<CatalogWriteResult>>> write, string notice)
        {
            _mutating = true;
            SetControls();
            await _owner._practiceTransitionGate.WaitAsync();
            try
            {
                if (!IsCurrent || _owner._closeAttemptRunning) return;
                var result = await Task.Run(write);
                if (!IsCurrent) return;
                if (result.IsSuccess)
                    await RefreshAsync(result.Data!.Affected.FirstOrDefault() ?? _selected?.Node, notice);
                else if (result.Error!.Code is "STALE_VERSION" or "NOT_FOUND")
                    await RefreshAsync(_selected?.Node, CatalogError(result.Error));
                else
                    SetStatus(result.Error!.Code == "IMPORT_CONFLICT" ? BinError(result.Error) : CatalogError(result.Error), error: true);
            }
            catch (Exception ex) when (IsCatalogAccessFailure(ex))
            {
                if (IsCurrent) SetStatus(UiStrings.Text("目录保存失败。") + ex.Message, error: true);
            }
            finally
            {
                _mutating = false;
                if (IsCurrent) SetControls();
                _owner._practiceTransitionGate.Release();
            }
        }

        private async Task CreateQuestionAsync()
        {
            if (_editor is null || _catalog is null || _mutating || _refreshing ||
                _selected is not { BankId: { } bankId } location) return;
            var write = NewWrite();
            var dialog = new CatalogQuestionDialog(_owner, location.QuestionLocation, null, [], async (content, assets) =>
            {
                var result = await _editor.CreateQuestionAsync(new CreateQuestionCommand(write, bankId, location.ChapterId, content, assets));
                return new Result<QuestionDto>(result.Data?.Question, result.Error);
            });
            await ApplyQuestionDialogAsync(location, dialog);
        }

        private async Task EditQuestionAsync()
        {
            if (_mutating || _refreshing || _loadingEditor || _selected is not { BankId: { } bankId } location ||
                _questions.SelectedItems.Count != 1 || _questions.SelectedItem is not ListBoxItem { Tag: QuestionDto selected }) return;
            var request = ++_editRequest;
            _loadingEditor = true;
            SetControls();
            QuestionEditorView? source = null;
            try
            {
                if (_editor is not null)
                {
                    var token = _lifetime.Token;
                    var result = await Task.Run(() => _editor.GetQuestionAsync(selected.Id, token), token);
                    if (!IsCurrent || request != _editRequest) return;
                    if (!result.IsSuccess)
                    {
                        SetStatus(CatalogError(result.Error!), error: true);
                        return;
                    }
                    source = result.Data!;
                    if (source.Question.Id != selected.Id || source.BankId != bankId || source.Question.ChapterId != location.ChapterId)
                    {
                        await RefreshAsync(location.Node, UiStrings.Text("题目位置已变化，已刷新目录。请重新选择题目。"));
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (!IsCurrent) { return; }
            catch (Exception ex) when (IsCatalogAccessFailure(ex))
            {
                if (IsCurrent && request == _editRequest) SetStatus(UiStrings.Text("题目读取失败。") + ex.Message, error: true);
                return;
            }
            finally
            {
                if (IsCurrent && request == _editRequest)
                {
                    _loadingEditor = false;
                    SetControls();
                }
            }

            if (!IsCurrent || request != _editRequest) return;
            var original = source?.Question ?? selected;
            var dialog = new CatalogQuestionDialog(_owner, location.QuestionLocation, original, source?.Assets ?? [],
                (content, assets) => _owner._services.Library.SaveNodeAsync(new SaveQuestionCommand(
                    bankId, original with
                    {
                        Type = content.Type, Stem = content.Stem, Options = content.Options, Answer = content.Answer,
                        Explanation = content.Explanation, StemMedia = content.StemMedia, ExplanationMedia = content.ExplanationMedia
                    },
                    original.RevisionId, assets) { ExpectedCatalogRevision = source?.CatalogRevision }));
            await ApplyQuestionDialogAsync(location, dialog);
        }

        private async Task ApplyQuestionDialogAsync(Location location, CatalogQuestionDialog dialog)
        {
            dialog.ShowDialog();
            if (!IsCurrent) return;
            if (dialog.Saved is { } saved)
                await RefreshAsync(location.Node, UiStrings.Text("题目已保存。已有练习继续使用当时的题目快照。"), saved.Id);
            else if (dialog.NeedsRefresh)
                await RefreshAsync(location.Node, UiStrings.Text("目录已刷新，请重新选择题目。"));
        }
    }

    private static string ContainerLabel(CatalogKind kind) => kind switch
    {
        CatalogKind.Group => "组",
        CatalogKind.Bank => UiStrings.Text("题库"),
        CatalogKind.Chapter => UiStrings.Text("章节"),
        _ => UiStrings.Text("题目")
    };

    private static string CatalogError(AppError error) => error.Field is null
        ? error.Message
        : $"{error.Message}（{error.Field}）";

    private static bool IsCatalogAccessFailure(Exception exception) =>
        exception is IOException or InvalidDataException or UnauthorizedAccessException or SqliteException;

    private Window CatalogDialog(string title, double width, double height) => new()
    {
        Title = title, Owner = this, Width = width, Height = height,
        MaxWidth = SystemParameters.WorkArea.Width, MaxHeight = SystemParameters.WorkArea.Height,
        WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        Background = (Brush)FindResource("CanvasBrush"), Foreground = (Brush)FindResource("TextBrush"),
        FontFamily = FontFamily, FontSize = FontSize, UseLayoutRounding = true
    };

    private bool ConfirmCatalogInput(string title, string context, FrameworkElement input, Control focus, string action, Func<bool> valid)
    {
        var dialog = CatalogDialog(title, 470, 230);
        dialog.SizeToContent = SizeToContent.Height;
        dialog.ResizeMode = ResizeMode.NoResize;
        var body = new StackPanel { Margin = new Thickness(20) };
        body.Children.Add(new TextBlock { Text = context, Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 0, 0, 14) });
        body.Children.Add(input);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = ActionButton(UiStrings.Text("取消"), (_, _) => dialog.DialogResult = false);
        cancel.IsCancel = true;
        actions.Children.Add(cancel);
        var accept = ActionButton(action, (_, _) => { if (valid()) dialog.DialogResult = true; }, true);
        accept.IsDefault = true;
        accept.IsEnabled = valid();
        if (focus is TextBox text) text.TextChanged += (_, _) => accept.IsEnabled = valid();
        if (focus is ComboBox combo) combo.SelectionChanged += (_, _) => accept.IsEnabled = valid();
        actions.Children.Add(accept);
        body.Children.Add(actions);
        dialog.Content = body;
        dialog.Loaded += (_, _) =>
        {
            focus.Focus();
            if (focus is TextBox inputText) inputText.SelectAll();
        };
        return dialog.ShowDialog() == true;
    }
}
