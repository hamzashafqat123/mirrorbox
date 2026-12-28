# 2. Compare by checksum, and copy when in doubt

**Context.** Two files with the same name and size are equal or not. Reading both sides every time is certain, but costs a full download. Times are cheap, but S3 does not keep the time of a file, and programs can set it. S3 has an ETag, which is often the MD5 of the content, and often not.

**Decision.** Size first. Then the ETag, but only in one direction: if it is equal to the MD5 of the local file, the content is equal. If not, that means nothing yet. Then the SHA-256 that MirrorBox stores in the metadata of each object. Then the modification time, if there is no checksum at all. If nothing can be compared, the file is copied. `--full` reads both sides.

To have the SHA-256 for the metadata, a file is read once before it is sent. The signature needs a hash of the body anyway.

**Alternatives.**
- *Size and time only.* Much faster for large local folders, because nothing is read. But it needs one HEAD request per object to get the time, and it misses changes.
- *Rebuild the ETag of an upload in parts from the local file.* Needs no metadata, but the size of the parts must be guessed, and it does not work with encryption.
- *The newer checksum headers of S3.* Good on Amazon, but other servers support them only partly.

**Consequences.**
- A run without changes reads all local files. For 500 small files that costs little; for a terabyte it takes hours.
- Objects from other tools are compared by MD5 if they are small enough. Large ones are copied once, and carry a SHA-256 after that.
- The SHA-256 is only as good as the store. It says what was uploaded, not what is on the disk of the server today. This is what `--full` is for.
