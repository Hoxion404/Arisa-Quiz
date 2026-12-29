using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using QuizApp.Contracts;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private sealed class CatalogQuestionDialog
    {
        private readonly MainWindow _owner;
        private readonly Window _window;
        private readonly Func<QuestionContent, IReadOnlyList<AssetDto>, Task<Result<QuestionDto>>> _write;
        private readonly IReadOnlyList<AssetDto> _originalAssets;
        private readonly QuestionDto? _original;
        private readonly StackPanel _form = new();
        private readonly StackPanel _answer = new();
        private readonly TextBlock _status = new() { Margin = new Thickness(0, 0, 0, 8) };
        private readonly ComboBox _type = new() { DisplayMemberPath = "Label", SelectedValuePath = "Type" };
        private readonly TextBox _stem, _explanation, _reference;
        private readonly Button _save, _cancel;
        private readonly List<OptionField> _options = [];
        private readonly List<TextField> _points = [];
        private readonly Dictionary<string, List<TextField>> _blanks = new(StringComparer.Ordinal);
        private readonly MediaField _stemMedia, _explanationMedia;
        private string[] _currentBlankIds = [];
        private bool _busy;

        private sealed record TypeChoice(QuestionType Type, string Label);
        private sealed record OptionField(OptionDto Option, TextBox Text, CheckBox Correct);
        private sealed record TextField(string Id, TextBox Text);

        private sealed class MediaField(string label, IReadOnlyList<MediaRef>? original)
        {
            public string Label { get; } = label;
            public IReadOnlyList<MediaRef>? References { get; set; } = original;
            public AssetDto? NewAsset { get; set; }
            public StackPanel Panel { get; } = new() { Margin = new Thickness(0, 0, 0, 14) };
        }

        public QuestionDto? Saved { get; private set; }
        public bool NeedsRefresh { get; private set; }

        public CatalogQuestionDialog(MainWindow owner, string location, QuestionDto? question, IReadOnlyList<AssetDto> assets,
            Func<QuestionContent, IReadOnlyList<AssetDto>, Task<Result<QuestionDto>>> write)
        {
            _owner = owner;
            _write = write;
            _original = question;
            _originalAssets = assets;
            _window = owner.CatalogDialog(question is null ? UiStrings.Text("新建题目") : UiStrings.Text("编辑题目"), 760, 720);
            _status.Foreground = (Brush)owner.FindResource("ErrorBrush");
            AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);

            _type.ItemsSource = TypeNames().Select(item => new TypeChoice(item.Item1, item.Item2)).ToArray();
            _type.SelectedValue = question?.Type ?? QuestionType.Single;
            _stem = EditorText(question?.Stem, 76);
            _explanation = EditorText(question?.Explanation, 72);
            _reference = EditorText(question?.Answer?.Reference, 66);
            _stemMedia = new MediaField(UiStrings.Text("题干图片"), question?.StemMedia);
            _explanationMedia = new MediaField(UiStrings.Text("解析图片"), question?.ExplanationMedia);

            foreach (var option in question?.Options ?? [])
                AddOption(option, question?.Answer?.OptionIds?.Contains(option.Id) == true);
            foreach (var point in question?.Answer?.Points ?? [])
                _points.Add(new TextField(point.Id, EditorText(point.Text)));
            foreach (var blank in question?.Answer?.Blanks ?? [])
                _blanks.TryAdd(blank.Id, blank.Accepted.Select(text => new TextField(blank.Id, EditorText(text))).ToList());

            _form.Children.Add(new TextBlock
            {
                Text = location, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14)
            });
            _form.Children.Add(Labeled(UiStrings.Text("题型"), _type));
            _form.Children.Add(Labeled(UiStrings.Text("题干"), _stem));
            _form.Children.Add(_stemMedia.Panel);
            _form.Children.Add(_answer);
            _form.Children.Add(Labeled(UiStrings.Text("解析"), _explanation));
            _form.Children.Add(_explanationMedia.Panel);

            _type.SelectionChanged += (_, _) => RenderAnswer();
            _stem.TextChanged += (_, _) =>
            {
                if (SelectedType == QuestionType.Fill && !_currentBlankIds.SequenceEqual(BlankIds())) RenderAnswer();
            };
            RenderAnswer();
            RenderMedia(_stemMedia);
            RenderMedia(_explanationMedia);

            var layout = new DockPanel { Margin = new Thickness(20) };
            var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
            DockPanel.SetDock(footer, Dock.Bottom);
            layout.Children.Add(footer);
            footer.Children.Add(_status);
            _status.Visibility = Visibility.Collapsed;
            var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            _cancel = owner.ActionButton(UiStrings.Text("取消"), (_, _) => _window.Close());
            _cancel.IsCancel = true;
            _save = owner.ActionButton(question is null ? UiStrings.Text("创建题目") : UiStrings.Text("保存题目"), async (_, _) => await SaveAsync(), true);
            actions.Children.Add(_cancel);
            actions.Children.Add(_save);
            footer.Children.Add(actions);
            layout.Children.Add(new ScrollViewer
            {
                Content = _form, Focusable = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            });
            _window.Content = layout;
            _window.Closing += (_, args) => args.Cancel = _busy;
            _window.Loaded += (_, _) => _stem.Focus();
        }

        public void ShowDialog() => _window.ShowDialog();

        private QuestionType SelectedType => (QuestionType)(_type.SelectedValue ?? QuestionType.Single);

        private static TextBox EditorText(string? text, double height = 44) => new()
        {
            Text = text ?? "", Tag = text, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = height,
            MaxHeight = 200, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        private static string ReadText(TextBox input)
        {
            var current = input.Text;
            return input.Tag is string original && original.ReplaceLineEndings("\n") == current.ReplaceLineEndings("\n")
                ? original : current;
        }

        private string[] BlankIds() => Regex.Matches(_stem.Text, @"\{\{([^}]+)\}\}")
            .Select(match => match.Groups[1].Value).ToArray();

        private void RenderAnswer()
        {
            DetachAnswerInputs(_answer);
            _answer.Children.Clear();
            switch (SelectedType)
            {
                case QuestionType.Single:
                case QuestionType.Multiple:
                case QuestionType.Indefinite:
                    RenderOptions();
                    break;
                case QuestionType.Fill:
                    RenderBlanks();
                    break;
                case QuestionType.Short:
                    RenderShortAnswer();
                    break;
            }
            _answer.Children.Add(new Separator { Margin = new Thickness(0, 6, 0, 14) });
        }

        private static void DetachAnswerInputs(Panel panel)
        {
            for (var i = panel.Children.Count - 1; i >= 0; i--)
            {
                if (panel.Children[i] is TextBox or CheckBox) panel.Children.RemoveAt(i);
                else if (panel.Children[i] is Panel nested) DetachAnswerInputs(nested);
            }
        }

        private void AddOption(OptionDto option, bool correct)
        {
            var check = new CheckBox { Content = UiStrings.Text("正确"), IsChecked = correct, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 6, 0) };
            AutomationProperties.SetName(check, $"选项 {option.Id} 为正确答案");
            check.Checked += (_, _) =>
            {
                if (SelectedType != QuestionType.Single) return;
                foreach (var other in _options.Where(field => field.Correct != check))
                    other.Correct.IsChecked = false;
            };
            _options.Add(new OptionField(option, EditorText(option.Text), check));
        }

        private void RenderOptions()
        {
            while (_options.Count < 2 && NextOptionId() is { } missing)
                AddOption(new OptionDto(missing, ""), false);
            _answer.Children.Add(SectionLabel(UiStrings.Text("选项与正确答案")));
            foreach (var field in _options)
            {
                var row = new DockPanel();
                var remove = RemoveButton($"删除选项 {field.Option.Id}", () =>
                {
                    _options.Remove(field);
                    RenderAnswer();
                    _answer.Children.OfType<Button>().Last().Focus();
                });
                remove.IsEnabled = _options.Count > 2;
                DockPanel.SetDock(remove, Dock.Right);
                row.Children.Add(remove);
                DockPanel.SetDock(field.Correct, Dock.Right);
                row.Children.Add(field.Correct);
                row.Children.Add(Labeled(UiStrings.Text("选项 ") + field.Option.Id, field.Text));
                _answer.Children.Add(row);
                _owner.AddMedia(_answer, field.Option.Media, _originalAssets, UiStrings.Text("选项 ") + field.Option.Id, _window);
            }
            var add = _owner.ActionButton(UiStrings.Text("添加选项"), (_, _) =>
            {
                if (NextOptionId() is not { } id) return;
                AddOption(new OptionDto(id, ""), false);
                RenderAnswer();
                _options[^1].Text.Focus();
            });
            add.HorizontalAlignment = HorizontalAlignment.Left;
            add.IsEnabled = NextOptionId() is not null;
            _answer.Children.Add(add);
        }

        private string? NextOptionId() => "ABCDEFGHIJKLMNOPQRSTUVWXYZ".Select(letter => letter.ToString())
            .FirstOrDefault(id => _options.All(field => field.Option.Id != id));

        private void RenderBlanks()
        {
            _currentBlankIds = BlankIds();
            _answer.Children.Add(SectionLabel(UiStrings.Text("填空答案")));
            _answer.Children.Add(new TextBlock
            {
                Text = UiStrings.Text("在题干中写入 {{b1}}、{{b2}} 等空位。每个空位可填写多个可接受答案。"),
                Margin = new Thickness(0, 0, 0, 8)
            });
            foreach (var id in _currentBlankIds.Distinct(StringComparer.Ordinal))
            {
                if (!_blanks.TryGetValue(id, out var fields))
                    _blanks.Add(id, fields = [new TextField(id, EditorText(null))]);
                if (fields.Count == 0) fields.Add(new TextField(id, EditorText(null)));
                for (var i = 0; i < fields.Count; i++)
                {
                    var field = fields[i];
                    var row = new DockPanel();
                    var remove = RemoveButton($"删除空位 {id} 的答案 {i + 1}", () =>
                    {
                        fields.Remove(field);
                        RenderAnswer();
                        fields[0].Text.Focus();
                    });
                    remove.IsEnabled = fields.Count > 1;
                    DockPanel.SetDock(remove, Dock.Right);
                    row.Children.Add(remove);
                    row.Children.Add(Labeled($"{id} 答案 {i + 1}", field.Text));
                    _answer.Children.Add(row);
                }
                var add = _owner.ActionButton(UiStrings.Text("添加 ") + id + UiStrings.Text(" 的可接受答案"), (_, _) =>
                {
                    var field = new TextField(id, EditorText(null));
                    fields.Add(field);
                    RenderAnswer();
                    field.Text.Focus();
                });
                add.HorizontalAlignment = HorizontalAlignment.Left;
                _answer.Children.Add(add);
            }
        }

        private void RenderShortAnswer()
        {
            _answer.Children.Add(Labeled(UiStrings.Text("参考答案"), _reference));
            if (_points.Count == 0) AddPoint();
            for (var i = 0; i < _points.Count; i++)
            {
                var field = _points[i];
                var row = new DockPanel();
                var remove = RemoveButton($"删除得分点 {i + 1}", () =>
                {
                    _points.Remove(field);
                    RenderAnswer();
                    _points[0].Text.Focus();
                });
                remove.IsEnabled = _points.Count > 1;
                DockPanel.SetDock(remove, Dock.Right);
                row.Children.Add(remove);
                row.Children.Add(Labeled($"得分点 {i + 1}", field.Text));
                _answer.Children.Add(row);
            }
            var add = _owner.ActionButton(UiStrings.Text("添加得分点"), (_, _) =>
            {
                AddPoint();
                RenderAnswer();
                _points[^1].Text.Focus();
            });
            add.HorizontalAlignment = HorizontalAlignment.Left;
            _answer.Children.Add(add);
        }

        private void AddPoint()
        {
            var index = 1;
            while (_points.Any(point => point.Id == $"p{index}")) index++;
            _points.Add(new TextField($"p{index}", EditorText(null)));
        }

        private Button RemoveButton(string name, Action action)
        {
            var button = _owner.ActionButton(UiStrings.Text("删除"), (_, _) => action());
            button.Margin = new Thickness(8, 0, 0, 12);
            AutomationProperties.SetName(button, name);
            return button;
        }

        private void RenderMedia(MediaField field)
        {
            field.Panel.Children.Clear();
            var count = field.References?.Count ?? 0;
            field.Panel.Children.Add(new TextBlock
            {
                Text = count == 0 ? field.Label + UiStrings.Text("　无") : $"{field.Label}　{count} 张",
                Foreground = (Brush)_owner.FindResource("MutedBrush"), Margin = new Thickness(0, 0, 0, 6)
            });
            if (count > 0)
            {
                var assets = field.NewAsset is { } asset ? [asset] : _originalAssets;
                if (assets.Count > 0) _owner.AddMedia(field.Panel, field.References, assets, field.Label, _window);
            }
            var actions = new WrapPanel();
            actions.Children.Add(_owner.ActionButton((count == 0 ? UiStrings.Text("添加") : UiStrings.Text("更换")) + field.Label,
                async (_, _) => await PickMediaAsync(field)));
            if (count > 0)
                actions.Children.Add(_owner.ActionButton(UiStrings.Text("清除") + field.Label, (_, _) =>
                {
                    field.References = [];
                    field.NewAsset = null;
                    RenderMedia(field);
                    ((WrapPanel)field.Panel.Children[^1]).Children[0].Focus();
                }));
            field.Panel.Children.Add(actions);
        }

        private async Task PickMediaAsync(MediaField field)
        {
            if (_busy) return;
            var picker = new OpenFileDialog
            {
                Title = UiStrings.Text("选择") + field.Label, Filter = UiStrings.Text("PNG 或 JPEG 图片|*.png;*.jpg;*.jpeg"), CheckFileExists = true
            };
            if (picker.ShowDialog(_window) != true) return;
            SetBusy(true);
            try
            {
                var asset = await ReadCatalogImageAsync(picker.FileName);
                field.References = [new MediaRef(asset.Id, field.Label)];
                field.NewAsset = asset;
                RenderMedia(field);
                SetError("");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or ArgumentException or InvalidOperationException)
            {
                SetError(UiStrings.Text("图片读取失败。") + ex.Message);
            }
            finally
            {
                SetBusy(false);
                ((WrapPanel)field.Panel.Children[^1]).Children[0].Focus();
            }
        }

        private static async Task<AssetDto> ReadCatalogImageAsync(string path)
        {
            await using var stream = File.OpenRead(path);
            if (stream.Length is 0 or > 10 * 1024 * 1024) throw new InvalidDataException(UiStrings.Text("图片大小须在 10 MiB 以内。"));
            var bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes);
            using var imageStream = new MemoryStream(bytes, writable: false);
            var decoded = BitmapDecoder.Create(imageStream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            var mime = decoded switch
            {
                PngBitmapDecoder => "image/png",
                JpegBitmapDecoder => "image/jpeg",
                _ => throw new InvalidDataException(UiStrings.Text("请选择 PNG 或 JPEG 图片。"))
            };
            var image = decoded.Frames[0];
            if ((long)image.PixelWidth * image.PixelHeight > 32_000_000)
                throw new InvalidDataException(UiStrings.Text("图片像素数须在 3,200 万以内。"));
            return new AssetDto(Convert.ToHexStringLower(SHA256.HashData(bytes)), mime, Convert.ToBase64String(bytes));
        }

        private bool TryRead(out QuestionContent content)
        {
            content = null!;
            if (string.IsNullOrWhiteSpace(_stem.Text)) return Invalid(UiStrings.Text("请输入题干。"), _stem);

            var type = SelectedType;
            var originalAnswer = _original?.Type == type ? _original.Answer : null;
            var baseAnswer = originalAnswer ?? new QuestionAnswerDto();
            IReadOnlyList<OptionDto> options = [];
            QuestionAnswerDto answer;
            switch (type)
            {
                case QuestionType.Single:
                case QuestionType.Multiple:
                case QuestionType.Indefinite:
                    var blankOption = _options.FirstOrDefault(field =>
                        string.IsNullOrWhiteSpace(field.Text.Text) && field.Option.Media is not { Count: > 0 });
                    if (blankOption is not null) return Invalid($"请输入选项 {blankOption.Option.Id} 的内容。", blankOption.Text);
                    var correctIds = _options.Where(field => field.Correct.IsChecked == true).Select(field => field.Option.Id).ToArray();
                    if (type == QuestionType.Single && correctIds.Length != 1)
                        return Invalid(UiStrings.Text("单选题请选择一个正确选项。"), _options[0].Correct);
                    if (type == QuestionType.Multiple && correctIds.Length < 2)
                        return Invalid(UiStrings.Text("多选题请至少选择两个正确选项。"), _options[0].Correct);
                    if (correctIds.Length == 0) return Invalid(UiStrings.Text("请选择正确选项。"), _options[0].Correct);
                    options = _options.Select(field => field.Option with { Text = ReadText(field.Text) }).ToArray();
                    var originalIds = originalAnswer?.OptionIds;
                    answer = baseAnswer with
                    {
                        OptionIds = originalIds is not null && correctIds.ToHashSet(StringComparer.Ordinal).SetEquals(originalIds)
                            ? originalIds : correctIds
                    };
                    break;
                case QuestionType.Fill:
                    var ids = BlankIds();
                    if (ids.Length == 0) return Invalid(UiStrings.Text("请在题干加入至少一个空位，例如 {{b1}}。"), _stem);
                    if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
                        return Invalid(UiStrings.Text("每个空位请使用不同编号。"), _stem);
                    var incomplete = ids.SelectMany(id => _blanks[id]).FirstOrDefault(field => string.IsNullOrWhiteSpace(field.Text.Text));
                    if (incomplete is not null) return Invalid($"请填写空位 {incomplete.Id} 的答案。", incomplete.Text);
                    answer = baseAnswer with
                    {
                        Blanks = ids.Select(id => new BlankAnswerDto(id, _blanks[id].Select(field => ReadText(field.Text)).ToArray())).ToArray()
                    };
                    break;
                default:
                    if (string.IsNullOrWhiteSpace(_reference.Text)) return Invalid(UiStrings.Text("请输入参考答案。"), _reference);
                    var emptyPoint = _points.FirstOrDefault(point => string.IsNullOrWhiteSpace(point.Text.Text));
                    if (emptyPoint is not null) return Invalid(UiStrings.Text("请填写每个得分点。"), emptyPoint.Text);
                    answer = baseAnswer with
                    {
                        Reference = ReadText(_reference),
                        Points = _points.Select(point => new PointDto(point.Id, ReadText(point.Text))).ToArray()
                    };
                    break;
            }

            content = new QuestionContent(type, ReadText(_stem), options, answer, ReadText(_explanation),
                _stemMedia.References, _explanationMedia.References);
            return true;
        }

        private async Task SaveAsync()
        {
            if (_busy || NeedsRefresh || !TryRead(out var content)) return;
            var assets = new[] { _stemMedia.NewAsset, _explanationMedia.NewAsset }.OfType<AssetDto>()
                .DistinctBy(asset => asset.Id, StringComparer.Ordinal).ToArray();
            SetError("");
            SetBusy(true);
            try
            {
                var result = await Task.Run(() => _write(content, assets));
                if (result.IsSuccess) Saved = result.Data!;
                else
                {
                    NeedsRefresh = result.Error!.Code is "STALE_VERSION" or "NOT_FOUND";
                    SetError(CatalogError(result.Error) + (NeedsRefresh ? UiStrings.Text("  可先复制未保存的内容，关闭后重新打开题目。") : ""));
                }
            }
            catch (Exception ex) when (IsCatalogAccessFailure(ex))
            {
                SetError(UiStrings.Text("题目保存失败。") + ex.Message);
            }
            finally { SetBusy(false); }

            if (Saved is not null) _window.Close();
            else if (NeedsRefresh) _cancel.Focus();
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            _form.IsEnabled = _cancel.IsEnabled = !busy;
            _save.IsEnabled = !busy && !NeedsRefresh;
        }

        private bool Invalid(string message, Control control)
        {
            SetError(message);
            control.Focus();
            control.BringIntoView();
            return false;
        }

        private void SetError(string message)
        {
            _status.Text = message;
            _status.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
            if (System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(_status) is { } peer)
                peer.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
        }
    }
}
