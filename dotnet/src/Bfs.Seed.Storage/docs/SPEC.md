# Bfs.Seed.Storage: behaviour

The public API in `src/Bfs.Seed.Storage` is the contract: signatures and doc comments are binding and do
not change. This document adds the behaviour. Rules are numbered so tests and feedback can name them.
Where API comments and this document are silent, behaviour is undefined and is not tested.

## B. Backend

- **B-1** All storage access goes through `IStorageBackend`. Its doc comments define it.
- **B-2** A backend rejects batches that are empty, over 100 operations, over several partitions, or that name a
  row twice, and column values of types not listed at `TableRow`. The library never sends such a batch.
- **B-3** Limits of Table Storage the library must respect: a string column holds at most 32,768 UTF-16
  characters, a byte[] column 65,536 bytes, a row about 1 MiB, a batch 4 MiB, a key 1,024 characters without
  `/ \ # ?` and control characters, a date at least 1601-01-01, a filter 15 comparisons. For the sizes of rows and batches
  count two bytes per character of names, keys and text, 4/3 of the length of byte arrays, 16 bytes for any other value.
  A batch is sent as JSON: there, count 6 bytes for every character of text, names and keys that is not an ASCII letter, digit, space or one of
  `- _ . , : ; / ( ) =`, and 2 for the others. A filter is at most 8,000 characters after URL encoding. Longer
  conditions, and those beyond 15 comparisons, are split over several queries or evaluated by the library.
- **B-4** Query pages may be short or empty although a continuation follows.
- **B-5** `AzureStorageBackend` implements the port on `SeedStorageClients`: tables and containers through
  `GetTableAsync`/`GetContainerAsync`, `RowOperationException` for 404, 409 and 412 with the right index, other
  `RequestFailedException`s unchanged. A continuation is an opaque string.
- **B-6** Exceptions of the backend other than `RowOperationException` pass through the library unchanged.
- **B-7** A cancelled token cancels the operation with `OperationCanceledException`.
- **B-8** A backend call can throw although it took effect (a lost answer). `RowOperationException` is certain: nothing was
  written. After any other exception from the write of a record, also cancellation, the library reads the row again before it undoes
  anything that belongs to the write (overflow blobs, claims, rows of N-7, files). If the write took effect, it keeps
  them; if it cannot find out, it leaves them in place. The exception passes through either way (B-6). Reading again and cleaning up
  do not use the caller's cancellation token.
- **B-9** `GetColumnsAsync` and `QueryColumnsAsync` are `GetRowAsync` and `QueryRowsAsync` for a caller that needs only the columns it
  names: the same rows, order, pages, continuations, keys and ETags, but a row may come without the columns that are not named. A named
  column that a row does not have is absent, as always; an empty list asks for keys and ETags only; the filter sees every column, named
  or not. Their default implementations return whole rows, so a backend written before them stays correct, and the library relies on
  nothing but the columns it named. `AzureStorageBackend` sends the names as `$select`, together with `PartitionKey` and `RowKey`. The
  library continues a query only with the columns it started with.

## M. Mapping

- **M-1** Supported types: classes and records with a primary constructor, with settable or init properties, or
  both. Constructor parameters match properties by name, ignoring case. Public readable properties with a setter
  or a matching constructor parameter are stored; computed ones are not.
- **M-2** Native columns: `string`, `bool`, `int`, `long`, `double`, `Guid`, `DateTime`, `DateTimeOffset`,
  `byte[]`. Stored as text: `decimal` (invariant, exact), enums (member name), `DateOnly` (`yyyy-MM-dd`).
  `TimeSpan` is stored as `long` ticks. Nullable forms likewise. Every other type is stored as JSON text.
- **M-3** Every value survives a round trip. `DateTimeOffset` returns the same instant with offset zero.
  `DateTime` returns as UTC: local times are converted, unspecified ones are taken as UTC.
- **M-4** The column name is the property name, or that given to `Column`.
- **M-5** Null is stored as no column. A missing column reads as the default value of the constructor parameter
  if it declares one, otherwise as the property's initializer value, otherwise as `default`. If that default is not null, a null
  is also noted in a library column (name starting with `_`), so that it survives the round trip (M-3).
- **M-6** Text longer than 32,768 characters and byte arrays over 65,536 bytes go to a blob in
  `OverflowContainer` and are restored on every read. If the row would still exceed 1 MiB, more columns do,
  largest first. The caller notices nothing. The blob is written before the row. After a replace or delete the
  old blob is deleted; after a failed write the new one is. Failing to delete a blob never fails the operation.
  A read whose blob a concurrent write has deleted reads the record again.
- **M-7** A date before 1601-01-01 in a `DateTime`/`DateTimeOffset` property is an `ArgumentException` that names
  the property; nothing is written.
  So are NaN and infinities in a `double`. So are, inside a value stored as JSON (M-2: a `float` or `char` property,
  lists, dictionaries, nested records): NaN and infinities in a `float` or `double`, with the default `JsonOptions`;
  and half a surrogate pair (a high surrogate without a low one behind it, or a
  low one without a high one before it) in a string, a `char` or a dictionary key, because JSON text cannot keep it
  (M-3). A `string` property, key or partition is not stored as JSON and keeps half surrogate pairs. Conditions never
  compare values stored as JSON on the server (Q-3, Q-4), so a constant in a condition is not rejected for this.
- **M-8** Key and partition properties are stored as columns too. If such a column is missing on a row (a table
  from before this library), the property is restored from the key.
- **M-9** Invalid declarations, reported by `AddStore`: no partition; no key; key, partition or index on a
  property that is ignored or of a type not listed at `Key`; invalid table name (letters and digits, 3 to 63,
  letter first); a column named `PartitionKey`, `RowKey`, `Timestamp` or `ETag`, two properties in one column,
  or a column name starting with `_` (reserved for the library); two indexes with one name; an expression that is
  not a plain property; a type registered twice; two types without a kind, or with the same kind, in one table;
  a column name that is not ASCII letters, digits and `_` starting with a letter, the
  default name of a property included (`Größe` needs `Column`);
  a kind that is not 1 to 50 letters and digits; `normalize` on a property that is not a string; a type that
  cannot be constructed.
- **M-10** Enums match their names ignoring case on read. Whether conditions find text in another case is undefined.
  A combination of flags is stored as its names joined by `, ` (`"Read, Write"`), a value without names as its number
  in text (`"16"`); both read back, the names in any order and case (`"write, READ"`).
- **M-11** `Column(property, ColumnEncoding)`, `Column(property, IColumnCodec<TValue, TColumn>)` and `Json(property, options)` replace the storage
  of M-2 for one property; each combines with a column name (M-4). Invalid declarations, reported by `AddStore` (M-9): a second encoding for
  one property; one for a property that is not stored, is part of the key or partition, or holds file references (F-7); `EnumAsInt` on a
  property that is not an enum, or an enum of `ulong`; `DecimalAsDouble` on one that is not `decimal`; JSON options on a property that M-2 does
  not store as JSON; null options or a null codec; a codec whose `TValue` is not the type of the property without `Nullable`, whose `TColumn`
  is not `string`, `bool`, `int`, `long`, `double`, `Guid`, `DateTime`, `DateTimeOffset` or `byte[]`, or whose `Comparisons` is undefined,
  other than `None` for `byte[]`, `Order` for `bool` or `Guid`, or `Order` for a `TValue` without `IComparable`. Index properties may have
  an encoding: index rows, their order (K-4, I-2) and unique comparisons depend on the value, not on the column.
- **M-12** `EnumAsInt` stores an enum as its numeric value, undefined values included: in an `int` column, for enums of `uint` and `long` in a
  `long` column. `DecimalAsDouble` stores a decimal as the nearest `double`; a value that does not come back equal is an `ArgumentException`
  naming the property, and nothing is written (as M-7). The scale (trailing zeros) is not kept; zero is stored as 0.0. Equality, ranges and
  `Contains` on such properties are sent to the server as numbers (Q-4); for `DecimalAsDouble` only with a constant that a double holds
  exactly, otherwise the library evaluates the condition.
- **M-13** A codec never sees null (M-5). The library writes `Encode(value)`; null is an `ArgumentException` naming the property, and other
  exceptions of `Encode` pass through; in both cases nothing is written, claims are released (I-11) and new blobs deleted (M-6). The column
  value is checked as M-7 says for `TColumn` and overflows as M-6 says if it is text or `byte[]`. Reading converts the column to `TColumn` as
  M-2 reads a property of that type, then calls `Decode`; a `FormatException`, `InvalidCastException`, `OverflowException` or
  `ArgumentException` there is an `InvalidOperationException` naming the property. M-3 holds if `Decode` inverts `Encode`; the library does
  not check that. Conditions: with `Comparisons` `None` the library evaluates them as C# does; with `Equality`, `==`, `!=` and `Contains`
  use `Equals` and are sent to the server with the encoded constant, other comparisons are evaluated by the library as C# does; with `Order`
  ranges use `IComparable` and are sent too. `StartsWith` on a property with an encoding or codec is evaluated by the library, and so is a
  condition whose constant `Encode` rejects. Q-4 applies: conditions that null or the default value fulfils are evaluated by the library.
- **M-14** `Json(property, options)` serializes and deserializes that property with the options instead of `JsonOptions`, also in overflow
  blobs (M-6); other properties keep `JsonOptions`. A nested object is so stored as one JSON document column with its own naming and
  converters, e.g. PascalCase for rows that other code reads. Text with half a surrogate pair is rejected under these options too (M-7).
- **M-15** Reading is lenient toward the other encoding: an `EnumAsInt` property reads member names (M-10) and numbers in text, a
  `DecimalAsDouble` property decimal text and integers, a property without encoding an int column for an enum and a double column for a decimal.
  A double column becomes the decimal of its shortest round-trip text on every target framework (P-1). Writes always use the declared
  encoding, so any write converts the row. Server-side conditions (M-12, M-13, Q-4) compare in the declared encoding and miss rows still in the
  other one, as Azure matches no column of another type; rewrite such rows, e.g. with a migration that modifies every record, before
  relying on such queries. Index rows depend on the value and are not affected (G-5 builds them for rows in either encoding).
- **M-16** Also reported by `AddStore` (K-7 to K-11): `PartitionFormat`, `KeyFormat` or a prefix for `ConfineToPartitions`
  without `RawKeys()`; `RawKeys()` with `Kind`; `RawKeys()`, a partition, a key or `ConfineToPartitions` declared twice; a raw
  partition or key of several properties without a format; a format that is null, has no place for each property, has
  places not named `{0}`, `{1}`, ... in this order, an unclosed place, a `}` that is not doubled, two places without text between them,
  text that no key may contain (K-7) or a format the type of its property does not take (K-8); a `SinglePartition` that no key
  may be (K-1, K-7); `ConfineToPartitions()` on a store whose partitions have nothing in common (neither `SinglePartition` nor a
  `PartitionFormat` that starts with text); a prefix that is empty, that no key may start with, that is combined with
  `SinglePartition`, or that no partition of the `PartitionFormat` can start with; stores that may not share a table (K-11).
  The message names the type.
- **M-17** Also invalid, reported by `AddStore`: an index over several properties (`x => new { x.A, x.B }`) that names a
  property twice or contains anything but plain properties of the types of I-3; `normalize` (also `IndexOptions.Normalize`,
  I-29) on an index without a string property, or on `IndexEach`; `IndexOptions` that are null; `IndexEach` on a property that is not a collection of a type listed at `Key`
  (a `string` is not a collection here), that is ignored, or with `Descending` or `KeysDescending`. Names: an index
  over several properties is called by their names joined with `_` unless it has a name; M-9 applies to that name, also
  between indexes of different scope.

## K. Keys

- **K-1** A key part that is null, an empty string or whitespace only (every character is whitespace by
  `char.IsWhiteSpace`, e.g. space, tab, line breaks, U+00A0, U+2028, U+3000; U+200B and U+FEFF are not, they are keys like
  any other, K-2) is an `ArgumentException`, as is a key with
  the wrong number of parts, a part of a type that does not fit the property, or a key over 1,024 characters after
  encoding. `int` is accepted for `long` properties.
- **K-2** Any other string works as a key part, including `/ \ # ? % ' | ~`, line breaks, umlauts and emoji.
  Different keys never collide, e.g. `("a|b","c")` and `("a","b|c")`, or `"a/b"` and `"a%2Fb"`.
- **K-3** In a store without a kind, a single-part string key or partition of letters `A-Z a-z`, digits and `- _ . @` is stored verbatim as
  RowKey/PartitionKey, so existing tables can be adopted. Other encodings are internal.
- **K-4** Record keys order by their parts: numbers (negative ones too) and dates by value, `false` before
  `true`, strings ordinally if they consist of the characters of K-3. The order of other strings is stable but
  undefined. Enums order by name.
- **K-5** Row keys starting with `~` are reserved for the library. Records of other kinds and index rows never
  show up in a store's results, neither do rows with reserved keys.
- **K-6** String keys are case-sensitive.
- **K-7** A store declared with `RawKeys()` reads and writes PartitionKey and RowKey as they are: the text of the key is the key,
  so rows that other code wrote are found, changed and deleted in place, and rows the store writes are found by that code. A raw
  key is refused with an `ArgumentException` before any backend call, never by the backend, if it is empty or whitespace (K-1), has
  more than 1,024 characters, contains `/ \ # ?`, a control character (U+0000 to U+001F, U+007F to U+009F) or half a surrogate
  pair, or starts with `~` or a character behind it (all non-ASCII characters; the keys from `~` on are reserved, K-5). Everything
  else is allowed, also `| : ; , ( ) % ' +`, spaces, and umlauts or emoji behind the first character. K-2 and K-3 do not apply. A
  condition with a value that no key can have matches nothing and does not throw. Indexes, unique indexes of both scopes, `TrackAdded`, units of
  work, overflow, files, `ModifyAsync`, migrations and `ReindexAsync` work as in other stores; their rows are reserved rows (K-5,
  I-10, N-7) and never collide with a raw key. A raw store has no kind.
- **K-8** A raw partition or key of one property is its text. Of several properties, or with text around one, it is composed by
  `PartitionFormat` / `KeyFormat`: literal text with a place `{0}`, `{1}`, ... per property in this order (`{{` and `}}` for the
  characters), with text between two places. A string part is written as it is; a part followed by text must not contain that
  text in a way that would move the end of the part (`ArgumentException`), the last part may contain anything a key may. Other
  types are written invariantly: `Guid` as `D` (or `{0:N}`), `int` and `long` as digits (or `{0:D19}`, a width up to 99), `bool` as
  `True`/`False`, enums by name, `DateOnly` as `yyyy-MM-dd`, `DateTime` and `DateTimeOffset` in UTC as
  `yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'`, or in a custom format of at least two characters that writes no forbidden character. `In`, `GetAsync`
  and `Key.Of` take the parts, not the composed text (K-1). On read the parts are taken from the keys (M-8): a key is split at the
  first occurrence of each text and must be exactly what the format writes for the parts found, otherwise the key properties keep their
  default values, like any missing column (M-5).
- **K-9** Raw keys order ordinally by their text (UTF-16 code units), within a partition and across partitions (Q-6); K-4 does
  not apply, so numbers order by value only with a width and dates only in a sortable format. `OrderBy` a key property is allowed
  only where that order is the order of the property: a key of one string property without text behind it; otherwise it is a
  `NotSupportedException` (Q-5). Conditions on key properties return what they say whatever range the library reads for them;
  Q-7 holds for equality on all parts (`PointRead`) and for equality, ranges and `StartsWith` on leading parts (`KeyRange`).
  Cursors and paging work as in Q-8 to Q-16.
- **K-10** `ConfineToPartitions()` confines a store to its partitions: the one of `SinglePartition`, or those starting with the
  leading text of its `PartitionFormat`; `ConfineToPartitions(prefix)` to the partitions starting with a prefix (raw keys only).
  Queries, scans, `CountAsync`, `NewestFirst`, `ReindexAsync` (its count included) and migrations then read and write only rows of
  these partitions and the store's own reserved rows; all other rows of the table are never read into results, changed or
  deleted, whoever wrote them. A partition outside the confinement is an `ArgumentException` at `In`, at every write and in a
  unit of work, before any backend call; a condition on it matches nothing; a cursor that stands outside ends the query with an
  empty last page. Confinement changes no key and no reserved row: it can be added to or removed from a store without a data migration.
- **K-11** Several stores share a table if their rows cannot be confused: stores with different kinds as before (K-5); stores
  without a kind, with the same kind, or where one has raw keys, only if both are confined (K-10) to partitions that cannot
  overlap (two different single partitions, a single partition that does not start with the other's prefix, two prefixes of which
  neither starts with the other). Two such stores of the same kind (or both without one) cannot both use
  `TrackAdded(acrossPartitions: true)`, and their global unique indexes need different names. A confined store also shares its
  table with rows of other code outside its partitions. Violations are reported by `AddStore` (M-16) and name both types.
- **K-12** Raw and encoded keys are different keys for every key that K-3 does not store verbatim: switching a store with data
  between them is a data migration (copy every record), and the store finds none of the old rows before. Changing a format (K-8) is one too.

## W. Single writes

- **W-1** Add, Replace, Upsert, Modify and Delete behave as documented on `IStore<T>` and `IPartition<T>`. The
  returned ETag is current and can be used for the next write.
- **W-2** In a store without indexes, Add without overflow is one backend call. So is Replace if no property of the
  type can overflow (no string, byte[] or JSON property besides keys); otherwise Replace reads first, to find old blobs.
- **W-3** `ModifyAsync` makes at most 5 attempts, then throws `ConcurrencyException`. Each attempt gets freshly
  read data. If the callback returns null, the result is the record as read. If the record vanishes in between, the result is null. A changed key or partition is an
  `InvalidOperationException` and nothing is written. An exception from the callback passes through.
- **W-4** `ModifyAsync` keeps columns of the row that belong to no property. Replace and Upsert do not.
- **W-5** Upsert and unconditional Delete succeed despite concurrent changes, making up to 5 attempts where index
  rows require it, then throw `ConcurrencyException`.
- **W-6** `default(ETag)` in Replace or Delete is an `ArgumentException`. `ETag.All` in Replace requires only that
  the record exists.
  Delete with an ETag returns false if the record is gone; in a unit of work that is a `ConcurrencyException`.
- **W-7** A null value is an `ArgumentNullException`.

## U. Units of work

- **U-1** All writes of a unit of work, with all index rows, commit in one `ExecuteAsync` call, across kinds.
- **U-2** Conflicts throw the exception of the single write, naming the record that failed, and nothing is
  written.
- **U-3** At most 100 row operations including index rows; more is `UnitOfWorkTooLargeException` before anything is
  written. If overflow cannot avoid a batch over 4 MiB, more values overflow until it fits.
  Counted as B-3 counts a batch, largest first, over all records of the unit of work: every `string`, `byte[]` and JSON
  value that is no key or partition property and takes more room than the note that names its blob (about 80 bytes),
  however small. Keys, key and partition columns, other values, index rows and the messages of jobs (J-8) stay in the
  batch. Records alone always fit then: 100 of them with keys and partitions of 1,024 characters take about 2.6 MB. If
  the batch is still over 4 MiB (long keys together with large job messages, or hundreds of columns that cannot
  overflow), the commit is an `InvalidOperationException` that names the size; nothing is written.
- **U-4** A value of another partition is an `ArgumentException` at the call; a type not registered or of another
  table an `InvalidOperationException` at the call; a second write to the same record an
  `InvalidOperationException` at the call.
- **U-5** An empty commit does nothing. After a commit, successful or not, the unit of work is finished: every
  further call is an `InvalidOperationException`.
- **U-6** Two records can swap values of a unique index of scope `Partition` in one unit of work, and one can take
  the value another gives up or is deleted with.
- **U-7** Upserts and unconditional deletes in a unit of work retry like W-5; conflicts of other writes in it do not
  retry.
- **U-8** `StoreBuilder<T>.LargeUnitsOfWork()` lifts U-1 and U-3 for the table of the type: a unit of work there may
  hold more row operations than one batch. One declaration holds for every type of the table. Tables without it behave
  exactly as before, call for call. In a table with it, a unit of work that fits one batch (U-9) still commits in one
  `ExecuteAsync` call as in U-1; a larger one is a *large unit* and commits as in U-10 to U-14. The caller does not
  choose. U-2 and U-4 to U-7 hold for large units too; so do I, M-6, F and N-7 (claims, blobs, tracking rows and
  creation-order rows are prepared before the commit point and settled after the unit is applied), and the creation
  order of N-2 is the order of the calls across all batches.
- **U-9** In a table with large units every partition that was written holds two reserved rows (K-5): a *gate* and a
  *journal*. Every write batch of the library to such a partition carries one more operation, a conditional write to
  the gate, and the first write of a partition creates gate and journal in its batch after one rejected attempt and
  one read. A single batch therefore holds at most 98 row operations of the caller's writes, index rows and jobs; a
  unit of work beyond that is a large unit. Writes to other partitions of the library (claims, creation order across
  partitions, markers) are unchanged.
- **U-10** A large unit first locks its partition: one batch removes the gate and marks the journal as locked. From
  then on no other write of the library to the partition gets through (U-16). Inside the lock it reads every record it
  writes and every index row it changes, and checks all conditions: an `Add` of a key that exists is a
  `DuplicateKeyException`, a stale or missing ETag a `ConcurrencyException`, a unique value taken a
  `UniqueConstraintException`, each naming its record (U-2). A unit that fails here, is too large (U-12) or is cancelled
  has written nothing to the partition but the lock, which it gives back in one batch; claims, blobs and tracking rows
  it prepared are released as after any failed write.
- **U-11** The commit point is one conditional write to the journal row, after the operations of the unit were stored
  in a blob named `unit-<id>` in `OverflowContainer`. Before it the unit is absent, behind it it will be applied
  completely (U-14) and `CommitAsync` no longer observes the cancellation token. The operations are applied in batches
  of at most 100, a record together with its index rows where a batch can hold them, cut by size as in B-3; every batch
  also advances a position in the journal row, conditionally, so each batch is applied exactly once whoever applies
  it. The last batch puts the gate back and makes the journal idle. `CommitAsync` returns when the unit is applied. If
  the answer of the commit write is lost and the journal cannot be read, the exception passes through and the unit is
  committed or absent, never partial (B-8); claims, blobs and files then stay in place.
- **U-12** A large unit holds at most 5,000 row operations and 32,000,000 bytes counted as in B-3; more is
  `UnitOfWorkTooLargeException` with nothing written. It stays within one partition (U-4). There is no unit of work
  across partitions or tables. Everything else a write does holds for a large unit as for a small one: indexes of every
  kind and scope (I-23, I-25: their rows across partitions are written before the commit point and settled after the
  unit is applied), `TrackAdded` and `TrackAddedAt` (N-7, N-11, N-13), expiry (E-4; an expired record in the way is
  purged first, for which the unit gives its lock back and starts again, E-3), files, long values, jobs and
  `EnqueueRaw` (J-15), raw keys and confinement (K-7, K-10).
- **U-13** The lock of U-10 is a lease: `LargeUnitLease` (default 1 minute) from `TimeProvider`, renewed by its unit
  whenever a third of it has passed between two steps of the preparation. A lock that is older is taken over by the
  next writer or by `RecoverAsync`: one batch puts the gate back. The unit that held it then fails at its commit
  write with `PartitionBusyException` and has written nothing; clocks are not trusted for that, only the conditional
  write.
- **U-14** A committed unit is rolled forward, never back. Whoever meets it - a write, a read (U-15), `ReindexAsync`,
  `RecoverAsync`, of any instance, also several at once - applies the batches that are left and opens the gate. Nothing
  can fail there: the operations are unconditional, and a row to delete that somebody removed past the library counts
  as deleted. A crash, a lost answer or a cancellation at any call leaves the unit either absent or committed, and a
  committed one is complete as soon as anybody touches the partition or runs `RecoverAsync`. A journal row with the
  column `NoJobs` belongs to a unit that a restore wrote (BK-35): its batches are applied without the outbox rows of
  its jobs, so these jobs are never sent. Only a restore writes the column, and it goes when the unit is complete.
- **U-15** No read of one partition returns a large unit half applied: `GetAsync`, `GetManyAsync`, the read of
  `ModifyAsync`, `FindByUniqueAsync` (also across partitions, for the record it returns), `LatestAsync` of a
  partition, and `ToListAsync`, `FirstOrDefaultAsync`, `CountAsync`, `PageAsync` and `PageAtAsync` (Q-17; page and
  total come from one state) of a partition query, also of one made with `Select` (Q-26) and of one with `MaxScanned`
  (Q-29). Such a read
  costs one more point read (the journal row, after the data); an instance's first read of a partition costs two. If
  a unit was committed meanwhile, the read completes it (U-14) and runs again; after 20 attempts it is a
  `PartitionBusyException`. A unit that only prepares (U-10) does not delay reads: they return the state before it.
  The journal row is read as a whole row whatever a query selects, and no row of a record carries anything of the
  protocol, so `Select` reads no column for it (Q-27). What a scan budget makes of a read comes from one state like
  any result: a page that the budget ends with its cursor (Q-30), and the `ScanBudgetExceededException` of Q-31, which
  is thrown only if the read that counts exceeded the budget. Rows that lie in the partition only while a unit is half
  applied therefore never use up a budget. A read that runs again has its whole budget again (Q-29).
  Not covered: `AsAsyncEnumerable`, also of a query with `Select`, completes a committed unit before it starts but may
  show one that commits while it streams, page by page; `QueryAllPartitions` on every path - a scan, the partitions of a range or of a confined store
  (Q-21, Q-22), an index across partitions (Q-20), also with `PageAtAsync` and `DeleteAllAsync` (Q-23) - and
  `LatestAsync` across partitions read past the protocol and may show a unit half applied until it is complete; each
  record they return is one the unit wrote or one from before it, never a mix. Pages of one query are separate reads.
  No query returns gate, journal or marker rows, also not of a store with raw keys (K-7).
- **U-16** A write that finds the gate closed has written nothing. If the unit under way is committed, the write
  completes it (U-14) and goes on; that is no attempt in the sense of W-3. If it is being prepared by another instance,
  the write waits, looking again every 250 ms, for at most `LargeUnitWait` (default 30 seconds, zero does not wait) and
  then throws `PartitionBusyException` (`Table`, `PartitionKey`); a lock past its lease is taken over instead (U-13).
  Large units wait for each other the same way, so they run one after another. A gate row that is missing although
  the journal is idle - removed past the library - is put back by the next write.
- **U-17** `ReindexAsync` writes to partitions of a table with large units behind the gate like any write (U-16) and
  completes a committed unit it meets; that holds for all it does there, also where it throws for records over the
  element limit (G-11). So does the purge of expired records (E-5, E-3), which is a delete through the write path. Rows
  in reserved partitions - claims, rows of indexes across partitions (I-25 to I-28), newest-first rows, expiry rows -
  are written past the gate, as they are written before and settled after any write. Gate and journal lie in the
  partition they guard and nowhere else: a store confined to its partitions (K-10) reads and writes the protocol rows
  of these partitions only, and no raw key can be one of them (K-7).
- **U-18** Where the library reads a record to decide about something outside its partition - whether the owner of a
  claim still has its value (I-10, I-11), whether a record still refers to a file (F), whether an outbox row exists
  (J-9) - it reads as in U-15. So a value, a file or a job of a committed unit counts from the commit point on, not
  from the batch that writes its row. Jobs of a large unit are sent after it is applied; J-9 holds with the commit
  point in place of the batch.
- **U-19** Before a unit locks, it writes a *marker* row in the reserved partition `~w` of the table, and removes it
  with its blob when it is over. `IUnitRecovery.RecoverAsync` goes through the markers of all tables with large units:
  it completes committed units (and returns their number), takes over locks past their lease, and removes markers and
  blobs of units that are over; a marker younger than `LargeUnitLease` whose unit is not under way is left for the
  next run. It never touches a unit that is being prepared within its lease, nor a marker for a partition that no
  store of the app can have (K-10): that unit belongs to other code sharing the table. Run it from a timer; without it, a
  committed unit of an instance that died stays until the next read or write of its partition, and readers across
  partitions (U-15) may see it half applied for that long.
- **U-20** Data and deployment. Declaring large units for a table with data needs no migration: gate and journal of a
  partition appear with its first write. From then on every app and instance that writes the table must declare it,
  before the first large unit runs: a writer without the declaration does not check the gate and can write into a
  unit that is being applied. Removing the declaration is safe once `RecoverAsync` has returned with no unit under way;
  the reserved rows then stay without effect. Stores of one app that share a table share the declaration (U-8), also
  confined ones (K-11). Names: gate, journal and markers lie in the table, the journal blob in `OverflowContainer`, both
  under their physical names (S-1). Backups: a snapshot holds a unit that was committed and not applied at T with its
  journal blob and the blobs of long values the journal names (BK-11), and a restore completes it before it checks the
  indexes (BK-38), which is no repair, each batch once also if the restore dies and is called again (BK-66), and without its jobs, which are dropped like every job that was not sent at T (U-14, BK-35); a unit that was only locked at T restores as the state before it, and its lock
  is taken over as in U-16. `LargeUnitLease` must be positive and `LargeUnitWait` not negative, otherwise a large unit is an
  `InvalidOperationException` at `CommitAsync`.

## I. Indexes

- **I-1** Index rows live in the partition of their record and change in the same batch as the record, for every
  write path including units of work (non-unique indexes of scope `Global`: I-25). After any completed or failed write, index and records agree.
- **I-2** A non-unique index also covers records whose value is null.
  Values order as key parts do (K-4). Every permitted record key works with every index, also one of 1,024 characters, and with `TrackAdded`.
- **I-3** Properties: the types listed at `Key`, and nullable forms. A non-null string may be empty or whitespace.
  A string longer than 256 characters after `normalize` is an `ArgumentException` for a unique index; for a
  non-unique one it works (the index may store a prefix). Characters are UTF-16 code units (`string.Length`): an emoji
  counts 2. Without `normalize`, `""` and whitespace-only strings are values like any other: two records cannot both
  have `""` in a unique index, and `" "` is another value than `""`.
- **I-4** Unique, scope `Partition`: a second record with the value in the partition is a
  `UniqueConstraintException` with the index name and the key of the record being written. Other partitions are
  independent. Null is exempt. Writing the same value back to the same record is no conflict.
- **I-5** Comparison is on the normalized value; the record keeps the original. `normalize` returning null or
  whitespace counts as null. Whitespace here: empty, or whitespace only as in K-1. Only a `normalize` makes a string
  null-like (I-3).
- **I-6** `FindByUniqueAsync` returns null for no match, also for null-like input after `normalize`. On `IStore<T>` it
  accepts only global indexes, on `IPartition<T>` both scopes; an unknown index or one of the wrong scope is an
  `ArgumentException`, as is a null value or one of the wrong type.
- **I-7** If both key and unique value are taken, `DuplicateKeyException` wins.
- **I-8** Two instances adding the same unique value at once: exactly one succeeds.
- **I-9** Changing a value frees the old one immediately for others, deleting a record too. Where B-8 or I-14 leaves a claim in
  place, it times out (I-11). So does a claim that parallel writes of the same record shared: none of them can know whether another
  still relies on it.
- **I-10** Scope `Global` is enforced by claim rows in reserved partitions of the same table (PartitionKey starting
  with `~`). Order: write the claim, commit the record, release the claim of the old value. The claim is
  conditional, so I-8 holds across partitions.
- **I-11** If the record write fails, the claims made for it are released. If the process dies in between, the
  claim remains: while it is younger than `ClaimTimeout` the value counts as taken, after that another record may take
  it over. A claim whose record has the value is never taken over, whatever its age. If half of `ClaimTimeout` has passed since
  the claim when the record is about to be committed, the claim is renewed first; if it was taken over, the write is a
  `UniqueConstraintException`.
- **I-12** The record a claim belongs to can always use it again, whatever its age, which renews it.
- **I-13** `FindByUniqueAsync` returns a record only if it exists and has the value now; leftover claims do not show.
- **I-14** Failing to release a claim does not fail the write.
- **I-15** Time comes from `TimeProvider`.
- **I-16** In one unit of work a global unique value cannot move between two records: `UniqueConstraintException`.
- **I-17** A unique index over several properties (`UniqueIndex(x => new { x.A, x.B })`, both scopes) makes their
  combination unique: I-4 to I-16 apply to the combination. A record with null in at least one of the properties (after
  `normalize`, which applies to every string property) is exempt, like a record with a null value in I-5. Combinations never
  run into each other: `("a,b", "c")` and `("a", "b,c")` are different.
- **I-18** A non-unique index over several properties (`Index(x => new { x.A, x.B })`) orders by the first property, then
  the next, each as in I-2 and K-4 with null last; `descending` reverses the values of all properties (null stays last in
  each); there is no direction per property. I-1 and I-2 apply: one row per record, also with null in any property.
- **I-19** Conditions use such an index if its first property is restricted (Q-7): equality on any number of leading
  properties and equality, a range, `StartsWith` or `Contains` on the next narrow the rows read; further conditions filter.
  A condition on a later property alone does not use it. A unique index over several properties is used only when every
  one of its properties is compared for equality with a value other than null.
- **I-20** I-3 for several properties: for a unique index the string values of all properties together may have 256
  characters after `normalize`, more is an `ArgumentException` naming the index; a record that is exempt is not limited.
  A non-unique index takes values of any length (it may store a prefix of the combination; results and order are those of
  the full values).
- **I-21** `FindByUniqueAsync` takes the values of an index over several properties as `Key.Of(a, b)` in the order of the
  declaration; I-6 and I-13 apply. Another number of values, a single value or a value of the wrong type is an
  `ArgumentException`.
- **I-22** `IndexEach(x => x.Tags)` indexes the elements of a collection property: a record is found under every distinct
  element that is not null; equal elements count once, null, an empty collection and null elements have no entry. The record
  keeps its collection unchanged. Elements are of the types listed at `Key` and compare as values do (K-4, K-6); long
  strings work as in I-3 for non-unique indexes.
- **I-23** A record may have at most 40 distinct elements in such an index; more is an `ArgumentException` naming the
  index and the limit, before anything is written.
- **I-24** The entries follow the collection in every write path (I-1): a write changes only the entries of elements that
  come or go. Within a partition each entry is one row operation of the batch and counts for U-3; with scope `Global` the
  entries are rows as in I-25 and do not count.
- **I-25** A non-unique index of scope `Global` (`Index(..., new IndexOptions { Scope = IndexScope.Global })`, also over
  several properties and for `IndexEach`) keeps one row per record and value in a reserved partition of the same table
  (PartitionKey starting with `~`, one partition per index; K-5). Any permitted partition and record key works. Records of
  such a store carry a creation token like in N-7. After any completed write, and after any failed, cancelled or
  interrupted one, every existing record is found through the index under exactly the values it has (I-2 included):
  a row is never missing, and rows that are left over do not show in results, counts or order.
- **I-26** These rows cannot change in the batch of the record. Rows for values the record gets are written before the
  record, in batches of their own that do not count for U-1 and U-3; failing to write one fails the write before the record
  (B-6). Rows of values the record gives up are removed after the record was written. If the record write fails, the rows
  written for it are removed, unless the record needs them by then. Removals are conditional: a write removes a row only
  if nobody has written that row since the write read or inserted it, so the loser of a race never takes a row of the
  winner, and a late removal never hides a record that has taken a value back. A record that is deleted and added again
  gets rows of its own.
- **I-27** Failing to remove a row does not fail the write (as I-14). A leftover row stays until `ReindexAsync`
  removes it; that removes only rows older than `ClaimTimeout` (I-15), because a younger one may belong to a write under
  way. A write that takes longer than half of `ClaimTimeout` between its rows and its record writes its rows again first.
- **I-28** `ReindexAsync` adds the rows of records that lack them, without disturbing writes that run at the same time,
  and removes leftover rows (I-27); G-5 applies. It also removes the rows of non-unique global indexes of the store's kind
  that the store does not declare any more (changed; before, they stayed): only rows that nobody has
  written for `ClaimTimeout`, each only as it was read, in batches. Rows of declared indexes, of other kinds in the table and all
  other rows are never touched by this. A run that fails, is cancelled or dies in between leaves the rest for the next
  run; the declared indexes are complete at every moment. As within partitions (G-10), the declaration of the instance
  that runs `ReindexAsync` decides: run it from the newest deployment.
- **I-29** `IndexOptions.Normalize` gives a non-unique index a function for its texts, as `normalize` gives a unique one
  (I-5, I-17): for both scopes and for an index over several properties, where it applies to every string property and the
  properties of other types are indexed as they are. The index holds, orders and finds what the function returns for the
  stored text; the record keeps the original. The function is not called for null, which stays null (I-2). If it returns
  null, the record is indexed under null. Unlike I-5, an empty or whitespace result is a value like any other (I-3). I-1,
  I-2 and I-25 to I-28 hold with the normalized values: a write that changes only the spelling of a text and not its
  normalized value changes no index row.
- **I-30** Normalized values order as other texts do (K-4, I-2): ordinally by the UTF-16 code units of what the function
  returns, null last, `Descending` reversed; records with the same normalized value come in key order (`KeysDescending`:
  descending; scope `Global`: partition, then key, Q-20). So with a function that folds case, `anna`, `Anna` and `ANNA` lie
  together in key order, before `bob`. The order is never linguistic: a function that returns `ä` puts it behind `z`.
- **I-31** The function must return the same result for the same text on every instance and in every deployment: nothing
  that depends on the culture of the thread, the time or other state. It is called before a write changes anything; an
  exception from it passes through and nothing is written. Texts of any length work as in I-3 and I-20 for non-unique
  indexes, counted after the function.
- **I-32** Adding `Normalize` to an index that has records, removing it, or changing what the function returns is a change
  of the index (G-10); the library cannot notice a changed function. Rows written before hold the values of before: until
  `ReindexAsync<T>` has run, a query through the index can miss such records and orders them by their old values, but never
  returns a record that does not match (Q-12). `ReindexAsync` writes the rows of the declared function and removes the
  others (I-28 for scope `Global`: those nobody has written for `ClaimTimeout`); a second run changes nothing (G-5). Run it
  when every writing instance has the new function, because an instance with the old one keeps writing rows of the old
  values. `normalize` of a unique index is unchanged (I-5, Q-7).

## Q. Queries

- **Q-1** Conditions: `== != < <= > >=`, `&& || !`, bool properties, `string.StartsWith(string)` and
  `StartsWith(string, StringComparison.Ordinal)`, `collection.Contains(x.Property)`, comparison with null,
  `string.Compare`/`CompareOrdinal`/`CompareTo` against 0, `HasValue`/`Value` of nullables, constants, captured variables and
  expressions without the parameter. `StartsWith` is ordinal in both forms, and strings compare ordinally.
- **Q-2** Results are those of C# semantics over the stored values, also where the server differs: `x.Name != "a"`
  includes null, `decimal` compares as a number, enums by value. The exception: a `DateTime` value in a condition is converted to UTC like a
  stored one (M-3), so that `x.CreatedAt > DateTime.Now` means what it says. Conditions that need `AllowClientEvaluation()` are excepted.
  A property compared with a constant of a wider type is converted to that type, as C# does it, and the constant is never
  narrowed into a match: for an `int` property, `x.Number < 1.5` matches 1 and not 2, and `x.Number == 4_294_967_297L`
  matches nothing. Where the library cannot evaluate such a comparison it is the `NotSupportedException` of Q-3, never another result.
- **Q-3** Everything else (`string.Contains`, other methods, members of JSON properties, two properties compared
  with each other) is a `NotSupportedException` naming the expression when the query runs, unless
  `AllowClientEvaluation()` was called.
- **Q-4** Conditions the server can evaluate are sent to it: equality and ranges on `string`, `bool`, `int`, `long`,
  `double`, `DateTime`, `DateTimeOffset`, `DateOnly`, and equality on `Guid`, enums and decimals. A condition that null or
  the default value of the property (M-5) fulfils is evaluated by the library instead, because rows without the column must be found too. With such a condition
  the backend does not return all rows of the partition. `Contains` with more values than one filter can hold is split;
  an empty collection matches nothing. Every filter is restricted to the keys of the store's kind.
- **Q-5** (Index here means a non-unique one.) Order without `OrderBy` is key order within a partition (K-4). `OrderBy` takes a single-part key property or the
  property of an ascending index, `OrderByDescending` the property of a descending index. Ties are in key order;
  nulls are last in both directions. Anything else, a second ordering, and ordering in `QueryAllPartitions` is a
  `NotSupportedException` at the call (indexes over several properties and descending keys: Q-18; `QueryAllPartitions` with a global index: Q-20).
- **Q-6** `QueryAllPartitions` without `AllowScan()` throws `ScanNotAllowedException` when run, unless Q-20 or Q-22 makes it bounded. With it
  the order is partition, then key (queries a global index serves: Q-20).
- **Q-7** Access path, first that applies: all key parts compared for equality: `PointRead`; `OrderBy` on an index: `Index`
  with it; a leading key part restricted by equality, range or `StartsWith`: `KeyRange`; an indexed property (unique of scope
  `Partition`, then non-unique, each in declaration order) restricted by equality, range, `StartsWith` or `Contains`:
  `Index`; otherwise `PartitionScan`. `QueryAllPartitions` is `PartitionRange` where Q-21 applies and no `OrderBy` names an
  index; otherwise `Index` where Q-20 applies; otherwise `TableScan`. Only conditions joined by `&&` at the top
  count. A unique index with `normalize` is not used for conditions; unique indexes only for equality and
  `Contains`. Non-unique indexes with a function: Q-33.
- **Q-8** An index query reads only the index range it needs and the records it names. The ETags it returns are those of
  the records.
- **Q-9** `PageAsync`: size 1 to 1,000, otherwise `ArgumentOutOfRangeException`. Pages are full except the last.
  The cursor is null exactly when nothing follows at that moment (with `MaxScanned`: Q-30). Following the cursors returns each record that
  exists throughout exactly once, in order, also if records are added or deleted in between.
  "Throughout" includes its place in the order: a record whose order value (the property of `OrderBy`/`OrderByDescending`)
  changes between two pages comes at its new place if that lies behind the cursor, also if an earlier page had it already,
  and not at all if it lies before the cursor. The other records are not affected. Key order and creation order (N-3)
  never change for a record.
- **Q-10** A cursor is opaque text without characters that need escaping in a URL. A malformed one or one of a query
  with other conditions, order or partition is an `ArgumentException`. The page size may change.
- **Q-11** `FirstOrDefaultAsync` and `PageAsync` stop reading when they have enough.
- **Q-12** A record that changes while an index query runs is returned in its current state if it still matches, and
  otherwise left out.
- **Q-13** Values in conditions cannot break out of the filter (quotes).
- **Q-14** Queries can be run repeatedly and derived from; `Where` on one does not change another. Captured variables are
  evaluated when the query runs.
- **Q-15** `CountAsync` counts the matches of the whole query.
- **Q-16** A cursor is self-contained: it works in a later request, in another process or instance and after a restart, does not
  expire, and can be used repeatedly. Nothing is kept in memory or storage for it. It is not a secret and not an
  authorization: a cursor changed by a client is an `ArgumentException` or yields another position in the same query, never a record
  outside its partition and conditions. This holds for `NewestFirst` and `LatestAsync` too.
- **Q-17** `PageAtAsync(pageNumber, pageSize, withTotal = true, maxSkip = 10_000)` (extension on `IStoreQuery<T>`)
  returns page `pageNumber` (from 1) of the query in its order, with `TotalCount` and `PageCount` (at least 1), in one
  pass. Table Storage cannot skip rows: the cost grows with the matches before the page, and with `withTotal` with all
  matches (as Q-15). Where a non-unique index within the partition expresses all conditions, matches outside the page cost
  only their index row, not their record, unless the store declares an expiry (E-2). `withTotal: false` stops after the page; `TotalCount` and `PageCount` are then
  null. A page behind the last is empty. `pageNumber` below 1, `pageSize` outside 1 to 1,000, a negative `maxSkip`, or a
  page that skips more than `maxSkip` matches is an `ArgumentOutOfRangeException` before anything is read. Q-6 and Q-12
  apply; a record deleted while the page is read is left out of the items but can still be counted in `TotalCount`. Unlike cursors (Q-9), page numbers shift when
  records come and go between two calls.
- **Q-18** `OrderBy(x => new { x.A, x.B })` takes the properties of an index over several properties, or its leading ones,
  in the order of the declaration; `OrderBy(x => x.A)` takes the index on `A` alone if there is one, otherwise the first
  index that begins with `A`, whose further properties then order the ties. `OrderByDescending` takes descending indexes
  likewise. With `KeysDescending` (`IndexOptions`) records with the same values come in descending instead of ascending key
  order (K-4; for keys of other characters the order is stable but undefined, as there). Q-8 to Q-16 apply to all of
  them; cursors of an index with `KeysDescending` are stable as in Q-9.
- **Q-19** `x => x.Tags.Contains(value)` on a property with `IndexEach` is a condition like those of Q-1 and uses that
  index (`Explain`: `Index`); results are in key order and Q-8 to Q-16 apply. Its negation is evaluated on the records.
  The elements cannot be ordered by (`NotSupportedException`). Without `IndexEach`, Q-3 applies as before.
- **Q-20** A non-unique index of scope `Global` serves `QueryAllPartitions` only: a condition on its first property
  (as in I-19, Q-19) makes the plan `Index`, reads only the rows of the matching values and the records they name, and
  needs no `AllowScan()`. Results are in index order: value, then partition, then key (with `KeysDescending` partition
  and key descending). `QueryAllPartitions().OrderBy(...)` is allowed for the properties of such an index (Q-18), with
  and without conditions; `PageAsync` and `FirstOrDefaultAsync` then read only as far as they need and need no
  `AllowScan()`, while reading all records without a condition on the index still does (Q-6). Queries within a partition do not
  use these indexes, neither for conditions nor for `OrderBy`.
- **Q-21** In `QueryAllPartitions`, conditions on the leading parts of the partition key restrict the partitions that are read, as Q-7 does for
  key parts: equality on any number of leading parts, then equality, a range or `StartsWith` on the next; `Contains` on the first part reads the
  partitions of each value. The path is `PartitionRange`, unless `OrderBy` names an index (Q-7). Results, order (partition, then key) and cursors are those of the `TableScan` of the same
  query; a cursor issued while such a query was a `TableScan` stays valid. Conditions apply to the values, not to the stored text: `StartsWith` on a string partition finds its
  values whether K-3 stores them verbatim or encoded. Not for a store with `SinglePartition`, and not with `NewestFirst` (N-8 reads its index).
- **Q-22** A `QueryAllPartitions` whose first partition part is compared for equality or with `Contains` reads only known partitions and needs no
  `AllowScan()`. With only a range or `StartsWith` on it, it can read any number of partitions and needs `AllowScan()` (Q-6). An empty
  list in `Contains` matches nothing (Q-4) but restricts no partition, so it needs `AllowScan()` too.
- **Q-23** `DeleteAllAsync` deletes every record the query matches as `DeleteAsync` of each record would: its index rows, unique values, overflow
  blobs, newest-first rows and files (F-9) go with it. It needs `AllowScan()` and `AllowClientEvaluation()` where reading needs them (Q-3, Q-6, Q-22).
  It holds at most 100 matches at a time and deletes those of one partition in batches (U-1); a batch that would exceed U-3 is split. It returns the
  number of records it deleted; one that someone else deleted meanwhile is not counted.
- **Q-24** A failure or cancellation of `DeleteAllAsync` passes through and leaves the batches committed before it. A batch whose
  answer was lost or that crashed after its commit leaves what a single delete leaves then (B-8): claims and rows of N-7, which do not show
  (I-13, N-7), and overflow blobs; its files go to the cleanup (F-11). Calling again, with the last cursor
  or without one, continues: what was deleted is not found again, and the result counts only what that call deleted. `MaxRecords` (at least 1,
  otherwise `ArgumentOutOfRangeException`) stops it after that many matches with a cursor; a result cursor is null when nothing matched behind the
  last match. `Progress` gets the running count and the cursor after every batch. The cursor is that of Q-9 and Q-10: a cursor of `PageAsync` of the
  same query works too, one of another query is an `ArgumentException`.
- **Q-25** `DeleteAllAsync` deletes a record only in the state it read. If it has changed since, it is read again and deleted if it still matches,
  otherwise it stays; after 5 changes in a row the `ConcurrencyException` passes through (Q-24). Records that are added or start to match while it
  runs may stay: stop writing first, or call again until it deletes nothing. In a table with large units of work its batches hold
  at most 98 operations (100 less gate and journal, U-9) so that a batch of records that fit commits in one call; one that still does not fit
  (records with very many index rows) is not split but commits as a large unit (U-8). It reads its records again inside its lock (U-10) and does
  not rely on what the query read: that may be the state before a unit which the delete itself had to complete first (U-16), and a record
  deleted in that state would leave the index rows of its new one behind.
- **Q-26** `Select(selector)` makes a query that returns the result of the selector for each match instead of the record, e.g.
  `Select(x => new { x.Id, x.Title })`, a type of the app, or one property of a reference type; `TResult` is a reference type (a single
  number needs `new { x.Count }`). The selector may read stored properties of the record (M-1) and compute with them and with captured
  values. Anything else it does with the record (a computed or ignored property, a field, the record as an argument or as the result) is a
  `NotSupportedException` at the call that names the expression; a null selector is an `ArgumentNullException`. The selector gets the
  stored values of these properties as a full read restores them: nulls and defaults for missing columns (M-5), long values (M-6),
  encodings and codecs (M-11 to M-15), keys from the key of the row where the column is missing (M-8). The record itself is not
  constructed for it, so no constructor or setter runs. A default that can be changed, such as the list of an initializer `= []`, is a
  copy of its own in every result, made as storing and reading the value makes one. One exception to "not constructed": a type whose
  constructor throws for what missing columns stand for (M-5: the defaults of its parameters, and `""` for texts without one), so that
  the library cannot learn in advance what its initializers give. There, for a row that lacks the column of a property the constructor
  does not take, the record is constructed from the columns of the constructor parameters of that row, as a full read does, and the
  property is read from it; the missing column of a constructor parameter reads as the default of the parameter. A selector that reads
  no property is allowed. If it returns null, `Stored.Value` is null. `ETag` is that of the record's row and `AddedAt` what the full read
  returns (N-1).
- **Q-27** A query with `Select` reads of each record only: the columns of the properties the selector reads; those of the properties
  its conditions read; those of the properties of the index it uses; and the library's own columns and the properties of `ExpiresAt` and
  `ExpireAfter(from:)`, which tell nulls, long values, creation and expiry. So everything that decides whether a record is returned is
  decided as without `Select`: conditions, expiry (E-2), records that changed while an index query ran (Q-12), left-over index rows
  (I-25), and creation order (N-3). Long values of other properties are not fetched from their blobs. This holds for rows read by a scan
  and for records read through an index (B-9). Conditions that read stored properties, compared by the library or evaluated as written
  (Q-3), are decided on the values the selector would get (Q-26), without constructing a record: no constructor sees a part of a
  record, so one that checks its parameters against each other cannot fail, and a condition makes the query read no columns but those
  of the properties it reads. The only difference to the query without `Select`: a type whose constructor, setters or getters change a
  value, so that a property does not return what was stored, has its conditions decided on what was stored. A condition that uses the
  record in another way (a computed property, the record as an argument; possible with `AllowClientEvaluation()`) makes the query read
  whole rows and decide all its conditions on the record a full read constructs; the result is still that of the selector. For the
  exception of Q-26, the columns of the constructor parameters are read too when the selector or a condition reads a property the
  constructor does not take. On a backend that returns whole rows (B-9) the results are the same.
- **Q-28** `Select` changes neither the matches nor their order, the access path (Q-7), the permissions the query needs (Q-3, Q-6) nor
  its cursors: a cursor of the query works for the query with any `Select` and the other way round (Q-10, Q-16). `IProjectedQuery<TResult>`
  has `AsAsyncEnumerable`, `ToListAsync`, `FirstOrDefaultAsync`, `PageAsync` and `PageAtAsync` (Q-17), under the rules of the query
  (Q-9 to Q-14, Q-29 to Q-31, and U-15 in a table with large units of work). Counting and deleting are done on the query itself.
- **Q-29** `MaxScanned(n)` limits the candidates one call examines to `n`; `n` below 1 is an `ArgumentOutOfRangeException` at the call, and
  a later `MaxScanned` replaces an earlier one. A candidate is a row the query has to look at to decide about a record: on a scan
  (`KeyRange`, `PartitionScan`, `TableScan`, `PartitionRange`) every row of a record that the backend returns, on an `Index` path every
  index row of its range. A candidate counts whether its record matches or not, also if the record has expired (E-2), is gone or changed
  (Q-12), or the index row is left over (I-25). Rows that a condition evaluated by the server (Q-4) excludes are not returned and do not
  count; a `PointRead` reads one row and is never stopped. The call asks the backend for at most one row more than the budget has left
  (the row that tells the end of the budget from the end of the data), per request, and reads the records of at most `n` index rows.
  Index rows whose value the index stores as a prefix (I-3) are read with their records as a group before the first of them counts. One
  exception: an `Index` query without `OrderBy` whose index rows are not in key order (a range or `StartsWith` on the indexed property,
  `Contains` with more than 16 values, a unique index, an index with `KeysDescending`) reads all index rows of its range to sort them, as
  it does without a budget and for every page; the budget then limits the records it reads. `MaxScanned` replaces neither `AllowScan()`
  nor `AllowClientEvaluation()`, and it is not part of a cursor (Q-10): the budget may change from call to call. In a table with large
  units of work a call that reads its partition again because a unit was committed meanwhile (U-15) examines up to `n` candidates each
  time: the budget limits every run of the read, at most 20, not their sum, and the result is that of the last run alone.
- **Q-30** `PageAsync` with a budget: if the budget is used up while candidates are left, before the call has found a full page and one
  further match, it returns the matches it found, which can be `size`, fewer or none (the exception to Q-9 and E-2, "pages are full"),
  with `ScanBudgetEnded` true and a cursor behind the last candidate it examined. The next call with that cursor continues exactly there:
  following the cursors returns what Q-9 promises, every record once and in order, however budget and page size change from call to call
  and wherever the budget ends (inside a short page of the backend (B-4), between two partitions, among index rows with the same value).
  Every call examines at least one further candidate, so following the cursors ends. Otherwise the page is that of Q-9 and
  `ScanBudgetEnded` is false: when the page is full and a further match was found within the budget, and when the query came to its end
  within the budget, also if its last candidate was the `n`-th (the cursor is then null). So a null cursor is always the end, and a cursor
  with `ScanBudgetEnded` says only that candidates are left: the page it leads to can be empty and the last.
- **Q-31** The calls that cannot return a cursor never return an incomplete result: `ToListAsync`, `AsAsyncEnumerable`,
  `FirstOrDefaultAsync`, `CountAsync` and `PageAtAsync` throw `ScanBudgetExceededException` (`MaxScanned`: the budget) once they would have
  to examine more than `n` candidates; `AsAsyncEnumerable` after it has returned the matches among the first `n`. They succeed when they
  are done within the budget: a query with at most `n` candidates, `FirstOrDefaultAsync` that finds a match among the first `n`,
  `PageAtAsync(withTotal: false)` whose page is complete. `DeleteAllAsync` examines the first `n` candidates behind its cursor, all of
  them however many chunks of matches it deletes on the way (Q-23) and unless `MaxRecords` stops it earlier, deletes the matches among
  them and stops with a cursor as `MaxRecords` does (Q-24); its cursor is null only when the query came to its end. A candidate whose
  record was read ahead but not reached does not count.
- **Q-32** In `Where`, `f(x.Property)` stands for the normalized value of a string property if `f` is the function a
  non-unique index of the store normalizes that property with (I-29): a call of the method the index was declared with (a
  static method or extension method, or a method of the same object), or an invocation of an equal delegate, e.g. one kept
  in a static field. Its value is what the function returns for the stored text, and null for null (the function is not
  called). It can stand wherever Q-1 takes a string property: `==`, `!=`, comparison with null, `StartsWith`,
  `collection.Contains(f(x.Property))`, `string.Compare`/`CompareOrdinal`/`CompareTo` against 0. Results are those of C#
  on the normalized values (Q-2), compared ordinally. The library normalizes the stored side only: the value compared
  with is taken as written, so the caller normalizes it too, `Where(x => Fold(x.Email) == Fold(input))`. Such a condition
  is evaluated by the library, is never sent to the server (Q-4) and needs no `AllowClientEvaluation()`. A function that
  no non-unique index of the property has, also that of a unique index, is a method like any other (Q-3). A function
  written as a lambda in the declaration cannot be named in a query: declare it as a method or keep the delegate.
- **Q-33** A condition on the normalized value uses an index with that function as a condition on a property uses any
  other index (Q-7, I-19, Q-20): equality on leading properties, then equality, a range, `StartsWith` or `Contains`, and
  `Explain` reports `Index`. In an index over several properties the conditions on its texts are written with the function
  and those on its other properties as always. The two never mix: a condition on the property itself (`x.Email == v`,
  ordinal as in Q-2) does not use an index that normalizes that property, and a condition on the normalized value uses no
  index without the function, no key and no unique index; each is then evaluated on the records the query reads otherwise.
  A store may have an index of each kind on one property, under different names.
- **Q-34** `OrderBy(x => f(x.Name))` takes the index that normalizes `Name` with `f`, and
  `OrderBy(x => new { x.Tenant, Name = f(x.Name) })` its leading properties, as Q-18 does for other indexes
  (`OrderByDescending`: descending indexes); the order is that of I-30. `OrderBy(x => x.Name)` never takes an index that
  normalizes `Name`, and an ordering through a function no index has is the `NotSupportedException` of Q-5.
- **Q-35** Q-8 to Q-17, Q-23 to Q-31 and U-15 hold for queries through an index with a function. Cursor positions are
  places in the order of the normalized values (Q-9): a record whose text gets another spelling with the same normalized
  value keeps its place. A condition on the normalized value is another condition than one on the property, so a cursor
  of one query is an `ArgumentException` for the other (Q-10). A cursor names the index, not the function: after a change
  of the function (I-32) it is still a position in the same query (Q-16).

## G. Migrations

- **G-1** Migrations run one after another in ordinal order of their ids; each completes once per storage account.
  `RunAsync` returns only those it ran. Duplicate or empty ids are an `InvalidOperationException` before anything runs.
- **G-2** A failing one throws `MigrationFailedException`; completed ones stay completed, later ones do not run. The
  next `RunAsync`, also right away, retries it with its last checkpoint. Cancellation is not a failure: it passes
  through as `OperationCanceledException`, and the lock is released.
- **G-3** Only one instance migrates at a time. Others wait up to `MigrationWait`, then throw
  `MigrationLockedException`; if the first finishes in time they continue without running its migrations again.
  With nothing left to run nobody waits.
- **G-4** A lock older than `MigrationLease` since the last checkpoint or start of a migration is taken over. An
  instance that lost its lock gets an exception from `SaveCheckpointAsync` and does not mark its migration completed.
- **G-5** `ReindexAsync` as documented, for all index kinds including global claims. Running it twice changes nothing.
  It works on records written before the library (K-3, M-8).
- **G-6** A migration added later with an id before completed ones runs too.
- **G-7** `AddMigrationsOnStartup` runs them in `IHostedService.StartAsync` (or `StartingAsync`) and lets exceptions out.
- **G-8** State is kept in `MigrationsTable`. `IMigrationContext.Store<T>` for an unregistered type is an
  `InvalidOperationException`.
- **G-9** Waiting and lease times come from `TimeProvider`.
- **G-10** An index added to a store with records, or one whose properties, direction, `KeysDescending` or `Normalize` (I-32) changed,
  knows only records written since: until `ReindexAsync<T>` has run, queries through it miss older records and a unique
  index is not enforced for them. This holds for every kind of index: over several properties, `IndexEach`, unique and
  non-unique, both scopes. `ReindexAsync` adds what is missing, removes the rows of the old declaration within the
  partitions (I-28 for global ones), reports existing duplicates of a unique index as `UniqueConstraintException`, and
  can run while other instances that already know the index write: afterwards indexes and records agree, and a later run
  changes nothing.
- **G-11** A record with more distinct elements than `IndexEach` allows (I-23) can exist where the index is added to a
  store with records. `ReindexAsync` then finishes first, for all records and indexes, these records included (they are found
  under every one of their elements, nothing is hidden), and then throws `IndexElementLimitException` with the table, the
  limit, the number of such records (`RecordCount`, counted per index) and index, stored keys and element count of the
  first 20 (`Records`). So the migration fails (G-2) and runs again on every start, changing nothing, until the records are
  within the limit or deleted; until then every write that keeps a record over the limit is the `ArgumentException` of I-23.

## F. Files

- **F-1** Content is never held in memory as a whole: uploads and reads work in parts of at most 8 MiB per file
  (`UploadTextAsync`, `ReadTextAsync` and `ReadBytesAsync` excepted). All access goes through `IFileBackend` and, for tracking,
  `IStorageBackend`.
- **F-2** `UploadAsync` returns size, SHA-256, content type, file name and time (`TimeProvider`). An empty file is valid. A
  content type that is empty or not of the form `type/subtype` with optional parameters is an `ArgumentException`. `MaxBytes` is
  checked while reading: the source is not read much beyond it (at most one part), and no file remains. The same holds when the source stream throws; its
  exception passes through.
- **F-3** Every upload gets a new name, never derived from the file name. File names may contain any characters.
- **F-4** The stream of `OpenReadAsync` supports reading, seeking (also behind the end, where reads return 0) and `Length`,
  not writing. Seeking loads nothing by itself; reading at a position loads only parts from there. A missing file throws in
  `OpenReadAsync`, not at the first read.
- **F-5** `validFor` must be positive and at most 7 days, otherwise `ArgumentOutOfRangeException`. Read links answer with the content
  type of the reference; with `asDownload` they carry `attachment` with the file name, safe for quotes, line breaks and
  non-ASCII characters (RFC 6266). `GetReadUrlAsync` does not check whether the file exists.
- **F-6** The headers of an `UploadTicket` contain at least `x-ms-blob-type: BlockBlob` and `x-ms-blob-content-type`.
  `CompleteUploadAsync` returns the content type and file name given to `CreateUploadAsync`, and no SHA-256. It also works after
  the URL expired, until the grace period after that is over.
  A repeated call returns an equal reference while the file belongs to no record, afterwards it is a `FileNotFoundException`.
- **F-7** File properties of a record are properties of type `FileRef`, `ImageRef` or `VideoRef` and collections of them
  (arrays, `List`, `IReadOnlyList`, `IEnumerable`, `ImmutableArray`, `ImmutableList`). They are stored as JSON (M-2); a `FileRef` property keeps an
  `ImageRef` or `VideoRef` as such. A property type that contains a file reference anywhere deeper is a
  `StoreConfigurationException`, because such files would be taken for orphans.
- **F-8** A file belongs to no record after its upload. The write that stores its reference (every write path, units of work too)
  attaches it. Attaching a file that another record has or that no longer exists is a `FileInUseException` or
  `FileNotFoundException`, and nothing is written. The same file twice in one record is allowed; in two records of one unit of work
  it is a `FileInUseException`, also when one of them gives it up. A file that an unfinished or crashed write of another
  record has claimed counts as that record's until the grace period after the claim is over. The same record can repeat
  its write at once. After the grace period another record can attach the file, if the first does not have it; until then `DeleteAsync` is a
  `FileInUseException`.
- **F-9** Replacing a reference by another or by null, dropping it from a collection, and deleting the record delete the file
  after the commit. If a parallel write of the same record has claimed the file too, it stays until the cleanup, because that write may
  still store it. References that stay are untouched. References are the same file when `Name` and container are equal (F-20).
- **F-10** If the record write fails, new files stay unattached and old ones attached: both remain readable, and the new ones can be
  used in another write.
- **F-11** A crash at any point loses no file a record has, and leaves no file behind for good: `CleanupAsync` deletes it once it
  is older than the grace period. Cleanup decides by whether the record really has the file, so it never deletes an
  attached one, even if tracking was not finished. It can run at any time and several times in parallel.
- **F-12** The age counts from the latest of: the end of the upload, for a direct upload instead the expiry of its URL, a write that claimed the
  file, a write that gave it up. It must be greater than the grace period. A file that a running write is attaching is therefore not cleaned up.
- **F-13** Failing to delete a file or to finish tracking after the commit does not fail the write; cleanup catches up.
- **F-14** W-2 does not apply to types with file properties. Tracking rows are written to `FilesTable` in batches of their own and
  do not count for U-1 and U-3. A write that changes no file reference writes no tracking rows.
- **F-15** `DeleteAsync` on a file of a record is a `FileInUseException`; the file stays.
- **F-16** Images: format by content, content type `image/png`, `image/jpeg`, `image/gif` or `image/webp` (lossy, lossless and extended).
  Width and height are those displayed: EXIF orientations 5 to 8 swap them. JPEG headers may lie behind metadata segments
  of any size. EXIF orientation in PNG and WebP is ignored. A width or height of zero is an `UnsupportedMediaException`.
- **F-17** Videos: `video/mp4`, `video/quicktime` (brand `qt  `) or `video/webm`. For MP4 and MOV width, height and duration
  come from the file, wherever the `moov` box is; a rotation of 90 or 270 degrees swaps width and height. With several tracks the
  first video track counts. 64-bit box sizes and version 1 headers are supported. For WebM they are null.
  A file without `ftyp` or without a video track is an `UnsupportedMediaException`. Zero dimensions, a zero duration and one of all
  one bits mean unknown: null. `ftyp` is the first box. A box size of 0 means to the end of the file. The duration is that of `mvhd`; a time
  scale of 0 means unknown.
- **F-18** `UploadImageAsync` and `UploadVideoAsync` read the source once and it need not be seekable. Damaged or truncated headers are
  an `UnsupportedMediaException`, never another exception or an endless loop; truncated means
  that the file ends before the last byte needed. Inspecting reads only the parts it needs, not the whole
  file.
- **F-19** `AsImageAsync` and `AsVideoAsync` keep all values of the reference except the content type, which comes from the content.
- **F-20** A file lives in `FilesContainer` or in a container of `FileContainers`, which `FileRef.Container` names (null for `FilesContainer`, which
  is also what a reference to it by name gets; JSON leaves the property out when it is null, so references of before stay valid). Two references are
  the same file when name and container are equal (F-9). A reference or option naming a container that is not
  declared is an `ArgumentException` in every `IFileStore` method and when a write attaches it; nothing is written. Declared names that are not
  valid container names, or the `OverflowContainer`, are an `InvalidOperationException` at the first file operation that takes a reference or options.
  The tracking rows of files in `FilesContainer` are the same as before.
- **F-21** `FileUploadOptions.Folder` puts the blob at `{Folder}/{random}`, for `UploadAsync`, `CreateUploadAsync` and the media uploads alike.
  A folder has segments separated by `/`; an empty, blank, `.` or `..` segment (also a leading or trailing `/`), a `\`, a control character, or a
  folder that makes the name longer than 1,024 characters or its tracking key longer than K-2 allows is an `ArgumentException` before anything
  is written. The random part is that of F-3; a folder never comes from the file name.
- **F-22** `AdoptAsync` takes over an existing blob of a container (F-20) under its own name: it returns a reference with its size, the given content
  type and file name, no SHA-256, and the time of the adoption as `UploadedAt`. The file then belongs to no record and can be attached as in F-8.
  A missing blob is a `FileNotFoundException`, an empty name, one longer than 1,024 characters, with control characters, or one whose tracking key
  is longer than K-2 allows an `ArgumentException`, and a content type as in F-2.
- **F-23** Adopting again while the file belongs to no record returns an equal reference and starts the grace period anew, also after a lost answer
  or when two instances adopt at once. With another content type, file name or `DeleteWithRecord` it is an `InvalidOperationException`. A file a
  record has (F-8) is a `FileInUseException`, a file the library uploaded itself an `InvalidOperationException`, and a file being deleted a
  `FileNotFoundException`.
- **F-24** An adopted blob is never deleted by the cleanup before a record had it: if no record attaches it within the grace period after the
  adoption, `CleanupAsync` ends its tracking and leaves the blob, without counting it; adopting it again later works as at first. Once a record had
  it, dropping it (F-9) deletes the blob with `DeleteWithRecord` (the default) and otherwise only ends the tracking. `DeleteAsync` deletes it as
  in F-15.
- **F-25** `ExistsAsync` tells whether the content of a reference exists, without reading it, in the reference's container (F-20).
- **F-26** `ListAsync(size, cursor, options)` returns one page of the files of one container as `FileEntry`: the name, the container as a
  reference names it (F-20: null for `FilesContainer`), the size, the content type of the blob (`application/octet-stream` when it has
  none) and the time it was written last. Files come ascending by name, ordinally. `FileListOptions.Prefix` restricts the listing to the
  names that start with it, compared ordinally and character by character, without regard to `/`: `tenant/42/` is a folder of F-21 with
  everything below it, `tenant/4` also matches `tenant/42/…` and `tenant/4x`. No prefix or an empty one lists all. `Container` is a
  container of F-20; one that is not declared, also the `OverflowContainer`, is an `ArgumentException`. A prefix longer than 1,024
  characters or with control characters is an `ArgumentException`, a size outside 1 to 1,000 an `ArgumentOutOfRangeException`; all
  before any backend call.
- **F-27** The listing shows the blobs of the container, whatever the library knows about them: files of records, files that belong
  to no record (after an upload, F-8, or until the cleanup takes them, F-11), direct uploads from the moment the client has put the
  content (F-6), adopted blobs, and blobs the library has never seen, such as those other code wrote. A blob whose upload is not
  complete is not listed; a deleted file is gone from the listing with its blob. `ListAsync` reads and writes no tracking row: it
  does not tell whether a record has a file, and neither starts nor ends any tracking. `FileEntry.ToFileRef()` returns a reference with
  the entry's values, `LastModified` as `UploadedAt` and no SHA-256. It reads the file (`OpenReadAsync`, `GetReadUrlAsync`,
  `ExistsAsync`); a record takes it as any other reference (F-8), so a blob the library does not track is a `FileNotFoundException` until
  it is adopted (F-22). For an adopted blob the entry has the content type of the blob, not the one given to `AdoptAsync`.
- **F-28** A page has `size` files unless it is the last one; short or empty pages of the backend (B-4) are followed. `Cursor` is
  null on the last page, which can be empty, because the service does not always know that nothing follows. A cursor continues the
  listing of its container and prefix with any page size and can be used again; with another container or prefix, or malformed, it
  is an `ArgumentException`. A file that exists from the first page to the last is listed exactly once; one that is created or
  deleted in between is listed or not; no file is listed twice. `ListAllAsync(options)` is the same listing as an async stream that
  loads page after page as it is read.
- **F-29** A page costs one list request per backend page and no other call, and asks for no more blobs than the page still needs. With
  `NamePrefix` and `NameSuffix` the listing is that of the environment's container (S-1), and entries name files as references do
  (S-2). The port is `IFileBackend.ListAsync(container, prefix, maxBlobs, continuation)`: blobs with name, size, content type and time,
  ascending by name, at most `maxBlobs` (1 to 5,000) per page. Its default is a `NotSupportedException` that names the backend, for
  backends written before it; `AzureFileBackend` and the in-memory account (T-1) implement it.
- **F-30** With `FileListOptions.OnlyTracked` the listing of F-26 shows only the files the library tracks: the blobs that have a
  tracking row in `FilesTable` (F-14) and are not being deleted. These are the files of records, the files that belong to no record
  (F-8) until the cleanup takes them (F-11), direct uploads from the moment the client has put the content, completed or not (F-6),
  and adopted blobs while their tracking lasts (F-22). Left out are the blobs the library has never seen, an adopted blob the
  cleanup has given back or its record has dropped without deleting it (F-24), a file that is being deleted while its blob is still
  there, and a blob whose name cannot have a tracking key (F-22). A tracking row without a blob lists nothing: an upload that is not
  complete, a direct upload whose content has not arrived, a blob that was deleted past the library. Tracking counts per container
  (F-20): a blob of the same name in another container is another file. The entries are those of F-26 and F-27, with the values
  of the blob; prefix, container, sizes and their exceptions are as in F-26. The listing decides by the tracking row alone and reads
  no record; it does not tell whether a record has the file, and it writes nothing.
- **F-31** Pages with `OnlyTracked` are as in F-28: a page has `size` files unless it is the last one, which can be empty, however
  many blobs between the tracked ones are passed over and however the backend cuts its pages (B-4); files come ascending by name.
  A tracked file that exists from the first page to the last is listed exactly once. One that is created or deleted, or whose
  tracking starts or ends, in between is listed or not; no file is listed twice. Blobs and tracking rows are read one after the
  other, not at one moment. A cursor continues the listing of its container, prefix and `OnlyTracked`, with any page size, and can
  be used again; a cursor of a listing without `OnlyTracked` used with it, or the other way round, is an `ArgumentException`, as
  for another container or prefix.
- **F-32** A listing with `OnlyTracked` reads the blobs as the listing without it does, and their tracking rows with them: per
  backend page of blobs one list request and one query of `FilesTable` for the range of tracking keys of that page, which asks for
  the state alone (B-9) and takes a further request per 1,000 rows; no query for a page without blobs, no read per file, no other
  call. Blobs that are not tracked are read and passed over, so a page costs by the blobs it passes under the prefix, not by the
  files it returns. The first list request of a call asks for as many blobs as the page needs; when not all of them were tracked,
  the next asks for more by the share found so far, at most 5,000. A page that ends within what a request returned goes on from
  there with the next call, which reads those blobs again but not their tracking rows. A request that fails, fails the call; nothing
  is kept between calls. With `NamePrefix` and `NameSuffix` container and tracking table are those of the environment (S-1), so a
  blob of a shared container (F-20) is tracked only in the environment that uploaded or adopted it.
- **F-33** `IFileStore.Raw(container)` gives the files of a container declared in `SentinelStorageOptions.RawFileContainers` by path;
  another container is an `ArgumentException`. The app chooses the paths, may overwrite, and alone deletes: a raw file has no
  tracking row, no record can own it, and `CleanupAsync` never touches it. The path is the blob name. It has 1 to 1,024 characters;
  control characters, `\`, halves of surrogate pairs, "." and ".." as segments and empty segments (so also a `/` at either end) are
  an `ArgumentException` before any backend call. Everything else is accepted as it is, so names of an existing app stay valid.
  `OpenReadAsync` returns null for a missing file. `ListAsync` streams the entries of F-26 under a prefix that is compared character
  by character, and shows every block blob of the container, also one whose name is no path here.
- **F-34** A container is either raw or tracked, so that neither side can delete files of the other. One of `RawFileContainers` that
  is also `FilesContainer`, `OverflowContainer` or in `FileContainers`, by its declared name or by its name in storage (S-1), is a
  `StoreConfigurationException` as in S-3. Everything of `IFileStore` that takes a container or a `FileRef`, and a record that is
  given such a reference, refuses a raw container with an `ArgumentException`. `FileEntry.Container` of a raw file names its
  container, so the reference of its `ToFileRef()` is refused as well. If a container was in `FileContainers` before, its tracking
  rows stay behind: the cleanup passes over them, `CompleteUploadAsync` does not find them, and a record that drops such a file
  leaves the blob. The library sees only its own configuration: two apps, or two releases of one, that declare a shared container
  differently are not noticed.
- **F-35** `PutAsync` puts content and content type in place with one request (large content is sent in parts before, which the last
  request puts together), so a reader sees the old file or the new one, each with its type. If the call throws, for whatever reason,
  an existing file is still whole: the old one, or the new one if only the answer was lost. Nothing is cleaned up then, for deleting
  could lose both. `overwrite: false` for an existing path is an `IOException` and changes nothing; its cleanup after a failure
  deletes only the version it wrote itself. The last of several writers wins; a large write that another writer overtook can end
  with an `IOException` and can be repeated. A stream of `OpenReadAsync` gives one version: if the file is replaced or deleted before
  all of it was loaded, reading throws an `IOException`. A file of up to 4 MiB is loaded with the first request.
- **F-36** `DeleteAsync` and `DeleteFolderAsync` delete a blob with its snapshots. `DeleteFolderAsync("tenant/4")` deletes the blobs
  whose names start with `tenant/4/`: not `tenant/42/a`, and not a blob named exactly `tenant/4`. The folder is checked like a path
  and must not be blank, so no argument empties the container. At most 16 deletes run at once, page by page of the listing. A delete
  that fails does not stop the others; at the end an `AggregateException` says how many failed and holds the first 100 exceptions,
  and a repeated call deletes what is left. The result counts the files this call deleted, without snapshots. A file that is written
  during the call is deleted or not.
- **F-37** `GetReadUrlAsync` of a raw file signs a link that can read this one blob and answers with the blob's own content type,
  without a file name. The file is not asked for, so a link to a missing file is possible and answers 404. Without `StableFor` the
  link expires `MinimumLifetime` after now. With `StableFor` time (`TimeProvider`) is divided into windows of that length, counted
  from 0001-01-01 00:00 UTC, so that a day begins at midnight UTC; the link expires `MinimumLifetime` after the end of its window,
  and within a window the same path gives the same link, character by character, as far as F-38 allows. Expiry times are whole
  seconds, rounded up. Both times must be positive and together at most 7 days, the limit of the service
  (`ArgumentOutOfRangeException`). Links are stable per path, not per content: a cache may show the old content after an overwrite.
- **F-38** Equal links need the same signing key and the same version of the storage SDK. With an account key (connection string) all
  instances have the same key until it is rotated. With a managed identity an instance fetches one user delegation key per window
  and keeps those of the 16 windows (start and expiry) used last, so making links costs one request per window, and links are
  stable within one instance until it restarts or uses more windows than that. The start and expiry of the key follow from the
  window alone, but the service does not promise equal keys for equal requests, so several instances can give several links for one
  path. An app that needs one link on all instances has to keep the link itself in a shared place. Links without `StableFor` share
  one key that is fetched again when a link outlives it; the closer `MinimumLifetime` is to 7 days, the more often. These keys are
  apart from the one of tracked files, whose links are as before. Revoking the delegation keys of the account ends the links.
- **F-39** Raw files need `IFileBackend.ReplaceAsync`, `ReadPartAsync`, `CreateFileUrlAsync` and `ListAsync`, and the health check
  `ProbeContainerAsync`. In a backend of somebody else they throw `NotSupportedException` until it implements them, and so does `Raw`
  in an `IFileStore` of somebody else.

## N. Newest first

- **N-1** With `TrackAdded()` the library notes the creation time of every record (`TimeProvider`) and returns it as
  `Stored<T>.AddedAt` on reads and writes. Replace, Modify, and Upsert of an existing record keep it. Deleting a record and adding it
  again makes it new. Without `TrackAdded()` `AddedAt` is null.
- **N-2** `NewestFirst()` returns the record created last first. Records created one after another by one instance are
  in that order even if the clock stands still or goes back (`AddedAt` may then run ahead of the clock by a few ticks per
  record). In a unit of work the order of the calls counts. Between instances the clocks decide.
- **N-3** `NewestFirst()` can be combined with `Where`, `PageAsync`, `FirstOrDefaultAsync` and the rest; Q-8 to Q-15 apply, with the
  cursor positions of Q-9 in creation order: following the cursors shows no record twice when new ones are added in between, and new ones only
  from the first page on. Combined with another ordering, or called twice, it is a `NotSupportedException` at the call. Without
  `TrackAdded()`, or for `QueryAllPartitions` without `acrossPartitions`, it and `LatestAsync` are an `InvalidOperationException` at the call.
- **N-4** `LatestAsync(n)` is `NewestFirst().PageAsync(n)`, cursors included, and reads only about n records: backend rows returned grow with n, not
  with the size of the partition or table.
- **N-5** `Explain` reports `Index` with the name `$newest`, also for `QueryAllPartitions`, unless all key parts are compared for equality
  within a partition (`PointRead`). Index names starting with `$` are an invalid declaration (M-9).
- **N-6** Within a partition the index row is written in the batch of the record (I-1, U-1) and counts for U-3: one more operation when a record is
  created or deleted, none when it is changed.
- **N-7** With `acrossPartitions` there is an additional row in a reserved partition (PartitionKey starting with `~`) of the same table. It is
  written before the record is created and removed after the record is deleted, in batches of their own that do not count for U-1 and U-3. So after a crash at any point
  every existing record is found, and leftover rows are skipped by queries. If the creation fails the row is removed, unless a record with this key and creation time exists; failing to remove one
  never fails an operation. Instances can create and delete the same record at the same tick; the row and the record name their creation
  (`_creation`), so that none removes the row of another.
- **N-8** `QueryAllPartitions().NewestFirst()` needs no `AllowScan()` for `PageAsync` and `FirstOrDefaultAsync` without conditions. With conditions, and for
  `ToListAsync`, `AsAsyncEnumerable` and `CountAsync`, it does (`ScanNotAllowedException`), because they may read everything.
- **N-9** Records from before `TrackAdded()` have `AddedAt` null and are not found by `NewestFirst()` at first. After `ReindexAsync` they are found too: after all others, in key order, across partitions
  in partition, then key order. Writing to them does not change that. `ReindexAsync` also removes the leftover rows of N-7.
- **N-10** `TrackAdded()` counts as an index for W-2 and W-5: Add still needs only one backend call without `acrossPartitions`.
- **N-11** `TrackAddedAt(x => x.Property, acrossPartitions)` is `TrackAdded` with the creation time taken from a stored `DateTimeOffset` or
  `DateTime` property (nullable or not) instead of the clock, so an import keeps its original order whatever order it runs in. `AddedAt` is the
  instant of the property in UTC (a `DateTime` as in M-3) on every read and write. Any other type, a property that is not stored, an expression
  that is no property, or a second `TrackAddedAt` is an invalid declaration (M-9). N-3 to N-8 and N-10 apply unchanged; N-2 does not.
- **N-12** `NewestFirst()` orders by that instant, whether it lies in the past or the future, also within a unit of work. Equal instants come in key
  order, across partitions in partition, then key order (the same order as in N-9). An instant before the year 1601 is an `ArgumentException` (M-7)
  and nothing is written. A record written behind the cursor of Q-9 is found on the following pages; one written before it is not.
- **N-13** A write that changes the property moves the record to its new place, for every kind of write (Replace, Modify, Upsert, unit of work);
  N-1's "keep it" does not apply. With `acrossPartitions` a move writes the new row of N-7 first and removes the old one after the record, like a creation
  followed by a deletion: after a failure, a lost answer or a crash the record is found once, at the place that its stored value gives. Two instances that
  create the same record with the same instant share one row of N-7.
- **N-14** A null value gives `AddedAt` null: the record comes after all records with a time, as in N-9. Records written before `TrackAddedAt` keep the
  `AddedAt` they had (null, or the clock's of `TrackAdded`) until they are written again; `ReindexAsync` does not change it.

## L. Locks

- **L-1** `ILocks` behaves as documented. A lock is a row in `LocksTable`; any name of 1 to 400 characters works, case-sensitive, also with
  characters that keys do not allow. A null, empty or longer name is an `ArgumentException`, as is a `RunOnceAsync` id of that kind. Every key the
  library writes for locks, counters and failed jobs has at most 512 characters, also for the longest names and scopes, so that it works on Azurite
  too; long names may be shortened in a way that keeps different names apart (for example with a hash).
- **L-2** At most one handle holds a name at a time, across instances and within one (no reentrancy). `TryAcquireAsync` reads and writes conditionally
  and returns null when another holder has the lock, whether that holder is alive or not, until its lease has run out.
- **L-3** A lock is held while the time is before `ExpiresAt`, which is `LockLease` after it was taken or last renewed. An expired lock can be taken by anybody, by a conditional write, so of
  several instances trying at once exactly one succeeds. Time comes from `TimeProvider`; clocks of instances are assumed to agree within a small part
  of the lease.
- **L-4** An open handle renews itself on a timer of the `TimeProvider` about every third of the lease, without being asked. `RenewAsync` renews at
  once. Renewing is conditional on the row being unchanged since our last write; if it changed, the lock is lost. A renewal that fails for another
  reason is tried again on the next tick.
- **L-5** `Lost` is cancelled when the handle is disposed, when a renewal finds the lock taken over, and at the latest when `ExpiresAt` passes without a
  successful renewal, also while a renewal is still in flight. Once lost, a handle stays lost: it never renews again and `RenewAsync` throws `LockLostException`.
- **L-6** Disposing releases the lock with a conditional write, without the caller's cancellation token, never throws, and can be repeated. A lock
  that was taken over is left alone. Afterwards the name is free at once.
- **L-7** `FencingToken` is 1 for the first acquisition of a name and grows by at least one with every later one, also after release, expiry and
  takeover. Two handles of one name never have the same token. Releasing keeps a small row per name for that purpose; these rows and the marks of L-10 are never removed.
- **L-8** `AcquireAsync` tries again about every second (`TimeProvider`) until the wait is over and then throws `LockUnavailableException`. A wait of
  zero tries once. Cancellation stops waiting with `OperationCanceledException`.
- **L-9** `RunExclusiveAsync` runs the work at most once, releases afterwards in every case and passes exceptions of the work through. The work's
  token is cancelled when the lock is lost (L-5) or the caller's token is cancelled.
- **L-10** `RunOnceAsync`: if the id is marked done, `AlreadyDone` without taking the lock. Otherwise it takes the lock of the id, waiting as
  `AcquireAsync` does, and checks the mark again. If the wait runs out it returns `Busy`, or `AlreadyDone` if the other instance has finished
  meanwhile. The work's token is as in L-9. After the work completes, the mark is written in the same batch as a conditional write of the lock row, so a holder
  whose lock was taken over never marks the id done: then `LockLostException`. The conditional write decides, not the clock: if it succeeds, the result
  is `Ran`. After a lost answer of that batch the mark is read again. A work that throws leaves the id unmarked and the lock released, so the next call runs it
  at once; its exception passes through unchanged. Ids and lock names are separate: `RunOnceAsync("x")` does not block `TryAcquireAsync("x")`.
- **L-11** B-8 applies: after an answer is lost while taking or renewing a lock, the library reads the row again and decides by whether it holds the
  lock with the new expiry: if it does, it goes on as after success. Otherwise the exception of the write passes through (B-6), also from
  `TryAcquireAsync` and `RenewAsync`; an automatic renewal tries again on the next tick (L-4), and a lock that was taken over is lost (L-5). If reading
  again fails too, the exception of the write passes through. Release with an unknown outcome is not repeated; the lock then expires.

## C. Counters and limits

- **C-1** `ICounters` behaves as documented. A counter is identified by name, scope and window kind; the same name and scope with another
  window kind is another counter. Name, scope and operation id may contain any characters. A null name or scope, a name of 0 or more than 100 characters, a
  scope of more than 400, an operation id of 0 or more than 100, or an undefined window is an `ArgumentException`; so is an amount below 1 or a
  limit below 0 in `TryAddAsync` and `TryAddAllAsync`, and an empty list of limits.
- **C-2** Windows in UTC: minutes and hours as on the clock, days from midnight, weeks from Monday 00:00, months and years as in the calendar.
  The window of a time is the one that contains it; its end is exclusive. `at` with any offset denotes its instant.
- **C-3** Concurrent adds from any number of instances never lose an add, and concurrent limited adds never take the value above the limit. Writes
  are conditional and are repeated after a conflict. A call that loses more than 20 times in a row throws `CounterBusyException` and has added
  nothing. Each conflict means another call succeeded, so of at most 20 calls started together on one counter none sees it.
- **C-4** Values never go below zero: a negative amount stops at zero. A counter that was never written, or was purged, has value 0. Adding zero
  writes nothing, and so does an add that changes nothing because the value is already zero; neither records an operation id.
- **C-5** `TryAddAsync` adds only if the value plus the amount is at most the limit. A refusal writes nothing and reports the current value. Time
  for the window is the time of the call.
- **C-6** Operation ids: an add with an id is recorded atomically with the change (the same batch), and a repeated call with the same counter,
  window and id changes nothing: `AddAsync` returns the current value, `TryAddAsync` reports accepted with the current value. A refused limited add
  records nothing, so repeating it is a new try. After an error other than a conflict the add may or may not have happened; the exception passes
  through and nothing is repeated without an id. With an id the caller can repeat it safely.
- **C-7** `TryAddAllAsync` tries the limits in the given order with limited adds. On the first refusal it gives the amount back to the counters
  accepted before, in the same windows, and stops. When an add fails with an exception, the amount is given back to the counters accepted before as well, and the exception passes
  through; the counter whose add failed is left as it is (C-6). A counter that accepted a repetition without adding is given back too, and its id
  removed. The time is taken once per call, so all windows belong to the same instant. Giving back is best effort: it does not use the caller's cancellation token and a failure does not fail the call. Giving back also
  removes the operation id recorded with the add, so repeating the call is a new try. With an operation id, each counter records the id; repeating an accepted call accepts again without adding. The same counter twice
  in the list is an `ArgumentException`. It is not atomic across counters: in between, others can see the first counters raised.
- **C-8** `GetHistoryAsync` returns every window that overlaps the range, in order, with zeros for windows never written. A range that is empty
  or reversed is an `ArgumentException`, as is one of more than 1,000 windows. It reads with point reads or range queries, never the whole table.
- **C-9** `PurgeAsync` removes the windows, and their recorded operation ids, of counters with the name whose window ended at or before the time,
  for every scope and window kind. It reads only the rows of that name: counters are laid out so that the windows of one name lie together in key
  order, by window kind and time. Other names and `Total` counters are untouched. It returns the number of windows removed (one per counter and window, whatever its value; operation ids not counted) and can run alongside
  adds, which then start again from zero.
- **C-10** A read is one point read. A plain add without contention is at most two backend calls: one read and one conditional write.
- **C-11** `DeleteAsync` removes every window of one name and scope, of every window kind, `Total` included, with their recorded operation ids, so
  that a repeated id counts again; also ids whose counter row is already gone. It returns the number of windows removed. It reads only the rows
  of that name. It can run alongside adds, which then start again from zero, and alongside another delete or `PurgeAsync`. A counter changed
  by an add while it is being deleted is read again with its ids; after 20 such conflicts in one window it is deleted as it is, and an id
  recorded at that moment may stay. It is not atomic: after a failure, calling it again removes the rest.
- **C-12** `DeleteByScopePrefixAsync` does the same for every scope of the name that starts with the prefix, compared ordinally, character by
  character. A null or empty prefix, or one of more than 400 characters, is an `ArgumentException`. A scope whose key is hashed (more than 400
  characters when encoded, which takes characters other than ASCII letters and digits) is matched by the `Scope` column that its counter and
  operation rows carry beside the value; other rows have no such column. Limit: a hashed scope none of whose rows was written by a release with
  this rule (0.12.0 and earlier wrote no column, and their replacing a counter row drops it) is not found by prefix; `DeleteAsync` with the
  exact scope finds it.

## J. Jobs and outbox

- **J-1** All queue access goes through `IQueueBackend`. `AzureQueueBackend` implements it on `SeedStorageClients.GetQueueAsync`: Base64 message
  encoding as the Functions trigger expects, the delay as visibility timeout, and a time to live of null as "never expires" (not the queue's default
  of 7 days). A queue message holds at most 64 KiB after encoding.
- **J-2** `AddJobQueue` declares a queue and its job types. A queue name must be a valid Azure queue name (3 to 63 characters, lower-case letters,
  digits and single hyphens, starting and ending with a letter or digit). A kind is 1 to 100 characters of ASCII letters, digits and `- _ .`, unique
  within its queue. `AddJobQueue` may be called several times for one queue, for example by several modules; the declarations add up. A type belongs
  to one queue and is declared once. Mistakes are `StoreConfigurationException` at registration. `AddJobHandler` for a type
  that is not declared, or a second handler for a type, is a `StoreConfigurationException` when the service provider is built or at the latest at the
  first dispatch; the library decides which.
- **J-3** A message is self-contained JSON text written by the library. It names the queue, the kind, the job id, the attempt, the time it was
  first enqueued and the job's time to live, and holds the job serialized with `JsonOptions`, in the format of its queue (J-16). A job whose JSON has more than 30,000 characters or more than 40,000 bytes in UTF-8 is an `ArgumentException`;
  larger data belongs in a record or file. Job ids are 1 to 100 characters, otherwise `ArgumentException`; the library makes them unique when not
  given. A job type that is not declared is an `InvalidOperationException` at `EnqueueAsync` and at `IUnitOfWork.Enqueue`.
- **J-4** `EnqueueAsync` sends one message with the delay and time to live of the options. A negative delay and a time to live of zero or below are an
  `ArgumentOutOfRangeException`. Then both are rounded up to whole seconds; a delay above 7 days is an `ArgumentOutOfRangeException`, and a delay not
  shorter than the time to live is an `ArgumentException`. It returns the job id. Exceptions of the backend pass through.
- **J-5** `DispatchAsync` reads the message (for a `QueueMessage`, its decoded text as the Functions trigger binds it), creates a service scope, resolves the job's handler there and calls `HandleAsync` with the
  deserialized job and its context. The attempt is the message's attempt plus the delivery count minus one, so a delivery after a crash counts as an
  attempt. When the handler completes: `Completed`.
- **J-6** When the handler throws and attempts remain, the dispatcher sends the job again with attempt + 1 and the delay
  `JobRetryDelays[attempt - 1]` (the last one when the list is shorter), the same job id, enqueue time and time to live (counted again from this send), and returns `RetryScheduled`, so the queue
  deletes the delivered message. If that delay is not shorter than the time to live, the job is not sent again but recorded as
  `AttemptsExhausted`. If sending fails, it throws, so the queue delivers the message again. When the handler throws on the last attempt (an attempt at or above `JobMaxAttempts`
  counts as the last), or throws `PermanentJobException` on any: it calls `GiveUpAsync` (again only if a failed recording leads to a new delivery), records the job in `IFailedJobs` with the reason and the exception text
  (shortened to at most 30,000 characters), and returns `Failed`. A lost answer while recording can leave two entries for one job. An exception from `GiveUpAsync` does not prevent recording; the entry tells it behind that of the handler. If recording fails, it throws. An `OperationCanceledException`
  while the dispatcher's token is cancelled passes through on every attempt, without retry or recording.
- **J-7** A message the library cannot read, or whose job cannot be deserialized, is recorded with `Unreadable`; one whose kind has no declared
  type or no handler in this app is recorded with `UnknownKind`. Both return `Failed` without calling any handler. When the envelope can be read, the entry has its queue, kind and job id; its attempts are
  counted as in J-5, otherwise they are the delivery count. `IFailedJobs.RetryAsync` sends a
  recorded job again as attempt 1 with its job id, now as its enqueue time and no time to live, to its queue, and then removes the entry (if
  sending fails, the entry stays), also for `UnknownKind` after a new deployment; for
  `Unreadable` it is an `InvalidOperationException`. Entries are listed most recently failed first, with pages and cursors as in Q-9 and Q-16; a page size outside 1 to 1,000 is an `ArgumentOutOfRangeException`, a cursor that is not one an `ArgumentException`.
  An id that does not name an entry, also a malformed one, makes `RetryAsync` and `DeleteAsync` return false.
- **J-8** `IUnitOfWork.Enqueue` adds an outbox row to the batch of the unit of work, in its partition with a reserved row key (K-5). It counts for
  U-3 and commits with the records or not at all. Queries never show outbox rows and `ReindexAsync` leaves them alone. A unit of work may contain
  only jobs, and the same job id twice. Validation as in J-3 and J-4 happens at `Enqueue`. `OutboxCheckDelay` must be positive and at most
  7 days, otherwise `InvalidOperationException` at `Enqueue`.
- **J-9** After every check that needs no write (validation, U-3, sizes) and before the batch, `CommitAsync` sends a check message per job, to its queue or as J-21 says, with a
  delay of `OutboxCheckDelay` and no time to live; if that fails, nothing is committed and the exception passes through. A unit of work that then
  loses a conflict leaves only check messages, which find nothing. After a successful commit it sends the jobs and deletes their outbox rows, without the caller's cancellation token;
  failures there do not fail the commit. After a lost answer of the batch the exception passes through (B-8) and the check message sends the job if
  the commit took effect. When a check message is dispatched, it returns `OutboxChecked`: if the outbox row still exists, the job is sent and the row deleted;
  otherwise nothing happens. If that send or the delete fails, it throws, so the check is delivered again (the job may then be sent twice). So every committed job is sent at least once even after a crash at any point, and no job of a failed commit is ever
  sent. The one exception: a commit slower than `OutboxCheckDelay` whose following send also fails.
- **J-10** Delivery is at least once. Repeated deliveries and retries of one job carry the same job id. A job from the outbox has the job id and
  enqueue time of its `Enqueue` call, whichever message sends it. Its delay and time to live count from the send.
- **J-11** Retry delays and give-up do not depend on host.json, except that a crash during the last allowed delivery leaves the message to the
  host: `maxDequeueCount` should be at least `JobMaxAttempts`.
- **J-12** `AcceptLegacy<T>(parse, jobId)` in `AddJobQueue` lets the dispatcher run messages that are not of the library (neither J-3 nor J-17) as jobs of `T`,
  which must be declared with `Job<T>` in the same call; otherwise, and for a second `AcceptLegacy<T>` in one queue, it is a
  `StoreConfigurationException`. A message that is not one of the library goes to the parsers of all queues in the order of declaration, first
  with its text, then, if it has one, with its Base64-decoded text; the first that returns a job wins. If none does, it is recorded as
  `Unreadable` (J-7), with the exceptions of parsers that threw.
- **J-13** A legacy job runs as in J-5 with the queue and kind of its type, the delivery count as attempt, the message's insertion time (or now, for a
  text) as enqueue time, and no time to live. Its job id is what `jobId` returns (1 to 100 characters; a longer one is replaced by its SHA-256 in
  hex) or, if that is null or empty or there is no selector, the SHA-256 of the text in lower-case hex, so redeliveries and repeated sends of the same
  text have the same id. If the job cannot be serialized with `JsonOptions`, it is `Unreadable`. Retries are sent as library messages (J-6) in the
  format of the queue (J-16), so only the dispatcher may read a queue with `Envelope`.
- **J-14** A legacy job that fails is recorded with its original text, queue, kind and job id. `RetryAsync` sends that text unchanged to its queue,
  where it is read as in J-12 again, starting at attempt 1. For a queue with `Additive` see J-19.
- **J-15** `SendRawAsync` and `IUnitOfWork.EnqueueRaw` send a text without envelope to a queue, e.g. for a consumer that does not use the
  library yet. An invalid queue name, an empty text, one of more than 49,152 bytes in UTF-8 (64 KiB in Base64), with half of a surrogate pair, or one
  that reads as a library message, and a job id in the options are an `ArgumentException`; delay and time to live are those of J-4. `EnqueueRaw`
  uses the outbox of J-8 to J-10: its check message goes to the target queue if it is declared with `AddJobQueue` (with `Additive`: J-21), otherwise to
  `OutboxCheckQueue`, which must then be set (`InvalidOperationException` at `EnqueueRaw`) and read by a dispatcher.
- **J-16** `SendAs(JobWireFormat)` in `AddJobQueue` sets the format in which jobs are sent to a queue: `Envelope` (J-3), the default, or
  `Additive` (J-17). `EnqueueAsync`, `IUnitOfWork.Enqueue`, also in large units, retries (J-6) and `IFailedJobs.RetryAsync` (J-7; J-14 and J-19 for entries without a format) use the format of the queue the app
  has now; an outbox row is sent as it was written. The dispatcher reads both formats and messages without either (J-12), as text or as its Base64 form,
  whatever is set, so the format can be changed in either direction while messages wait.
- **J-17** An additive message is the JSON object of the job as `JsonOptions` writes it, with one more property, last, whose name is
  always `$job`: an object with `queue`, `kind`, `id`, `attempt`, `enqueuedAt` and `timeToLive` (ticks or null). The limits of J-3 apply to the job without
  it; the message then always fits the queue. A message is additive if it is a JSON object with exactly one `$job`, at any
  place, that is an object with a valid queue name, kind and job id, an attempt of at least 1, a time and a time to live that is positive, null or
  missing; further properties in it are ignored. It is recognised before the envelope and the parsers of J-12. The job is deserialized
  without `$job`, so neither `UnmappedMemberHandling.Disallow` nor extension data see it. Any other `$job` is foreign: the message is read as if the library did not
  know the name. `SendRawAsync` and `EnqueueRaw` refuse an additive text like every library message (J-15). A consumer without the library can read the message
  only if the JSON of the job type is what it parses (names and their casing, enums, dates as `JsonOptions` writes them) and it ignores unknown properties;
  System.Text.Json does by default, but not with `UnmappedMemberHandling.Disallow`, for a polymorphic type or with `ReferenceHandler.Preserve`.
- **J-18** With `Additive`, a job that does not serialize to a JSON object, or to one with a property `$job`, is an `ArgumentException` at `EnqueueAsync` and at
  `IUnitOfWork.Enqueue`. A waiting job that has that problem, or more than 48,128 bytes of JSON, runs all the same. If it came in an envelope, its retries stay in the envelope. If it came
  without one (J-12), it cannot be retried with an attempt count, so its first failure is final: `GiveUpAsync`, then an entry with
  `AttemptsExhausted`, its original text and the reason in `Error`.
- **J-19** `IFailedJobs.RetryAsync` sends an entry recorded from a message without the library's format (J-14) to a queue with `Additive` as an additive message with the job
  id of the entry, as attempt 1, now as its enqueue time and no time to live. If the parsers of J-12 no longer read the text as a job of the
  same queue and kind, or J-18 rules it out, it sends the original text. An entry whose queue the app does not declare is sent in the form its message had.
- **J-20** Every `SendAs` for one queue, in one or several `AddJobQueue` calls, must name the same format; another one, or a value that is
  not of the enum, is a `StoreConfigurationException` at registration. A call without `SendAs` agrees with any.
- **J-21** The check messages (J-9) of jobs and raw texts for a queue with `Additive` go to `OutboxCheckQueue` if it is set, since consumers without the library
  cannot read them, otherwise to the queue itself. A name that is not a queue name is an `InvalidOperationException` at `Enqueue` and
  `EnqueueRaw`. A dispatcher must read that queue, and no consumer without the library. For `Envelope` nothing changes.
- **J-22** Releases of the library before `JobWireFormat` read an additive message only through `AcceptLegacy`, as one without envelope: with the
  delivery count as attempt and the id of the selector; without a selector the id differs per attempt, as the text does. Without
  `AcceptLegacy` they record it as `Unreadable`. Where such releases share a queue, first bring all of them to one that reads both formats, then
  release `SendAs(Additive)`. A release from before the library needs no preparation.

## S. Names and manifest

- **S-1** `NamePrefix` and `NameSuffix` (`SentinelStorageOptions`) are put around the names of the library's own tables and
  containers (`MigrationsTable`, `FilesTable`, `LocksTable`, `CountersTable`, `FailedJobsTable`, `OverflowContainer`,
  `FilesContainer`), with `NameScope.All` also around the tables of all stores, the queues of all jobs and `RawFileContainers` (S-6). Both are empty by
  default: then every name is the declared one. Apps with different prefixes or suffixes share nothing in one storage account:
  records, files, locks, counters, the history of migrations (G-1) and jobs are separate. Changing them means other tables: data
  already written stays behind under the old names and must be copied.
- **S-2** The app keeps using the names it declared: `IStore.TableName`, `JobContext.Queue`, `FailedJob.Queue`, the first
  argument of `AddStore` and `AddJobQueue`. `IMigrationContext.Backend` resolves a declared table or container name the same way
  as the stores do, and leaves every other name as it is, so a migration can read tables of other code. A queue trigger listens
  on the name in storage (S-4).
- **S-3** Reported with a `StoreConfigurationException` by `IStorageManifest.Describe()` and by the first use of the library,
  before any backend call: a `NamePrefix` that is not lower-case letters and digits starting with a letter; a `NameSuffix` that
  is not lower-case letters and digits; an undefined `NameScope`; a table name that, with prefix and suffix, is not 3 to 63
  letters and digits starting with a letter; a container or queue name that is not 3 to 63 lower-case letters, digits and single
  hyphens starting and ending with a letter or digit; two different declared names that become the same table, container or
  queue; a container that is raw and tracked (F-34); a store in a table of the library while prefix or suffix apply to the library only. The message names the option or
  the declared name, and the resulting name with its length.
- **S-4** `IStorageManifest.Describe()` lists every table, container and queue of the app under its name in storage (S-1), each
  once, tables first, then containers, then queues, each by name: per use the purpose, the declared name, a description (for
  stores the type, kind and confinement) and the record or job type. A table declared in several spellings is one table (M-9).
  A use is `OnDemand` if the declarations do not show that the app needs it: locks and counters always; the migrations table
  without a registered migration; files table and container without a store with file properties; the overflow container
  without a store whose values can overflow (M-6); the failed-jobs table without a job queue. Containers of `RawFileContainers` are listed and never `OnDemand`. A resource is `OnDemand` if all
  its uses are.
- **S-5** `Describe()` is derived from options and declarations alone: it calls no backend, needs none to be registered,
  creates nothing and returns the same every time.
- **S-6** `RawFileContainers` belong to the app like the tables of its stores: `NamePrefix` and `NameSuffix` apply to them only with
  `NameScope.All`. With `NameScope.Library` environments that share an account share these containers, unless they declare different
  ones.

## H. Health

- **H-1** `IStorageHealth.CheckAsync()` (registered by `AddSentinelStorage`) returns a `StorageHealthReport` with one
  `StorageResourceHealth` per checked table, container and queue, under its name in storage (S-1); tables first, then containers,
  then queues, each by name: kind, name, status, the duration of its check and, unless it is healthy, a one-line `Error` and the `Exception`. `IsHealthy` is true
  if no resource is `Missing`, `Forbidden`, `Failed` or `TimedOut`; `Failures` are those resources; `Description` is one line that
  names them by kind, name and status, without texts of the service. What a resource answers never throws. `CheckAsync` throws
  only an `OperationCanceledException` for the caller's token, a `StoreConfigurationException` for a configuration that
  `Describe()` rejects (S-3), and an `InvalidOperationException` for a `HealthTimeout` that is not positive or a `HealthOnDemand`
  that is null.
- **H-2** Checked are the resources of `IStorageManifest.Describe()` (S-4) that have a use that is not `OnDemand`, and those with a
  use named in `SentinelStorageOptions.HealthOnDemand` (e.g. `Locks`, `Counters` for an app that uses them); each container of
  `FileContainers` (F-20) when the `FilesContainer` is checked; each container of `RawFileContainers` (F-33); the `OutboxCheckQueue` (J-15, J-21) when it is set; and the state table
  of backups (BACKUP-DESIGN BK-61) when `AddBackups` is registered. Each resource is checked once. An app that declares nothing has
  nothing to check and is healthy.
- **H-3** A check asks whether the resource exists and can be read: for a table with a query that finds no row, for a container
  with a listing that finds no blob, for a queue by reading its properties. With `HealthChecksWrites` (default true) it also
  asks whether the app may write to its tables, the `FilesContainer`, the `OverflowContainer` and `RawFileContainers`, with a delete of a row or blob that
  does not exist, which the service counts as a failed request (404). The containers of `FileContainers` are only read, because
  they may belong to other code. Whether the app may send to a queue cannot be asked without sending, so a queue is only read;
  that needs a role that may read queue properties (Storage Queue Data Contributor or Reader). A check reads no row, blob or
  message of the app, writes and sends nothing, and creates no table, container or queue, also where the app runs locally and
  the library otherwise creates what it uses.
- **H-4** The status follows the answer: 404 is `Missing`, 401 and 403 are `Forbidden`, no answer in time is `TimedOut` (H-5), and
  any other answer or exception is `Failed`, for that resource only; the others are checked all the same. `Error` holds the
  status and error code of the service and the first line of its message, or the type and message of another exception; it can
  name the storage account. A resource whose backend cannot check (H-7) is `NotChecked`, which does not make the report unhealthy.
- **H-5** Resources are checked in parallel, at most 8 at a time, with one or two requests each (twice that for a container that
  holds both files and long values) and without retries of the library's own. All of them together have `SentinelStorageOptions.HealthTimeout` (default 5 seconds, by `TimeProvider`): a
  resource that has not answered by then, or whose turn has not come, is `TimedOut`, and the call returns then, also if a backend
  does not react to the cancellation.
- **H-6** Callers at the same time share one check; a caller whose token is cancelled ends only its own wait. Nothing is kept
  between checks: a call after a check has finished starts a new one. Each failure is logged as a warning in the category
  `Bfs.Seed.Storage.Health`, if logging is registered.
- **H-7** The ports are `IStorageBackend.ProbeTableAsync` and `ProbeContainerAsync` (for the `OverflowContainer`),
  `IFileBackend.ProbeContainerAsync` and `IQueueBackend.ProbeQueueAsync`: they complete, or throw what the service answers
  (`RequestFailedException` with status 404, 401 or 403). Their default is a `NotSupportedException`, for backends written before
  them. The Azure backends implement H-3 on the service clients; the in-memory account as in T-9. The check passes the names
  in storage to the backends that are registered, also when `AddBackups` has put the write stop in front of them.

## P. Platform

- **P-1** The package targets `net10.0` (like every package of seed-packages) and behaves the same on .NET 10 and on later runtimes it
  rolls forward to. The test suites run on `net10.0`, on the .NET 10 runtime (no roll forward).

## T. Testing package

- **T-1** The package `Bfs.Seed.Storage.Testing` (targets like P-1) offers `InMemoryStorage`, one storage account in memory with tables, blobs
  for long values, files with signed links and queues. `services.AddSentinelStorageInMemory(storage?)` registers the storage (a new one if none
  is given), one `InMemoryConnection` to it, its `IStorageBackend`, `IFileBackend` and `IQueueBackend`, its `IBackupSource` (`InMemoryBackupSource`,
  for `AddBackups()`, which must come after it: BACKUP-DESIGN BK-65), and its clock as `TimeProvider` and `FakeTimeProvider`; it replaces earlier registrations of these services, so it may be called before or after `AddSentinelStorage`, and needs no
  `AddSeedStorage`. Several service providers on one `InMemoryStorage` behave like several instances of an app on one account.
- **T-2** On the in-memory account the library behaves as on Azure: the suites that run on Azurite run on it unchanged, also with
  `InMemoryPaging.ShortAndEmpty` (pages of at most 3 rows and empty pages in between, B-4). Rows come back in key order, ETags change with every
  write, `ExecuteAsync` fails as a whole with `RowOperationException` 404, 409 or 412 and the index of the operation, continuations are only valid
  for the query that returned them, and signed links work only for the blob, permission, headers and expiry they were created with.
  Listings of files (F-29) come in ordinal name order, are cut into pages like queries, and are logged as `StorageCallKind.ListFiles`
  with the prefix as `StorageCall.Name`; files carry the time of `InMemoryStorage.Clock` at which they were written.
  Raw files (F-33) are logged as `ReplaceFile`, `ReadFilePart` and `FileUrl`, and otherwise like tracked ones (`UploadFile` without
  overwrite, `FileSize`, `DeleteFile`, `ListFiles`).
- **T-3** A comparison of a column with a value of another type is no match for every operator, also `ne`; so is a comparison with a missing
  column. A number column does not match a text value, an `int` column does not match a `long` or `double` value, a date column does not match a
  text value. (The fake of the library's own tests rejects such a filter instead; Azurite compares loosely, answers 500 for a `long` value against
  an `int` or `double` column, and agrees with Azure only for `eq` of a number or `bool` or `Guid` column with a text value and of a `long`
  column with an `int` value.)
- **T-4** Everything goes by `InMemoryStorage.Clock`, a `FakeTimeProvider` that starts at 2026-01-01 00:00 UTC unless another one is given:
  the library through the registered `TimeProvider`, queue delays and times to live, and the expiry of links. Nothing waits for real time.
- **T-5** Requests beyond the limits of B-2, B-3 and J-1 throw `StorageRequestRejectedException`, a `RequestFailedException` with status 400, and
  change nothing: values, keys, names, column types, row and batch sizes, batches over several partitions or naming a row twice, filters of more
  than 15 comparisons or 8,000 characters, foreign continuations, and messages, delays and times to live the queue does not take.
- **T-6** Each connection logs its calls in order (`StorageFaults.Calls`, with kind, target, keys, operations, filter, rows returned and whether
  the call took effect) and takes faults for matching calls, counted from the `nth` matching call for `times` calls: `FailBefore` (nothing
  happens), `FailAfter` (the call takes effect, its answer is lost, B-8), `CancelBefore` (`OperationCanceledException`, B-7), `CrashBefore` and
  `CrashAfter` (the call and every later call of the connection throw `SimulatedCrashException`), and `RunBefore`/`RunAfter`, which run code,
  e.g. a write of another instance, just before or after the call takes effect. Every call completes asynchronously.
- **T-7** `InMemoryJobHost` does what the Functions host does with a queue: `DeliverNextAsync` receives the next visible message, hides it for
  `VisibilityTimeout`, passes its text and dequeue count to `IJobDispatcher` and deletes it when the dispatcher returns; when the dispatcher throws
  the message is visible again at once, and after `MaxDequeueCount` (10) deliveries it is moved to `Poisoned` instead. `RunUntilIdleAsync`
  delivers until the queue is empty, advancing the clock to the next message when none is visible, and throws `JobHostLoopException` instead of
  delivering more than `maxDeliveries` messages.
- **T-8** The in-memory account returns only the columns a call asked for (B-9), as the service does with `$select`, so a test notices code
  that reads others. The log shows them in `StorageCall.Columns` (null for whole rows).
- **T-9** The in-memory account has every table, container and queue, so every probe of the health check (H-7) succeeds. Probes are logged as
  `StorageCallKind.Probe` with the resource as `Target`, its kind as `StorageCall.Resource` and `StorageCall.Writes`, and take the faults of
  T-6: `FailBefore(c => c.Kind == StorageCallKind.Probe && c.Target == "orders", new RequestFailedException(404, ...))` makes a table missing
  for the check, status 403 forbidden.


## R. Sequences

- **R-1** `ISequences` behaves as documented. A sequence is identified by its name: 1 to 100 characters, any characters, case-sensitive.
  A null, empty or longer name and an operation id of 0 or more than 100 characters are an `ArgumentException`; a count below 1 and a
  negative value for `EnsureAtLeastAsync` an `ArgumentOutOfRangeException`. Invalid calls write nothing. Sequences live in `CountersTable`, each in
  a partition of its own starting with `~` that no counter has, so counters (also `PurgeAsync`, C-9) never touch them; keys follow L-1.
- **R-2** A sequence never used has value 0. `NextAsync` returns the value plus one and `ReserveAsync(n)` the n values after it; both make
  the last value handed out the value. No value is handed out twice, across instances, and a call that starts after another has returned
  gets larger values. A call that would go beyond `long.MaxValue` is an `InvalidOperationException` and writes nothing.
- **R-3** Writes are conditional and repeated after a conflict. A call that loses more than 50 times in a row throws `SequenceBusyException`
  and has used no value; each conflict means another call succeeded, so of at most 50 calls started together on one sequence none sees it.
  Without contention a call is one read and one conditional write; with an operation id its row is read first.
- **R-4** Values are free of gaps as long as calls succeed. A call that fails before its write uses nothing. After a lost answer (B-8) the
  exception passes through and the values may be used; without an operation id they are then a gap. With an operation id the range is
  recorded in the batch that writes the value, and a repeated call with the same sequence and id returns that range, whatever count it asks
  for, and uses nothing; so a caller that repeats failed calls with their id gets every value exactly once. A rejection reported for a write
  that took effect is detected the same way.
- **R-5** `EnsureAtLeastAsync(v)` sets the value to v if it is below, by a conditional write repeated after conflicts, so it never lowers the
  value, never overshoots, and no value at or below v is handed out after it returned. It returns the value afterwards (v or more), writes
  nothing if the value is v or more, and can be repeated. The values it skips are gaps.
- **R-6** `GetAsync` is one point read. `PurgeOperationIdsAsync` removes the operation ids of the sequence recorded before the time (by
  `TimeProvider` when recorded), reads only that sequence's rows, returns the number removed, and can run alongside other calls and other
  purges; a later repetition of a call whose id was removed hands out new values.

## E. Expiry

- **E-1** `ExpiresAt(x => x.Property)` and `ExpireAfter(lifetime, from: x => x.Property)` declare when records expire: at the value of the
  `ExpiresAt` property; where it is null or not declared, `lifetime` after the value of `from`; where that is null or not declared, `lifetime`
  after each write (sliding). Without either a record never expires. The properties are stored `DateTimeOffset` or `DateTime` properties
  (nullable or not; a `DateTime` as in M-3). Any other type, a property that is not stored, an expression that is no property, declaring
  either twice, or a lifetime that is not positive or longer than 1,000 years is an invalid declaration (M-9). The writing instance computes the
  expiry from its `TimeProvider` and stores it with the record (`_expires`); a lifetime past the end of 9999 ends there. Where the property and
  `_expires` differ: E-11.
- **E-2** From the expiry instant on (`now >= expiry` by the reading instance's `TimeProvider`) a record is invisible, as if deleted: to
  `GetAsync`, `GetManyAsync`, `FindByUniqueAsync`, every query and access path (`NewestFirst`, `LatestAsync`, `PageAsync`, `CountAsync`
  included), and `ModifyAsync`, which returns null without calling the change. Pages stay full (Q rules apply to the visible records). Records
  written before the declaration expire by their properties (`ExpiresAt`, or `from` plus the lifetime); with a sliding lifetime they never
  expire until written again.
- **E-3** Writes treat an expired record as absent: `AddAsync` and `UpsertAsync` create a new record (new `AddedAt`, N-1), `ReplaceAsync` and
  `Replace` in a unit of work fail with `ConcurrencyException` (`Deleted`), `ModifyAsync` returns null, `DeleteAsync` returns false. Before
  that the write removes the expired record as purging would (E-5), and then continues; if that removal fails, the write fails and changes
  nothing. The handler of E-9 is part of that removal. Its unique values are free from the expiry instant: a write that takes one removes the expired holder first. A write that meets
  more than ten expired records in a row gives up with `ConcurrencyException`. Upsert and Delete of an expiring store read the record first
  (no blind writes, W-2 still holds for Add).
- **E-4** A write that gives a record a new expiry first lists it in a row of the reserved partition `~x(Kind)` of the same table, in a call
  of its own that does not count for U-1 and U-3: Add of a record with expiry costs two calls. Writes that keep the expiry write no such row,
  nor do writes of a store that purges by scan (E-10).
  Only purging removes these rows; a write that waits longer than half of `ClaimTimeout` before its batch writes its row again.
- **E-5** `IExpiredRecords.PurgeAsync()` removes the records of every expiring store that have expired by the purging instance's clock;
  `PurgeAsync<T>()` those of one store (`InvalidOperationException` if it is not registered or does not expire). It reads only the rows of E-4
  that are due, never the partitions of records (except E-10), and deletes each record only if it is unchanged since it was read (ETag), through the normal
  delete: index rows, claims, rows of N-7, long values and files go with it. It returns the number of records it removed. It removes rows of E-4
  whose record is gone or expires at another time (if no row lists it there, E-11) once it removed the record or the row is older than `ClaimTimeout`, so it never removes the row of
  a write still in progress, nor one of another confined store of the same kind (K-11). A record it cannot remove does not stop the others: it throws the first failure at the end, and the next purge
  tries again. Several purges can run at once, alongside writes; each record is removed and counted once. Cancellation stops it between
  records.
- **E-6** Every instance decides by its own clock: with clocks apart, a record can be visible on one instance and invisible on another for that
  difference, and the instance ahead removes it first.
- **E-7** `ReindexAsync` lists the records that have an expiry but no row of E-4, such as those written before the declaration, so that
  purging finds them. It does not remove rows of E-4, and writes none for a store that purges by scan (E-10).
- **E-8** `AddExpiryPurge(interval)` (positive, at most 30 days, else `ArgumentOutOfRangeException`) registers one hosted service that calls
  `IExpiredRecords.PurgeAsync()` (E-5) each `interval` of the registered `TimeProvider`, the first time one interval after the host has
  started; the start itself purges nothing and is not delayed. A purge that fails is logged and the next interval tries again; the service
  never ends because of it. Stopping the host cancels a purge in progress and ends the service without an error. Calling it again replaces
  the interval and still registers one service. Without the call nothing purges by itself.
- **E-9** `AddExpiryHandler<T, THandler>()` registers an `IExpiryHandler<T>`, whose `BeforePurgeAsync` runs before an expired record is deleted,
  whether by `PurgeAsync` or by a write that finds it in its way (E-3), and with the whole record, long values included. It does not run for a
  `DeleteAsync` or `DeleteAllAsync` of a record that has not expired. Each call has a service scope of its own.
  - One handler per type. A second one, or one for a type that is not registered or does not expire, is a `StoreConfigurationException` at the
    first use of the library, whatever the order of `AddStore` and `AddExpiryHandler`.
  - The record is read right before the call, behind a committed large unit (U-18); if it is gone, has changed since it was found expired, or has not
    expired, the handler does not run. Afterwards exactly the version it got is deleted (ETag). The library holds no lock on the partition meanwhile
    (a large unit gives its lock back first, U-12), so the handler may use the stores, also the same partition. A write to its own record is an
    `InvalidOperationException`, as it would call the handler again without end.
  - If it throws, or the record cannot be read, the record stays. A purge goes on with the other records and throws the first failure at the end
    (E-5), the next one tries again; a write fails with that exception and changes nothing. A `StorageConflictException` or
    `UnitOfWorkTooLargeException` of the handler's own writes arrives as the inner exception of an `InvalidOperationException`, so that nobody
    takes it for the outcome of the write. Cancellation passes through.
  - It can run more than once for a record: after a failure or a crash behind it, and in several purges and writes at once, of which one deletes
    and counts the record. So it must be repeatable. By the time a slow handler ends, another instance can have added a new record under the same
    key; it must work with what its record names, not with the key alone.
  - An instance that does not see the record as expired - a release without the expiry, a clock behind (E-6) - can still change it while the handler
    runs. The changed record then stays, although the handler has run for the version before.
  - Without a handler purging and writes make the same calls as before; with one each removal reads the record once more.
- **E-10** `ExpiresAt(x => x.Property, o => o.PurgeByScan())`: writes list no record (E-4), so an add costs one call, and `PurgeAsync` finds the records that
  are due with a filter on the property, sent to the server, in the partitions (K-10) and keys (K-5) of the store. So it also finds
  records written or changed by a release that does not know the expiry, without `ReindexAsync`. The service reads all records of the store for each
  purge; it returns only those due, without their other columns. Where the server cannot compare the property (a codec without `Order`, M-13; a part of a raw
  key), it returns all of them and the library decides. All else is as in E-5 and E-9.
  - Together with `ExpireAfter` it is a `StoreConfigurationException`.
  - Rows of E-4 from before the switch, or of instances still without it, change nothing about when a record expires. Each purge also reads those that are
    due and removes them as in E-5, so they are gone once the last listed time and `ClaimTimeout` have passed.
  - Switching back needs `ReindexAsync` (E-7): it lists the records written in between.
- **E-11** A release that does not know the expiry can change the `ExpiresAt` property and leave `_expires` as it was. The property wins if it has a value; without
  `ExpireAfter` it decides alone, and null means never. With `ExpireAfter` and no value in the property `_expires` counts, also if that
  release has changed the property of `from` or cleared that of `ExpiresAt`. For rows the library wrote both agree. A value in a blob (M-6) or one that cannot
  be read as a date counts as unknown, and then `_expires` decides.
  - Reads, queries and writes follow at once. If such a release moved the expiry later, the purge that finds the row of E-4 due lists the record under
    its real expiry before it removes that row, so a later purge finds it.
  - If it moved the expiry earlier, the record is invisible from the new instant on, but purging finds it only at the time listed before, unless the store
    purges by scan (E-10), a write meets it (E-3) or `ReindexAsync` has listed it (E-7).
