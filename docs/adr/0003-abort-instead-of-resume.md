# 3. Interrupted uploads are aborted, not resumed

**Context.** A large file is sent in parts. If the process dies, S3 keeps the parts, invisible but paid for, until somebody completes or aborts the upload.

**Decision.** Unfinished uploads under the prefix are aborted at the start of the next run, and the file is sent again from the beginning. Before an upload in parts starts, the uploads of exactly this key are looked for once more, because some servers list them only that way. If an upload fails or is interrupted, MirrorBox aborts it itself.

**Why not resume.** The metadata with the SHA-256 is fixed when the upload is created, and it cannot be read back before the upload is complete. A later run could compare the ETag of each part with the file on disk, but it could not know which SHA-256 it has promised for the whole. If the file had changed in the meantime, the object would carry a wrong checksum, and every later run would believe it. Resuming safely needs a local journal of uploads, and then there are two places that can disagree.

**Alternatives.**
- *A journal file next to the source.* The source should never be written to.
- *A journal in the home folder.* Does not help when the next run is on another machine or in a new container.
- *A bucket rule that removes old uploads.* A good idea in addition, but it takes at least a day and not every server has it.

**Consequences.**
- A crash at 99% of a large file costs the whole file. With a fast connection this does not matter; for hundreds of gigabytes it does.
- A second run at the same time on the same prefix would abort the uploads of the first one. The first one then fails, and nothing wrong is stored.
- Uploads of other programs under the same prefix are aborted too. The prefix belongs to the mirror, which would delete their objects anyway.
