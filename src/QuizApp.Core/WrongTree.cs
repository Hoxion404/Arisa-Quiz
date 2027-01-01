using QuizApp.Contracts;

namespace QuizApp.Core;

internal sealed partial class Services
{
    private static List<WrongQuestion> OrderWrongQuestions(CatalogSnapshot catalog, List<WrongQuestion> rows)
    {
        if (rows.Count <= 1) return rows;
        var groups = catalog.Groups.ToDictionary(g => g.Id, StringComparer.Ordinal);
        var banks = catalog.Banks.ToDictionary(b => b.Id, StringComparer.Ordinal);
        var chapterRanks = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        var liveQuestions = new Dictionary<string, Dictionary<string, QuestionDto>>(StringComparer.Ordinal);

        foreach (var placed in catalog.Banks)
        {
            var doc = placed.Document;
            liveQuestions[placed.Id] = doc.Questions.ToDictionary(q => q.Id, StringComparer.Ordinal);
            var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
            var byParent = doc.Chapters.OrderBy(c => c.Order).ThenBy(c => c.Id, StringComparer.Ordinal)
                .ToLookup(c => c.ParentId);
            var stack = new Stack<ChapterDto>();
            var roots = byParent[null].ToArray();
            for (var i = roots.Length - 1; i >= 0; i--) stack.Push(roots[i]);
            var nextRank = 1;
            while (stack.Count > 0)
            {
                var chapter = stack.Pop();
                if (!ranks.TryAdd(chapter.Id, nextRank++)) continue;
                var children = byParent[chapter.Id].ToArray();
                for (var i = children.Length - 1; i >= 0; i--) stack.Push(children[i]);
            }
            chapterRanks[placed.Id] = ranks;
        }

        (int Tier, int GroupOrder, string GroupId, int BankOrder, string BankId, int ChapterRank, string FallbackChapter, int QuestionOrder, string QuestionId) KeyOf(WrongQuestion row)
        {
            var bankId = row.Source?.Id ?? "";
            var snapshot = row.Attempts[0].Snapshot;
            if (bankId.Length > 0 && banks.TryGetValue(bankId, out var placed))
            {
                var hasGroup = placed.GroupId != null && groups.TryGetValue(placed.GroupId, out var group);
                var tier = hasGroup ? 0 : 1;
                var groupOrder = hasGroup ? groups[placed.GroupId!].Order : 0;
                var groupId = hasGroup ? placed.GroupId! : "";
                var live = liveQuestions[bankId].GetValueOrDefault(row.Key.QuestionId);
                var chapterId = live != null ? live.ChapterId : snapshot.ChapterId;
                var questionOrder = live != null ? live.Order : snapshot.Order;
                var chapterRank = chapterId == null ? 0
                    : chapterRanks[bankId].TryGetValue(chapterId, out var rank) ? rank : int.MaxValue;
                var fallbackChapter = chapterRank == int.MaxValue ? (chapterId ?? "") : "";
                return (tier, groupOrder, groupId, placed.Order, bankId, chapterRank, fallbackChapter, questionOrder, row.Key.QuestionId);
            }
            return (bankId.Length > 0 ? 2 : 3, 0, "", 0, bankId, snapshot.ChapterId == null ? 0 : 1, snapshot.ChapterId ?? "", snapshot.Order, row.Key.QuestionId);
        }

        return rows.OrderBy(row => KeyOf(row).Tier)
            .ThenBy(row => KeyOf(row).GroupOrder)
            .ThenBy(row => KeyOf(row).GroupId, StringComparer.Ordinal)
            .ThenBy(row => KeyOf(row).BankOrder)
            .ThenBy(row => KeyOf(row).BankId, StringComparer.Ordinal)
            .ThenBy(row => KeyOf(row).ChapterRank)
            .ThenBy(row => KeyOf(row).FallbackChapter, StringComparer.Ordinal)
            .ThenBy(row => KeyOf(row).QuestionOrder)
            .ThenBy(row => KeyOf(row).QuestionId, StringComparer.Ordinal)
            .ToList();
    }

    // Group IDs and placements are authoritative. Group titles are never parsed as paths.
    private static WrongFolder BuildWrongTree(CatalogSnapshot catalog, List<WrongQuestion> rows)
    {
        var sources = rows.ToLookup(x => x.Source?.Id ?? "", StringComparer.Ordinal);
        var live = catalog.Banks.Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
        var banks = catalog.Banks.OrderBy(b => b.Order).ThenBy(b => b.Id,StringComparer.Ordinal)
            .Where(b => sources.Contains(b.Id)).ToLookup(b => b.GroupId);
        var children = new List<WrongFolder>();
        WrongFolder Bank(PlacedBank b) => BuildBankFolder(b.Document,sources[b.Id].ToArray());

        foreach (var group in catalog.Groups.OrderBy(g => g.Order).ThenBy(g => g.Id,StringComparer.Ordinal))
        {
            var members = banks[group.Id].Select(Bank).ToArray();
            if (members.Length > 0)
                children.Add(new(WrongFolderKind.Group,group.Id,group.Title,
                    members.SelectMany(b => b.Questions).ToArray(),members));
        }
        children.AddRange(banks[null].Select(Bank));
        foreach (var legacy in sources.Where(g => g.Key.Length != 0 && !live.Contains(g.Key)).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var title = legacy.Select(x => x.Source?.Title).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
            children.Add(new(WrongFolderKind.LostBank,legacy.Key,title ?? legacy.Key,legacy.ToArray(),[]));
        }
        if (sources.Contains("")) children.Add(new(WrongFolderKind.Unknown,"","",sources[""].ToArray(),[]));
        return new(WrongFolderKind.All,"","",rows,children);
    }

    private static WrongFolder BuildBankFolder(BankDocument bank, WrongQuestion[] rows)
    {
        var current = bank.Questions.ToDictionary(x=>x.Id,StringComparer.Ordinal);
        var chapters = bank.Chapters.ToDictionary(c=>c.Id,StringComparer.Ordinal);
        var contents = new Dictionary<string,List<WrongQuestion>>(StringComparer.Ordinal);
        var direct = new List<WrongQuestion>();
        var missing = new List<WrongQuestion>();
        foreach (var row in rows)
        {
            // A moved question follows its live location. Deleted questions retain the saved chapter ID.
            var id = current.TryGetValue(row.Key.QuestionId,out var question)
                ? question.ChapterId : row.Attempts[0].Snapshot.ChapterId;
            if (id == null) { direct.Add(row); continue; }
            if (!chapters.ContainsKey(id)) { missing.Add(row); continue; }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (id != null && chapters.TryGetValue(id,out var ancestor) && seen.Add(id))
            {
                if (!contents.TryGetValue(id,out var list)) contents[id] = list = [];
                list.Add(row);
                id = ancestor.ParentId;
            }
        }
        var byParent = chapters.Values.Where(c => contents.ContainsKey(c.Id))
            .OrderBy(c=>c.Order).ThenBy(c=>c.Id,StringComparer.Ordinal).ToLookup(c=>c.ParentId);
        // Assemble bottom-up so deep chapter hierarchies do not require recursive calls.
        var pending = new Queue<ChapterDto>(byParent[null]);
        var order = new Stack<ChapterDto>();
        while (pending.TryDequeue(out var chapter))
        {
            order.Push(chapter);
            foreach (var child in byParent[chapter.Id]) pending.Enqueue(child);
        }
        var nodes = new Dictionary<string,WrongFolder>();
        foreach (var c in order)
            nodes[c.Id] = new(WrongFolderKind.Chapter,c.Id,c.Title,contents[c.Id],
                byParent[c.Id].Select(child=>nodes[child.Id]).ToArray());
        var folders = byParent[null].Select(c=>nodes[c.Id]).ToList();
        if (direct.Count > 0) folders.Add(new(WrongFolderKind.Direct,bank.Bank.Id,"",direct,[]));
        if (missing.Count > 0) folders.Add(new(WrongFolderKind.LostChapter,bank.Bank.Id,"",missing,[]));
        return new(WrongFolderKind.Bank,bank.Bank.Id,bank.Bank.Title,rows,folders);
    }
}
