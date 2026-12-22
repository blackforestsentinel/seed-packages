# Bfs.Seed.Storage: backups, snapshots and restore (design)

Status: **phase 1 (MVP) is implemented**; the rest is proposal. Date: 2026-12-19. **Section 17 describes what is built
and overrides the earlier sections where they differ**: the decisions taken, the rules that changed (marked
*[revised: 17]* below), the new rules BK-49 to BK-57, the API as built, and what is missing. Section 18 adds
BK-58 to BK-65 and BK-67 to BK-70: names in shared accounts, further and raw containers, sequences, expiry, the in-memory account, kinds of blobs and the first snapshot. BK-66 (in
17.1) says how a restore goes on after a crash behind its comparison with the snapshot. Nothing changes the
existing public API or `SPEC.md`; everything is additive. Sections marked **normative** are written like `SPEC.md` and numbered `BK-n`, so
that tests can name them once the feature is built. The other sections are rationale.

Terms: the **source** is the storage account the app works on. The **repository** (or vault) is where backups live.
A **snapshot** is one restorable state of the source. An **object** is an immutable file in the repository.

## 1. Summary

- **Approach.** A content-addressed repository on any store that can create, read, list and delete files (BK-54):
  a file server over explicit FTPS (the default), a blob container of a *separate* storage account, a folder. Every run reads
  all tables in full (that is cheap: 1,000 rows per transaction) and writes them as gzip'd NDJSON **segments** whose
  boundaries depend only on row keys, named by the SHA-256 of their content. Blobs (files, overflow values) are
  immutable by name in this library (F-3; overflow blobs get a new GUID per write), so they are copied **server-side,
  once**, and shared by every snapshot. A snapshot is a small manifest that lists segments and blobs. So every
  snapshot is a full restore point, but only what changed is stored and, more important for the bill, only what
  changed is *written*.
- **Consistency.** Table Storage has no snapshot, so the capture is repeated until two passes in a row produce
  identical segments (a double collect over ETags). Then the snapshot equals the state of the source at one instant T,
  with one stated exception (BK-12). Backups run at night; when two passes differ, the run announces a short, bounded
  **write stop** (default: at most 5 minutes, BK-49 to BK-53) so that the capture converges. If it still does not, the
  snapshot is kept, marked `Fuzzy`, and the run reports a warning. After a restore, the library's own `Reindexer` is
  the verification and the repair.
- **Not backed up:** queues and anything in flight in them. Outbox rows (J-8) are in the tables and are therefore
  backed up, but a restore drops them: no job is sent again after a restore (BK-35).
- **Retention** is "the last N" (default 14) with optional daily/weekly/monthly keeps and a maximum age. Pruning is
  mark-and-sweep under a repository lock, with a grace period; it never deletes an object a remaining manifest names.
- **Restore** goes into an empty target (a new account, or Azurite), blobs first, then rows by idempotent upserts with
  checkpoints, then verification by digests and by the library's invariants. An app does not start on a half-restored
  account.
- **Hosting.** In-process: `IBackups` next to `ILocks` and `ICounters`, called from a timer trigger; every operation is
  resumable and takes a time budget. The same service runs from a console host for drills and for pruning under a
  separate identity.
- **Cost** for 5 GB of blobs, 2 M rows, daily, keep 14: about **0.5 USD a month** (worst case), against about
  19 USD a month for 14 naive full copies. Almost all of the difference is write transactions, not storage (section 7).

## 2. Prior art and what it teaches

A script-based backup of an existing app (a pipeline that runs nightly, exports the tables and copies the blobs to an
FTPS host) served as the starting point:

| It does | Verdict for this design |
|---|---|
| Every night is a complete restore point; blob contents stored once per version (`sha256(name, ETag)`), manifests per night | Kept: same idea, for tables too |
| Prune after every backup, also when the backup failed; never deletes the newest valid backup of an item; dry run first; a deletion is checked by listing | Kept (BK-24 to BK-30) |
| Before deleting objects it reads every remaining manifest and reports referenced objects that are missing | Kept, and done on every run (BK-19) |
| Restore clears nothing first; `deleteExtraneous` only after an item was restored completely; a failed restore is run again | Kept (BK-31, BK-36, BK-41) |
| Retention tied to the deletion period for personal data | Kept as `MaxAge` (BK-27); a configuration choice |
| Derived index tables and the run-once marks (`systembootstrap`) are backed up, because a restored mark would keep a backfill from running again | Kept: marks of L-10 and index rows are backed up (BK-3) |
| Queues are not backed up: "a restored message would re-run finished work" | Kept (BK-5) |
| Three hand-kept lists (backup, restore, storage code) "keep in step" | Replaced: scope comes from the store registry and options, and unlisted tables are reported (BK-2) |
| Tables are exported without regard to consistency between tables, indexes and blobs | Replaced by BK-9 to BK-14 |
| Blob contents are downloaded to the agent and uploaded by FTPS; the first 10 GB take hours and several nights, bounded by a 60-minute job and the lifetime of a token | Replaced by server-side copy within Azure (BK-16). An off-Azure mirror stays possible because the repository is a tree of immutable files (section 9) |
| All tables in one bundle per night, in full | Replaced by segments shared between snapshots |
| Restore verification is the Content-MD5 of blobs; no restore drill | Replaced by BK-37 to BK-39 and section 13 |

Storage accounts of seed apps are built with the Terraform module `storage` of
[seed-terraform](https://github.com/blackforestsentinel/seed-terraform): tables, queues and containers from `project.yaml`, a
deletion lock, blob versioning and soft delete of 7 days, and lifecycle rules. The repository account belongs there as
well (section 9); the library creates no infrastructure.

## 3. Operating rules that apply

General rules for backups and resilient operation. The design refers to them as R1 to R12.

| | Rule | Where it is applied |
|---|---|---|
| R1 | RPO, RTO, retention, geo copy, immutability and the drill rhythm are decided by the business; the developers propose | Section 15 lists them as open decisions; the defaults are proposals |
| R2 | 3-2-1, extended 3-2-1-1-0: one copy off site, one immutable, zero errors in the restore check | Separate account, optional second region or provider, immutability, verification with zero tolerance (sections 9, 10) |
| R3 | Redundancy replicates deletions and bugs and replaces no backup | GRS, object replication and versioning are complements only (section 8) |
| R4 | Never delete, overwrite or restore unasked; a restore into a shared environment is a question; destructive changes show what they affect first | Restore refuses a non-empty target, `Replace` and prune need explicit options, dry run reports counts (BK-25, BK-31, BK-41) |
| R5 | Backups have a named owner; failures of the backup alert in the production channel | BK-44, BK-45; who that is, is an open decision |
| R6 | Every scheduled job reports success and the alarm fires when the report is missing | BK-45 |
| R7 | A backup is one only after it was restored and the duration measured; restore test at least quarterly, the automated drill with data checks is worth it; in an environment apart from production | Section 13, BK-37 to BK-39 |
| R8 | Anything against real Azure resources only after explicit approval | Drill pipeline is delivered, a person approves; tests run on fakes and Azurite |
| R9 | Timeouts at every network boundary, bounded retries with backoff, idempotent writes | BK-42, BK-43 |
| R10 | Retention at least 14 to 35 days, because a data error often shows after a week | Default keep 14; recommendation in section 15 |
| R11 | Single records cannot be removed from backups: backups run out by retention, and a deletion log deletes again after a restore; soft-delete copies hold personal data and need their own period | `MaxAge`, the note on soft delete in section 9, the restore hook (BK-40) |
| R12 | Restore runbook includes the rework after the restore; RTO is measured in the drill, not copied from an SLA | Section 11.4, section 13 |

## 4. Scope: what is backed up (normative)

- **BK-1** A snapshot contains, in full: every table of a registered store (records of all kinds, index rows, claim
  and newest-first partitions, outbox rows: everything in the table, reserved keys of K-5 included), `MigrationsTable`,
  `FilesTable`, `LocksTable`, `CountersTable`, `FailedJobsTable`, the blobs of `OverflowContainer`, `FilesContainer`,
  `FileContainers` (BK-62) and `RawFileContainers` (BK-67),
  and every table and container added with `IncludeTable`/`IncludeContainer`. Rows are stored raw, as the backend
  returns them, with their ETag; the library does not interpret records while backing up.
- **BK-2** Scope is derived, not listed by hand: tables from the store registry and `SentinelStorageOptions`. When the
  source can list its tables and containers (section 12.2), each one that is neither in scope nor excluded is reported in the
  result as `Unlisted`; with `UnlistedPolicy.Fail` the run fails before it captures anything. Excluded by default:
  containers `azure-webjobs-*`, `$*`, `deploymentpackage`, and tables `AzureWebJobs*`. A table or container in scope
  that does not exist is reported as `Missing` and is not an error.
- **BK-3** Derived rows are backed up although they could be rebuilt: index rows, claims, rows of N-7. They make a
  restore verifiable (BK-38) and keep it independent of the app's current declarations. The marks of L-10, the
  fencing rows of L-7, the migration history and the recorded operation ids of C-6 are data, not caches: without them
  a restored app would run backfills and migrations again or repeat adds.
- **BK-4** Tables are **stable** or **volatile**. Volatile are `LocksTable` and `CountersTable`, and tables included with
  `isVolatile: true`. Volatile tables are captured once, in the last pass, and do not take part in BK-10: each of
  their rows is a committed state from within the capture window, nothing more. (A held lock renews its row every
  third of its lease, L-4; a table like that never stands still.)
- **BK-5** Queues are not backed up, neither their messages nor poison queues. Reasons: a message in flight is
  invisible and cannot be read without changing it; delayed messages are invisible too; a restored message would run
  finished work again; and the library's own queue traffic is reconstructible or disposable: retries (J-6) are lost
  like any work in flight, outbox check messages (J-9) are replaced by BK-35. What an app must not lose belongs in a
  record or in the outbox, as J-3 already says for large data.
- **BK-6** Lock holders are backed up as rows but mean nothing after a restore: a restored lease has expired or
  expires within `LockLease` (L-3). The migration lock row is not restored (BK-34).
- **BK-7** Files that belong to no record, files in state `Deleting` or `Deleted`, and direct uploads that were not
  completed are captured as far as their blobs exist; their absence is never an error. After a restore they are what
  they would be after a crash, and `CleanupAsync` deals with them (F-11).
- **BK-8** Not in a snapshot: signed links (F-5; they die with the account key or delegation key), secrets, the
  infrastructure itself (Terraform), and `host.json`.

## 5. Consistency

### 5.1 The problem

A query over a table is not isolated: pages are read at different times, and a batch committed in between is seen in
part. A record and its index rows lie far apart in one partition (`(Kind)...` and `~(Kind)...`), claims and newest-first
rows in other partitions, files in another table, overflow values in blobs. A plain copy can therefore contain a record
without its index row, a claim without its record, two records with the same globally unique value (A gave it up after
it was read, B took it before it was read), or a row that names a blob deleted before the blob was copied. The first
kinds can be repaired by `ReindexAsync` (G-5); two records with one unique value cannot (`UniqueConstraintException`).
Repair alone is therefore not enough.

### 5.2 Options considered

| Option | Guarantee | Cost | Decision |
|---|---|---|---|
| Plain copy, repair on restore | none between partitions | none | rejected as the only mechanism; it is the fallback (`Fuzzy`) |
| Write stop (quiesce): a gate every write path checks | exact | changes every write path, costs a backend read now and then (W-2, C-10), fails writes during the capture, and still rests on clock assumptions like L-3 | later phase, opt-in (section 14) |
| Change log written by the library with every batch, replayed over a copy | exact, incremental | one more row operation per write (U-3), a new permanent structure | rejected: too invasive for a nightly backup |
| **Repeated capture until stable (double collect)** | state at one instant T, except rows that lived only within the window | reads the tables twice or more; no change to write paths | **chosen** |

Reading is the cheap part of Table Storage (2 M rows are 2,000 transactions, about 0.0001 USD), which is why paying
with reads instead of with write-path complexity is the right trade here. Internal business apps are quiet at night
(R1 context), so the capture normally converges at once.

### 5.3 Rules (normative)

- **BK-9** A run captures in passes. A pass reads every stable table completely in key order with `QueryRowsAsync` and
  cuts it into segments (BK-15). A pass starts only after the previous one has ended for all stable tables.
- **BK-10** The capture is **stable** when two consecutive passes produced the same list of segment ids for every stable
  table. The segment id covers keys, ETags and columns, so that means: no row was written, added or removed between
  its two reads. Then T is the start of the last pass.
- **BK-11** Before the manifest is written, the **reference closure** is checked against the repository: every blob named
  by an `_overflow` note of a captured row is in the snapshot, and so is the blob of every captured `FilesTable` row in
  state `Attached` or `Claimed`. A blob that is missing was deleted after T, which the library only does after it
  changed the row (M-6, F-9: the row is written first, the tracking row is set to `Deleting` first), so the capture
  counts as not stable and another pass follows.
- **BK-12** A snapshot of a stable capture has `Consistency = Consistent` and guarantees: every captured row of a stable
  table had exactly the captured content at T; every blob a captured row refers to is in the snapshot; no row that
  existed from before the first pass until after the last is missing. **Not guaranteed:** a row that was created and
  deleted again within the capture window may be missing although it existed at T (its absence was seen twice). All
  rows of such a short-lived write are then missing together, or the capture is not stable (a row captured once and
  gone the next time is a difference).
- **BK-13** A `Consistent` snapshot is therefore a state the library is specified to recover from: what a crash of all
  instances at T would have left, less short-lived rows. Writes that were under way at T appear as their crash states:
  a claim without its record (I-11), a file `Claimed` (F-8, F-11), a row of N-7 without its record, an outbox row whose
  job was not sent (J-9). Consistency between partitions that the *app* assumes (a record in one partition that names
  a record in another) is as good as at T, with the exception of BK-12.
- **BK-14** After `MaxCapturePasses` (default 4) without stability, or when the time budget ends first, the run writes
  the snapshot of its last pass with `Consistency = Fuzzy`, names the tables that kept changing, and returns
  `SucceededWithWarnings`. A fuzzy snapshot guarantees per row only: each row is a committed state from within the
  window. Restoring it needs the repair of BK-38 and can end in `UniqueConstraintException`, which the report then
  names. A run does not start while a migration holds its lock (G-3), and it does not write a manifest if one took
  the lock meanwhile: result `Skipped`.

What the guarantee rests on: Azure Storage reads are strongly consistent in the primary region, and an ETag never
comes back once a row was written again (also not after delete and insert). Both are assumptions of the library
already (W-1, B-8).

### 5.4 Reconciliation after a restore

The restored tables are raw rows. The library then treats them as it treats a table after a crash, with machinery it
has: `Reindexer` for index rows, claims and newest-first rows of every registered store (G-5, N-9; idempotent), claim
timeouts (I-11), `CleanupAsync` for files (F-11), and the outbox pass of BK-35. For a `Consistent` snapshot the
reindex run must find nothing to change in the partitions of records; a difference there is reported as an error of
the backup, not silently repaired away (BK-38).

## 6. Repository format (normative)

```
<prefix>/repository.json                                   format version, repository id, source id, created
<prefix>/lock                                              holder and expiry (BK-24)
<prefix>/snapshots/<snapshotId>/manifest.json              written last: its existence is the commit
<prefix>/snapshots/<snapshotId>/pin.json                   optional: exempt from retention
<prefix>/segments/<hh>/<sha256>.ndjson.gz                  rows of a table, or entries of a container listing
<prefix>/blobs/<container>/<hh>/<sha256(name, ETag)>       one blob version, content and properties
<prefix>/drills/<time>.json                                results of verifications and restore drills
```

- **BK-15** A segment is a run of consecutive rows of one table in key order, as NDJSON, one row per line:
  `{"p":PartitionKey,"r":RowKey,"e":ETag,"c":{column:value}}`, columns in ordinal name order. Strings and booleans are
  JSON values; other types are tagged, so that every type of `TableRow` survives exactly: `{"i":30}` int, `{"l":"…"}`
  long, `{"d":"…"}` double (round-trip text, also NaN and infinities of adopted tables), `{"g":"…"}` Guid, `{"t":"…"}`
  DateTimeOffset with seven decimals, `{"b":"…"}` byte[] as Base64. A new segment starts at the first row of a table
  and before every row whose key hash `H(PartitionKey, RowKey) mod 4096` is zero, and at the latest after 64 MiB of
  text. Boundaries so depend only on the keys present: an added or removed row changes the segment it falls in, not
  the ones after it. The id is the SHA-256 of the uncompressed text. The manifest also keeps, per segment, the number
  of rows, the first key, and a **data digest**: the SHA-256 of the same text without the ETags, for BK-37.
- **BK-16** *[revised: 17]* A blob is stored once per version under `sha256(container, name, ETag)`. It is copied from the source
  to the repository by the service (`Put Blob From URL`, for large blobs `Put Block From URL`), conditional on the
  source ETag, with content type, the other headers, metadata and Content-MD5. Where the repository cannot copy from
  the source (another provider, another tenant, Azurite without that feature) the content is streamed in parts of at
  most 8 MiB (F-1). The listing of a container (name, ETag, size, properties, object name) is stored in segments like
  a table, keyed by blob name.
- **BK-17** *[revised: 17]* Objects are immutable and written create-only. An object that exists is never written again; whether it
  exists is decided by listing the repository in the same run, never by an older manifest. Equal bytes under two
  blob names are stored twice: finding that out would need the content read, which costs more than it saves. (Files
  uploaded through the library do carry a SHA-256 in their reference; using it is possible later.)
- **BK-18** *[revised: 17]* `manifest.json` is written last, create-only, and names: format version, library version, snapshot id
  (`yyyyMMddTHHmmssZ-<8 hex>`, so ids order by time), source id, T, the capture window, the consistency level with the
  passes it took, for every table its role (store, files, locks, counters, migrations, failed jobs, included), its
  class (BK-4), row count and segments, for every container its role, blob count, bytes and listing segments, the ids
  of completed migrations, the names from `SentinelStorageOptions`, a digest of every store declaration (kinds,
  indexes; for information), counts of what was reused and what was new, and the warnings. A snapshot without a
  manifest does not exist; what a crashed run wrote is garbage for BK-28 or the start of the next run.
- **BK-19** *[revised: 17]* Before the manifest is written the run verifies, by its listing of the repository, that every segment and
  blob the manifest names is there with the expected size. So does every later run for the snapshots that exist
  (`VerifyDepth.Listing`, a few list calls): a snapshot with a missing object is reported as `Damaged` in the result
  and the run ends `SucceededWithWarnings` at best (R2: zero errors).
- **BK-20** `repository.json` binds the repository to one source (an id the operator sets, for example account name and
  environment). A run against a repository of another source id fails before it reads or writes anything else. An
  unknown higher format version fails every operation except listing.

## 7. Cost

### 7.1 Model

Symbols: `R` rows, `r` average row size, `c` gzip ratio of NDJSON (4 to 8; 6 assumed), `B` blobs, `S_b` their total
size, `δ_b` share of blobs added per day, `ε_b` share deleted per day, `σ` share of table segments that change per day
(1 in the worst case, when changes are spread evenly; near the share of partitions touched when they cluster), `N`
snapshots kept, `P` capture passes (normally 2), `D_min` minimum storage duration of the tier in days.

| Item | Formula |
|---|---|
| Table reads per run | `P · R / 1,000` table transactions; no egress within a region |
| Table data per full | `G_t = R · r / c` |
| Segment writes per run | `σ · R / 4,096` blob writes |
| Table storage in the repository | `G_t · (1 + σ · (N − 1))` |
| Blob copies per run | `δ_b · B` writes in the repository, as many reads on the source; first run `B` |
| Blob storage in the repository | `S_b · (1 + ε_b · max(N, D_min))` |
| Listing per run | `(B_source + B_repository) / 5,000` list calls |
| Prune per run | list calls as above, `N` manifest reads, one delete per object swept (deletes are free) |
| Restore | `B` writes on the target, `B` reads and `S_b + G_t` retrieval from the repository, `R / 100` to `R` table transactions (one batch per partition at best, B-2) |

Tiers, with planning prices (USD, LRS, West Europe class, **not verified against the price list**, see section 16):

| Tier | Storage per GB and month | Writes per 10,000 | Reads per 10,000 | Retrieval per GB | Minimum duration |
|---|---|---|---|---|---|
| Hot | ~0.019 | ~0.06 | ~0.005 | 0 | none |
| Cool | ~0.010 | ~0.12 | ~0.012 | ~0.01 | 30 days |
| Cold | ~0.0045 | ~0.22 | ~0.12 | ~0.03 | 90 days |
| Archive | ~0.002 | ~0.13 | ~6 | ~0.02, hours of rehydration | 180 days |

Table Storage: ~0.045 per GB and month, ~0.00036 per 10,000 transactions. Transfer between European regions ~0.02 per
GB; to the internet ~0.09 per GB after a free allowance.

- Deleting before the minimum duration is billed as if the object had stayed. With keep 14 that only concerns objects
  whose source blob was deleted: they cost 30 days in Cool instead of 14. It is a billing rule, not a barrier.
- **Default tier: Cool** for blobs, segments and manifests. Cold halves storage, but doubles the write price and makes
  each drill cost retrieval; it pays from tens of GB with little churn. Archive is not used: rehydration takes hours
  (that would be the RTO), archived blobs cannot be read for verification or be the source of a copy, and Azure's own
  vaulted backup does not use it either. An option for monthly keeps of large repositories at most.
- Server-side copy moves no data through the app: no memory, no egress within the region, one write and one read.

### 7.2 Worked example

5 GB in 50,000 blobs, 2 M rows of about 1 KB (2 GB raw, `G_t` ≈ 0.33 GB), per day 1 % of rows changed, 1 % of blobs
added, 0.5 % deleted, one run a day, keep 14, Cool, same region.

| | Custom, worst case (`σ = 1`) | Custom, clustered (`σ = 0.1`) | 14 naive full copies |
|---|---|---|---|
| First run, once | 50,000 copies ≈ 0.60, 490 segments ≈ 0.01 | same | same per day |
| Table reads | 4,000 a day ≈ 0.005 a month | same | 2,000 a day |
| Segment writes | 490 a day ≈ 0.18 a month | 49 a day ≈ 0.02 | 490 a day ≈ 0.18 |
| Blob copies | 500 a day ≈ 0.18 a month | same | 50,000 a day ≈ **18.00** |
| Table storage | 0.33 · 14 = 4.6 GB ≈ 0.05 | 0.76 GB ≈ 0.01 | 4.6 GB ≈ 0.05 |
| Blob storage | 5 · (1 + 0.005 · 30) = 5.75 GB ≈ 0.06 | same | 70 GB ≈ 0.70 |
| **Per month** | **≈ 0.5 USD** | **≈ 0.3 USD** | **≈ 19 USD** |

- One full restore or drill: 50,000 writes to a hot target ≈ 0.30, reads and retrieval from Cool ≈ 0.12, table writes
  below 0.10: **≈ 0.5 USD**. A monthly drill costs about as much as the backups of the month.
- A second region for the repository adds the transfer (≈ 0.11 once, ≈ 0.25 a month here) and the storage again.
- The same shape at 100 times the size (500 GB, 5 M blobs): about 50 USD a month against about 1,900.
- Run time is not in the price but in the plan: the first run copies 50,000 blobs (minutes to an hour with 16 copies
  in parallel), a daily run reads 2 M rows twice (a few minutes with 4 readers). Restoring rows is the slow part when
  partitions are small: one transaction per partition and at most 100 rows each. **Measure it in the first drill**
  (R12); the result is the real RTO.

## 8. Native Azure features: what they can and cannot replace

Facts as found in December 2026; the ones marked (unverified) are in section 16.

| Feature | Covers | Does not cover | Role here |
|---|---|---|---|
| Table Storage | No native backup, snapshot, soft delete or point-in-time restore was found (unverified as an absolute) | everything | the reason for the custom table capture |
| GRS / RA-GRS | loss of a region | deletions, bugs, ransomware: they replicate (R3) | optional on the repository account |
| Blob soft delete, versioning, container soft delete | deleting and overwriting blobs by mistake, within the kept days; already set by the Terraform module (7 days) | loss of the account, tables, consistency with the rows | first line of defence on the source, and the protection of the repository (BK-29) |
| Point-in-time restore for block blobs (operational backup) | containers back to a time within the kept days, in the same account; no fee beyond versions, change feed and soft-deleted data | another account, tables; it restores in place only | complement on the source; after such a restore run `CheckIntegrityAsync` (BK-39) |
| Azure Backup, vaulted backup for blobs | isolated copies in a backup vault, daily or weekly, up to 10 years, at most 100 containers per account, a fee per protected instance plus vault storage | tables; a common instant with the rows | can replace the blob half: `BlobCapture.ListingOnly` (phase 3) stores the listing and leaves the content to the vault; the closure is then checked after the native restore |
| Object replication | asynchronous copy of block blobs to another account | tables; a point in time; behaviour on deletion needs checking (unverified) | not used |
| Immutable storage (time-based retention, legal hold), resource locks | deleting or changing repository objects, deleting the account | | on the repository account (section 9) |
| Lifecycle management | tiering and deleting by age | deleting by reference: it would delete objects that snapshots still share | must **not** delete in the repository; tiering by age is allowed |
| AzCopy, Data Factory | bulk copies of blobs; AzCopy v10 does not copy tables | consistency, retention, restore of rows | mirroring the repository elsewhere |

## 9. Repository, retention and protection

### 9.1 Where the repository lives

- A storage account of its own (StorageV2, LRS or ZRS), same region as the source so that copies are free and fast,
  created by Terraform next to the source (a variable block for the `storage` module or a small module of its own:
  account, one container, role assignments, delete lock, soft delete and versioning, no lifecycle deletion). One
  repository per source account and environment (BK-20). A repository in the *source* account is allowed for
  development only: it shares the fate of the account.
- **Off site (R2).** The repository consists of immutable files plus manifests, so any dumb tool can mirror it:
  geo-redundancy of the account (simplest), or a scheduled `azcopy sync` without `--delete-destination` to a second
  region or another provider (for example over FTPS). A mirror is a valid repository whenever the
  manifests it holds have all their objects, which `VerifyAsync` checks against any `IBackupRepository`. Whether a
  second copy is required is the operator's decision (section 15).
- **Identities.** The app's identity gets *Storage Blob Data Contributor* on the repository container if it prunes
  itself. Stricter: a custom role without delete for the app, and pruning from a pipeline with its own identity
  (`PruneAsync` from the console host). Then a compromised app can add backups but not destroy them.

### 9.2 Retention (normative)

- **BK-21** *[revised: 17]* `BackupRetention`: `KeepLast` (default 14) keeps the N newest snapshots; `KeepDaily`, `KeepWeekly`,
  `KeepMonthly` (default 0) keep the newest snapshot of each of the last so many UTC days, ISO weeks and months
  (grandfather-father-son); a snapshot is kept if any rule keeps it. `MaxAge` (default null) removes a snapshot older
  than that whatever the other rules say, except BK-23.
- **BK-22** *[revised: 17]* A pinned snapshot (`pin.json`, set by `PinAsync` or `BackupRunOptions.Pin`, for example before a risky
  migration) is exempt from the keep rules, but not from `MaxAge` unless the pin says so with its own expiry.
- **BK-23** *[revised: 17]* The newest `Consistent` snapshot is never removed by a prune, and neither is the newest snapshot overall:
  when backups stop working they are the only restorable states. If one of them is older than `MaxAge`, the prune
  reports `RetentionExceeded` and ends `SucceededWithWarnings`; a person decides.
- **BK-24** *[revised: 17]* Backup, prune, pin and delete take the repository lock: a blob written create-only with holder and expiry,
  renewed while held, taken over conditionally once expired, as L-2 to L-5 do with rows. Only one of them runs at a
  time per repository; the others return `Busy` at once. Verification and restore only read and take no lock; they
  tolerate a prune by reading the manifest first and failing on a missing object.
- **BK-25** `PruneAsync` with `DryRun` (the default of `PruneOptions`) deletes nothing and returns what it would
  delete: snapshots with their ids and times, the number and bytes of objects. Deleting needs `DryRun = false`.
- **BK-26** Order of a prune: decide the snapshots to remove; delete their `manifest.json` (now they do not exist);
  read every remaining manifest; list all segments and blobs; delete those no remaining manifest names **and** that are
  older than `SweepGrace` (default 48 hours, longer than any run). A manifest that cannot be read or parsed stops the
  prune before any object is deleted. Deleting is checked by the next listing; an object that is still there is tried
  again in the next prune.
- **BK-27** With `MaxAge = m` and no exemption in effect, no content of the source survives in the repository longer
  than `m` plus `SweepGrace` after it was deleted in the source, and no state older than `m` can be restored. Soft
  delete, versioning and immutability periods of the repository account add to that and must be counted in a deletion
  promise (R11).
- **BK-28** Garbage is harmless and bounded: objects of crashed runs, of passes that were not the last, and of removed
  snapshots are swept by the next prune after the grace period. A prune that crashes anywhere leaves a repository in
  which every remaining manifest is complete; running it again finishes the work.
- **BK-29** The library never relies on the repository refusing a delete. Protection against an operator or an
  attacker with delete rights comes from the account: versioning and soft delete at least as long as the alert path
  needs to notice (proposal: 14 days), a delete lock on the account, optionally a time-based immutability policy on
  the container. With immutability, a prune that is refused reports the objects as `Deferred` and succeeds.
- **BK-30** *[revised: 17]* `DeleteSnapshotAsync` removes one snapshot by id under the lock (its manifest; objects go with the next
  prune). It refuses the snapshots of BK-23 unless `force` is set.

## 10. Backup run (normative)

- **BK-46** Order of a run: take the lock; check `repository.json` (BK-20) and the migration lock (BK-14); list the
  repository; **pre-copy** the blobs of all containers in scope that the repository lacks; capture passes until BK-10;
  capture the volatile tables; list the containers again and copy what is new; closure check (BK-11), on a miss
  another pass; BK-19; write the manifest; record the outcome (BK-44); release the lock. Pruning is a separate call
  that a scheduled run makes afterwards, also when the backup failed (as the prior art does: the deletion period
  does not pause).
- **BK-47** `TimeBudget`: when it ends during the pre-copy, the run returns `Incomplete` without a snapshot; what it
  copied stays and the next run continues there. The passes and everything after them must fit into one run. A
  run that loses the repository lock stops and writes no manifest.
- **BK-48** *[revised: 17]* Reading is parallel across tables and bounded by `MaxParallelism` (default 4 readers, 16 copies), so that
  a backup does not use up the account's request rate for the app. A throttled or failed call is retried per BK-42.

## 11. Restore

### 11.1 Rules (normative)

- **BK-31** `RestoreAsync` restores a snapshot into the storage the process is configured for (its `IStorageBackend`
  and `IFileBackend`): to restore into another account, run the app or the console host against that account. The
  tables and containers must exist (Terraform first). The target must be **empty**: no rows in the tables in scope, no
  blobs in the containers in scope, except a marker of an unfinished restore of the same snapshot. Otherwise
  `RestoreTargetNotEmptyException`, and nothing is written (R4). `RestoreMode.Replace` (phase 3) is the only way
  around that.
- **BK-32** First it writes the **restore marker** to `BackupStateTable`: snapshot id, state `Restoring`, start, a
  checkpoint. Then blobs, then rows, then the steps of BK-34 to BK-38, then state `Restored` with the time and the
  report. Blobs come before rows for the reason M-6 writes the blob before the row.
- **BK-33** Rows are written with upserts in batches per partition within B-2 and B-3, segment by segment, the
  checkpoint saved after each segment; blobs that are in place with the same size and Content-MD5 are skipped. A
  restore that crashed or was cancelled is continued by calling `RestoreAsync` again with the same snapshot; with
  another snapshot it is a `RestoreInProgressException`. Running a finished restore again changes nothing and returns
  the stored report. How it continues once the steps of BK-38 have begun: BK-66.
- **BK-34** *[revised: 17]* Not restored as they are: the migration lock row (dropped); the tokens of L-7 (raised by
  `FencingTokenJump`, default 1,000,000, so that a token given out after the snapshot is not given out again); of
  `FilesContainer` and `OverflowContainer` only blobs a restored row names (a `FilesTable` row, an `_overflow` note):
  blobs created after T would otherwise stay forever, because nothing tracks them. Everything else is restored
  unchanged, including ETag-independent library columns. ETags are new: a client that kept an old one gets
  `ConcurrencyException`; cursors keep working (Q-16).
- **BK-35** *[revised: 17]* Outbox rows: `RestoreOptions.Outbox` is `Keep` (default: rows stay, nothing is sent, the report counts
  them), `Send` (each job is sent and its row deleted, as a check message would, J-9; jobs can then arrive twice,
  J-10) or `Drop`. A drill never uses `Send`: jobs have effects outside the storage. For a real recovery the operator
  decides; `SendOutboxAsync` does it later for rows that were kept.
- **BK-36** Migrations: the history is restored, so completed migrations do not run again and those the snapshot lacks
  run at the next start (G-1, G-6): an older snapshot is brought up to the current app this way. A snapshot that names
  completed migrations the running app does not know (data newer than the code) is a
  `RestoreIncompatibleException` unless `AllowNewerData` is set.
- **BK-37** *[revised: 17]* Verification, always: every table is read back and cut as in BK-15; row counts and data digests must equal
  the manifest's; every restored blob must have the size and Content-MD5 of the listing. One difference fails the
  restore with a report; the marker stays `Restoring`.
- **BK-38** *[revised: 17]* Integrity, always, for every registered store: the reindex comparison of G-5 over the restored tables. For
  a `Consistent` snapshot, index rows in record partitions that are missing or orphaned are **errors** in the report
  (they mean BK-12 did not hold); claims and rows of N-7 that are missing or left over are repaired and counted,
  because BK-13 allows them. For a `Fuzzy` snapshot everything repairable is repaired and counted, and a
  `UniqueConstraintException` is reported with the index and the keys. Also checked: every `_overflow` note and
  every file reference of a record resolves to a blob (the latter through the store's declaration, F-7).
- **BK-39** *[revised: 17]* `CheckIntegrityAsync` runs the checks of BK-38 on any storage without changing it (`Repair = false`), also
  on the live one: useful after a point-in-time restore of blobs, after an incident, and in the drill.
- **BK-40** *[revised: 17]* After a successful restore the library calls every registered `IRestoreParticipant` once, with the
  snapshot's T: the place where an app sends work again that it tracks in records, and applies its deletion log again
  (R11). A participant that throws leaves the marker at `Restoring` with the step noted; the call is repeated on the
  next `RestoreAsync`.
- **BK-41** *[revised: 17]* `AddRestoreGuardOnStartup` checks the marker in `IHostedService.StartAsync` and lets
  `RestoreInProgressException` out while the state is `Restoring`, like G-7, so no instance serves a half-restored
  account. Without the guard the check is the app's business.

### 11.2 Partial restore

- A **single table** is cheap, since segments are per table: `RestoreOptions.Tables`. BK-31 then applies to those
  tables only. Restoring a record table without `FilesTable` and the containers leaves its file and overflow
  references open, so the restore adds the blobs those rows name and reports file references without tracking rows.
- A **single partition** (a tenant) is cheap to *read*: the manifest has the first key of each segment, so only the
  segments that overlap are fetched. It is not cheap to *write back* into a live table: ETags, unique values that
  were taken meanwhile, and claims in other partitions need decisions only the app can make. Therefore phase 3 offers
  reading, not merging: `OpenSnapshotAsync` returns a read-only `IStorageBackend` over a snapshot, on which the
  library's stores and queries work, so an app or a script can look up records in a backup and write the ones it
  wants through `IStore<T>` with all checks.

### 11.3 Pointing the app at restored data

- Disaster (account lost or unusable): Terraform creates the account with tables, containers and roles; the console
  host or the app with a stopped trigger restores; the app starts (guard passes, migrations run). If the account
  name changed, the storage setting of the app changes with it (in `project.yaml`/Terraform, not by hand).
- Rollback to an earlier state while the account lives: restore into a **new** account and switch, keep the old one
  until the result is accepted. In place only with `RestoreMode.Replace` and a confirmation (R4).
- Queues of the old account hold messages for a state that no longer exists: stop the triggers and clear the queues
  before the app starts on restored data, or accept that handlers find records missing (they must tolerate that
  anyway, J-10).

### 11.4 Runbook items after a restore (R12)

Signed links issued before are invalid if the account changed; direct uploads in progress fail and are cleaned up;
locks are free; rate-limit counters are those of T; fencing tokens jumped; jobs in flight at the time of loss are
gone unless they were in the outbox or a participant sends them again; role assignments, CORS, private endpoints
and alerts of a new account come from Terraform and are checked in the drill.

## 12. API and extension points

### 12.1 Public API (proposed, additive)

```csharp
namespace Bfs.Seed.Storage;

/// <summary>
/// Backups of the whole storage to a repository, snapshots of the last backups, and restore. Registered by
/// <see cref="BackupExtensions.AddBackups"/>. Every operation can be repeated after a failure. See BACKUP-DESIGN.
/// </summary>
public interface IBackups
{
    /// <summary>
    /// Captures a snapshot. Returns <see cref="BackupStatus.Busy"/> at once when another backup or prune runs,
    /// <see cref="BackupStatus.Incomplete"/> when the time budget ended first; call again to continue.
    /// </summary>
    Task<BackupResult> RunAsync(BackupRunOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>The snapshots of the repository, newest first.</summary>
    Task<IReadOnlyList<SnapshotInfo>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>One snapshot; null when it does not exist.</summary>
    Task<SnapshotInfo?> GetAsync(string snapshotId, CancellationToken cancellationToken = default);

    /// <summary>Removes snapshots by <see cref="BackupOptions.Retention"/> and objects no snapshot needs. Deletes nothing unless <see cref="PruneOptions.DryRun"/> is false.</summary>
    Task<PruneResult> PruneAsync(PruneOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Exempts a snapshot from retention until <paramref name="until"/> (null: until unpinned); false when it does not exist.</summary>
    Task<bool> PinAsync(string snapshotId, string reason, DateTimeOffset? until = null, CancellationToken cancellationToken = default);

    /// <summary>Removes one snapshot; false when it does not exist.</summary>
    /// <exception cref="InvalidOperationException">it is the newest snapshot or the newest consistent one and <paramref name="force"/> is false</exception>
    Task<bool> DeleteSnapshotAsync(string snapshotId, bool force = false, CancellationToken cancellationToken = default);

    /// <summary>Checks that a snapshot can be restored: that its objects exist, or also that their content is intact.</summary>
    Task<VerifyResult> VerifyAsync(string snapshotId, VerifyDepth depth = VerifyDepth.Listing, CancellationToken cancellationToken = default);

    /// <summary>Restores a snapshot into the storage of this process, which must be empty, and verifies it. Continues an unfinished restore of the same snapshot.</summary>
    /// <exception cref="RestoreTargetNotEmptyException">the target holds data; nothing was written</exception>
    /// <exception cref="RestoreInProgressException">a restore of a different snapshot is unfinished; its id is on the exception</exception>
    /// <exception cref="RestoreIncompatibleException">the snapshot is newer than this app or of an unknown format</exception>
    /// <exception cref="RestoreVerificationException">the restored data differs from the snapshot</exception>
    Task<RestoreResult> RestoreAsync(string snapshotId, RestoreOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Sends the jobs of outbox rows that a restore kept, and deletes the rows. Returns their number.</summary>
    Task<int> SendOutboxAsync(CancellationToken cancellationToken = default);

    /// <summary>Checks the invariants of the storage of this process: indexes, claims, overflow values, file references.</summary>
    Task<IntegrityReport> CheckIntegrityAsync(IntegrityOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>What the last runs did and whether a restore is unfinished, from <see cref="BackupOptions.StateTable"/>; reads no repository.</summary>
    Task<BackupState> GetStateAsync(CancellationToken cancellationToken = default);
}

/// <summary>Settings of backups.</summary>
public sealed class BackupOptions
{
    /// <summary>The blob container of the repository, in another storage account than the data. Not needed when an <see cref="IBackupRepository"/> is registered.</summary>
    public Uri? RepositoryContainer { get; set; }

    /// <summary>Folder within the container; empty: its root.</summary>
    public string RepositoryPrefix { get; set; } = "";

    /// <summary>Names the storage this repository belongs to, e.g. "myapp-prod". A repository of another source is refused.</summary>
    public string SourceId { get; set; } = "";

    /// <summary>Which snapshots <see cref="IBackups.PruneAsync"/> keeps.</summary>
    public BackupRetention Retention { get; set; } = new();

    /// <summary>Table for the outcome of runs and the restore marker.</summary>
    public string StateTable { get; set; } = "sentinelbackups";

    /// <summary>Capture passes before a snapshot is written as <see cref="SnapshotConsistency.Fuzzy"/>.</summary>
    public int MaxCapturePasses { get; set; } = 4;

    /// <summary>Table readers at a time; blob copies are four times as many.</summary>
    public int MaxParallelism { get; set; } = 4;

    /// <summary>Objects younger than this are never swept; longer than any run.</summary>
    public TimeSpan SweepGrace { get; set; } = TimeSpan.FromHours(48);

    /// <summary>What a run does about tables and containers that are neither in scope nor excluded.</summary>
    public UnlistedPolicy Unlisted { get; set; } = UnlistedPolicy.Warn;

    /// <summary>Access tier for new objects ("Hot", "Cool", "Cold"); null: the account's default.</summary>
    public string? AccessTier { get; set; } = "Cool";

    /// <summary>Adds a table that no store is registered for. Volatile: captured once and not waited for (counters, logs).</summary>
    public BackupOptions IncludeTable(string table, bool isVolatile = false);

    /// <summary>Adds a blob container besides the library's.</summary>
    public BackupOptions IncludeContainer(string container);

    /// <summary>Leaves a table or container out; a trailing * matches any rest.</summary>
    public BackupOptions Exclude(string tableOrContainer);
}

/// <summary>Which snapshots are kept; a snapshot stays if any rule keeps it.</summary>
public sealed record BackupRetention(int KeepLast = 14, int KeepDaily = 0, int KeepWeekly = 0, int KeepMonthly = 0, TimeSpan? MaxAge = null);

/// <summary>Options of one run.</summary>
public sealed record BackupRunOptions
{
    /// <summary>Stop starting new work after this long; null: no limit.</summary>
    public TimeSpan? TimeBudget { get; init; }

    /// <summary>Free text kept in the manifest, e.g. "before migration 2026-12-19-x".</summary>
    public string? Label { get; init; }

    /// <summary>Pins the snapshot with this reason.</summary>
    public string? Pin { get; init; }
}

public enum BackupStatus { Succeeded, SucceededWithWarnings, Incomplete, Busy, Skipped }

public enum SnapshotConsistency { Consistent, Fuzzy }

public enum VerifyDepth { Listing, Content }

public enum UnlistedPolicy { Ignore, Warn, Fail }

public enum OutboxRestore { Keep, Send, Drop }

/// <param name="Snapshot">Null unless a snapshot was written.</param>
public sealed record BackupResult(BackupStatus Status, SnapshotInfo? Snapshot, IReadOnlyList<BackupWarning> Warnings, BackupStatistics Statistics);

public sealed record SnapshotInfo(
    string Id, DateTimeOffset CapturedAt, SnapshotConsistency Consistency, int Passes, long Rows, long Blobs, long BlobBytes,
    string? Label, bool IsPinned, bool IsDamaged, IReadOnlyList<SnapshotItem> Items);

public sealed record RestoreOptions
{
    /// <summary>Only these tables; null: everything in the snapshot.</summary>
    public IReadOnlyList<string>? Tables { get; init; }

    /// <summary>What happens to jobs that were committed but not sent at the time of the snapshot.</summary>
    public OutboxRestore Outbox { get; init; } = OutboxRestore.Keep;

    /// <summary>Added to every fencing token (SPEC L-7).</summary>
    public long FencingTokenJump { get; init; } = 1_000_000;

    /// <summary>Accept a snapshot with completed migrations this app does not know.</summary>
    public bool AllowNewerData { get; init; }

    public TimeSpan? TimeBudget { get; init; }
}

/// <summary>Called once after a restore, e.g. to send pending work again or to apply deletions made since.</summary>
public interface IRestoreParticipant
{
    Task AfterRestoreAsync(RestoreContext context, CancellationToken cancellationToken);
}

public static class BackupExtensions
{
    /// <summary>Registers <see cref="IBackups"/>. Needs AddSentinelStorage(). <see cref="IBackupRepository"/> and <see cref="IBackupSource"/> are only registered when missing.</summary>
    public static IServiceCollection AddBackups(this IServiceCollection services, Action<BackupOptions> configure);

    /// <summary>Registers a participant; its dependencies are injected.</summary>
    public static IServiceCollection AddRestoreParticipant<TParticipant>(this IServiceCollection services) where TParticipant : class, IRestoreParticipant;

    /// <summary>Keeps the host from starting while a restore is unfinished.</summary>
    public static IServiceCollection AddRestoreGuardOnStartup(this IServiceCollection services);
}
```

`PruneOptions(bool DryRun = true)`, `PruneResult`, `VerifyResult`, `RestoreResult`, `IntegrityReport`, `BackupState`,
`BackupWarning`, `BackupStatistics`, `SnapshotItem`, `RestoreContext` and the four exceptions are plain records and
classes in the style of `Exceptions.cs`; their members follow from the rules and are fixed with the tests.

Usage, as in the README:

```csharp
builder.Services.AddBackups(b =>
{
    b.RepositoryContainer = new Uri("https://mybackups.blob.core.windows.net/backups");
    b.SourceId = "myapp-prod";
    b.Retention = new BackupRetention(KeepLast: 14, MaxAge: TimeSpan.FromDays(28));
    b.IncludeTable("analyticsmonthly", isVolatile: true).IncludeContainer("genimages");
});

[Function("NightlyBackup")]                                  // timer trigger, 02:00 UTC
public async Task Run([TimerTrigger("0 0 2 * * *")] TimerInfo timer, CancellationToken token)
{
    var result = await backups.RunAsync(new BackupRunOptions { TimeBudget = TimeSpan.FromMinutes(20) }, token);
    await backups.PruneAsync(new PruneOptions(DryRun: false), token);       // also after a failed backup
    if (result.Status == BackupStatus.Succeeded) await heartbeat.PingAsync(token);
}
```

### 12.2 New ports

`IStorageBackend`, `IFileBackend` and `IQueueBackend` do not change. Two ports are added; the fakes of the tests
implement them next to the existing ones.

```csharp
/// <summary>What a backup needs from the source besides <see cref="IStorageBackend"/>. The default works on SeedStorageClients.</summary>
public interface IBackupSource
{
    /// <summary>All tables of the account, for BK-2; null when the source cannot list them.</summary>
    Task<IReadOnlyList<string>?> ListTablesAsync(CancellationToken cancellationToken = default);

    /// <summary>All containers of the account; null when the source cannot list them.</summary>
    Task<IReadOnlyList<string>?> ListContainersAsync(CancellationToken cancellationToken = default);

    /// <summary>Blobs in name order with a continuation, as <see cref="IStorageBackend.QueryRowsAsync"/> pages rows; an empty page with a continuation is allowed.</summary>
    Task<BlobPage> ListBlobsAsync(string container, int maxBlobs, string? continuation, CancellationToken cancellationToken = default);

    /// <summary>Where a service can read the blob itself, with the authorization to send along; null when it must be streamed.</summary>
    Task<BlobCopySource?> GetCopySourceAsync(string container, string name, CancellationToken cancellationToken = default);

    /// <summary>Reads a part of a blob (as <see cref="IFileBackend.ReadRangeAsync"/>, for any container).</summary>
    Task<BinaryData?> ReadRangeAsync(string container, string name, long offset, int count, CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces a blob with its properties, from a copy source or a stream: the write side of a restore.</summary>
    Task WriteBlobAsync(string container, BlobEntry entry, BlobCopySource? from, Stream? content, CancellationToken cancellationToken = default);
}

/// <summary>The repository: named immutable objects. Implemented on a blob container; a folder or another provider works too.</summary>
public interface IBackupRepository
{
    /// <summary>Creates an object. With <paramref name="ifMatch"/> null it must not exist; otherwise it replaces that version (only the lock uses this).</summary>
    /// <exception cref="IOException">the condition failed; nothing was written</exception>
    Task<ETag> WriteAsync(string name, Stream content, ETag? ifMatch = null, CancellationToken cancellationToken = default);

    /// <summary>Creates an object from a blob the service reads itself; false when this repository cannot, and the caller streams.</summary>
    Task<bool> TryCopyAsync(string name, BlobCopySource source, BlobEntry properties, CancellationToken cancellationToken = default);

    /// <summary>Opens an object; null when it does not exist.</summary>
    Task<Stream?> OpenReadAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Objects below a prefix in name order, with size, ETag and creation time.</summary>
    Task<RepositoryPage> ListAsync(string prefix, string? continuation, CancellationToken cancellationToken = default);

    /// <summary>Deletes an object; false when it did not exist or the repository refuses (immutability).</summary>
    Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default);
}
```

- Rows are read with the existing `QueryRowsAsync(table, null, 1000, continuation)`; restore writes with
  `ExecuteAsync`. A projection query (keys and ETags only) would make later passes lighter but is not needed: reads
  within a region cost transactions, not bytes.
- `AzureBlobBackupRepository` takes the container URI and the `TokenCredential` of the host. Copying from the source
  account needs *Storage Blob Data Reader* on the source for the identity whose token goes along
  (`x-ms-copy-source-authorization`), which the app has already.
- Internal reuse: `Reindexer` gets a mode that reports instead of writing (BK-38, BK-39); `Outbox` gets the pass of
  BK-35; `OverflowNote.Parse` and `FileRows` are used as they are.

### 12.3 Where it runs

- **In-process, the default.** The app has the store declarations (needed for BK-38), the identity and the settings.
  A timer trigger calls `RunAsync` and `PruneAsync`. Function time limits are respected by `TimeBudget` and by
  resumability; nothing has to survive in memory between calls.
- **Through the library's jobs (phase 2).** `AddBackupJobs(queueName)` declares a job that runs one slice and sends
  itself again while the result is `Incomplete`: useful for the first large copy and for restores under a time limit.
- **Console host.** A small project that calls `AddSentinelStorage`, the app's `AddStore` registrations (a shared
  extension method of the app) and `AddBackups`, with verbs `backup`, `prune`, `verify`, `restore`, `drill`. It is what
  the drill pipeline and a stricter prune identity use, and what restores into a new account before the app runs
  there. Without store registrations it still backs up and restores raw tables named with `IncludeTable`; BK-38 then
  covers overflow notes and tracking rows only.
- **Not a separate script language.** The prior art keeps storage knowledge in Python next to the C# that owns it,
  which is why three lists must be "kept in step". Here the code that writes the rows also backs them up.

## 13. Operations

- **BK-42** *[revised: 17]* Every call to the source and the repository has a timeout and is retried on throttling (429, 503), timeouts
  and connection errors with exponential backoff and jitter, at most 5 attempts; other errors are not retried (R9). All
  writes are safe to repeat: create-only objects (an "exists" on the retry is success after the size was compared),
  upserts, conditional lock and marker writes, deletes.
- **BK-43** Lost answers (B-8): after an exception from a create-only write the object is looked up before the write
  counts as failed; after one from the manifest write the manifest is read back and compared; after one from a
  lock write the lock is read again as in L-11.
- **BK-44** Every run, prune, verification and restore writes its outcome to `BackupStateTable` (time, status,
  snapshot id, counts, duration, first warnings) and logs it structured, with the snapshot id in every line and no
  record content. A failure passes through as its exception (B-6) after the outcome was recorded.
- **BK-45** Alerting is the app's, on these signals (R5, R6): a heartbeat after `Succeeded` (the alarm fires at 06:00
  when it is missing), `GetStateAsync().NewestConsistentSnapshotAt` older than 26 hours as a health degradation, any
  `Damaged`, `RetentionExceeded`, `Fuzzy` twice in a row, and a prune that failed.
- **Restore drill (R7, R8).** A scheduled pipeline, monthly as a proposal, approved by a person and run apart from
  production: start Azurite (or a drill account from Terraform), run the console host with `drill`: restore the
  newest snapshot with `Outbox = Keep`, BK-37, BK-38, a sample of files compared by the SHA-256 in their references,
  an app-supplied smoke check (for example the newest record of a store is at most a day older than T), measure the
  duration, write `drills/<time>.json`, delete the target. A drill fails on a single difference. The measured
  duration is reported against the RTO. Once a year the same against a real empty account with the real roles.
- **Nightly `VerifyDepth.Listing`** of all snapshots is part of every run (BK-19); `VerifyDepth.Content` (reads every
  segment and compares its SHA-256; blobs by MD5) weekly or in the drill, since it reads the whole repository.

## 14. Failure modes and tests

### 14.1 Failure modes

| # | Scenario | Intended behaviour | Rules |
|---|---|---|---|
| 1 | Crash or cancellation in the middle of a backup | No manifest, so no snapshot. The lock expires. The next run finds the objects that were written and continues; leftovers are swept after the grace period | BK-18, BK-28 |
| 2 | Lost answer on an object or manifest write | Look up, compare, go on; never a second snapshot with the same id | BK-43 |
| 3 | Throttling of source or repository | Backoff, bounded; then the run fails with the exception, the outcome is recorded, the next run reuses the work | BK-42, BK-44 |
| 4 | Writes during the capture | Further passes; then `Consistent`, or `Fuzzy` with the tables named | BK-10, BK-14 |
| 5 | Overflow blob or file deleted between the row's capture and the copy | Closure check misses it, another pass captures the row as it is now | BK-11 |
| 6 | Blob overwritten in an included container between listing and copy | The conditional copy fails, the blob is listed again and copied in its new version | BK-16 |
| 7 | Record created and deleted within the window | May be missing as a whole; never in part without the capture counting as unstable | BK-12 |
| 8 | Migration runs during or starts before the backup | `Skipped`; no manifest | BK-14 |
| 9 | Two instances start a backup, or backup and prune overlap | One holds the lock, the other returns `Busy` | BK-24 |
| 10 | The holder of the lock stalls past its lease | It notices on the next renewal or conditional write and stops without a manifest; objects it wrote are ordinary garbage | BK-24, BK-47 |
| 11 | Crash in the middle of a prune | Manifests of removed snapshots are gone, some objects remain: garbage. Every remaining snapshot is complete | BK-26, BK-28 |
| 12 | Prune meets a manifest it cannot read | Stops before deleting any object | BK-26 |
| 13 | Object missing or changed in the repository (operator, attacker, bit rot) | Found by the listing check of the next run or the content check; snapshot `Damaged`, alert; restore of it fails at BK-37 at the latest. Recovery from versions or soft delete of the account | BK-19, BK-29 |
| 14 | Repository of another environment configured by mistake | Fails before anything is read or written | BK-20 |
| 15 | Crash in the middle of a restore | Marker `Restoring`; the app does not start; calling again continues at the checkpoint, or, behind the comparison with the snapshot, with the steps that complete units and repair indexes | BK-32, BK-33, BK-41, BK-66 |
| 16 | Restore into an account that holds data | `RestoreTargetNotEmptyException`, nothing written | BK-31 |
| 17 | Migration added between backup and restore | Runs at the next start on the restored data | BK-36 |
| 18 | Snapshot newer than the code (rollback of the app) | `RestoreIncompatibleException` unless allowed | BK-36 |
| 19 | Store declaration changed since the snapshot (new index) | The reindex of BK-38 reports missing rows as repairs for that index; the app's migration with `ReindexAsync` does the same | BK-38 |
| 20 | Fuzzy snapshot with one unique value on two records | The restore fails with `RestoreVerificationException`, which names index and keys; the marker stays `Restoring` until a person resolves it in the storage and calls again | BK-38, BK-66 |
| 21 | Outbox rows in the snapshot, and jobs in the journal of a large unit that was committed and not applied | Dropped and counted; no check message and no later write sends them, also if the restore dies and is called again *[revised: 17]* | BK-35, BK-66 |
| 22 | A table in scope is missing in the source, or one exists that nobody listed | `Missing` in the result; `Unlisted` warning or failure | BK-2 |
| 23 | Backups stop working for weeks | The newest snapshots are kept beyond `MaxAge`, with `RetentionExceeded`; heartbeat alarm long before | BK-23, BK-45 |
| 24 | Time budget ends during the first big copy | `Incomplete`; the next run continues | BK-47 |
| 25 | A row the format cannot hold (unknown column type from an adopted table) | The run fails and names table and key; nothing is skipped silently | BK-15 |

### 14.2 Test plan

Tests follow the layout that exists: black-box tests against the public API in `Bfs.Seed.Storage.Tests` (with
`FakeBackend`, `FakeFiles`, `FakeQueues`, `Clock`, `StorageTest`), tests of the implementation with crash and
interleaving hooks in `Bfs.Seed.Storage.ImplementationTests` (`CrashTests`, `InterleavingTests`, `Invariants`,
`AzuriteTests`). Every test names its rule.

- **Fakes.** `FakeBackupRepository` (in memory, with conditions, creation times from the fake clock, and the fault
  hooks the other fakes have: fail before or after the effect, throttle, crash at call n). `FakeBackend` and `FakeFiles`
  implement `IBackupSource`. A `RepositoryConformanceTests` class runs against the fake and the Azurite
  implementation, like `BackendConformanceTests`.
- **Round trip (BK-1, BK-15, BK-33, BK-37).** For the stores of `Models.cs` with every column type, keys of K-2,
  overflow values, files, global and partition indexes, `TrackAdded(acrossPartitions)`, counters, locks, marks, failed
  jobs, outbox rows: back up, restore into a second fake environment, compare all rows without ETags, run
  `Invariants.Check`, and read every record through `IStore<T>`. Randomized as in `RandomizedTests`, with the seed in
  the failure message.
- **Format (BK-15).** Each type and edge value (long beyond 2^53, NaN in an adopted table, dates at 1601, empty
  strings, 64 KiB byte arrays, 1 MiB rows, keys of 1,024 characters) survives; segment boundaries do not move when a
  row is added elsewhere; the same rows give the same ids on two runs.
- **Consistency (BK-9 to BK-14).** With the interleaving hooks: a writer between and within passes makes another
  pass; the committed snapshot equals the recorded state at T except short-lived rows; a unit of work is never
  half in a `Consistent` snapshot; a global unique value never appears on two records of a `Consistent` snapshot;
  continuous writes end `Fuzzy` after `MaxCapturePasses`; volatile tables do not block; an overflow blob and a file
  deleted after the row's capture lead to a new pass (scenario 5); a migration lock gives `Skipped`.
- **Crash at every call (BK-18, BK-28, BK-33).** As `CrashTests` do: for n = 1, 2, … crash the nth backend or
  repository call of a backup, a prune and a restore, run again, and assert the end state equals that of a run
  without a crash, and that at no point a manifest names a missing object.
- **Lost answers and throttling (BK-42, BK-43).** Each write kind with "took effect but threw", and bursts of 503.
- **Retention (BK-21 to BK-30).** Table-driven for the keep rules over a fake calendar; property test: random
  sequences of backup, source changes, prune, crash and pin never lose an object of a remaining snapshot and
  eventually remove every object of no snapshot; grace period; dry run changes nothing; unreadable manifest stops the
  sweep; newest consistent snapshot survives `MaxAge`.
- **Restore rules.** Non-empty target, another snapshot in progress, resume at each checkpoint, repeat after success,
  fencing jump (a token after restore is higher than any before), migration history and lock row, blobs created
  after T are not restored, outbox `Keep`/`Send`/`Drop` with `QueueDriver`, newer data, participant that throws, start
  guard.
- **Damage (BK-19, BK-37, BK-38).** Remove an object, flip a byte in a segment, truncate a blob, drop an index row
  from a segment by hand: each is found by the step that claims to find it, and the report names it.
- **Azurite (`AzuriteFeatureTests`).** The real backend and repository end to end, paging of listings, the batch
  limits of B-3 on restore, key lengths of L-1, server-side copy or its fallback.
- **Efficiency (like `QueryEfficiencyTests`).** A second run on an unchanged source writes one manifest and no other
  object; a changed row writes one segment; a prune lists once; counts of backend calls stay within `P · R / 1,000`
  plus a constant.
- **Drill.** The pipeline of section 13 is itself the acceptance test of the feature; its first run on a copy of real
  data gives the RTO.

## 15. Rollout

| Phase | Content | Value |
|---|---|---|
| **1: MVP (built)** | `IBackups.RunAsync`, `ListAsync`, `GetAsync`, `PruneAsync` with `KeepLast` and `MaxAge`, `VerifyAsync` (`Listing` and `Content`), `RestoreAsync` into empty storage with BK-37 and BK-38, `GetStateAsync`; the repository format, segments, double collect, closure check, write stop, lock, grace sweep; the repository port for dumb stores with its conformance suite; repositories on FTPS, on Azure Blob (copy within the service, stream fallback) and on a folder; fakes and the test plan; the restore drill on fakes, Azurite and a local FTPS server | Everything the script-based backup gives today, plus consistency, verification, a measured restore, and far fewer writes |
| 2 | Start guard (`AddRestoreGuardOnStartup`), `IRestoreParticipant`, pins and `DeleteSnapshotAsync`, a snapshot before migrations, GFS keeps (daily, weekly, monthly), parallel table readers, `CheckIntegrityAsync` on live storage, a console host (`backup`, `prune`, `restore`, `drill`), backup through the library's jobs, the drill pipeline against a real account and the real FTPS host, Terraform for the state table and the repository | Safe recovery in production, operations |
| 3 | Outbox `Send` on restore (only if that decision changes), single-table restore, `OpenSnapshotAsync` for reading records out of a snapshot, `RestoreMode.Replace`, `BlobCapture.ListingOnly` with Azure Backup for blobs, a mirror command for a second repository, immutability-aware pruning | Convenience and special cases |

The write stop moved from phase 3 into the MVP, in another shape than outlined in the proposal: writes wait instead
of failing, so no write path of the library changed (BK-49 to BK-53).

### Decisions taken (2026-12-19), and what is still open

Decided, and built as section 17 says:

1. **Build the MVP** (phase 1).
2. **Backups run nightly with little or no load; about five minutes of downtime are acceptable.** So the run may stop
   writes for a bounded time (BK-49 to BK-53); beyond that it captures while the app writes.
3. **Retention is configurable; the default keeps the last 14 snapshots; `MaxAge` caps how long backups may be kept**
   (BK-21, BK-23, BK-27).
4. **A capture that does not converge gives a warning and a snapshot marked `Fuzzy`,** not a failed run (BK-14).
5. **Backups go to another provider; the default target is explicit FTPS.** The
   repository is a port for dumb file stores (BK-54 to BK-57).
6. **Outbox jobs are not sent again after a restore** (BK-35).

Still open:

1. **RPO, RTO, criticality** per app (R1). The build assumes a nightly run (RPO 24 hours).
2. **No real FTPS host was tested.** Tests ran against a local FTPS server. Some FTPS servers (ProFTPD, for example) want
   every data connection to resume the TLS session of the control connection; whether .NET's TLS does that against a
   given host is not verified. The provider tests the server before its first use and fails with
   the step that did not work; `FtpsBackupOptions.TlsVersions` (default TLS 1.2) and `ConfigureClient` (for example
   the GnuTLS stream of FluentFTP, which resumes sessions) are the levers. A first run
   against a real host belongs to phase 2.
3. **Default of the write stop:** `WhenNeeded` (no stop on a quiet night) or `Always`? And: writes *wait* up to
   `MaxDuration` (requests may time out at their callers); should they fail fast with an exception instead?
4. **`MaxAge` and the last snapshot:** by default the newest snapshot and the newest consistent one outlive `MaxAge`
   with a warning (BK-23), so that a broken backup job does not end in no backup at all. If a deletion promise is
   absolute, set `KeepNewestBeyondMaxAge = false`. Which default is right?
5. **Immutability and who may delete** on the FTPS host; today the app's login can delete its own backups.
6. **Owner of backups and of the drill,** the alert channel, and the drill rhythm (R5, R7).
7. **Scope per app:** which app tables outside the library are included, which are volatile, which are left out.
8. **Where the state table (`BackupOptions.StateTable`) is created:** in the `seed-terraform` storage module or per app.
9. **A second, independent copy** (3-2-1, R2): the FTPS repository is one copy off site; a second repository needs the
   mirror command of phase 3 or a second `IBackups` registration.

## 16. Facts not verified

- **Prices** in section 7 are planning values from memory of the public list; the pricing pages did not return numbers
  to the search. The ratios (dedup against full copies, transactions dominating storage at this size) do not depend
  on the exact values; the totals do. Check with the pricing calculator for the region before quoting them.
- **Table Storage has no native backup:** found as statements of Microsoft Q&A (2022 to 2023) and by the absence of
  Table Storage from the Azure Backup "what's new" pages of 2026; no page states it for December 2026.
- **Azure Backup for blobs:** daily or weekly schedule, no archive tier, at most 100 containers, system-assigned
  identity only, are from the support matrix and a Q&A answer of January 2026; the current fee per protected
  instance was not found.
- **Server-side copy details:** that `Put Blob From URL` accepts an Entra token for the source of another account in
  the same tenant, its size limit (about 5,000 MiB, above that by blocks), that it carries properties and MD5 over,
  and whether Azurite supports all of it, must be confirmed when the repository is implemented; the stream fallback
  (BK-16) exists for the case that it does not.
- **Object replication and deletions:** not checked; the feature is not used.
- **The library's deletion order for files** (tracking row set to `Deleting` before the blob is deleted) was read
  from `FileTracker.cs` and is not stated in `SPEC.md`; BK-11 depends on it and should get a test of its own, or F-9
  a sentence.
- **Run times** in section 7.2 are estimates. The drill measures them.
- `Bfs.Seed.Storage` (`SeedStorageClients`) was not available as source: whether it can list tables and containers
  and hand out a credential for the repository decides how much of `IBackupSource` is new code.

Sources: [Azure Backup, blob backup overview](https://learn.microsoft.com/en-us/azure/backup/blob-backup-overview),
[blob backup support matrix](https://learn.microsoft.com/azure/backup/blob-backup-support-matrix?tabs=vaulted-backup),
[Azure Backup, what's new](https://learn.microsoft.com/en-us/azure/backup/whats-new),
[access tiers for blob data](https://learn.microsoft.com/azure/storage/blobs/access-tiers-overview),
[blob pricing](https://azure.microsoft.com/en-us/pricing/details/storage/blobs/),
[Q&A: Azure Storage tables backup options](https://learn.microsoft.com/en-us/answers/questions/735718/azure-storage-tables-backup-options),
[Q&A: recommended backup solution for Table Storage](https://learn.microsoft.com/en-us/answers/questions/812889/azure-table-storage-recommended-backup-solution).

## 17. The MVP as built (normative; overrides earlier sections where they differ)

### 17.1 Rules that changed

- **BK-16** A blob is stored once per version under `sha256(container, name, ETag)`. A repository that implements
  `IBackupBlobCopier` is asked to copy it within the service (Azure Blob: Put Blob From URL with a signed link);
  wherever that is not offered or fails, the content is streamed through the app. FTPS and folders always stream.
- **BK-17** Objects are immutable, but the library does not rely on a store refusing a second write or writing
  atomically. An object that exists is used when a committed manifest names it with the size it has, or when its size
  is the size expected; otherwise it is what a dead run left: it is deleted and written again. A write that fails is
  looked up (BK-43), removed if it is there with another size, and repeated.
- **BK-18** The manifest is written last and is the commit. See BK-56 for how half a manifest is told from damage.
- **BK-19** Before the manifest is written, the run lists the folders it wrote to and compares names and sizes. Every
  run also checks that every snapshot still has all its objects with their sizes and reports `Damaged` otherwise. A
  segment that was lost is written again by the next run while its rows are unchanged (its name is its content).
  `VerifyAsync(Content)` reads every object: segments against their digest, blobs against their size.
- **BK-21** `BackupRetention(KeepLast = 14, MaxAge = null, KeepNewestBeyondMaxAge = true)`. `KeepLast` keeps the N
  newest snapshots. `MaxAge` removes every snapshot captured longer ago, whatever `KeepLast` says. Daily, weekly and
  monthly keeps are phase 2.
- **BK-22, BK-30** Pins and `DeleteSnapshotAsync` are not built (phase 2).
- **BK-23** The newest snapshot and the newest `Consistent` one are not removed by `KeepLast`. They also outlive
  `MaxAge`, with a warning `RetentionExceeded` at every prune, unless `KeepNewestBeyondMaxAge` is false: then `MaxAge`
  is absolute and a prune can remove the last snapshot (BK-27 holds without exception).
- **BK-24** One run or prune at a time, by the lock of BK-55. A caller that finds the repository held gets `Busy`.
- **BK-34, BK-35** Not restored as they are: the lock row of the migrations (dropped); lock rows (restored free, with
  the token raised by `RestoreOptions.FencingTokenJump`, default 1,000,000, so that tokens given out between snapshot
  and restore stay behind, L-7); and **outbox rows, which are dropped**: no job is sent again after a restore. A kept
  row would be sent after all, by a check message that is still in a queue or by the next write to the partition
  (J-9), so "kept but inert" does not exist within the J-rules. The restore counts them in
  `RestoreResult.OutboxRowsDropped` and reports a warning; what those jobs should have done is for a person to decide.
  The same holds for the jobs of a large unit of work that was committed and not applied at T (SPEC U-18). They are
  not rows yet but lie in the journal of the unit, and completing the unit would write them. So the restore writes
  the journal row of a committed unit with the column `NoJobs`, and whoever applies the batches of such a unit
  leaves out the rows of its jobs (SPEC U-14): the restore itself (BK-66), or a read, a write or a check message of
  an app that runs while the restore is interrupted. The mark is on the row from the first moment the row is in the
  table, so there is no point at which a crash leaves a job that can be sent. The restore counts these jobs with the
  others, from the journal blob of the snapshot: the rows of jobs in the batches that were not applied at T. Those
  of applied batches are rows in the snapshot and are counted there, so no job is counted twice (in a `Fuzzy`
  snapshot, whose journal row and rows can come from different moments, the count is as exact as the snapshot).
  An instance with a version of the library that does not know the column would write the rows. It must not run
  before the restore has completed; no instance should, and the marker tells when that is (BK-32).
  Blobs that no captured row refers to (overflow blobs without a note, files without a tracking row that appeared
  during the capture) are not in a snapshot and so do not come back.
- **BK-37** Verification compares every restored table row by row with what the snapshot says it must hold (keys,
  columns, types, values), and every blob by name and size. A difference fails the restore with
  `RestoreVerificationException`; the marker stays `Restoring`. It is made when all rows and blobs are written and
  before anything else changes them (BK-66).
- **BK-38** The counts of repairs are the rows the comparison added or removed. Gate and journal, which every batch
  to a partition of a table with large units carries (SPEC U-9), are not counted.
- **BK-39, BK-40, BK-41** `CheckIntegrityAsync` on live storage, `IRestoreParticipant` and the start guard are not
  built (phase 2). The marker exists and is in `GetStateAsync().Restore`; an app can check it at its start itself.
- **BK-66** A restore has two phases, and its marker (BK-32) tells which one it is in.
  **Writing:** blobs and rows are written (BK-33) and compared with the snapshot (BK-37), with the blobs that rows
  refer to (BK-38). A difference ends the restore here with `RestoreVerificationException`, before anything else has
  changed the storage. If nothing differs, one write puts the counts of the comparison into the marker (rows, blobs,
  jobs dropped, in outbox rows and in the journals of units, locks released); from this write on the restore is
  completing.
  **Completing:** units of work that were committed and not applied at T are completed (SPEC U-20), without their
  jobs (BK-35), then every registered store is compared with its index rows and repaired (BK-38). These steps change what was restored. The
  storage then no longer equals the snapshot and is never compared with it again: a restore that is called again
  while completing writes and compares no row and no blob of the snapshot. It takes the counts from the marker and
  repeats the steps, each of which can be repeated: a batch of a unit is applied once whoever applies it (SPEC U-11),
  and the repair writes nothing where index rows fit their records. Every attempt compares every store, so the
  restore that completes has found all of them sound.
  The marker adds up what the attempts repaired, per store. It notes a store before the store is compared and the
  repairs when its comparison has ended, also when it ended because the store cannot be made sound. An attempt that
  dies in between takes its counts with it: the restore that completes then reports the warning `RestoreInterrupted`
  for that store, `IndexRowsRepaired` and `OtherRowsRepaired` may be too low, and with them the error of BK-38 about
  a consistent snapshot may be missing. The store is sound all the same.
  A store that cannot be made sound (BK-14: one unique value on two records) fails the restore with
  `RestoreVerificationException` while it is completing; a person resolves it in the storage and calls
  `RestoreAsync` again. BK-33 holds in both phases: until the marker is `Restored`, a restore of another snapshot is
  a `RestoreInProgressException`, and nothing may write to the storage but the restore and the person who resolves
  what it reports.
- **BK-42** Calls to the repository are repeated up to `RepositoryAttempts` (5) times with a growing delay
  (`RepositoryRetryDelay`, 2 s, doubled, with jitter). Timeouts are the duty of the repository implementation; calls
  to the source rely on the retry policy of the Azure SDK.
- **BK-48** Tables are read one after the other; blob copies run `MaxParallelism` (4) at a time. Parallel readers are
  phase 2.

### 17.2 The write stop (decision 2)

- **BK-49** A run can announce a **write stop**: a row in the state table with a start (`Notice`, default 30 s, after
  the announcement) and an end. `AddBackups` puts a gate in front of `IStorageBackend` and `IFileBackend`; from the
  start on, every write of rows, of long texts and of files **waits** until the row is gone or its end has passed.
  Writes do not fail, and no write path of the library changed. An instance looks for an announcement at most every
  half `Notice`, and only when it is about to write; an instance that waits looks every second.
- **BK-50** `BackupQuiesce.Mode`: `WhenNeeded` (default) announces the stop only after two passes differed, so a quiet
  night sees none; `Always` announces it before the first pass; `Off` never, and the gate does nothing.
- **BK-51** The stop is bounded by `BackupQuiesce.MaxDuration` (default 5 minutes): at its end writes go on, whatever
  happened to the run that announced it. Never stopped: reads; the locks and counters tables and tables included as
  volatile (they are not compared, BK-4, and lock holders must be able to renew); the state table. Uploads by signed
  link cannot be stopped. An instance that cannot read the state table writes on.
- **BK-52** A pass that, going by the duration of the pass before, cannot end within the stop is not started under
  it: the run withdraws the stop, reports `QuiesceWindowExceeded` and goes on capturing while the app writes (BK-9 to
  BK-14). The same happens when the end passes during a pass.
- **BK-53** The stop never decides about consistency. A snapshot is `Consistent` only by two equal passes and the
  closure check (BK-10, BK-11); an instance that ignores the stop (another version, a wrong clock) can make a snapshot
  `Fuzzy` but never wrongly `Consistent`. `Quiesced` in a snapshot says that both deciding passes ran under the stop.

Why it is in the MVP: with a nightly run and five minutes of acceptable downtime it turns "hope that nobody writes"
into a capture that converges, for the price of two decorators. Why it waits instead of failing: a few minutes of
waiting at night is what was accepted; an exception would need handling in every caller.

### 17.3 Repositories on dumb stores (decision 5)

- **BK-54** The repository is the port `IBackupRepository`: create an object, open it for reading, list by folder
  prefix (name, size, and modification time if the store tells it), delete. Nothing else is assumed: no conditional
  write, no atomic write, no rename, no copy within the store. A listing that follows a completed write shows the
  object. The conformance suite `BackupRepositoryConformanceTests` states the contract; every implementation runs it.
- **BK-55** The lock on such a store: a holder writes an object of its own, `locks/<expiry>-<holder>`, then lists the
  folder. If it sees a lock of another holder that has not expired, it deletes its own and has lost; two holders can
  both lose, never both win. The lock is renewed (new object, old one deleted) when a third of its lease
  (`RepositoryLockLease`, 30 minutes) has passed, and confirmed before the manifest is written; a run whose lease ran
  out commits nothing. The lock of a dead run blocks for the rest of its lease. Time is the library's clock.
- **BK-56** A manifest file is `{"manifest": {...}, "sha256": "<digest of the manifest text>"}`. A file that cannot
  be parsed was cut off by a write that did not complete: it is **not a snapshot**, is reported as
  `IncompleteManifest`, and is swept after the grace period. A file that parses but does not fit its digest is
  **damage**: it is reported, asking for it by id throws, and no prune deletes anything until a person has dealt
  with it (BK-26).
- **BK-57** File servers share one implementation: `FileSystemBackupRepository` on the five calls of
  `IBackupFileSystem` (list a folder, read, write, create a folder, delete). `LocalBackupFileSystem` is a folder.
  `FtpsBackupFileSystem` (package `Bfs.Seed.Storage.Ftps`, on FluentFTP) is **explicit FTPS**: AUTH TLS before
  the password, certificate and host name verified, data connections encrypted, no fallback to plain FTP, the
  password in no log or message. It uses one connection, one command at a time, with absolute paths below the base
  path. A file is uploaded under its own name and its size then asked from the server (STOR, SIZE): a size that does
  not fit fails the write, and BK-17 does the rest; temporary names and renames are not used, because the library
  already tells whole objects from parts by size and commits by the manifest alone. Before its first use in a process
  the server is tested (upload, list, read back, delete of a probe file), so that a host that does not behave fails
  the run at once, naming the step. It offers TLS 1.2 only by default (`FtpsBackupOptions.TlsVersions`): under
  TLS 1.3 uploads to the local test server hung at the end of data connections in several of 23 tests per run (none in two runs with TLS 1.2). An SFTP server would be one more implementation of `IBackupFileSystem`.
- Garbage is swept only when the store tells its age (BK-28): objects of unknown age stay, with a warning `NotSwept`.
  The age is the store's time stamp compared with the library's clock, so `SweepGrace` (48 hours) must stay far above
  any difference between the two clocks and any time-zone error of a server.
- A listing of a repository on a file server costs one command per folder; segments and blobs lie in up to 256
  folders each, so a run on FTPS spends a few hundred listings on reading the repository. That is the price of
  folders that stay small; it is paid once per run.

### 17.4 API as built

```csharp
services.AddSentinelStorage(...);                       // and the stores, as before
services.AddFtpsBackupRepository(o => { o.Host = ...; o.User = ...; o.Password = ...; o.BasePath = "backups/myapp"; });
// or AddAzureBlobBackupRepository(containerUri), AddLocalBackupRepository(folder),
//    AddFileSystemBackupRepository(...), AddBackupRepository(...)
services.AddBackups(o =>
{
    o.SourceId = "myapp-prod";                       // required: binds the repository to this storage (BK-20)
    o.Retention = new BackupRetention(KeepLast: 14, MaxAge: TimeSpan.FromDays(30));
    o.Quiesce.Mode = BackupQuiesceMode.WhenNeeded;      // MaxDuration 5 min, Notice 30 s
    o.IncludeTable("apptable").IncludeContainer("appblobs").Exclude("scratch*");
});

public interface IBackups
{
    Task<BackupResult> RunAsync(BackupRunOptions? options = null, CancellationToken ct = default);   // TimeBudget, Label
    Task<IReadOnlyList<SnapshotInfo>> ListAsync(CancellationToken ct = default);                    // newest first
    Task<SnapshotInfo?> GetAsync(string snapshotId, CancellationToken ct = default);
    Task<PruneResult> PruneAsync(PruneOptions? options = null, CancellationToken ct = default);     // DryRun = true by default
    Task<VerifyResult> VerifyAsync(string snapshotId, VerifyDepth depth = VerifyDepth.Listing, CancellationToken ct = default);
    Task<RestoreResult> RestoreAsync(string snapshotId, RestoreOptions? options = null, CancellationToken ct = default);
    Task<BackupState> GetStateAsync(CancellationToken ct = default);
}
```

`AddBackups` must follow `AddSentinelStorage` and the registration of the backends. `BackupResult.Status` is
`Succeeded`, `SucceededWithWarnings`, `Incomplete` (time budget), `Busy` or `Skipped` (a migration runs);
`BackupResult.Warnings` carries codes (`Fuzzy`, `QuiesceWindowExceeded`, `Unlisted`, `Missing`, `Damaged`,
`MissingBlob`, `BlobChanged`, `RetentionExceeded`, `IncompleteManifest`, `NotSwept`, `Restore`, `RestoreInterrupted`, `BlobsLeftOut`); every warning is
also logged, and the outcome of the last backup, prune and restore is in the state table (`GetStateAsync`, BK-44).
Other options: `StateTable` ("sentinelbackups"; the app's identity needs it, Terraform creates it),
`MaxCapturePasses` (4), `MaxParallelism` (4), `SweepGrace` (48 h), `Unlisted` (`Warn`), `SegmentRows` (4096),
`RepositoryLockLease`, `RepositoryAttempts`, `RepositoryRetryDelay`. Exceptions: `BackupRepositoryException`,
`RestoreTargetNotEmptyException`, `RestoreInProgressException`, `RestoreIncompatibleException`,
`RestoreVerificationException`. Ports: `IBackupRepository`, `IBackupBlobCopier`, `IBackupFileSystem`,
`IBackupSource` (blobs and names of the source; `AzureBackupSource` by default).

### 17.5 Not in the MVP

Pins and `DeleteSnapshotAsync`; daily, weekly and monthly keeps; `CheckIntegrityAsync` on live storage;
`IRestoreParticipant`; the start guard; a console host; parallel table readers; outbox `Send`; single-table restore;
a run against the real FTPS host or a real Azure account; per-call timeouts of the library around the repository port
(the implementations have their own); Terraform for the state table.

### 17.6 Tests

`tests/Bfs.Seed.Storage.Tests/Backups`: the conformance suite of the repository port (fake, folder, Azure Blob
on Azurite, FTPS on a local test server); the run (scope, passes, fuzzy, budget, lock); the write stop with several
instances; faults (a crash before and after every call to the repository, lost answers of every write, writes cut
off, half and damaged manifests, lost and changed objects); retention and prune (including a crash at every call and
a seeded property test); restore (refusals, resume after a crash at every write, outbox, locks, migrations, orphans,
all column types, repairs); resume after a crash at every write while the restore completes large units and repairs
index rows, a store that a person has to make sound, and the jobs of the units it completes, which no check message
sends at any point (`BackupRestoreResumeTests`, BK-35, BK-66, on the fakes and on Azurite); and the restore drill end to end on the fakes, on Azurite and with the repository on FTPS. Tests name
their rule (`[Trait("Rule", "BK-n")]`). They use the fake clock and no real waiting. Azurite tests
need `SENTINEL_STORAGE_AZURITE=true`; FTPS tests need a local server and `SENTINEL_STORAGE_FTPS=127.0.0.1:<port>`.

## 18. Names, further containers and the newer shapes of storage (normative)

The library got `NamePrefix`, `NameSuffix` and `NameScope` (SPEC S), further containers of files (SPEC F-20),
confined stores and raw keys (SPEC K-10), indexes across partitions, sequences (SPEC R), expiry (SPEC E), raw
texts in the outbox (SPEC J-15) and the in-memory account (SPEC T) after section 17 was written. These rules say
what backups do with them. A **declared name** is the one the app uses (SPEC S-2); a **storage name** is the one
in the storage account (SPEC S-1).

- **BK-58** A backup reads and a restore writes under storage names, resolved from declared names as the stores
  resolve them (`StorageLayout`), so an environment never reads, overwrites or checks the tables and containers
  of another one in a shared account. This holds for the capture, the check for empty storage (BK-31), the
  comparison after the restore (BK-37) and the integrity check (BK-38). The write stop sits below the names and
  exempts the state table, the locks and the counters by their storage names (BK-51). A name in
  `IncludeTable`/`IncludeContainer` that the app declares is resolved the same way; any other is a storage name.
  `Exclude` and the `Unlisted` warnings use storage names.
- **BK-59** The manifest keeps for every table and container the declared name (`name`) and the storage name at the
  capture (`storageName`; `SnapshotItem.Name` and `StorageName`). A restore goes by the declared name: it writes to
  the storage name the *restoring* configuration gives it. So a snapshot of prod is restored into staging by an app
  with the prefix of staging and a repository with the snapshot; a name the restoring app does not declare is used
  as it is. The restore logs every name that differs from the snapshot's. A manifest without `storageName` (written
  before this rule) is read as one whose names are equal. Blob objects in the repository are named by the declared
  container (BK-16), so changing the prefix does not copy every blob again.
- **BK-60** The check of BK-2 compares storage names. When `NamePrefix` or `NameSuffix` is set, names of other
  environments are not reported: with `NameScope.All` only names that start with the prefix and end with the suffix
  are checked; with `NameScope.Library` a name that is a table or container of the library (the state table
  included) under another prefix or suffix is left out, and every other name is checked as before. Without prefix
  and suffix nothing tells whose a name is: everything is checked, and `Exclude("stg*")` leaves other environments
  out.
- **BK-61** `BackupOptions.StateTable` is a table of the library: its storage name gets prefix and suffix with either
  `NameScope`. So the outcomes (BK-44), the restore marker (BK-32) and the write stop (BK-49) are per environment: a
  backup of prod never stops the writes of staging. A name that is no table name with prefix and suffix is a
  `StoreConfigurationException` at the first use of `IBackups` or of a write of the app. Create the table under its
  storage name.
- **BK-62** The containers of `SentinelStorageOptions.FileContainers` are in the scope with role `Files`, like
  `FilesContainer` (BK-1, BK-11): a snapshot holds their blobs that have a tracking row or were there before the
  capture. A tracking row names its container; a file that a record needs and that is missing makes the snapshot
  fuzzy and is reported as `container/name`.
- **BK-63** Sequences live in `CountersTable`, which is captured once, after the last pass over the records (BK-4).
  A sequence only grows, and a record gets its number before it is written; so the captured value of a sequence is
  at or beyond every number in a captured record, also in a fuzzy snapshot, and `NextAsync` after a restore never
  hands out a number a restored record uses. Recorded operation ids (SPEC R-4) come back, so a repeated call gets its
  range again. Numbers handed out after the capture are handed out again unless `RestoreOptions.SequenceJump`
  (default 0) is set: it is added to every sequence, at the price of a gap (as `FencingTokenJump`, BK-35, for
  locks; that one has a default because a gap in fencing tokens costs nothing). Counters are not changed.
- **BK-64** A table is captured and restored as a whole (BK-1): with the rows of other code beside confined stores
  (SPEC K-10), the partitions of indexes across partitions (`~i(kind)name`), the rows of expiry (`~x(kind)`, SPEC
  E-4) and expired records that were not purged. Raw keys need nothing: rows are stored under the keys they have.
  After a restore an expired record is invisible as before (SPEC E-2) and `PurgeAsync` removes it; index rows are
  not rebuilt but compared (BK-38), and a consistent snapshot needs no `ReindexAsync`. Outbox rows are dropped and
  counted (BK-35) for jobs and for raw texts (SPEC J-15) alike, but only in partitions of a registered store: a row
  of other code that looks like one stays. Stores are told apart by table, kind and, when confined, partitions
  (BK-38).
- **BK-65** `AddBackups()` is called last. With `AddSentinelStorageInMemory()` before it, backups work on the
  in-memory account: the Testing package registers `InMemoryBackupSource`, which lists the account and writes the
  overflow container as long values and every other container as files. If `IStorageBackend` or `IFileBackend` is
  registered again after `AddBackups()`, resolving `IBackups` throws `InvalidOperationException` naming the order,
  before any backend is created or called; otherwise backups would read the backend from before while the app
  writes to the new one.
- **BK-67** The containers of `SentinelStorageOptions.RawFileContainers` (SPEC F-33) are in the scope with role `Raw`. No row
  names their files, so a snapshot holds everything the listing after the last pass shows, and a missing file cannot be
  noticed. The files can be replaced and deleted at any time, so a name is not taken for a version: blobs are stored by
  their ETag (BK-16), and one that changed between listing and copy is listed and copied again. If it changes then too, the
  capture goes on with another pass (BK-11); a file that still changes in the last one is missing in the snapshot, which is
  `Fuzzy` and names it as `BlobChanged`. One that was deleted meanwhile is left out. With the
  write stop (BK-49) writes and deletes through `IRawFiles` wait until the raw containers are copied; without it they are as of
  shortly after the tables, each file by itself, so a record that holds the path of a raw file can name one that is newer or
  gone. Consistency (BK-10) says nothing about raw files. A restore brings back name, content and content type. A release that
  does not know the role restores such a container like an included one.
- **BK-68** Append blobs in containers in scope are backed up and restored as append blobs, with content, headers and
  metadata, so the app can go on appending. A snapshot holds the state of the listing: the bytes up to the listed length, which
  appending does not change. So a blob that grows while it is copied is captured, needs no further pass and does not make the
  snapshot `Fuzzy`. It is read in pieces of 4 MiB, and a piece the service refuses because of a write at that moment is
  read again, so a slow repository does not lengthen a read. If it was deleted, replaced or created again meanwhile, BK-67 applies as for block blobs; it is told
  by its kind, creation time and length. The listing in the snapshot marks append blobs (`"k":"append"`), and the manifest then
  has format 2: releases before 0.14.0 report such a snapshot as damaged, restore nothing from it and prune nothing while it
  exists, instead of restoring block blobs. Snapshots without append blobs keep format 1. Every state that is captured is an object of its own
  (BK-16), so a log that grows daily is stored whole for every snapshot. A sealed append blob comes back unsealed.
- **BK-69** Page blobs are not backed up. A run warns once per container in scope that holds some, with their number
  (`BlobsLeftOut`), also when it ends `Incomplete`. A container that holds page blobs only is not empty for a restore (BK-31).
- **BK-70** While the repository holds no snapshot, a prune keeps segments and blobs whatever their age: a first backup under
  a `TimeBudget` can take more nights than `SweepGrace`, and would otherwise lose what it copied first and never complete. With
  `MaxAge` they are swept at that age, so BK-27 holds. Once there is a snapshot BK-26 applies again: when a later addition
  takes longer than `SweepGrace` over several runs, raise it.

Tests: `BackupNameTests` (BK-58 to BK-61), `BackupShapeTests` and `BackupShapeFakeTests` (BK-62 to BK-64, drills
per shape on the fakes, with short pages and on Azurite), `BackupInMemoryTests` (BK-65),
`BackupRawFileTests` and `BackupRawFileAzureTests` (BK-67), `BackupBlobKindTests` and `BackupBlobKindAzureTests` (BK-68, BK-69),
`BackupPruneTests` (BK-70).
