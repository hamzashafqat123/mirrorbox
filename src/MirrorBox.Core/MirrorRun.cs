using System.Collections.Concurrent;

namespace MirrorBox.Core;

public sealed record MirrorOptions
{
    public bool DryRun { get; init; }

    /// <summary>Compare by reading both sides, without trust in stored checksums and times.</summary>
    public bool Full { get; init; }

    public bool AllowEmptySource { get; init; }

    public int MaxDelete { get; init; } = 100;

    public int Parallel { get; init; } = 8;
}

public enum Outcome
{
    /// <summary>The target is an exact mirror of the source as it was read.</summary>
    Done,

    /// <summary>Only a plan was made.</summary>
    Planned,

    /// <summary>Something went wrong. If that was before the deletions, nothing was deleted.</summary>
    Failed,

    /// <summary>A safety rule stopped the run before it changed anything.</summary>
    Refused,

    Interrupted,
}

public sealed record MirrorResult(
    Outcome Outcome,
    Plan? Plan,
    IReadOnlyList<string> Copied,
    IReadOnlyList<string> Deleted,
    IReadOnlyList<Problem> Failures,
    IReadOnlyList<Note> Notes,
    int LeftoversRemoved,
    string? Refusal);

/// <summary>
/// One run. The order of the steps is the safety of the tool: list completely, compare, copy, check the target,
/// ask the source once more about everything that is to be deleted, and only then delete. A failure in any step ends the run
/// before the next one.
/// </summary>
public sealed class MirrorRun(IStore source, IStore target, MirrorOptions options, RunProgress progress, Action<Plan, Listing, Listing>? onPlan = null)
{
    private const int TriesForChangingFiles = 3;

    private readonly ConcurrentQueue<Problem> _failures = new();
    private readonly ConcurrentQueue<string> _copied = new();
    private readonly ConcurrentQueue<string> _deleted = new();
    private readonly List<Note> _notes = [];
    private Plan? _plan;
    private int _leftovers;

    public async Task<MirrorResult> RunAsync(CancellationToken stop)
    {
        string? refusal = null;
        Outcome outcome;
        try
        {
            outcome = await StepsAsync(stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            outcome = Outcome.Interrupted;
        }
        catch (RefusedException e)
        {
            outcome = Outcome.Refused;
            refusal = e.Message;
        }
        catch (Exception e)
        {
            _failures.Enqueue(new Problem("", e.Message));
            outcome = Outcome.Failed;
        }

        return new MirrorResult(outcome, _plan, Sorted(_copied), Sorted(_deleted), _failures.ToList(), _notes, _leftovers, refusal);
    }

    private async Task<Outcome> StepsAsync(CancellationToken stop)
    {
        progress.Begin("listing", 0);
        var from = await source.ListAsync(stop);
        var files = from.Items.Values.Where(item => item.Kind == ItemKind.File && !IsFolderMark(item)).ToList();
        _notes.AddRange(from.Notes);
        _notes.AddRange(from.Items.Values.Where(item => item.Kind == ItemKind.Link).Select(link => new Note(link.Key, "A link. Links are not followed and not copied.")));
        if (files.Count == 0 && !options.AllowEmptySource)
        {
            throw new RefusedException($"The source is {(from.RootMissing ? "missing" : "empty")}: {source.Description}. An exact mirror of it would delete everything at the target. "
                + "If that is what you want, add --allow-empty-source.");
        }

        var before = await target.ListAsync(stop);
        _notes.AddRange(before.Notes);
        var plan = await PlanAsync(files, before, stop);
        _plan = plan;
        onPlan?.Invoke(plan, from, before);
        foreach (var problem in plan.Problems)
        {
            _failures.Enqueue(problem);
        }

        if (plan.Deletes.Count > options.MaxDelete)
        {
            throw new RefusedException($"This would delete {plan.Deletes.Count} items at the target, and the limit is {options.MaxDelete}. Nothing was changed. "
                + $"If the plan is right, add --max-delete {plan.Deletes.Count}.");
        }

        if (options.DryRun)
        {
            return _failures.IsEmpty ? Outcome.Planned : Outcome.Failed;
        }

        _leftovers = await target.RemoveLeftoversAsync(stop);
        var written = new ConcurrentDictionary<string, Written>(before.Names);
        var waiting = new ConcurrentDictionary<string, IStagedItem>();
        try
        {
            await CopyAsync(plan, written, waiting, stop);
            if (!_failures.IsEmpty)
            {
                return Outcome.Failed;
            }

            if (plan.Copies.Count + plan.Deletes.Count > 0)
            {
                await CheckTargetAsync(plan, before, written, stop);
            }

            await DeleteAsync(plan, stop);
            if (!_failures.IsEmpty)
            {
                return Outcome.Failed;
            }

            foreach (var (key, item) in waiting)
            {
                await item.CommitAsync(stop);
                _copied.Enqueue(key);
            }

            foreach (var key in plan.Respell)
            {
                await target.FixCaseAsync(key, stop);
            }

            return Outcome.Done;
        }
        finally
        {
            foreach (var item in waiting.Values)
            {
                await item.DisposeAsync();
            }
        }
    }

    private async Task<Plan> PlanAsync(List<Item> files, Listing before, CancellationToken stop)
    {
        var pairing = Planner.PairUp(files, before.Items, before.Names, target.HasFolders, target.ReasonToRefuse);
        var same = new ConcurrentDictionary<Pair, bool>();
        var problems = new ConcurrentQueue<Problem>();
        progress.Begin("comparing", pairing.Both.Count);
        await ForEachAsync(pairing.Both, pair => pair.Source.Key, problems, async pair =>
        {
            same[pair] = await Comparer.SameAsync(source, target, pair, options.Full, stop);
        }, stop);

        // What could not be compared is neither the same nor to be copied. It is a problem, and problems prevent deletions.
        var unknown = problems.Select(problem => problem.Key).ToHashSet(StringComparer.Ordinal);
        var known = pairing with { Both = pairing.Both.Where(pair => !unknown.Contains(pair.Source.Key)).ToList() };
        return Planner.Build(known, pair => same[pair], before.Names, target.HasFolders, problems);
    }

    private Task CopyAsync(Plan plan, ConcurrentDictionary<string, Written> written, ConcurrentDictionary<string, IStagedItem> waiting, CancellationToken stop)
    {
        progress.Begin("copying", plan.Copies.Count);
        return ForEachAsync(plan.Copies, copy => copy.Source.Key, _failures, async copy =>
        {
            var staged = await CopyOneAsync(copy, stop);
            if (copy.Blocked)
            {
                waiting[copy.Source.Key] = staged;
                return;
            }

            await staged.DisposeAsync();
            written[copy.Source.Key] = staged.Written;
            _copied.Enqueue(copy.Source.Key);
        }, stop);
    }

    private async Task<IStagedItem> CopyOneAsync(Copy copy, CancellationToken stop)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var content = await source.OpenAsync(copy.Source, stop);
                return await target.StageAsync(copy.Source.Key, content, commit: !copy.Blocked, stop);
            }
            catch (SourceChangedException e) when (attempt < TriesForChangingFiles)
            {
                progress.Log($"{copy.Source.Key}: {e.Message} Reading it again.");
            }
        }
    }

    /// <summary>
    /// Lists the target again and compares it with what must be there now. This finds writes that were lost although the store
    /// said yes, and anybody else who writes to the same place. Deleting would not be safe in either case.
    /// </summary>
    private async Task CheckTargetAsync(Plan plan, Listing before, ConcurrentDictionary<string, Written> written, CancellationToken stop)
    {
        progress.Begin("checking the target", 0);
        var after = await target.ListAsync(stop);
        var unexplained = new Dictionary<string, Item>(after.Items, before.Names);
        foreach (var (key, expected) in written)
        {
            unexplained.Remove(key, out var found);
            Require(found is { Kind: ItemKind.File } && found.Size == expected.Size && SameTime(found.ModifiedUtc, expected.ModifiedUtc)
                && (found.ETag == expected.ETag || (await target.GetFactsAsync(found, stop)).Sha256 == expected.Sha256), key, "is not at the target as it was written");
        }

        foreach (var item in plan.Same.Select(pair => pair.Target).Concat(plan.Deletes))
        {
            unexplained.Remove(item.Key, out var found);
            Require(found == item, item.Key, "changed at the target during this run");
        }

        foreach (var key in unexplained.Keys)
        {
            Require(false, key, "appeared at the target during this run");
        }

        static bool SameTime(DateTime? found, DateTime? expected) => found is null || expected is null || found == expected;

        static void Require(bool condition, string key, string what)
        {
            if (!condition)
            {
                throw new StoreException($"{key} {what}. Does something else write there? Nothing was deleted.");
            }
        }
    }

    private async Task DeleteAsync(Plan plan, CancellationToken stop)
    {
        // A listing can be wrong without an error. So the source is asked about every single key before the first one is deleted.
        progress.Begin("asking the source again", plan.Deletes.Count);
        var copied = plan.Copies.Select(copy => copy.Source.Key).ToHashSet(StringComparer.Ordinal);
        await ForEachAsync(plan.Deletes.Where(item => !copied.Contains(item.Key)).ToList(), item => item.Key, _failures, async item =>
        {
            if (await source.ExistsAsync(item.Key, stop))
            {
                throw new StoreException("The listing of the source did not have it, but it exists. Nothing was deleted.");
            }
        }, stop);
        if (!_failures.IsEmpty)
        {
            return;
        }

        progress.Begin("deleting", plan.Deletes.Count);
        await ForEachAsync(plan.Deletes, item => item.Key, _failures, async item =>
        {
            await target.DeleteAsync(item, stop);
            _deleted.Enqueue(item.Key);
        }, stop);
    }

    /// <summary>Does the work for all items with bounded parallelism. One failure does not keep the others from being done.</summary>
    private Task ForEachAsync<T>(IReadOnlyList<T> items, Func<T, string> key, ConcurrentQueue<Problem> failures, Func<T, Task> work, CancellationToken stop) =>
        Parallel.ForEachAsync(items, new ParallelOptions { MaxDegreeOfParallelism = options.Parallel, CancellationToken = stop }, async (item, _) =>
        {
            try
            {
                await work(item);
            }
            catch (Exception e) when (!(e is OperationCanceledException && stop.IsCancellationRequested))
            {
                failures.Enqueue(new Problem(key(item), e.Message));
            }

            progress.ItemDone();
        });

    /// <summary>Consoles of object stores create empty objects like "photos/". A folder shows itself, so they are not copied to one.</summary>
    private bool IsFolderMark(Item item) => target.HasFolders && item.Size == 0 && item.Key.EndsWith('/');

    private static List<string> Sorted(IEnumerable<string> keys) => keys.Order(StringComparer.Ordinal).ToList();
}
