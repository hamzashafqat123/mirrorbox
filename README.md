# MirrorBox

A command line tool that makes a folder an exact copy of another folder, or of a part of an S3 bucket, and back. It never deletes anything after a failed copy. C# / .NET 8.

[![CI](https://github.com/hamzashafqat123/mirrorbox/actions/workflows/ci.yml/badge.svg)](https://github.com/hamzashafqat123/mirrorbox/actions/workflows/ci.yml) [![License: MIT](https://img.shields.io/badge/License-MIT-0e4f4a.svg)](LICENSE)

![Four runs in a terminal: a first copy, a run in which one upload is refused and nothing is deleted, a run that finishes the work, and an empty source that is refused](docs/run.svg)

This is a reference implementation for learning and discussion. It has not run in production; for that, use [rclone](https://rclone.org). See [Limits](#limits).

Author: Hamza Shafqat · https://hamza-shafqat.pages.dev

## What it does

- Mirrors one way: folder to bucket, bucket to folder, or folder to folder. Works with S3-compatible servers through a custom endpoint.
- Shows a plan first. Copies, checks the result, and deletes only then.
- Sends large files in parts, several at a time, and removes what interrupted uploads have left.
- Repeats requests that are worth it, with growing random pauses, and goes on with a broken download where it stopped.
- Limits deletions, bandwidth and the number of requests at once. Prints text for people or JSON for programs.

**The guarantee:** after a run that reports success, the target is an exact mirror of the source as it was read. If any listing, comparison or copy failed, nothing was deleted. An interrupted run leaves every object either old or new, and complete.

## Why it's interesting

- **A deletion needs proof.** That a key is missing in a listing is weak evidence. MirrorBox lists the target a second time, and asks the source about every single key, before it deletes the first one. This also catches servers that forget entries without any error.
- **The S3 client is written from Amazon's documentation,** with Signature Version 4, and without an SDK. Its signatures are tested with the examples that Amazon publishes.
- **Every fault at every request.** A small run is repeated with each kind of failure at request 1, 2, 3 and so on to the last: errors, cut connections, answers that are lost after the write has happened, listings that lie.
- **A file that changes while it is read is noticed twice:** by its size and time, and because the bytes that are sent must have the hash of the first reading.
- **A lost answer to "complete the upload" is not a failure.** MirrorBox asks the object itself whether it is the right one.

## Architecture

```mermaid
flowchart LR
    L[List both sides<br/>completely] --> C[Compare] --> P{Plan}
    P -- "--dry-run, empty source,<br/>too many deletions" --> X[Stop:<br/>nothing changed]
    P --> K[Copy everything]
    K -- "any failure" --> F[Stop:<br/>nothing deleted]
    K --> V[List the target again]
    V -- "not as written" --> F
    V --> A[Ask the source about<br/>every key to delete]
    A -- "one exists" --> F
    A --> D[Delete]
```

Folder and bucket are two implementations of one small interface. A folder gets each file under a temporary name first, flushed and then renamed. A bucket shows an object only when it is complete.

The order of the steps is in [`MirrorRun.cs`](src/MirrorBox.Core/MirrorRun.cs), and the rules are in [`Planner.cs`](src/MirrorBox.Core/Planner.cs), which knows nothing of files and networks. [docs/DESIGN.md](docs/DESIGN.md) has a sequence diagram, a list of failures and the exact cases in which [a change can be missed](docs/DESIGN.md#when-a-change-can-be-missed). The decisions: [deletions come last](docs/adr/0001-deletions-come-last-and-need-proof.md), [comparing](docs/adr/0002-compare-by-checksum.md), [abort instead of resume](docs/adr/0003-abort-instead-of-resume.md), [names](docs/adr/0004-names-are-refused-not-changed.md).

## How I know it works

| Guarantee | Test |
|---|---|
| Success means an exact mirror | `RandomTreeTests`: 270 random changes of a tree, in all three directions, each followed by two runs, a part of them with random faults. The target is compared with a dictionary, and so is the plan |
| Nothing is deleted after a failure | `FaultTests`: every fault at every request, and a server that is gone for good from request N on. `FolderTests`: a file that cannot be read, a listing that forgot something |
| Old or new, never half | `KillTests`: the real program is killed at every request of an upload and at every step of a download, and then started again. The test server also records every version of an object that was ever visible |
| A file is copied as one version | `A_file_that_changes_while_it_is_read`: overwritten between any two pieces that are read, also with an unchanged time |
| Other writers are noticed | `Another_writer_at_the_target_stops_the_deletions` |
| Hostile keys stay inside | `Hostile_keys_do_not_leave_the_target_folder`, `Links_in_the_target_are_removed_and_never_written_through` |
| Signatures are right | `SignatureTests`: the four examples from Amazon's documentation, for the client and for the test server, which have separate code for it |
| Keys do not leak | `Messages_do_not_contain_keys`, `Keys_never_appear_in_the_output` |

There are 148 tests: 134 in one process and 14 that start the real program. Three run only on Linux, one only on Windows, and one, against a real S3 server, only in CI.

All of them pass on Windows 11, and also on Ubuntu in WSL, except those that belong to the other system. On Windows I ran the fault, bucket and folder tests and the killed processes ten times in a row, the first round and a half with four busy loops beside them, and had no failure. No test waits for a fixed time and hopes: the test server and the program stop at a known request or step and say so.

**What is not verified on my machine.** I have no Docker and no cloud account here. All local tests use a small S3 server that I wrote myself, so they show that client and server agree with my reading of the documentation. (By hand I also read an object back from that server with curl, and its hash was right.) The `docker` job in CI runs the same client against [SeaweedFS](https://github.com/seaweedfs/seaweedfs), kills a container in the middle of an upload, and checks the objects with curl, which has its own code for signatures. Amazon S3 itself was never contacted.

**Breaking it on purpose.** `scripts/mutation-check.ps1` copies the source to a temporary folder, breaks one rule at a time and runs the tests that should notice.

In the first complete run one of 31 changes was not noticed: a listing that breaks off after the first page was accepted as complete. The other safety checks prevented a wrong deletion, but new files would have been missing without a word. I wrote `A_listing_with_a_hole_is_not_believed` for it and added one more change of the same kind. All 32 are caught now.

<details>
<summary>All 32 changes and the tests that caught them</summary>

| Broken on purpose | Caught by |
|---|---|
| Deletions happen although a copy failed | `A_file_that_never_stops_changing_is_an_error` and 1 more |
| The source is not asked again before a deletion | `A_listing_that_forgot_something_does_not_lead_to_its_deletion` and 1 more |
| The target is not checked before the deletions | `Another_writer_at_the_target_stops_the_deletions` and 1 more |
| A listing without a next page counts as complete | `A_listing_with_a_hole_is_not_believed` |
| The number of entries in a page is not checked | `A_listing_with_a_hole_is_not_believed` |
| Only the first page of a listing is read | `Bucket_to_folder` and 1 more |
| No limit on deletions | `Too_many_deletions_are_refused_before_anything_is_copied` and 1 more |
| An empty source is accepted | `An_empty_or_missing_source_is_refused_unless_forced` and 1 more |
| Every ETag is taken for an MD5 | `An_etag_that_is_no_md5_is_not_taken_for_one` |
| Without any proof two files count as equal | `Without_a_checksum_the_time_in_the_metadata_decides_and_without_a_time_the_file_is_copied` |
| The checksum of a download is not checked | `The_full_check_finds_and_repairs_damage_that_the_metadata_hides` |
| Two versions of an object can be joined | `A_download_goes_on_where_it_broke_and_notices_a_new_version` |
| Files are written under their final name | `Killed_at_any_step_of_a_download` |
| A change between hashing and sending is not noticed | `A_file_that_changes_while_it_is_read_is_read_again` |
| The size and time of a file are not checked again | `A_file_that_never_stops_changing_is_an_error` |
| Leftovers of a dead run stay | `Only_the_prefix_is_touched` and 3 more |
| A second upload after a lost answer stays | `A_lost_answer_to_create_or_complete_leaves_no_second_upload` |
| A lost answer to "complete" is a failure | `A_lost_answer_to_create_or_complete_leaves_no_second_upload` |
| An upload that is gone counts as completed | `An_upload_that_disappears_is_not_taken_for_a_success` |
| Ctrl+C leaves an unfinished upload | `Cancelling_at_any_request_does_no_harm_and_leaves_no_upload` |
| An error after the status 200 is not seen | `One_passing_fault_at_any_request_changes_nothing` |
| Object names are cleaned up like paths | `Deleting_a_strange_key_does_not_hit_another_one` |
| The prefix does not end with a slash | `Only_the_prefix_is_touched` |
| Keys may contain ".." | `Keys_that_are_no_safe_names_are_refused` |
| Links in the target are followed | `Links_in_the_target_are_removed_and_never_written_through` |
| Case always counts | `A_name_that_differs_only_in_case_is_not_deleted_where_case_does_not_count` |
| Names that collide are not noticed | `Names_that_a_target_without_case_cannot_hold_together_are_problems` |
| Files do not wait until their place is free | `A_file_becomes_a_folder_and_a_folder_becomes_a_file` and 1 more |
| Every error is tried again | `Errors_that_do_not_go_away_are_not_tried_again` and 1 more |
| Retry-After is ignored | `Pauses_grow_are_random_and_respect_the_server` and 1 more |
| Requests at once have no limit | `Parts_are_sent_in_parallel_but_never_more_than_allowed` |
| Each transfer has a bandwidth limit of its own | `The_bandwidth_limit_holds_for_all_transfers_together` |

</details>

## Benchmark

```powershell
dotnet run --project src/MirrorBox.Lab -c Release -- bench
```

Measured from the start of the real program to its end: 500 files of 4 KB, and one file of 64 MB. Median of 3 runs in seconds, with the slowest in brackets. The test server ran in memory on the same laptop, once without delay and once waiting 20 ms before every answer, about like a server in another city.

| Task | No delay | 20 ms delay |
|---|---|---|
| 500 small files, new, `--parallel 1` | 3.01 (3.66) | 17.03 (17.24) |
| 500 small files, new, `--parallel 8` | 1.48 (1.84) | 3.15 (3.31) |
| 500 small files, new, `--parallel 32` | 1.35 (1.51) | 1.78 (1.85) |
| 500 small files, no changes | 1.02 (1.22) | 1.24 (1.25) |
| 500 small files, back to a new folder | 2.80 (2.90) | 6.64 (6.98) |
| 64 MB file, new, `--parallel 1` | 4.47 (4.65) | 5.06 (5.06) |
| 64 MB file, new, `--parallel 8` | 3.85 (3.85) | 4.37 (4.43) |
| 64 MB file, no changes | 1.72 (1.81) | 1.74 (1.81) |
| 64 MB file, back to a new folder | 6.01 (9.49) | 9.86 (18.67) |

| Folder to folder | Seconds |
|---|---|
| 500 small files, new, `--parallel 1` | 6.55 (7.04) |
| 500 small files, new, `--parallel 8` | 3.22 (3.64) |
| 500 small files, no changes | 0.93 (0.99) |
| 64 MB file, new | 4.63 (5.95) |

The start of the program alone takes 0.19 s.

- **Parallel requests pay for waiting, not for work.** With 20 ms of delay, 8 at a time are 5.4 times as fast as one. Without delay the laptop itself is the limit, and 32 gain almost nothing over 8.
- **"No changes" is cheap for small files.** One listing is enough, because the ETags are MD5s. For the 64 MB file, most of the time goes into hashing it.
- **Safety costs time.** Each file is read twice for an upload, and each download is flushed to the disk before it gets its name.

These numbers only compare the rows with each other. Laptop with an i5-8250U (4 cores, 8 threads), 8 GB of memory and Windows 11, on 2026-12-28. Client and server shared the processor with other builds that were running, so the slowest runs, above all the downloads, are noisy. They say nothing about a real network or Amazon S3.

## Tech stack

C# 12, .NET 8, `HttpClient`, xUnit. No packages in the tool itself. The test server uses ASP.NET Core.

## Commands

```
mirrorbox <source> <target> [options]
```

A place is a folder or `s3://bucket/prefix`. One of the two must be a folder.

| Option | Meaning |
|---|---|
| `--dry-run` | Show the plan and change nothing. |
| `--full` | Compare by reading both sides completely. |
| `--max-delete N` | Refuse a plan that deletes more than N items. Default 100. |
| `--allow-empty-source` | Go on if the source is empty or missing. |
| `--parallel N` | Requests or files at the same time. Default 8. |
| `--bwlimit RATE` | Bytes per second for all transfers together, such as `5M`. |
| `--part-size SIZE` | Send larger files in parts of this size. Default `16M`. |
| `--retries N`, `--timeout SECONDS` | Attempts per request (6), and how long nothing may move (60). |
| `--endpoint URL`, `--region NAME` | The S3 server. Or `AWS_ENDPOINT_URL` and `AWS_REGION`. |
| `--credentials-file FILE` | Otherwise `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY` and `AWS_SESSION_TOKEN`. Keys on the command line are refused. |
| `--json`, `--verbose` | One JSON document; every item and every repeated request. |

| Exit code | Meaning |
|---|---|
| 0 | The target is an exact mirror. With `--dry-run`: the plan is shown. |
| 1 | Something failed. The output says what, and whether anything was deleted. |
| 2 | The command is wrong, or there are no credentials. |
| 3 | A safety rule refused the run: empty source, too many deletions, or folders inside each other. |
| 130 | Interrupted by Ctrl+C. |

## Run locally

Needs the .NET 8 SDK and nothing else. From this folder in PowerShell, this shows the four runs in the picture above with made-up files and a test server in memory:

```powershell
dotnet run --project src/MirrorBox.Lab -c Release -- demo
```

To try it by hand, start the test server in one window:

```powershell
dotnet run --project src/MirrorBox.Lab -c Release -- serve 9000
```

And in a second one:

```powershell
$env:AWS_ENDPOINT_URL = 'http://127.0.0.1:9000'
$env:AWS_ACCESS_KEY_ID = 'FAKE-TEST-KEY'
$env:AWS_SECRET_ACCESS_KEY = 'fake-test-secret-not-a-real-key'
dotnet build src/MirrorBox.Cli -c Release
Set-Alias mirrorbox (Resolve-Path src/MirrorBox.Cli/bin/Release/net8.0/mirrorbox.exe)
mirrorbox docs s3://demo/docs --dry-run
mirrorbox docs s3://demo/docs
mirrorbox s3://demo/docs "$env:TEMP\mirrorbox-try"
mirrorbox docs s3://demo/docs --json
```

## Run tests

```powershell
dotnet test MirrorBox.sln -c Release
```

The suite takes a few minutes, because it repeats a run for every fault at every request. The mutation check takes about half an hour:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\mutation-check.ps1
```

## Run with Docker

The compose file starts SeaweedFS on port 8333 and has MirrorBox as a tool. The bucket is created with curl:

```bash
cp .env.example .env    # mirrors ./docs; set MIRRORBOX_FOLDER for another folder
docker compose up --detach --wait s3
curl --aws-sigv4 aws:amz:us-east-1:s3 --user FAKE-DEMO-KEY:fake-demo-secret-not-a-real-key -X PUT http://127.0.0.1:8333/demo
docker compose run --rm mirrorbox /source s3://demo/photos
```

## Project structure

```
src/MirrorBox.Core           The order of steps, rules, folder store, S3 client. No dependencies.
src/MirrorBox.Cli            Command line, output, exit codes.
src/MirrorBox.Lab            S3 test server that fails on command, demo, benchmark.
tests/MirrorBox.Tests        Rules, stores, random trees, faults.
tests/MirrorBox.ProcessTests The real program: killed, interrupted, wrong commands.
scripts/                     Mutation check.
docs/                        Design notes and decision records.
```

## Limits

- A mirror is not a backup. A file that is deleted or damaged at the source is deleted or damaged at the target by the next run.
- One run per target at a time.
- An interrupted upload of a large file starts again from the beginning.
- Every local file that has the same size as its object is read on every run. There is no cache of hashes.
- Folder to folder, a change that keeps size and modification time is only found with `--full`.
- A file that was replaced by a link at the source counts as gone, and is deleted at the target.
- Links, permissions, owners and empty folders are not mirrored. Links are listed as skipped.
- A key that cannot be a file name, for example one with a colon on Windows, is a failure on every run, so nothing is deleted there until it is renamed.
- Not tested on macOS, on network shares or against Amazon S3.

More in [docs/DESIGN.md](docs/DESIGN.md#limits).

## What I'd add next

- A cache of hashes by path, size and time, with a full check now and then.
- Filters for names, which must also decide what may be deleted.
- Listings that are merged as two sorted streams, for buckets that do not fit in memory.
- A journal, so that uploads of very large files can be resumed.

## Prior art

- [rclone](https://github.com/rclone/rclone) by Nick Craig-Wood and many others does this for more than seventy storage systems. I read its documentation pages for `sync`, for S3, for local files and the general options, and the issues [#523](https://github.com/rclone/rclone/issues/523), [#3128](https://github.com/rclone/rclone/issues/3128), [#5732](https://github.com/rclone/rclone/issues/5732) and [#6582](https://github.com/rclone/rclone/issues/6582), not its source code. They were my checklist: deletions after the transfers and not after errors, a limit on deletions, overlapping places, ETags that are no MD5, a checksum in the metadata, files that change during the copy, partial files with a final rename, unfinished uploads, forbidden names, Unicode forms and long paths. MirrorBox writes the modification time in the metadata format that rclone documents, but I have not tested the two together. Differences: MirrorBox asks the source again before it deletes, compares checksums by default, refuses an empty source and more than 100 deletions unless told otherwise, and refuses names that do not fit instead of replacing characters.
- [Signature Version 4](https://docs.aws.amazon.com/AmazonS3/latest/developerguide/sig-v4-header-based-auth.html), [ListObjectsV2](https://docs.aws.amazon.com/AmazonS3/latest/API/API_ListObjectsV2.html), [CompleteMultipartUpload](https://docs.aws.amazon.com/AmazonS3/latest/API/API_CompleteMultipartUpload.html) and the [error best practices](https://docs.aws.amazon.com/AmazonS3/latest/developerguide/ErrorBestPractices.html) in Amazon's S3 documentation. The second-to-last one says that an error can follow the status 200.

No code was copied from any of these.
