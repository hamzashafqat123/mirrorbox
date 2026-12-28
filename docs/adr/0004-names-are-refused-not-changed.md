# 4. Names that do not fit are refused, not changed

**Context.** S3 keys are any text up to 1,024 bytes. Windows forbids some characters, reserves names such as `NUL`, drops dots at the end and ignores case. A key like `../../x` is an attack if it is used as a path.

**Decision.** A key that cannot be a file under exactly its own name is a failure, with a reason. Names are never encoded, cut or normalised. Every part of a key is checked before it becomes a path, links on the way are not followed, and what Windows would change silently is refused. In the other direction, names on disk are read in a form that Windows does not change, so `NUL` or `x.` can be uploaded.

**Alternatives.**
- *Replace forbidden characters by similar ones,* as rclone does. Then everything can be stored. The price is a table for each kind of store, and names that already contain a similar character. rclone's [#3128](https://github.com/rclone/rclone/issues/3128) is about files that were deleted for that reason.
- *Skip such keys with a warning.* Then the target would not be an exact mirror, but the run would say that it is.

**Consequences.**
- One key with a colon in a bucket means that a mirror to a Windows folder never reports success and never deletes. The user has to rename the key or choose a smaller prefix.
- On case-insensitive folders the comparison ignores case, so `Readme` is not deleted right after `README` was written over it. Whether a folder ignores case is tried out, not concluded from the operating system.
