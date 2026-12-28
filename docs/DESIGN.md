# MirrorBox design notes

## The problem

Making one place an exact copy of another needs deletions, and deletions are where such tools destroy data. A network error on page 7 of a listing looks like a thousand files that are gone. A copy fails, and the old version is deleted anyway. A disk is not mounted, and an empty folder is mirrored over the only backup. A process dies and leaves half a file under the right name.

MirrorBox must therefore be sure before it deletes, and must never show half a file.

## The guarantee

1. After a run that reports success (exit code 0), the target holds the same names and contents as the source, as they were read.
2. If any listing, comparison or copy failed, nothing was deleted.
3. After a crash at any moment, every object at the target is either the old version or the new one, and complete.

"As they were read" is there because the source can change during the run. Each single file is copied as one version. The files together are not a snapshot of one moment.

## The approach

The order of the steps is the safety. A failure in one of them means that the later ones do not happen.

| Step | What it is for |
|---|---|
| 1. List both sides completely | An error, a missing page or a contradiction ends the run. |
| 2. Compare, make the plan | `--dry-run` stops here. So do an empty source and too many deletions. |
| 3. Remove leftovers | Unfinished uploads and temporary files of a dead run. |
| 4. Copy | Each file appears complete or not at all. One failure does not stop the other copies, but it stops everything after them. |
| 5. List the target again | Finds writes that were lost although the store said yes, and anybody else who writes there. |
| 6. Ask the source about every key that is to be deleted | Finds a listing that forgot something without an error. |
| 7. Delete | |
| 8. Give names to the files whose place was taken | For example a file `a` where a folder `a/` was. It was written completely in step 4. |

| Part | File in `src/MirrorBox.Core` | Job |
|---|---|---|
| Order of the steps | `MirrorRun.cs` | The core of the project. |
| Rules | `Planner.cs` | What to copy, delete and hold back. Only names and sizes, no input or output. |
| Comparison | `Comparer.cs` | Same or not. |
| Safe names | `Names.cs` | Which keys may be paths, and which paths may be keys. |
| Folder | `Local/LocalStore.cs` | Temporary file, flush, rename. |
| Bucket | `S3/S3Store.cs` | Listing, uploads in parts, leftovers. |
| Requests | `S3/S3Client.cs`, `S3/SignatureV4.cs`, `S3/RetryPolicy.cs` | Signing, retries, limits. |

`MirrorBox.Core` has no dependencies besides .NET.

## Data model

MirrorBox keeps no state of its own. The target is the state, so there is nothing that can be out of date.

```
object            the bytes of the file, under prefix/key
  x-amz-meta-mirrorbox-sha256   SHA-256 of the content
  x-amz-meta-mtime              modification time in seconds, with decimals
folder/.mirrorbox-<32 hex digits>.tmp   a file that is being written, in the folder where it belongs
```

## An upload in parts

```mermaid
sequenceDiagram
    participant F as Source file
    participant M as MirrorBox
    participant S as S3
    M->>F: open, note size and time
    M->>F: read once: SHA-256 of the whole and of each part
    M->>S: abort unfinished uploads of this key
    M->>S: create upload, with the SHA-256 as metadata
    par several parts at once
        M->>F: read the part again
        M->>S: part 1, signed with its SHA-256
    and
        M->>S: part 2, signed with its SHA-256
    end
    Note over M,F: a part differs from the first reading:<br/>the file changed, abort, start again
    M->>F: size and time still the same?
    M->>S: complete
    Note over S: only now the object changes
    S--xM: the answer is lost
    M->>S: complete, once more
    S-->>M: NoSuchUpload
    M->>S: HEAD: is it our SHA-256?
    S-->>M: yes, done
```

The hash of each part is in the signature of its request, so the server refuses bytes that were damaged on the way. Because the second reading must give the hashes of the first one, all parts belong to the same version of the file, and no part has to be kept in memory.

## When a change can be missed

By default two files of the same name are compared like this:

| Case | Compared | A change is missed if |
|---|---|---|
| The sizes differ | Size | never |
| Bucket, ETag is an MD5 | MD5 of the local file, which is read | the MD5 is equal. That does not happen by accident, but can be built on purpose. |
| Bucket, any other ETag, uploaded by MirrorBox | SHA-256 in the metadata, one HEAD request per object | the stored bytes were damaged without the store noticing |
| Bucket, other ETag, no SHA-256, but `x-amz-meta-mtime` | Modification time | size and time are equal, but not the content |
| Bucket, none of these | Nothing. The file is copied. | never |
| Folder to folder | Modification time | size and time are equal, but not the content. Some programs set the time back. |

`--full` reads both sides completely, compares SHA-256 and believes nothing that is written down. It costs a download of everything that has the same size on both sides.

The ETag of an upload in parts is not an MD5 of the content (it ends with a dash and the number of parts), and neither is that of an object encrypted with a key service, which looks like one. So an ETag that is equal to the MD5 proves that the content is equal, and one that differs proves nothing.

## What happens when

| Event | Behaviour |
|---|---|
| 500, 503, 429, timeout, broken connection | Tried again, up to 6 attempts, with a random pause that grows up to 20 s. `Retry-After` is added to it. |
| 403, 404, 400 and other answers that will not change | Fails at once. |
| The server says nothing for 60 s | The request is given up and tried again. The limit is about silence, not about the whole transfer. |
| A download breaks | Only the rest is asked for, with `If-Match`. If the object has changed, it starts again from the beginning. |
| A listing has a page without a next one, a wrong count, a key twice or from outside | The run fails. Nothing was changed. |
| A listing leaves out keys without any sign | At the source, step 6 finds it. At the target, step 5 finds it. |
| A file changes while it is read | It is read again, up to 3 times. Then it is a failure. |
| A file cannot be read | A failure. The others are copied, nothing is deleted. |
| Somebody else writes to the target during the run | Found in step 5 if it happened before that. Nothing is deleted. |
| Ctrl+C or SIGTERM | Requests stop, unfinished uploads and temporary files are removed, exit code 130. A second Ctrl+C ends at once. |
| The process is killed | The next run removes what it left and does the rest. |

## Names

- Keys from a bucket are text by strangers. A key with `..`, an empty part, or a name that Windows cannot hold (`NUL`, `a:b`, `x.`) is refused when the target is a folder. It counts as a failure, so nothing is deleted. Names are never changed to fit.
- Names that differ only in case cannot live together in most Windows folders. Both are refused. If a file exists there with other case, it is recognised as the same one and gets the new spelling.
- Unicode forms are kept as they are. `é` as one character and as two are two names, on both supported systems and in S3.
- Links are not followed and not copied, but listed as skipped. A link at the target is removed, never written through.
- Pipes, sockets and devices are skipped. On Linux, opening a pipe would wait for ever.
- Windows paths are used in their long form, so there is no limit of 260 characters.

## Limits

- One run per target at a time. Two runs do not produce wrong contents, but they stop each other.
- An upload in parts that was interrupted starts again from the beginning ([ADR 3](adr/0003-abort-instead-of-resume.md)).
- Comparing with a bucket reads every local file of the same size. There is no cache of hashes.
- Only names and contents are mirrored, and the time when a file is copied. Permissions, owners, empty folders and other metadata are not.
- The target folder must not be reachable from the source through a trick that paths do not show, such as `subst`, a bind mount or a network share of the same disk. Links and junctions are recognised.
- A rename is atomic against a crash of the process. After a power failure the content is on disk, because it was flushed, but the rename may be lost: then the old file is still there.
- Versioned buckets keep the old versions, and "delete" adds a marker, as always in S3.
- The whole listing is held in memory.

## At 100x scale

- Listings of a hundred million keys do not fit in memory. Both sides come in an order, so they can be merged as two streams. Local folders would have to be sorted in the byte order of S3.
- Comparing would need a cache of hashes by path, size, time and file number, with an occasional full check.
- Deletions would use the request that removes 1,000 keys at once, and the question to the source would be a second listing instead of one request per key.
- Resuming uploads would pay off for files of hundreds of gigabytes.
