using System.Globalization;
using System.Text;
using System.Text.Json;
using MirrorBox.Core;

namespace MirrorBox.Cli;

/// <summary>Everything the user sees. The plan and the result go to the standard output, progress and warnings to the error output.</summary>
internal sealed class Display(TextWriter output, TextWriter error, CommandLine line, bool colours, bool animate)
{
    private const int MostLines = 12;
    private readonly object _lock = new();
    private bool _statusShown;

    public void Header(IStore source, IStore target)
    {
        if (!line.Json)
        {
            output.WriteLine($"{Bold("MirrorBox")}{(line.Run.DryRun ? Yellow("  dry run") : "")}");
            output.WriteLine($"  from  {Clean(source.Description)}");
            output.WriteLine($"  to    {Clean(target.Description)}");
            output.WriteLine();
        }
    }

    public void ShowPlan(Plan plan, Listing source, Listing target)
    {
        if (line.Json)
        {
            return;
        }

        ClearStatus();
        var bytes = plan.Copies.Sum(copy => copy.Source.Size);
        output.WriteLine($"{Bold("Plan")}  {plan.Copies.Count} to copy ({Size(bytes)}), {plan.Deletes.Count} to delete, {plan.Same.Count} unchanged");
        var width = Math.Clamp(plan.Copies.Select(copy => copy.Source.Key).Concat(plan.Deletes.Select(item => item.Key)).Select(key => key.Length).DefaultIfEmpty().Max(), 44, 70);
        string Row(string key, long size) => $"  {Clean(key).PadRight(width)} {Size(size),9}";
        Lines(plan.Copies.Where(copy => copy.Replaces is null).ToList(), copy => Green("+ new    ") + Row(copy.Source.Key, copy.Source.Size));
        Lines(plan.Copies.Where(copy => copy.Replaces is not null).ToList(), copy => Yellow("~ changed") + Row(copy.Source.Key, copy.Source.Size));
        Lines(plan.Deletes, item => Red("- delete ") + (item.Kind == ItemKind.Link ? "  " + Clean(item.Key) + " (a link)" : Row(item.Key, item.Size)));
        Lines(plan.Respell, key => Yellow("~ respell") + "  " + Clean(key));
        var notes = source.Notes.Concat(source.Items.Values.Where(item => item.Kind == ItemKind.Link).Select(item => new Note(item.Key, "A link. It is not followed and not copied."))).ToList();
        Lines(notes, note => Dim("  skipped") + $"  {Clean(note.Key)}  {Dim(note.Text)}");
        output.WriteLine();
        output.Flush();
    }

    public void ShowResult(MirrorResult result, RunProgress progress, TimeSpan time)
    {
        ClearStatus();
        if (line.Json)
        {
            output.WriteLine(Json(result, progress, time));
            return;
        }

        var problems = result.Failures.Count == 1 ? "1 problem" : $"{result.Failures.Count} problems";
        var toDelete = result.Plan?.Deletes.Count ?? 0;
        output.WriteLine(result.Outcome switch
        {
            Outcome.Done => Green("Done.") + " The target is an exact mirror of the source as it was read.",
            Outcome.Planned => "Nothing was changed.",
            Outcome.Refused => Red("Refused.") + " " + Clean(result.Refusal!),
            Outcome.Interrupted => Red("Interrupted.") + $" {Deletions()} Run it again to finish.",
            _ => Red("Not finished.") + $" {problems}. {Deletions()}",
        });
        Lines(result.Failures, problem => Red("! problem") + $"  {(problem.Key.Length == 0 ? "" : Clean(problem.Key) + ": ")}{Clean(problem.Reason)}");
        if (result.Outcome is Outcome.Done or Outcome.Failed or Outcome.Interrupted)
        {
            var leftovers = result.LeftoversRemoved == 0 ? "" : $", {result.LeftoversRemoved} leftovers of an interrupted run removed";
            output.WriteLine(Dim($"  {result.Copied.Count} copied, {result.Deleted.Count} deleted, {result.Plan?.Same.Count ?? 0} unchanged, {progress.Retries} requests repeated{leftovers}, {time.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s"));
        }

        string Deletions() => result.Deleted.Count == 0 ? "Nothing was deleted at the target." : $"{result.Deleted.Count} of {toDelete} planned deletions were done.";
    }

    public void Log(string text)
    {
        if (line.Verbose)
        {
            ClearStatus();
            error.WriteLine(Dim(Clean(text)));
        }
    }

    public async Task AnimateAsync(RunProgress progress, CancellationToken stop)
    {
        while (animate && !stop.IsCancellationRequested)
        {
            lock (_lock)
            {
                var count = progress.Total == 0 ? "" : $"  {progress.Done}/{progress.Total}";
                var bytes = progress.Bytes == 0 ? "" : $"  {Size(progress.Bytes)}";
                error.Write($"\r\u001b[2K  {progress.Phase}{count}{bytes}");
                _statusShown = true;
            }

            await Task.Delay(100, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        ClearStatus();
    }

    public static string Size(long bytes)
    {
        double value = bytes;
        foreach (var unit in (string[])["B", "KB", "MB", "GB"])
        {
            if (value < 1000)
            {
                return value.ToString(unit == "B" || value >= 100 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + unit;
            }

            value /= 1024;
        }

        return value.ToString("0.0", CultureInfo.InvariantCulture) + " TB";
    }

    /// <summary>Names from a bucket can contain control characters, and those could do anything to a terminal.</summary>
    internal static string Clean(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            result.Append(char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? '\uFFFD' : c);
        }

        return result.ToString();
    }

    private string Json(MirrorResult result, RunProgress progress, TimeSpan time) => JsonSerializer.Serialize(new
    {
        outcome = result.Outcome.ToString().ToLowerInvariant(),
        exitCode = Program.ExitCode(result.Outcome),
        dryRun = line.Run.DryRun,
        plan = result.Plan is not { } plan ? null : new
        {
            @new = plan.Copies.Where(copy => copy.Replaces is null).Select(copy => new { key = copy.Source.Key, size = copy.Source.Size }),
            changed = plan.Copies.Where(copy => copy.Replaces is not null).Select(copy => new { key = copy.Source.Key, size = copy.Source.Size }),
            delete = plan.Deletes.Select(item => new { key = item.Key, size = item.Size }),
            respell = plan.Respell,
            unchanged = plan.Same.Count,
        },
        copied = result.Copied,
        deleted = result.Deleted,
        failures = result.Failures.Select(problem => new { key = problem.Key, reason = problem.Reason }),
        notes = result.Notes.Select(note => new { key = note.Key, text = note.Text }),
        refusal = result.Refusal,
        leftoversRemoved = result.LeftoversRemoved,
        requestsRepeated = progress.Retries,
        bytesSent = progress.Bytes,
        seconds = Math.Round(time.TotalSeconds, 3),
    }, new JsonSerializerOptions { WriteIndented = true });

    private void Lines<T>(IReadOnlyList<T> items, Func<T, string> text)
    {
        var shown = line.Verbose ? items.Count : Math.Min(items.Count, items.Count <= MostLines + 1 ? items.Count : MostLines);
        foreach (var item in items.Take(shown))
        {
            output.WriteLine("  " + text(item));
        }

        if (shown < items.Count)
        {
            output.WriteLine(Dim($"            and {items.Count - shown} more (--verbose shows all)"));
        }
    }

    private void ClearStatus()
    {
        lock (_lock)
        {
            if (_statusShown)
            {
                error.Write("\r\u001b[2K");
                error.Flush();
                _statusShown = false;
            }
        }
    }

    private string Paint(string text, string code) => colours ? $"\u001b[{code}m{text}\u001b[0m" : text;

    private string Bold(string text) => Paint(text, "1");

    private string Dim(string text) => Paint(text, "2");

    private string Red(string text) => Paint(text, "31");

    private string Green(string text) => Paint(text, "32");

    private string Yellow(string text) => Paint(text, "33");
}
