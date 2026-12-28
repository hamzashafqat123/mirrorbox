# Breaks one rule at a time, in a temporary copy of the source, and checks that the tests notice.
# Usage: powershell -ExecutionPolicy Bypass -File scripts\mutation-check.ps1 [-From 1] [-To 5]
param([int]$From = 1, [int]$To = 999)

$ErrorActionPreference = 'Stop'
$env:MSBUILDDISABLENODEREUSE = '1'
$root = Split-Path -Parent $PSScriptRoot
$work = Join-Path ([IO.Path]::GetTempPath()) "mirrorbox-mutants-$PID"
$core = 'src\MirrorBox.Core'

# Unit and Process are filters: which tests should notice. Without them, that project is not run.
$mutants = @(
    @{ Name = 'Deletions happen although a copy failed'; File = "$core\MirrorRun.cs"; Unit = 'FolderTests'
       Edits = @(, @("if (!_failures.IsEmpty)`n            {`n                return Outcome.Failed;`n            }`n`n            if (plan.Copies", 'if (plan.Copies')) }
    @{ Name = 'The source is not asked again before a deletion'; File = "$core\MirrorRun.cs"; Unit = 'A_listing_that_forgot|One_refusal'
       Edits = @(, @('await source.ExistsAsync(item.Key, stop)', 'await Task.FromResult(false)')) }
    @{ Name = 'The target is not checked before the deletions'; File = "$core\MirrorRun.cs"; Unit = 'Another_writer|One_refusal'
       Edits = @(, @('await CheckTargetAsync(plan, before, written, stop);', '')) }
    @{ Name = 'A listing without a next page counts as complete'; File = "$core\S3\S3Store.cs"; Unit = 'A_listing_with_a_hole'
       Edits = @(, @('throw Broken("there are more pages, but no way to the next one");', 'return new Listing(items, StringComparer.Ordinal, notes, RootMissing: false);')) }
    @{ Name = 'The number of entries in a page is not checked'; File = "$core\S3\S3Store.cs"; Unit = 'A_listing_with_a_hole'
       Edits = @(, @('page.Number("KeyCount") != entries.Count', 'page.Number("KeyCount") < 0')) }
    @{ Name = 'Only the first page of a listing is read'; File = "$core\S3\S3Store.cs"; Unit = 'RandomTreeTests'
       Edits = @(, @('case "false":', 'case "false" or "true" when items.Count > 0:')) }
    @{ Name = 'No limit on deletions'; File = "$core\MirrorRun.cs"; Unit = 'Too_many_deletions'; Process = 'Exit_codes'
       Edits = @(, @('plan.Deletes.Count > options.MaxDelete', 'plan.Deletes.Count < 0')) }
    @{ Name = 'An empty source is accepted'; File = "$core\MirrorRun.cs"; Unit = 'An_empty_or_missing_source'; Process = 'Exit_codes'
       Edits = @(, @('files.Count == 0 && !options.AllowEmptySource', 'files.Count < 0')) }
    @{ Name = 'Every ETag is taken for an MD5'; File = "$core\Comparer.cs"; Unit = 'An_etag_that_is_no_md5'
       Edits = @(, @("if (hashes?.Md5 == stored.ETag)`n            {`n                return true;`n            }", 'return hashes?.Md5 == stored.ETag;')) }
    @{ Name = 'Without any proof two files count as equal'; File = "$core\Comparer.cs"; Unit = 'Without_a_checksum'
       Edits = @(, @('facts.ModifiedUtc is { } time && time == file.ModifiedUtc', '(facts.ModifiedUtc ?? file.ModifiedUtc) == file.ModifiedUtc')) }
    @{ Name = 'The checksum of a download is not checked'; File = "$core\S3\S3Content.cs"; Unit = 'The_full_check'
       Edits = @(, @('expected is not null && found != expected', 'found.Length == 0')) }
    @{ Name = 'Two versions of an object can be joined'; File = "$core\S3\S3Content.cs"; Unit = 'A_download_goes_on'
       Edits = @(@('if (_answer.ETag != _etag)', 'if (_answer.ETag is null)'), @(', ("if-match", $"\"{_etag}\"")', ''), @('_facts.Sha256 is not null ? (read.Sha256, _facts.Sha256) : (read.Md5, _facts.Md5)', '(read.Sha256, _facts.Sha256)')) }
    @{ Name = 'Files are written under their final name'; File = "$core\Local\LocalStore.cs"; Process = 'Killed_at_any_step'
       Edits = @(@('Names.NewTemporary());', "key[(key.LastIndexOf('/') + 1)..]);"), @('FileMode.CreateNew', 'FileMode.Create'),
                 @('File.Move(temporary, path, overwrite: true);', ''), @('File.Delete(temporary);', '')) }
    @{ Name = 'A change between hashing and sending is not noticed'; File = "$core\S3\S3Client.cs"; Unit = 'A_file_that_changes'
       Edits = @(, @('Transfer.Hex(hash) != body.Sha256', 'body.Sha256.Length == 0')) }
    @{ Name = 'The size and time of a file are not checked again'; File = "$core\Local\LocalContent.cs"; Unit = 'A_file_that_never_stops'
       Edits = @(, @('RandomAccess.GetLength(_file) != Length || File.GetLastWriteTimeUtc(_file) != _modified', 'Length < 0')) }
    @{ Name = 'Leftovers of a dead run stay'; File = "$core\MirrorRun.cs"; Unit = 'What_a_dead_run|Only_the_prefix'; Process = 'KillTests'
       Edits = @(, @('_leftovers = await target.RemoveLeftoversAsync(stop);', '_leftovers = await Task.FromResult(0);')) }
    @{ Name = 'A second upload after a lost answer stays'; File = "$core\S3\S3Store.cs"; Unit = 'A_lost_answer'
       Edits = @(, @('if (mayHaveTwin)', 'if (mayHaveTwin && parts.Count == 0)')) }
    @{ Name = 'A lost answer to "complete" is a failure'; File = "$core\S3\S3Store.cs"; Unit = 'A_lost_answer'
       Edits = @(, @('when (e.Code == "NoSuchUpload")', 'when (e.Code == "Never")')) }
    @{ Name = 'An upload that is gone counts as completed'; File = "$core\S3\S3Store.cs"; Unit = 'An_upload_that_disappears'
       Edits = @(, @('if (S3Metadata.Read(found).Sha256 != whole || found.Length != length)', 'if (whole.Length + length == 0)')) }
    @{ Name = 'Ctrl+C leaves an unfinished upload'; File = "$core\S3\S3Store.cs"; Unit = 'Cancelling_at_any_request'
       Edits = @(, @('await AbortQuietlyAsync(key, upload);', 'await Task.CompletedTask;')) }
    @{ Name = 'An error after the status 200 is not seen'; File = "$core\S3\S3Client.cs"; Unit = 'One_passing_fault'
       Edits = @(, @('response.IsSuccessStatusCode && !isError', 'response.IsSuccessStatusCode')) }
    @{ Name = 'Object names are cleaned up like paths'; File = "$core\S3\S3Client.cs"; Unit = 'Deleting_a_strange_key'
       Edits = @(, @('DangerousDisablePathAndQueryCanonicalization = true', 'DangerousDisablePathAndQueryCanonicalization = false')) }
    @{ Name = 'The prefix does not end with a slash'; File = "$core\S3\S3Store.cs"; Unit = 'Only_the_prefix'
       Edits = @(, @('? name + "/" : "";', '? name : "";')) }
    @{ Name = 'Keys may contain ".."'; File = "$core\Names.cs"; Unit = 'Hostile_keys|Keys_that_are_no_safe'
       Edits = @(, @('"." or ".." =>', '"." =>')) }
    @{ Name = 'Links in the target are followed'; File = "$core\Local\LocalStore.cs"; Unit = 'Links_in_the_target'
       Edits = @(, @('if (IsLink(next) || !next.Exists)', 'if (!next.Exists)')) }
    @{ Name = 'Case always counts'; File = "$core\Planner.cs"; Unit = 'A_name_that_differs_only_in_case'
       Edits = @(, @('new Dictionary<string, Item>(target, names)', 'new Dictionary<string, Item>(target, StringComparer.Ordinal)')) }
    @{ Name = 'Names that collide are not noticed'; File = "$core\Planner.cs"; Unit = 'Names_that_a_target_without_case'
       Edits = @(, @('hasFolders ? FindContested(wanted, names) : []', 'hasFolders ? FindContested([], names) : []')) }
    @{ Name = 'Files do not wait until their place is free'; File = "$core\Planner.cs"; Unit = 'A_file_becomes_a_folder|Files_whose_place'
       Edits = @(, @('bool Blocked(string key) => hasFolders &&', 'bool Blocked(string key) => key.Length == 0 &&')) }
    @{ Name = 'Every error is tried again'; File = "$core\S3\RetryPolicy.cs"; Unit = 'Only_errors_that_can|Errors_that_do_not'
       Edits = @(, @('S3Exception e => e.Code', 'S3Exception e => e.Status > 0 || e.Code')) }
    @{ Name = 'Retry-After is ignored'; File = "$core\S3\RetryPolicy.cs"; Unit = 'Retry_after|Pauses_grow'
       Edits = @(, @(' + (retryAfter ?? TimeSpan.Zero)', '')) }
    @{ Name = 'Requests at once have no limit'; File = "$core\S3\S3Client.cs"; Unit = 'Parts_are_sent'
       Edits = @(, @('new SemaphoreSlim(parallel)', 'new SemaphoreSlim(1000 + parallel)')) }
    @{ Name = 'Each transfer has a bandwidth limit of its own'; File = "$core\Throttle.cs"; Unit = 'The_bandwidth_limit'
       Edits = @(, @('_free > now ? _free : now', 'now')) }
)

function Invoke-Tests([string]$project, [string]$filter) {
    $output = dotnet test (Join-Path $work "tests\$project") -c Release --no-build --nologo --filter $filter --logger 'console;verbosity=normal'
    if (-not ($output | Select-String -Quiet '^\s*(Total tests|Passed!|Failed!)')) { throw "No test ran in $project with the filter $filter." }
    $output | Select-String '^\s+Failed ([\w.]+)' | ForEach-Object { ($_.Matches[0].Groups[1].Value -split '\.')[-1] } | Sort-Object -Unique
}

$missed = 0
New-Item -ItemType Directory -Force $work | Out-Null
try {
    Copy-Item (Join-Path $root 'Directory.Build.props'), (Join-Path $root '.editorconfig') $work
    foreach ($folder in 'src', 'tests') {
        robocopy (Join-Path $root $folder) (Join-Path $work $folder) /E /XD bin obj /NFL /NDL /NJH /NJS /NP | Out-Null
    }

    foreach ($mutant in $mutants | Select-Object -First $To | Select-Object -Skip ($From - 1)) {
        $path = Join-Path $work $mutant.File
        $original = [IO.File]::ReadAllText($path)
        $source = $original.Replace("`r`n", "`n")
        foreach ($edit in $mutant.Edits) {
            if (([regex]::Matches($source, [regex]::Escape($edit[0]))).Count -ne 1) {
                throw "Mutant '$($mutant.Name)' no longer matches exactly one place in $($mutant.File)."
            }

            $source = $source.Replace($edit[0], $edit[1])
        }

        [IO.File]::WriteAllText($path, $source)
        $mutant.Name
        foreach ($kind in 'Unit', 'Process') {
            if (-not $mutant[$kind]) { continue }
            $project = if ($kind -eq 'Unit') { 'MirrorBox.Tests' } else { 'MirrorBox.ProcessTests' }
            $build = dotnet build (Join-Path $work "tests\$project") -c Release -m:1 --nologo -v q -p:TreatWarningsAsErrors=false -p:EnforceCodeStyleInBuild=false -p:UseSharedCompilation=false
            if ($LASTEXITCODE -ne 0) { $build | Select-Object -Last 5; throw "Mutant '$($mutant.Name)' does not compile." }
            $failed = @(Invoke-Tests $project $mutant[$kind])
            if ($failed.Count -eq 0) { "    NOT CAUGHT by $project"; $missed++ }
            $failed | ForEach-Object { "    $($kind): $_" }
        }

        [IO.File]::WriteAllText($path, $original)
    }
}
finally {
    Remove-Item -Recurse -Force $work
}

"$([Math]::Min($To, $mutants.Count) - $From + 1) mutants, $missed misses"
exit $missed
