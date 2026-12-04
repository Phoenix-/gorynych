# Out-of-line journal media: considered and deferred

The content-addressed design below was considered and deferred. With roughly a hundred
sessions, its GC, quota, mixed-version and rollback machinery is disproportionate to the
benefit. The selected design keeps media inline and replaces old media with text placeholders
under a per-journal byte budget; see [Journal](service-protocol.md#journal).

Revisit this proposal if the number of sessions grows substantially or users need old images
to remain available in replay after they would otherwise be evicted. The following records the
considered alternative; it is not the current implementation plan.

## Standards and representation

[ACP v1 content](https://agentclientprotocol.com/protocol/v1/content) sends image and audio
as content blocks with base64 `data` and `mimeType`. A `resource_link` names a resource; it is
not a substitute for an inline image, and clients are not required to resolve our private files.
On the wire, including replay, send the original ACP block with its original bytes, MIME type,
URI, annotations and other content metadata. Do not send a local blob path or the storage marker.

Use the digest convention and blob path of the [OCI image layout](https://github.com/opencontainers/image-spec/blob/main/image-layout.md)
and [descriptor](https://github.com/opencontainers/image-spec/blob/main/descriptor.md):
`<data>/journal-blobs/blobs/sha256/<64 lowercase hex>`, where the name is the SHA-256 of
the decoded bytes. This adopts OCI's digest and blob naming, not an OCI image layout: there is
no OCI index or manifest. Deduplicate identical bytes across sessions and MIME types; retain
the MIME type on each reference.

For old-reader compatibility, write a valid ACP text block in place of each externalized block:

```json
{
  "sessionUpdate": "user_message_chunk",
  "messageId": "example",
  "content": {
    "type": "text",
    "text": "[Media attachment stored by Gorynych; open with a newer version to view.]",
    "_meta": {
      "gorynych/journalBlob": {
        "version": 1,
        "digest": "sha256:<64 lowercase hex>",
        "size": 1229883,
        "mac": "<HMAC-SHA-256>",
        "originalJson": "eyJ0eXBlIjoiaW1hZ2UiLCJtaW1lVHlwZSI6ImltYWdlL3BuZyJ9"
      }
    }
  },
  "_meta": { "gorynych/journalBlobGuard": "<unique random id>" }
}
```

`originalJson` is base64 of the original block's UTF-8 JSON without `data`, including any
`uri`, annotations and its own `_meta`; the descriptor is internal, not an ACP extension that a
client needs to understand.
The unique guard is per journaled update, not per digest: the old `SessionJournal.TryMerge`
compares the **update** `_meta`, not the content `_meta`. The guard prevents even adjacent
references to the same image from being merged with each other or with surrounding text. The
new reader recognizes only this versioned storage form, verifies size and digest, rebuilds
`data` as canonical base64 and removes both internal markers before replay. It preserves the
message ID, position, order and all non-storage fields. It must handle recognized image/audio
blocks wherever journaled ACP content can occur, including nested tool and child-message
content; do not interpret arbitrary user JSON as a reference. Reserve and sanitize internal
marker keys at every untrusted ingress. An old writer cannot be assumed to sanitize them, so
authenticate the version, digest, size, exact `originalJson` bytes, guard and session ID with
HMAC-SHA-256 under a persistent per-data-directory secret. Specify a versioned, domain-separated,
length-prefixed byte encoding for these inputs; do not sign JSON text whose formatting an old
rewrite can change. Verify the MAC before re-inflation; protect the secret like the data directory,
copy it with backups and fail closed if it is missing. Bind to the session rather than the journal
position, which an old rewrite can renumber. GC treats an invalid or unverifiable marker as an
uncertain root and aborts sweeping; it must not delete its possible blob.

## Writes, replay and failures

Externalize image and audio blocks **above 64 KiB decoded**, for both prompts/steers and
journaled agent output. Smaller blocks and existing inline journals stay inline. This keeps small
icons cheap and bounds the repeated base64 expansion of screenshots; the threshold and quota
below are initial choices to measure, not protocol limits.

For a prompt with several blocks, validate the entire prompt and reserve the required unique
blob bytes before journaling or forwarding any block. Decode to a temporary file in the blob
filesystem while hashing; check decoded size, write and flush it durably, then atomically
install it under its digest without overwriting an existing object. A concurrent dedup winner is
verified by size and hash. Persist the installed file and directory entry before appending any
reference; flush the journal entry using the journal's durability policy. Use platform-specific
durable file and directory barriers and test the claimed guarantees on Windows, Linux and macOS;
if a filesystem cannot provide the necessary ordering, fail the write rather than claim crash
safety. A crash before the entry commits may leave an orphan, never a committed reference to an
uninstalled blob. A failed install, hash mismatch or disk-full error refuses the prompt before
forwarding, and releases reservations. Temporary files are also orphan candidates.

Hold a blob-store cross-process lock through install and journal publication, ordered **before**
the per-journal stripe lock. Replay holds it until referenced bytes have been read and verified,
so GC cannot unlink a blob between discovering and opening it. Do not hold it while sending to
clients or waiting for the agent. Missing, corrupt or unrecognized references must not be silently
dropped or treated as user input: report a clear replay error with the session and digest, retain
the journal, and allow repair from backup or native history. Never trust a URI, follow a symlink
out of the blob directory, or fetch a remote resource during re-inflation.

At the service prompt and steering gate, validate each image `mimeType` as a syntactically valid
concrete `image/*` media type, in addition to base64 and the existing 20 MiB per-block limit.
Reject missing, malformed or non-image MIME types with `InvalidParams` before any journal write
or forwarding. This is a declared-type check, not content sniffing; an adapter may still reject
an unsupported image format. Apply it to both inline and externalized images.

## Collection, quota and rolling versions

Use mark-and-sweep under the same cross-process blob lock, with the lock order above. Mark all
references in **every** current session journal and retained `<journal>.*.before` history, including
tombstoned or not-yet-loaded sessions and nested content. Scan on-disk files, not only live feeds
or a mutable refcount. A shared hash is live while any root refers to it. Compaction, replace,
retained-history deletion and session delete update roots under the same lock; deleting one
session never directly deletes its blobs. An interrupted or uncertain scan, malformed marker,
unreadable journal or unavailable lock aborts sweeping, rather than guessing that a blob is dead.
Sweep only unmarked objects and abandoned temp files after a grace period; an orphan is safe
and will be reconsidered. Interrupted GC is repeatable. Readers and writers cannot race the
mark/sweep interval, and crashes release OS locks.

Propose a configurable **512 MiB** blob budget per data directory, counting unique installed
blobs and concurrent reservations. Before a new prompt/steer, run safe GC and reserve all new
bytes atomically; if reachable blobs leave insufficient room, return a clear JSON-RPC error before
journaling or forwarding. Never evict a referenced blob to meet quota. A journaled agent output
may arrive after a turn was accepted and cannot be refused retroactively: if its blob cannot be
reserved or installed, keep that block inline and report the condition. Thus the blob quota is
hard, but it does not by itself bound total journal bytes or cover old inline history.

Old builds read old inline journals unchanged. When an old build reads the new storage form it
sees the text placeholder, not a malformed image or an inaccessible `file:` URI. Its ordinary
compaction keeps the guard and reference together; verify this with the exact previous build,
including same-message adjacent chunks. An old build cannot re-inflate the image, and legacy
history reconciliation or a rewrite can discard metadata: do not promise full-fidelity rollback.
Before a controlled rollback that requires images, stop all writers and materialize references
back to inline blocks with a new-build maintenance command; then start the old build.

Crucially, old builds do not acquire the new blob lock. A registry of only new processes cannot
prove that none are running. Disable GC whenever a legacy service might be running or can start;
run it only behind a maintenance fence that stops **all** service instances and prevents old
ones from starting through the entire scan and sweep. If that fence cannot be established,
retain blobs and report quota pressure. Mixed-version reading remains possible with placeholders,
but online GC must not assume that old processes participate in the new lock protocol.

## Open decisions and validation

- Confirm 64 KiB and 512 MiB, and whether a quota refusal should be a standard internal error
  with a structured diagnostic or a dedicated service extension.
- Specify the cross-platform maintenance fence and durable rename/directory barriers before
  enabling GC; test power-loss ordering, interrupted scans and old/new rolling processes.
- Test deduplication, multiple sessions and retained histories, concurrent replay/GC/delete,
  nested content, corrupt and missing blobs, quota races, and exact old-build placeholder and
  compaction behavior. Measure journal bytes, blob bytes, replay latency and lock hold times.
