using System.Windows;
using System.Globalization;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using QuizApp.Contracts;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private sealed record StatsChoice(string? Value, string Label);
    private sealed record DailyRow(string Day, int Correct, int Wrong, int Pending, int Skipped, bool Legacy)
    {
        public int Graded => Correct + Wrong;
        public string Accuracy => Graded == 0 ? "—" : ((double)Correct / Graded).ToString("P1");
    }

    private async Task<UIElement> BuildStatsPageAsync()
    {
        CollectStudyTime();
        await SaveStudyTimeAsync();
        var loaded = await _services.Records.GetStatsReportAsync();
        if (!loaded.IsSuccess) return ErrorPage(loaded.Error!);
        var report = loaded.Data!;
        var page = new StackPanel();
        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition());
        var drawerColumn = new ColumnDefinition { Width = GridLength.Auto };
        layout.ColumnDefinitions.Add(drawerColumn);
        page.Children.Add(layout);

        var overview = new StackPanel();
        layout.Children.Add(overview);
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        overview.Children.Add(top);
        var settings = new Button
        {
            Content = L("统计设置", "Statistics settings"), MinHeight = 36, Padding = new Thickness(12, 5, 12, 5),
            HorizontalAlignment = HorizontalAlignment.Right
        };
        DockPanel.SetDock(settings, Dock.Right);
        top.Children.Add(settings);
        var range = StatisticsPicker(L("时间范围", "Date range"),
        [
            new("today", L("今天", "Today")), new("week", L("近 7 天", "Last 7 days")),
            new("month", L("近 30 天", "Last 30 days")), new("all", L("全部时间", "All time")),
            new("custom", L("自定义", "Custom"))
        ]);
        range.SelectedIndex = 1;
        range.HorizontalAlignment = HorizontalAlignment.Left;
        range.MinWidth = 145;
        top.Children.Add(range);

        var summary = NewCard(overview);
        var scope = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
            Foreground = (Brush)FindResource("MutedBrush") };
        summary.Children.Add(scope);
        var metrics = new UniformGrid { Columns = 4 };
        summary.Children.Add(metrics);
        var graded = AddMetric(metrics, L("已判题数", "Graded"));
        var accuracy = AddMetric(metrics, L("正确率", "Accuracy"));
        var rounds = AddMetric(metrics, L("练习轮数", "Sessions"));
        var duration = AddMetric(metrics, L("刷题用时", "Practice time", "練習時間"));
        var trend = NewCard(overview);
        AddSectionHeading(trend, L("每日趋势", "Daily activity"), L("柱状图显示每天已判题数。", "Bars show questions graded each day."));
        var plot = new ContentControl { Margin = new Thickness(0, 14, 0, 0), Focusable = false };
        trend.Children.Add(plot);
        var legacyNote = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0),
            Foreground = (Brush)FindResource("MutedBrush"), Text = L("部分旧记录按开练日归档。", "Some older entries use the session start date.") };
        overview.Children.Add(legacyNote);
        if (report.UnreadableArchives > 0)
            overview.Children.Add(Notice(L("部分存档无法读取", "Some archives could not be read"),
                L($"本次统计跳过了 {report.UnreadableArchives} 个存档。", $"{report.UnreadableArchives} archives were excluded.",
                    $"{report.UnreadableArchives} 件の履歴を集計から除外しました。"), "pending"));

        var aside = new StackPanel { Width = 292, Margin = new Thickness(12, 0, 0, 0), Visibility = Visibility.Collapsed };
        Grid.SetColumn(aside, 1);
        layout.Children.Add(aside);
        var filters = NewCard(aside);
        AddSectionHeading(filters, L("统计设置", "Statistics settings"), L("组合筛选后查看每日明细。", "Combine filters to see the daily breakdown."));
        var subject = AddStatsFilter(filters, L("科目", "Subject"), report.Sessions.Select(row => row.Subject ?? "")
            .Distinct().OrderBy(value => value).Select(value => new StatsChoice(value,
                value.Length == 0 ? L("未分科", "Uncategorized") : value)));
        var bank = AddStatsFilter(filters, L("题库", "Question bank"), []);
        var session = AddStatsFilter(filters, L("单个存档", "Practice archive"), []);
        var types = AddStatsFilter(filters, L("题型", "Question type"),
            Enum.GetValues<QuestionType>().Select(type => new StatsChoice(type.ToString(), LocalQuestionType(type))));
        var today = DateTime.Today;
        var from = new DatePicker { SelectedDate = today.AddDays(-6), Margin = new Thickness(0, 4, 0, 0) };
        var to = new DatePicker { SelectedDate = today, Margin = new Thickness(0, 4, 0, 0) };
        var dateFields = new StackPanel();
        dateFields.Children.Add(Labeled(L("起始日期", "Start date"), from));
        dateFields.Children.Add(Labeled(L("结束日期", "End date"), to));
        filters.Children.Add(dateFields);
        var apply = new Button { Content = L("应用筛选", "Apply filters"), Margin = new Thickness(0, 10, 0, 0) };
        filters.Children.Add(apply);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("ErrorBrush") };
        filters.Children.Add(error);

        var detail = NewCard(aside);
        detail.Children.Add(new TextBlock { Text = L("每日明细", "Daily breakdown"), FontSize = 16, FontWeight = FontWeights.SemiBold });
        var list = new StackPanel();
        detail.Children.Add(new ScrollViewer { Content = list, MaxHeight = 380, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        static string? Value(ComboBox picker) => (picker.SelectedItem as StatsChoice)?.Value;
        IEnumerable<StatsSession> Subjects() => report.Sessions.Where(row => Value(subject) is not { } s || s == (row.Subject ?? ""));
        void RefreshArchives()
        {
            var archived = Subjects().Where(row => Value(bank) is not { } b || b == row.BankId)
                .OrderByDescending(row => row.StartedOn).ThenByDescending(row => row.Title);
            RefreshStatisticsPicker(session, archived.Select(row => new StatsChoice(row.Id, $"{row.Title} · {row.BankTitle}")));
        }
        void RefreshBanks()
        {
            RefreshStatisticsPicker(bank, Subjects().GroupBy(row => row.BankId).OrderBy(group => group.First().BankTitle)
                .Select(group => new StatsChoice(group.Key, group.First().BankTitle)));
            RefreshArchives();
        }

        void Render()
        {
            error.Text = "";
            var mode = Value(range);
            dateFields.Visibility = mode == "custom" ? Visibility.Visible : Visibility.Collapsed;
            var start = mode switch
            {
                "today" => today,
                "week" => today.AddDays(-6),
                "month" => today.AddDays(-29),
                "custom" => from.SelectedDate,
                _ => null
            };
            DateTime? end = mode == "custom" ? to.SelectedDate : mode == "all" ? null : today;
            if (mode == "custom" && (start is null || end is null || start > end))
            {
                error.Text = L("请选择有效的起止日期。", "Choose a valid start and end date.");
                return;
            }
            var firstDay = start is { } a ? DateOnly.FromDateTime(a) : DateOnly.MinValue;
            var lastDay = end is { } b ? DateOnly.FromDateTime(b) : DateOnly.MaxValue;
            var matching = Subjects().Where(row => (Value(bank) is not { } key || key == row.BankId) &&
                (Value(session) is not { } id || id == row.Id)).Select(row => row.Id).ToHashSet();
            var type = Value(types);
            var filtered = report.Activities.Where(row => matching.Contains(row.SessionId) &&
                row.Day >= firstDay && row.Day <= lastDay && (type is null || row.Type.ToString() == type)).ToArray();
            var byActivity = filtered.ToLookup(row => row.Day);
            var times = type is null ? report.StudyTimes.Where(row => matching.Contains(row.SessionId) &&
                row.Day >= firstDay && row.Day <= lastDay).ToArray() : [];
            var byTime = times.ToLookup(row => row.Day);
            var rows = byActivity.Select(group => group.Key).Union(byTime.Select(group => group.Key)).Order()
                .Select(day => new DailyRow(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    byActivity[day].Sum(row => row.Correct), byActivity[day].Sum(row => row.Wrong),
                    byActivity[day].Sum(row => row.Pending), byActivity[day].Sum(row => row.Skipped),
                    byActivity[day].Any(row => row.UsesStartDate))).ToArray();
            var durations = byTime.ToDictionary(group => group.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                group => group.Sum(record => record.Milliseconds));
            var total = rows.Sum(row => row.Graded);
            graded.Text = total.ToString("N0");
            accuracy.Text = total == 0 ? "—" : ((double)rows.Sum(row => row.Correct) / total).ToString("P1");
            rounds.Text = filtered.Select(row => row.SessionId).Union(times.Select(row => row.SessionId)).Count().ToString("N0");
            duration.Text = type is null ? ClockDuration(times.Sum(record => record.Milliseconds)) : "—";
            var active = new[] { subject, bank, session, types }.Select(picker => picker.SelectedItem as StatsChoice)
                .Where(choice => choice?.Value is not null).Select(choice => choice!.Label).ToArray();
            scope.Text = string.Join(" · ", active);
            scope.Visibility = active.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            legacyNote.Visibility = rows.Any(row => row.Legacy) ? Visibility.Visible : Visibility.Collapsed;
            var chartRows = rows;
            if (rows.Length > 0 && start is not null && end is not null && lastDay.DayNumber - firstDay.DayNumber < 31)
            {
                var byDate = rows.ToDictionary(row => row.Day);
                chartRows = Enumerable.Range(firstDay.DayNumber, lastDay.DayNumber - firstDay.DayNumber + 1)
                    .Select(DateOnly.FromDayNumber).Select(day => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                    .Select(day => byDate.GetValueOrDefault(day) ?? new DailyRow(day, 0, 0, 0, 0, false)).ToArray();
            }
            plot.Content = DailyActivityChart(chartRows);
            list.Children.Clear();
            if (rows.Length == 0) list.Children.Add(new TextBlock { Text = L("暂无符合条件的记录。", "No matching activity.") });
            foreach (var row in rows.Reverse())
            {
                var item = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0),
                    Text = L($"{row.Day}  ·  正确率 {row.Accuracy}\n对 {row.Correct}　错 {row.Wrong}　跳过 {row.Skipped}　待自评 {row.Pending}",
                        $"{row.Day}  ·  {row.Accuracy} accuracy\n{row.Correct} correct · {row.Wrong} wrong · {row.Skipped} skipped · {row.Pending} pending",
                        $"{row.Day}  ·  正答率 {row.Accuracy}\n正解 {row.Correct} · 不正解 {row.Wrong} · スキップ {row.Skipped} · 自己採点待ち {row.Pending}")
                        + (durations.TryGetValue(row.Day, out var time) ? "\n" + L("刷题用时", "Practice time", "練習時間") + "  " + ClockDuration(time) : "")
                        + (row.Legacy ? L("\n含按开练日归档的记录", "\nIncludes entries dated by session start") : "")
                };
                list.Children.Add(item);
            }
        }
        RefreshBanks();
        subject.SelectionChanged += (_, _) => RefreshBanks();
        bank.SelectionChanged += (_, _) => RefreshArchives();
        void SetDrawer(bool open)
        {
            aside.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            settings.Content = open
                ? L("收起统计设置", "Close statistics settings", "統計設定を閉じる")
                : L("统计设置", "Statistics settings", "統計設定");
        }
        settings.Click += (_, _) => SetDrawer(aside.Visibility != Visibility.Visible);
        range.SelectionChanged += (_, _) =>
        {
            if (Value(range) == "custom") SetDrawer(true);
            Render();
        };
        apply.Click += (_, _) => Render();
        Render();
        return page;
    }

    private string LocalQuestionType(QuestionType type) => type switch
    {
        QuestionType.Single => L("单选", "Single choice"), QuestionType.Multiple => L("多选", "Multiple choice"),
        QuestionType.Indefinite => L("不定项", "Variable choice"), QuestionType.Fill => L("填空", "Fill in"),
        _ => L("简答", "Short answer")
    };

    private static ComboBox StatisticsPicker(string label, IEnumerable<StatsChoice> options)
    {
        var picker = new ComboBox { ItemsSource = options.ToArray(), DisplayMemberPath = nameof(StatsChoice.Label), SelectedIndex = 0 };
        AutomationProperties.SetName(picker, label);
        return picker;
    }

    private ComboBox AddStatsFilter(Panel parent, string label, IEnumerable<StatsChoice> options)
    {
        var picker = StatisticsPicker(label, options.Prepend(new(null, L("全部", "All"))));
        parent.Children.Add(Labeled(label, picker));
        return picker;
    }

    private void RefreshStatisticsPicker(ComboBox picker, IEnumerable<StatsChoice> options)
    {
        var prior = (picker.SelectedItem as StatsChoice)?.Value;
        var choices = options.Prepend(new(null, L("全部", "All"))).ToArray();
        picker.ItemsSource = choices;
        picker.SelectedItem = choices.FirstOrDefault(choice => choice.Value == prior) ?? choices[0];
    }

    private static TextBlock AddMetric(Panel parent, string label)
    {
        var metric = new StackPanel { Margin = new Thickness(2, 0, 8, 0) };
        var value = new TextBlock { FontSize = 23, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        metric.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
        metric.Children.Add(value);
        parent.Children.Add(metric);
        return value;
    }

    private UIElement DailyActivityChart(DailyRow[] rows)
    {
        if (rows.Length == 0) return new TextBlock { Text = L("暂无符合条件的记录。", "No matching activity.") };
        var highest = Math.Max(1, rows.Max(row => row.Graded));
        var bars = new UniformGrid { Rows = 1, MinWidth = rows.Length * 42 };
        foreach (var row in rows)
        {
            var bar = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom,
                ToolTip = L($"{row.Day} · 已判 {row.Graded} · 正确率 {row.Accuracy}", $"{row.Day} · {row.Graded} graded · {row.Accuracy} accuracy",
                    $"{row.Day} · 採点済み {row.Graded} · 正答率 {row.Accuracy}") };
            AutomationProperties.SetName(bar, (string)bar.ToolTip);
            bar.Children.Add(new Border { Background = (Brush)FindResource(row.Graded > 0 ? "AccentBrush" : "LineBrush"),
                Height = Math.Max(2, 105.0 * row.Graded / highest), Width = 15, CornerRadius = new CornerRadius(4, 4, 0, 0) });
            bar.Children.Add(new TextBlock { Text = row.Day[5..], HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0), FontSize = 11 });
            bars.Children.Add(bar);
        }
        return new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = bars, MinHeight = 130 };
    }
}
