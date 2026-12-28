namespace MirrorBox.Core;

/// <summary>The same name on both sides.</summary>
public sealed record Pair(Item Source, Item Target);

public sealed record Problem(string Key, string Reason);

/// <summary>The names of both sides put next to each other. Contents have not been looked at.</summary>
public sealed record Pairing(IReadOnlyList<Item> New, IReadOnlyList<Pair> Both, IReadOnlyList<Item> Extra, IReadOnlyList<Problem> Problems);

/// <param name="Blocked">Something that will be deleted has the place of this file. It is written completely, and gets its name after that.</param>
public sealed record Copy(Item Source, Item? Replaces, bool Blocked);

/// <summary>Everything a run is going to do, before it does anything.</summary>
/// <param name="Respell">Keys that exist at the target with other upper and lower case letters.</param>
public sealed record Plan(
    IReadOnlyList<Copy> Copies,
    IReadOnlyList<Item> Deletes,
    IReadOnlyList<string> Respell,
    IReadOnlyList<Pair> Same,
    IReadOnlyList<Problem> Problems);

/// <summary>The rules that decide what is copied and what is deleted. Only names and sizes: no files, no network.</summary>
public static class Planner
{
    public static Pairing PairUp(
        IEnumerable<Item> source,
        IReadOnlyDictionary<string, Item> target,
        StringComparer names,
        bool hasFolders,
        Func<string, string?> refuse)
    {
        var wanted = source.ToList();
        var contested = hasFolders ? FindContested(wanted, names) : [];
        var existing = new Dictionary<string, Item>(target, names);
        List<Item> created = [];
        List<Pair> both = [];
        List<Problem> problems = [];
        foreach (var item in wanted)
        {
            existing.Remove(item.Key, out var other);
            var reason = refuse(item.Key) ?? (contested.Count > 0 && WithParents(item.Key).Any(contested.Contains)
                ? "Another name differs only in upper and lower case, or is a file and a folder at once. The target cannot hold both."
                : null);
            if (reason is not null)
            {
                problems.Add(new Problem(item.Key, reason));
            }
            else if (other is null)
            {
                created.Add(item);
            }
            else
            {
                both.Add(new Pair(item, other));
            }
        }

        return new Pairing(created, both, existing.Values.ToList(), problems);
    }

    public static Plan Build(Pairing pairing, Func<Pair, bool> isSame, StringComparer names, bool hasFolders, IEnumerable<Problem> moreProblems)
    {
        var same = pairing.Both.Where(isSame).ToList();
        var changed = pairing.Both.Except(same).ToList();

        // A link at the target is removed, not written through. The file then takes its place.
        var deletes = pairing.Extra.Concat(changed.Where(pair => pair.Target.Kind == ItemKind.Link).Select(pair => pair.Target)).ToList();
        var leaving = deletes.Select(item => item.Key).ToHashSet(names);
        var leavingFolders = deletes.SelectMany(item => Parents(item.Key)).ToHashSet(names);
        bool Blocked(string key) => hasFolders && (leavingFolders.Contains(key) || WithParents(key).Any(leaving.Contains));

        var copies = pairing.New.Select(item => new Copy(item, null, Blocked(item.Key)))
            .Concat(changed.Select(pair => new Copy(pair.Source, pair.Target, Blocked(pair.Source.Key))))
            .OrderBy(copy => copy.Source.Key, StringComparer.Ordinal);
        return new Plan(
            copies.ToList(),
            deletes.OrderBy(item => item.Key, StringComparer.Ordinal).ToList(),
            FindRespelled(pairing, names).Order(StringComparer.Ordinal).ToList(),
            same,
            pairing.Problems.Concat(moreProblems).ToList());
    }

    public static IEnumerable<string> Parents(string key)
    {
        for (var slash = key.IndexOf('/'); slash >= 0; slash = key.IndexOf('/', slash + 1))
        {
            yield return key[..slash];
        }
    }

    private static IEnumerable<string> WithParents(string key) => Parents(key).Append(key);

    private static HashSet<string> FindContested(List<Item> items, StringComparer names)
    {
        var spelling = new Dictionary<string, string>(names);
        var files = items.Select(item => item.Key).ToHashSet(names);
        var contested = new HashSet<string>(names);
        foreach (var item in items)
        {
            foreach (var path in WithParents(item.Key))
            {
                var isFolder = path.Length < item.Key.Length;
                if (!spelling.TryAdd(path, path) && spelling[path] != path || isFolder && files.Contains(path))
                {
                    contested.Add(path);
                }
            }
        }

        return contested;
    }

    private static IEnumerable<string> FindRespelled(Pairing pairing, StringComparer names)
    {
        var folders = new Dictionary<string, string>(names);
        foreach (var folder in pairing.Both.Select(pair => pair.Target).Concat(pairing.Extra).SelectMany(item => Parents(item.Key)))
        {
            folders.TryAdd(folder, folder);
        }

        return pairing.Both.Where(pair => pair.Source.Key != pair.Target.Key).Select(pair => pair.Source.Key)
            .Concat(pairing.New.Select(item => item.Key).Where(key => Parents(key).Any(folder => folders.TryGetValue(folder, out var old) && old != folder)))
            .Distinct();
    }
}
