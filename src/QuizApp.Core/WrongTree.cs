using QuizApp.Contracts;

namespace QuizApp.Core;

internal sealed partial class Services
{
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
        foreach (var legacy in sources.Where(g => g.Key.Length != 0 && !live.Contains(g.Key)))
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
