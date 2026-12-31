using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using QuizApp.Contracts;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private sealed class WrongLayout : Grid
    {
        private readonly TreeView tree;
        private readonly StackPanel results;
        private bool? narrow;
        public WrongLayout(TreeView directory, StackPanel content)
        {
            tree = directory;
            results = content;
            ColumnDefinitions.Add(new ColumnDefinition());
            ColumnDefinitions.Add(new ColumnDefinition());
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Children.Add(tree);
            Children.Add(results);
        }

        protected override Size MeasureOverride(Size constraint)
        {
            var stack = constraint.Width < 750;
            if (narrow != stack)
            {
                narrow = stack;
                ColumnDefinitions[0].Width = stack ? new GridLength(1,GridUnitType.Star) : new GridLength(310);
                ColumnDefinitions[1].Width = stack ? new GridLength(0) : new GridLength(1,GridUnitType.Star);
                SetColumn(results,stack ? 0 : 1);
                SetRow(results,stack ? 1 : 0);
                tree.Margin = stack ? new Thickness(0,0,0,14) : new Thickness(0,0,16,0);
                tree.MaxHeight = stack ? 245 : 610;
            }
            return base.MeasureOverride(constraint);
        }
    }

    private TreeView WrongDirectory(WrongFolder root, Dictionary<WrongFolder,string> paths, Dictionary<WrongKey,string> labels)
    {
        var tree = new TreeView
        {
            Name = "WrongSourceTree", Padding = new Thickness(6),
            VerticalAlignment = VerticalAlignment.Top, BorderThickness = new Thickness(1),
            Background = (Brush)FindResource("SurfaceBrush"), BorderBrush = (Brush)FindResource("LineBrush")
        };
        AutomationProperties.SetName(tree,L("错题目录","Mistake folders","間違いの目次"));
        ScrollViewer.SetHorizontalScrollBarVisibility(tree, ScrollBarVisibility.Auto);
        var style = (Style)FindResource("CatalogTreeItem");
        string NameOf(WrongFolder node) => node.Kind switch
        {
            WrongFolderKind.All => L("全部错题","All mistakes","すべての間違い"),
            WrongFolderKind.Direct => L("库直属题","No chapter","章なし"),
            WrongFolderKind.Unknown => L("来源未知","Unknown source","出典不明"),
            WrongFolderKind.LostChapter => L("原章节不可用","Chapter unavailable","元の章なし"),
            WrongFolderKind.LostBank => node.Title + L("（原库不可用）"," (unavailable)","（元の問題集なし）"),
            _ => node.Title
        };
        string KindOf(WrongFolderKind kind) => kind switch
        {
            WrongFolderKind.Group => L("组","Group","組"),
            WrongFolderKind.Bank or WrongFolderKind.LostBank => L("库","Bank","集"),
            WrongFolderKind.Chapter => L("章","Ch.","章"),
            _ => ""
        };
        var pending = new Queue<(ItemsControl Parent,WrongFolder Node,string Path,string Name)>();
        pending.Enqueue((tree,root,"",NameOf(root)));
        while (pending.TryDequeue(out var entry))
        {
            var (parent,node,path,name) = entry;
            var full = path.Length == 0 ? name : path + "  ›  " + name;
            paths[node] = full;
            foreach (var row in node.Questions) labels[row.Key] = full;
            var kind = KindOf(node.Kind);
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            if (kind.Length > 0)
                header.Children.Add(new TextBlock { Text = kind, Foreground = (Brush)FindResource("MutedBrush"),
                    FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0,0,7,0) });
            header.Children.Add(new TextBlock { Text = name, TextWrapping = TextWrapping.NoWrap });
            header.Children.Add(new TextBlock { Text = node.Questions.Count.ToString(), Margin = new Thickness(9,0,0,0),
                Foreground = (Brush)FindResource("AccentBrush"), FontWeight = FontWeights.SemiBold });
            var item = new TreeViewItem { Header = header, Tag = node, Style = style, ToolTip = full,
                IsExpanded = node.Kind is WrongFolderKind.All or WrongFolderKind.Group || root.Questions.Count <= 30 };
            AutomationProperties.SetName(item,$"{kind} {name} ({node.Questions.Count})");
            parent.Items.Add(item);
            if (node == root) item.IsSelected = true;
            var duplicates = node.Children.GroupBy(NameOf,StringComparer.CurrentCultureIgnoreCase)
                .Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
            int ordinal = 0;
            foreach (var child in node.Children)
            {
                var title = NameOf(child);
                if (duplicates.Contains(title)) title += $" ({++ordinal})";
                pending.Enqueue((item,child,node == root ? "" : full,title));
            }
        }
        return tree;
    }
}
