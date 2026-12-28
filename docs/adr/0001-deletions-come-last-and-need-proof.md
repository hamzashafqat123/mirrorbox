# 1. Deletions come last and need proof

**Context.** A mirror has to delete. The reason for a deletion is that a key is missing in a listing of the source, and a missing key is weak evidence: a failed page, a folder that cannot be read or a bug in a server looks the same. In the issue tracker of rclone there is a report of exactly this: a server behind a proxy answered with an error that was taken for "not there", and files were marked for deletion ([#6582](https://github.com/rclone/rclone/issues/6582)).

**Decision.**

1. A listing is an object that exists only if all pages were read and agree with themselves. There is no partial listing in the code that could be used by mistake.
2. Copies come before deletions. Any failure in listing, comparing or copying ends the run before the first deletion.
3. The target is listed a second time after the copies. What was written must be there with the right size and ETag, and there must be nothing unknown.
4. The source is asked about each single key before anything is deleted. If one of them exists, the listing was wrong, and nothing is deleted.
5. More than 100 deletions need `--max-delete`, and an empty source needs `--allow-empty-source`. Both are refused before anything is copied.

**Alternatives.**
- *Delete before copying.* Needs less space at the target, but a failure in between leaves neither the old nor the new files.
- *Delete while copying.* Fastest, but a failure comes too late.
- *Move deleted files to a folder instead.* Useful, but a different promise: the target would not be an exact mirror. Versioned buckets do this better.

**Consequences.**
- One file that can never be copied, such as a locked one, keeps the target from ever being cleaned up. The run says so and has exit code 1.
- The target needs room for old and new files at the same time.
- The extra cost is one listing per run that changes something, and one request per deletion.
- When a folder has to make room for a file of the same name, the file cannot get its name before the deletion. It is written completely first, so that only a rename is left to do. A crash between the two leaves neither of them, and the next run finishes it.
