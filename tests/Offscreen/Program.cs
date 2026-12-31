using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QuizApp.Contracts;
using QuizApp.Desktop;

static class Program
{
    static readonly BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    static MainWindow window = null!;
    static FieldInfo Field(string name) => typeof(MainWindow).GetField(name,Private)!;
    static MethodInfo Method(string name) => typeof(MainWindow).GetMethod(name,Private)!;
    static void Ensure(bool ok,string message) { if (!ok) throw new Exception(message); }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length != 2 || args[0] != "--data-dir" || !Path.IsPathFullyQualified(args[1])
            || !Path.GetFileName(args[1]).StartsWith("isolated-") || Directory.Exists(args[1])) return 2;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary {
            Source = new Uri("/QuizApp;component/Themes/Controls.xaml",UriKind.Relative) });
        int code = 1;
        app.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                window = new MainWindow();
                using var services = (QuizServices)Field("_services").GetValue(window)!;
                Ensure(services.DataRoot == args[1],"Data isolation");
                await Check(services);
                Ensure(!window.IsVisible,"Must never show window");
                code = 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); }
            finally { app.Dispatcher.InvokeShutdown(); }
        });
        Dispatcher.Run();
        return code;
    }

    static void Draw(StackPanel page,string? name,int width=920)
    {
        var frame = new Border { Child=page, Width=width, Padding=new Thickness(20),
            Background=(Brush)window.FindResource("CanvasBrush") };
        TextElementFont(frame);
        frame.Measure(new Size(width,double.PositiveInfinity));
        frame.Arrange(new Rect(frame.DesiredSize));
        frame.UpdateLayout();
        if (name == null) return;
        var bitmap = new RenderTargetBitmap(width,Math.Min(1000,(int)Math.Ceiling(frame.ActualHeight)),96,96,PixelFormats.Pbgra32);
        bitmap.Render(frame);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(name+".png");
        png.Save(file);
    }

    static void TextElementFont(Border frame)
    {
        System.Windows.Documents.TextElement.SetFontFamily(frame,new FontFamily("Microsoft YaHei UI"));
        System.Windows.Documents.TextElement.SetFontSize(frame,14);
        System.Windows.Documents.TextElement.SetForeground(frame,(Brush)window.FindResource("TextBrush"));
    }

    static async Task Check(QuizServices app)
    {
        await WrongFixture.Seed(app,"基础数学","甲卷  ","期末复习");
        await WrongFixture.Seed(app,"巩固练习","乙卷  ","期末复习");
        var p = app.Practice;
        var rows = (await p.GetWrongBookAsync()).Data!.Questions;
        var first = rows.First().Source!.Id;
        var keys = rows.Where(x=>x.Matches(first)).OrderBy(x=>x.Attempts[0].Snapshot.Type).Select(x=>x.Key).ToArray();
        var session = (await p.StartWrongAsync(WrongFixture.Id(),keys,"错题专练")).Data!;
        foreach (var lang in new[]{"zh-CN","en","ja"})
        {
            Field("_settings").SetValue(window,new AppSettings { Language=lang });
            typeof(MainWindow).Assembly.GetType("QuizApp.Desktop.UiStrings")!.GetProperty("Language",BindingFlags.Static|BindingFlags.NonPublic)!.SetValue(null,lang);
            var book = (StackPanel)await (Task<UIElement>)Method("BuildWrongPageAsync").Invoke(window,null)!;
            var layout = (Grid)book.Children[0];
            var directory = (TreeView)layout.Children[0];
            var results = (StackPanel)layout.Children[1];
            var tools = (WrapPanel)results.Children[1];
            var all = (Button)tools.Children[0];
            var start = (Button)tools.Children[2];
            var list = (StackPanel)((ScrollViewer)results.Children[3]).Content;
            var root = (TreeViewItem)directory.Items[0];
            var group = (TreeViewItem)root.Items[0];
            var bank = (TreeViewItem)group.Items[0];
            var other = (TreeViewItem)group.Items[1];
            var chapter = (TreeViewItem)bank.Items[0];
            var child = (TreeViewItem)chapter.Items[0];
            Ensure(!start.IsEnabled && list.Children.Count==10 && group.Items.Count==2,"All wrong questions");
            var frame = new Border { Child=book, Width=1080 };
            frame.Measure(new Size(1080,double.PositiveInfinity));
            frame.Arrange(new Rect(frame.DesiredSize));
            frame.UpdateLayout();
            frame.Child=null;
            group.IsSelected=true;
            Ensure(list.Children.Count==10 && directory.SelectedItem==group,"Group rollup");
            group.IsExpanded=false;
            group.IsExpanded=true;
            other.IsSelected=true;
            Ensure(list.Children.Count==5,"Sibling bank");
            all.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Ensure(start.IsEnabled && list.Children.Count==5,"Select bank");
            child.IsSelected=true;
            Ensure(list.Children.Count==1,"Subchapter filter");
            var box = (CheckBox)((StackPanel)((Border)list.Children[0]).Child).Children[0];
            box.IsChecked=true;
            box.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            chapter.IsSelected=true;
            Ensure(list.Children.Count==3 && ((TextBlock)results.Children[2]).Text.Contains("6"),"Chapter descendants");
            Draw(book,"tree-"+lang,1080);
            Ensure(Grid.GetColumn(results)==1 && directory.SelectedItem==chapter,"Wide selection");
            ((Border)book.Parent).Child=null;
            Field("_settings").SetValue(window,new AppSettings { Language=lang,Theme="Dark" });
            Method("ApplyTheme").Invoke(window,null);
            Draw(book,"narrow-"+lang,580);
            Ensure(Grid.GetRow(results)==1 && Grid.GetColumn(results)==0 && directory.SelectedItem==chapter,"Narrow selection");
            Field("_settings").SetValue(window,new AppSettings { Language=lang });
            Method("ApplyTheme").Invoke(window,null);
            Console.WriteLine($"{lang} banks=2 total=10 selected=6 chapter=3 subchapter=1 wide/light narrow/dark");
            Field("_page").SetValue(window,"错题本");
            start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var gate = (SemaphoreSlim)Field("_practiceTransitionGate").GetValue(window)!;
            await gate.WaitAsync();
            gate.Release();
            var active = (SessionOpenView)Field("_activeSession").GetValue(window)!;
            Ensure(active.Session.Total==6 && active.Session.Answered==0,"One click practice");
            Console.WriteLine($"{lang} one-click created {active.Session.Total} questions");
            for (int i=0;i<5;i++)
            {
                session=(await p.UpdateAsync(new(session.SessionId,WrongFixture.Id(),session.Version,session.CurrentIndex,PracticeAction.Navigate,TargetIndex:i))).Data!.Session;
                var opened=(await p.OpenAsync(session.SessionId)).Data!;
                Field("_activeSession").SetValue(window,opened);
                var page=(StackPanel)await (Task<UIElement>)Method("BuildPracticePageAsync").Invoke(window,[0])!;
                Draw(page,i==0 || lang=="zh-CN" ? $"practice-{lang}-{i}" : null);
                var card=page.Children.OfType<Border>().Select(b=>b.Child).OfType<StackPanel>()
                    .Single(x=>x.Children[0] is TextBlock label && label.Name=="QuestionTypeLabel");
                var tag=(TextBlock)card.Children[0];
                var stem=(TextBlock)card.Children[1];
                var prompt=opened.CurrentItem!.Prompt;
                var expected=(string)typeof(MainWindow).GetMethod("TypeText",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,[prompt.Type])!;
                var header=string.Concat(((TextBlock)page.Children[0]).Inlines.OfType<System.Windows.Documents.Run>().Select(run=>run.Text));
                var top=tag.TranslatePoint(new Point(),page);
                var bottom=stem.TranslatePoint(new Point(),page);
                Ensure((int)prompt.Type==i && tag.Text==expected && stem.Text==prompt.Stem && header.Contains("/ 5") && !header.Contains(expected) &&
                    !header.Replace(" ","").Replace("　","").Contains("··") && Math.Abs(top.X-bottom.X)<0.1 &&
                    top.Y+tag.ActualHeight<=bottom.Y,"Progress, type or alignment");
                Console.WriteLine($"{lang} {i} {tag.Text} label={top} stem={bottom} header={header}");
            }
            await CheckCleanup(app,keys,lang);
            await CheckRecycleAndImport(app,lang);
        }
    }

    static T? FindNamed<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is T match && match.Name == name) return match;
        if (root is ContentControl cc && cc.Content is DependencyObject contentObj)
        {
            var found = FindNamed<T>(contentObj, name);
            if (found != null) return found;
        }
        if (root is Decorator dec && dec.Child != null)
        {
            var found = FindNamed<T>(dec.Child, name);
            if (found != null) return found;
        }
        if (root is Panel panel)
        {
            foreach (UIElement child in panel.Children)
            {
                var found = FindNamed<T>(child, name);
                if (found != null) return found;
            }
        }
        return null;
    }

    static void DrawElement(FrameworkElement element, string name, int width = 920)
    {
        var frame = new Border
        {
            Child = element, Width = width, Padding = new Thickness(20),
            Background = (Brush)window.FindResource("CanvasBrush")
        };
        TextElementFont(frame);
        frame.Measure(new Size(width, double.PositiveInfinity));
        frame.Arrange(new Rect(frame.DesiredSize));
        frame.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width, Math.Min(1000, Math.Max(100, (int)Math.Ceiling(frame.ActualHeight))), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(frame);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(name + ".png");
        png.Save(file);
        frame.Child = null;
    }

    static async Task CheckRecycleAndImport(QuizServices app, string lang)
    {
        var catalog = app.FirstRelease!.Catalog;
        var tempDir = Path.Combine(Path.GetTempPath(), "offscreen-recycle-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var jsonOpts = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase, WriteIndented = true };
            jsonOpts.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase));
            string SaveDoc(string name, BankDocument doc)
            {
                var file = Path.Combine(tempDir, name);
                File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(doc, jsonOpts), new System.Text.UTF8Encoding(false));
                return file;
            }
            BankDocument MakeDoc(string id, string title, string stem)
            {
                var ch = new ChapterDto(Guid.NewGuid().ToString("D"), null, lang == "en" ? "Intro" : lang == "ja" ? "序論" : "绪论", 0);
                var q = new QuestionDto(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), ch.Id, 0,
                    QuestionType.Single, stem, [new("A", "A"), new("B", "B")], new(OptionIds: ["A"]), "OK");
                return new BankDocument("local-quiz-bank", 1, new BankDto(id, title, null), [ch], [q], []);
            }

            var bank1Id = Guid.NewGuid().ToString("D");
            var bank2Id = Guid.NewGuid().ToString("D");
            var bank3Id = Guid.NewGuid().ToString("D");
            var title1 = lang == "en" ? "Warm Disease Mock Bank" : lang == "ja" ? "温病学模擬問題集" : "温病学期末模拟题库";
            var title2 = lang == "en" ? "Secondary Trash Bank" : lang == "ja" ? "予備ごみ箱問題集" : "备用回收站题库";
            var title3 = lang == "en" ? "Active Conflict Bank" : lang == "ja" ? "有効競合問題集" : "活动冲突测试题库";

            var doc1 = MakeDoc(bank1Id, title1, "Q1-old");
            var doc2 = MakeDoc(bank2Id, title2, "Q2");
            var doc3 = MakeDoc(bank3Id, title3, "Q3-old");
            foreach (var (n, d) in new[] { ("b1.json", doc1), ("b2.json", doc2), ("b3.json", doc3) })
            {
                var st = (await app.Import.StageAsync([new(SaveDoc(n, d))], new("local-quiz-bank"))).Data!;
                Ensure((await app.Import.CommitAsync(st.StageId, st.Revision, new(ImportMode.Create))).IsSuccess, "Seed recycle bank");
            }
            foreach (var id in new[] { bank1Id, bank2Id })
            {
                var rev = (await catalog.GetCatalogAsync()).Data!.Revision;
                var sel = new DeleteSelection(rev, [new(new(CatalogKind.Bank, id))]);
                var prev = (await catalog.PreviewDeleteAsync(sel)).Data!;
                Ensure((await catalog.DeleteAsync(new(new(Guid.NewGuid().ToString("D"), prev.Revision), sel, prev.PreviewToken))).IsSuccess, "Move to trash");
            }

            // 1) Render Catalog Recycle Bin (single delete + empty bin) & verify interactive confirmation
            Field("_page").SetValue(window, "题库管理");
            var catalogPage = (StackPanel)await (Task<UIElement>)Method("BuildLibraryPageAsync").Invoke(window, null)!;
            var binRow = (WrapPanel)catalogPage.Children[1];
            var openBin = (Button)binRow.Children[0];
            openBin.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(150);
            var emptyBtn = FindNamed<Button>(catalogPage, "EmptyBinButton");
            var purgeBtn = FindNamed<Button>(catalogPage, "PurgeBatchButton");
            Ensure(emptyBtn != null && emptyBtn.IsEnabled && purgeBtn != null, "Recycle bin purge/empty buttons");
            DrawElement(catalogPage, "recycle-bin-" + lang, 960);

            // Click single purge -> confirm card -> verify confirm button
            purgeBtn!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var confirmPurge = FindNamed<Button>(catalogPage, "ConfirmPurgeButton");
            Ensure(confirmPurge != null, "Single purge confirm view");
            DrawElement(catalogPage, "recycle-purge-confirm-" + lang, 960);

            // Cancel single purge back to bin (Escape or Cancel button is first button in actions)
            var cancelPurge = ((WrapPanel)confirmPurge!.Parent).Children.OfType<Button>().First();
            cancelPurge.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(150);
            emptyBtn = FindNamed<Button>(catalogPage, "EmptyBinButton");
            Ensure(emptyBtn != null && emptyBtn.IsEnabled, "Back to bin after cancel");

            // Click Empty Bin -> confirm card -> render
            emptyBtn!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var confirmEmpty = FindNamed<Button>(catalogPage, "ConfirmEmptyButton");
            Ensure(confirmEmpty != null, "Empty bin confirm view");
            if (lang == "zh-CN")
            {
                Field("_settings").SetValue(window, new AppSettings { Language = lang, Theme = "Dark" });
                Method("ApplyTheme").Invoke(window, null);
                DrawElement(catalogPage, "recycle-empty-confirm-dark", 960);
                Field("_settings").SetValue(window, new AppSettings { Language = lang });
                Method("ApplyTheme").Invoke(window, null);
            }
            DrawElement(catalogPage, "recycle-empty-confirm-" + lang, 960);

            // 2) Render Import Preview windows: TrashSameNameBank + inline confirm, Active conflict, Ambiguous conflict
            var createPreview = typeof(MainWindow).GetMethod("CreateImportPreviewWindow", Private)!;

            // 2a) TrashSameNameBank
            var doc1Updated = MakeDoc(bank1Id, title1, "Q1-updated");
            var st1 = (await app.Import.StageAsync([new(SaveDoc("b1-new.json", doc1Updated))], new("local-quiz-bank"))).Data!;
            var c1 = (await app.Import.InspectConflictAsync(st1.StageId, st1.Revision)).Data!;
            Ensure(c1.Kind == ImportConflictKind.TrashSameNameBank && c1.PurgeTarget != null, "TrashSameNameBank detected");
            ImportReceipt? committedReceipt = null;
            var w1 = (Window)createPreview.Invoke(window, [st1, new Action<ImportReceipt, bool>((r, _) => committedReceipt = r), c1])!;
            var root1 = (Grid)w1.Content;
            w1.Content = null;
            var purgeImportBtn = FindNamed<Button>(root1, "ImportPurgeTrashButton")!;
            var cloneBtn1 = FindNamed<Button>(root1, "ImportCloneButton")!;
            var cancelBtn1 = FindNamed<Button>(root1, "ImportCancelButton")!;
            Ensure(purgeImportBtn.Visibility == Visibility.Visible && cloneBtn1.Visibility == Visibility.Visible && cancelBtn1.Visibility == Visibility.Visible, "Trash conflict buttons");
            DrawElement(root1, "import-trash-conflict-" + lang, 900);

            // Trigger inline confirmation panel
            purgeImportBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var confirmPanel1 = FindNamed<StackPanel>(root1, "ImportPurgeConfirmPanel")!;
            Ensure(confirmPanel1.Visibility == Visibility.Visible, "Inline confirm visible");
            DrawElement(root1, "import-trash-confirm-" + lang, 900);
            await app.Import.CancelAsync(st1.StageId);

            // Execute actual purge+import via backend to confirm end-to-end & clean up b1 from trash
            var st1Run = (await app.Import.StageAsync([new(SaveDoc("b1-run.json", doc1Updated))], new("local-quiz-bank"))).Data!;
            var c1Run = (await app.Import.InspectConflictAsync(st1Run.StageId, st1Run.Revision)).Data!;
            var runRes = await app.Import.CommitAsync(st1Run.StageId, st1Run.Revision,
                new(ImportMode.PurgeTrashAndCreate, ExpectedTrashBatchId: c1Run.PurgeTarget!.BatchId, ExpectedCatalogRevision: c1Run.CatalogRevision));
            Ensure(runRes.IsSuccess && runRes.Data!.BankId == bank1Id, "PurgeTrashAndCreate succeeded");
            Ensure((await catalog.ListTrashAsync()).Data!.Entries.Count == 1, "Only unrelated bank2 remains in trash");

            // 2b) Active conflict -> NO purge button
            var doc3Updated = MakeDoc(bank3Id, title3, "Q3-updated");
            var st3 = (await app.Import.StageAsync([new(SaveDoc("b3-new.json", doc3Updated))], new("local-quiz-bank"))).Data!;
            var c3 = (await app.Import.InspectConflictAsync(st3.StageId, st3.Revision)).Data!;
            Ensure(c3.Kind == ImportConflictKind.Active && c3.PurgeTarget == null, "Active conflict detected");
            var w3 = (Window)createPreview.Invoke(window, [st3, new Action<ImportReceipt, bool>((_, _) => { }), c3])!;
            var root3 = (Grid)w3.Content;
            w3.Content = null;
            Ensure(FindNamed<Button>(root3, "ImportPurgeTrashButton")!.Visibility == Visibility.Collapsed, "No purge on active conflict");
            Ensure(FindNamed<Button>(root3, "ImportCloneButton")!.Visibility == Visibility.Visible, "Clone visible on active conflict");
            if (lang == "zh-CN") DrawElement(root3, "import-active-conflict-zh-CN", 900);
            await app.Import.CancelAsync(st3.StageId);

            // 2c) Ambiguous trash conflict (title mismatch on bank2 in trash) -> NO purge button
            var doc2Renamed = MakeDoc(bank2Id, title2 + " (v2)", "Q2-renamed");
            var st2 = (await app.Import.StageAsync([new(SaveDoc("b2-renamed.json", doc2Renamed))], new("local-quiz-bank"))).Data!;
            var c2 = (await app.Import.InspectConflictAsync(st2.StageId, st2.Revision)).Data!;
            Ensure(c2.Kind == ImportConflictKind.TrashAmbiguous && c2.AmbiguityReason == "TITLE_MISMATCH", "Ambiguous conflict detected");
            var w2 = (Window)createPreview.Invoke(window, [st2, new Action<ImportReceipt, bool>((_, _) => { }), c2])!;
            var root2 = (Grid)w2.Content;
            w2.Content = null;
            Ensure(FindNamed<Button>(root2, "ImportPurgeTrashButton")!.Visibility == Visibility.Collapsed, "No purge on ambiguous conflict");
            if (lang == "zh-CN") DrawElement(root2, "import-ambiguous-conflict-zh-CN", 900);
            await app.Import.CancelAsync(st2.StageId);

            // Empty remaining trash batch (bank2) and clean up bank1 & bank3 so next lang iteration starts clean
            var trashLeft = (await catalog.ListTrashAsync()).Data!;
            Ensure(trashLeft.Entries.Count == 1, "One batch left before empty");
            var emptyRes = await catalog.EmptyTrashAsync(new(new(Guid.NewGuid().ToString("D"), trashLeft.Revision), trashLeft.Entries.Select(x => x.BatchId).ToArray()));
            Ensure(emptyRes.IsSuccess && emptyRes.Data!.BatchCount == 1, "Empty bin succeeded");
            Ensure((await catalog.ListTrashAsync()).Data!.Entries.Count == 0, "Trash empty");

            // Clean up seeded active banks bank1 & bank3 so later lang iterations don't pile up
            foreach (var id in new[] { bank1Id, bank3Id })
            {
                var rev = (await catalog.GetCatalogAsync()).Data!.Revision;
                var sel = new DeleteSelection(rev, [new(new(CatalogKind.Bank, id))]);
                var prev = (await catalog.PreviewDeleteAsync(sel)).Data!;
                var del = (await catalog.DeleteAsync(new(new(Guid.NewGuid().ToString("D"), prev.Revision), sel, prev.PreviewToken))).Data!;
                var purge = await catalog.PurgeTrashAsync(new(new(Guid.NewGuid().ToString("D"), del.Revision), del.BatchId));
                Ensure(purge.IsSuccess, "Cleanup seeded bank");
            }
            Ensure(committedReceipt == null, "Preview not directly invoked");
            Console.WriteLine($"{lang} recycle-purge=ok empty-bin=ok import-conflict(active/trash/ambiguous)=ok");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    static async Task CheckCleanup(QuizServices app, WrongKey[] keys, string lang)
    {
        var p = app.Practice;
        var round = (await p.StartWrongAsync(WrongFixture.Id(),keys,lang switch
            { "en"=>"Mistake review", "ja"=>"間違いの復習", _=>"错题专练" })).Data!;
        async Task Step(int i, PracticeAction action, AnswerInput? input=null, Verdict? verdict=null)
        {
            var r=await p.UpdateAsync(new(round.SessionId,WrongFixture.Id(),round.Version,i,action,input,Verdict:verdict));
            Ensure(r.IsSuccess,r.Error?.Message ?? "");
            round=r.Data!.Session;
        }
        await Step(0,PracticeAction.Submit,new(["B"]));
        await Step(1,PracticeAction.Submit,new(["A"]));
        await Step(2,PracticeAction.Skip);
        await Step(4,PracticeAction.Submit,new(Text:"边长的平方"));
        await Step(4,PracticeAction.SelfReview,verdict:Verdict.Correct);
        await Step(4,PracticeAction.Finish);
        Field("_page").SetValue(window,"存档");
        var page=(StackPanel)await (Task<UIElement>)Method("BuildSessionsPageAsync").Invoke(window,[round.SessionId])!;
        var list=(StackPanel)page.Children[1];
        var card=(StackPanel)((Border)list.Children[0]).Child;
        var panel=card.Children.OfType<StackPanel>().Single(x=>x.Name=="ReviewCleanup");
        var buttons=(WrapPanel)panel.Children[0];
        var remove=(Button)buttons.Children[0];
        var undo=(Button)buttons.Children[1];
        Ensure(remove.IsEnabled && remove.Content.ToString()!.Contains("2") && undo.Visibility==Visibility.Collapsed,"Preview");
        Ensure((await p.GetWrongBookAsync()).Data!.Questions.Count==10,"No automatic removal");
        // Keep the finish card and toolbar, leaving unrelated sessions out of the preview.
        while(list.Children.Count>1) list.Children.RemoveAt(1);
        Draw(page,"finish-"+lang);
        ((Border)page.Parent).Child=null;
        async Task Click(Button button)
        {
            var gate=(SemaphoreSlim)Field("_practiceTransitionGate").GetValue(window)!;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await gate.WaitAsync();
            gate.Release();
        }
        await Click(remove);
        Ensure(!remove.IsEnabled && remove.Content.ToString()!.Contains("0") && undo.Visibility==Visibility.Visible,"Removed and disabled");
        var book=(StackPanel)await (Task<UIElement>)Method("BuildWrongPageAsync").Invoke(window,null)!;
        var layout=(Grid)book.Children[0];
        var tree=(TreeView)layout.Children[0];
        var root=(WrongFolder)((TreeViewItem)tree.Items[0]).Tag;
        var tools=(WrapPanel)((StackPanel)layout.Children[1]).Children[1];
        Ensure(root.Questions.Count==8 && !((Button)tools.Children[2]).IsEnabled,"Updated counts / selection");
        Field("_settings").SetValue(window,new AppSettings { Language=lang, Theme="Dark" });
        Method("ApplyTheme").Invoke(window,null);
        Draw(page,"removed-"+lang,640);
        Field("_activeSession").SetValue(window,(await p.OpenAsync(round.SessionId)).Data);
        var history=(StackPanel)await (Task<UIElement>)Method("BuildHistoryPageAsync").Invoke(window,null)!;
        var again=history.Children.OfType<StackPanel>().Single(x=>x.Name=="ReviewCleanup");
        var back=(Button)((WrapPanel)again.Children[0]).Children[1];
        Ensure(back.Visibility==Visibility.Visible,"Reopened undo");
        await Click(back);
        Ensure((await p.GetWrongBookAsync()).Data!.Root.Questions.Count==10,"Restored");
        Draw(history,"undo-"+lang);
        Field("_settings").SetValue(window,new AppSettings { Language=lang });
        Method("ApplyTheme").Invoke(window,null);
        Console.WriteLine($"{lang} correct=2 manually removed=2 remaining=8 disabled=true reopened undo restored=10");
    }
}
