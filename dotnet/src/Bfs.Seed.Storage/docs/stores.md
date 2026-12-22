# Bfs.Seed.Storage: typed stores

> Developer guide with examples for every feature: [developer-guide.html](developer-guide.html) (open it in a browser). Rules: [SPEC.md](SPEC.md), backups: [BACKUP-DESIGN.md](BACKUP-DESIGN.md).

Typed stores on Azure Table Storage with transactions, unique and sorted indexes, queries with paging, migrations, and
files in Blob Storage. Built on the clients and the connection `SeedStorage` of `AddSeedStorage()` in the same package. Targets `net10.0`.

## Setup

```csharp
public sealed record User(string Tenant, string Id, string? Email, string? Team, int Age)
{
    public string? Notes { get; init; }
    public ImageRef? Photo { get; init; }
}

builder.AddSeedStorage();                       // clients and the connection SeedStorage
builder.Services.AddSentinelStorage();          // optional: options => options.FileGracePeriod = ...
builder.Services.AddStore<User>("users", s => s
    .Kind("User")                               // only if several types share the table
    .Partition(u => u.Tenant)
    .Key(u => u.Id)
    .UniqueIndex(u => u.Email, IndexScope.Global, email => email.Trim().ToLowerInvariant())
    .Index(u => u.Age)
    .TrackAdded(acrossPartitions: true));
```

Inject `IStore<User>`, `IFileStore`, `IMigrationRunner`, `ILocks`, `ICounters`, `ISequences`, `IJobQueue`,
`IJobDispatcher`, `IFailedJobs`, `IExpiredRecords`, `IStorageManifest` and `IUnitRecovery`; all are singletons. `IBackups`
is available after `AddBackups()` (see "Backups"). Locally the connection string
`UseDevelopmentStorage=true` is enough; tables and containers are then created on first use.

### Azure roles

With a managed identity the app needs, on the storage account:

- **Storage Table Data Contributor** for records, indexes, migrations and file tracking
- **Storage Blob Data Contributor** for files and long values
- **Storage Blob Delegator** for signed links
- **Storage Queue Data Contributor** for jobs (sending; the queue trigger needs its own role assignment)

The tables and containers must exist: those of your stores, `sentinelmigrations`, `sentinelfiles`, `sentinel-files` and
`sentinel-overflow`, and if you use them `sentinellocks`, `sentinelcounters`, `sentinelfailedjobs` and your job queues (the
names can be changed in `SentinelStorageOptions`). For backups also the state table `sentinelbackups`
(`BackupOptions.StateTable`): the library does not create it, so create it with Terraform or the other infrastructure
and give the app identity Storage Table Data Contributor on it.

## Reading and writing

```csharp
var added = await users.AddAsync(new User("acme", "1", "Ann@example.com", "red", 30));  // DuplicateKeyException, UniqueConstraintException
await users.ReplaceAsync(added.Value with { Age = 31 }, added.ETag);                    // ConcurrencyException if changed since
await users.UpsertAsync(new User("acme", "2", null, "red", 25));

var acme = users.In("acme");
var user = await acme.GetAsync("1");
await acme.ModifyAsync("1", u => u with { Age = u.Age + 1 });                           // repeats after conflicts
await acme.DeleteAsync("2");
var byEmail = await users.FindByUniqueAsync("Email", "ann@example.com");
```

Keys of several parts: `.Key(o => o.Year, o => o.Number)` and `GetAsync(Key.Of(2026, 17))`.

## Units of work

All writes to one table and partition, of any kind, take effect together or not at all.

```csharp
await acme.BeginUnitOfWork()
    .Add(new User("acme", "3", null, "blue", 40))
    .Delete<User>("1")
    .CommitAsync();
```

A unit of work is one batch of Table Storage: at most 100 row operations, index rows included; more is
`UnitOfWorkTooLargeException`.

### Large units of work

A table can take units of work beyond one batch, e.g. a billing run with hundreds of items:

```csharp
services.AddStore<BillingItem>("billing", s => s.Partition(b => b.Tenant).Key(b => b.Id).LargeUnitsOfWork());

var run = billing.In(tenant).BeginUnitOfWork();     // same API; up to 5,000 row operations and 32 MB
foreach (var item in items) run.Add(item);
await run.CommitAsync();                            // all of it or nothing, also after a crash
```

The declaration holds for every type of the table and must be the same in every app that writes it. How it works: the
unit locks its partition, checks everything, stores its operations in a blob and commits with one write to a journal row.
From there it is applied batch by batch; if the process dies, the next read or write of the partition - by any instance -
completes it. Readers of the partition never see half of it.

What it costs, in tables that declare it:

- every write carries one more row operation (a single batch holds 98 instead of 100), every read of a partition one more
  point read, also with `Select`; a read that meets a unit committed meanwhile runs again, each time with the whole
  budget of `MaxScanned`;
- while a unit prepares, other writes to its partition wait up to `LargeUnitWait` (30 s) and then throw
  `PartitionBusyException`; reads go on. A unit that prepares longer than `LargeUnitLease` (1 min) without progress is
  abandoned and fails with `PartitionBusyException`, nothing written;
- queries over all partitions (`QueryAllPartitions` on every path, `LatestAsync` of a store) and `AsAsyncEnumerable` are
  not covered: they may see a unit while it is being applied.

Indexes of every kind, `TrackAdded`, expiry, files, jobs, raw keys and confined stores work in a large unit as in a small
one. A backup taken while a unit is committed and not yet applied holds the unit; the restore completes it.

Run the recovery from a timer (every few minutes), so that a unit whose process died is completed even if nobody touches
its partition:

```csharp
int completed = await provider.GetRequiredService<IUnitRecovery>().RecoverAsync(ct);
```

Existing tables need no migration. Deploy the declaration to all writers before the first large unit runs.

## Queries

```csharp
var adults = await acme.Query().Where(u => u.Age >= 18 && u.Team == "red").OrderBy(u => u.Age).ToListAsync();
var plan = acme.Query().Where(u => u.Age >= 18).Explain();                              // Index "Age"
var all = await users.QueryAllPartitions().AllowScan().CountAsync();
var found = await acme.Query().Where(u => u.Notes!.Contains("vip")).AllowClientEvaluation().ToListAsync();
```

A `DateTime` in a condition is converted to UTC like a stored one, so `u.CreatedAt > DateTime.Now` works as expected.
Conditions on keys and indexes read only what they need. Everything else reads the partition, and a query over all partitions
the table; that has to be allowed with `AllowScan()`.

### Newest first and paging

```csharp
app.MapGet("/users", async (string? cursor, IStore<User> users, CancellationToken token) =>
{
    try
    {
        var page = await users.LatestAsync(50, cursor, token);                          // or any query: .PageAsync(50, cursor, token)
        return Results.Ok(new { items = page.Items.Select(i => i.Value), next = page.Cursor });
    }
    catch (ArgumentException)
    {
        return Results.BadRequest("Invalid cursor.");
    }
});
```

`next` is null on the last page. A cursor is safe in a URL, needs no state on the server and never expires. It is readable for
the client: it contains the key of the last record and, with `OrderBy`, its value.

`TrackAdded` takes the creation time from the clock. To keep the original order of imported records, take it from a property
instead: `.TrackAddedAt(e => e.OccurredAt, acrossPartitions: true)`. `AddedAt` is then that time, equal times come in key order,
a record moves when the property changes, and records without a time come last (SPEC N-11 to N-14).

### All partitions of a tenant, and deleting by query

When the partition key starts with the tenant, `QueryAllPartitions().Where(x => x.TenantId == tenant)` reads only the partitions
of that tenant (`Explain().Path` is `PartitionRange`) and needs no `AllowScan()`; `Contains` on a list of tenants does the same.
`StartsWith` and ranges on the first part read a range of partitions, which still needs `AllowScan()`.

`DeleteAllAsync` deletes what a query matches as `DeleteAsync` would, with index rows, unique values, overflow blobs,
newest-first rows and files, in batches per partition:

```csharp
var result = await users.QueryAllPartitions().Where(u => u.TenantId == tenant).DeleteAllAsync(
    new DeleteAllOptions { MaxRecords = 10_000, Cursor = saved, Progress = progress }, token);
// result.Cursor is null when nothing more matches; otherwise pass it on the next call.
```

It needs `AllowScan()` and `AllowClientEvaluation()` where reading the query does. After a crash or cancellation call it again
(with the last reported cursor, or without one): it deletes the rest and counts only what it deleted itself. A record that was
changed meanwhile is deleted only if it still matches.

### Indexes over several properties

```csharp
services.AddStore<Ticket>("tickets", s => s.Partition(t => t.Project).Key(t => t.Id)
    .Index(t => new { t.Status, t.Priority })                                           // name "Status_Priority"
    .UniqueIndex(t => new { t.Assignee, t.Due }, name: "Slot"));

var open = await project.Query().Where(t => t.Status == "open" && t.Priority >= 2).ToListAsync();   // Index "Status_Priority"
var board = await project.Query().OrderBy(t => new { t.Status, t.Priority }).PageAsync(50);
var taken = await project.FindByUniqueAsync("Slot", Key.Of("kim", new DateOnly(2026, 5, 1)));
```

The index orders by its properties one after another. Conditions use it when its first property is restricted: equality on
leading properties, then a range or prefix on the next. A unique index makes the combination unique; a record with null in
one of the properties is exempt.

### Order of ties

```csharp
.Index(t => t.Due, new IndexOptions { Descending = true, KeysDescending = true })       // newest day first, then greatest key
```

Records with the same value come in key order, with `KeysDescending` in descending key order. A second property in the index
(see above) orders ties by a value instead.

### Indexes across partitions

```csharp
.Index(t => t.Assignee, new IndexOptions { Scope = IndexScope.Global })

var mine = await tickets.QueryAllPartitions().Where(t => t.Assignee == "kim").ToListAsync();          // no AllowScan needed
var page = await tickets.QueryAllPartitions().OrderBy(t => t.Assignee).PageAsync(50, cursor);
```

Results come in the order value, partition, key. Such an index costs one or two more calls per write that changes its value,
because its rows live outside the partition of the record. Queries within a partition do not use it. A process that dies
mid-write can leave a row behind; queries skip it and `ReindexAsync` removes it later.

### Texts regardless of case

```csharp
public static class Text
{
    public static string? Fold(string text) => text.Trim().ToLowerInvariant();          // the same result for the same text, always
}

.Index(u => u.Email, new IndexOptions { Normalize = Text.Fold })                         // also over several properties and with IndexScope.Global
.Index(u => u.Name, new IndexOptions { Name = "NameFolded", Normalize = Text.Fold })

var byMail = await acme.Query().Where(u => Text.Fold(u.Email!) == Text.Fold(input)).ToListAsync();     // "Ann@X.de" finds "ann@x.de "
var typed = await acme.Query().Where(u => Text.Fold(u.Name!)!.StartsWith(Text.Fold(prefix)!)).PageAsync(20);
var sorted = await acme.Query().OrderBy(u => Text.Fold(u.Name!)).PageAsync(50, cursor);                // anna, Anna, ANNA, bob
```

The index holds what the function returns; the record keeps the text as written. A condition or ordering goes through the
index when it applies **the same function** to the property, like an expression index in SQL (`lower(email) = lower($1)`).
The library normalizes only the stored side, so normalize the value you compare with too. `u.Email == value` stays an exact,
ordinal comparison and does not use such an index. Declare the function as a method or keep the delegate in a field, so that
queries can name it; an inline lambda cannot be named. The order is ordinal on the normalized texts, not linguistic.
Changing the function, or adding it to an index that has records, needs `ReindexAsync<T>()` in a migration; until then the
index misses older records. For a unique index, `normalize` on `UniqueIndex` with `FindByUniqueAsync` does the same.

### Indexes over the elements of a list

```csharp
.IndexEach(t => t.Tags)                                                                  // List<string>, string[], int[] ...

var bugs = await project.Query().Where(t => t.Tags!.Contains("bug")).ToListAsync();     // Index "Tags"
```

A record is found under each of its distinct elements, at most 40 per record. With `IndexScope.Global` the same works in
`QueryAllPartitions`.

### Pages by number

```csharp
var page = await project.Query().Where(t => t.Status == "open").PageAtAsync(pageNumber: 3, pageSize: 25);
// page.Items, page.TotalCount, page.PageCount
```

Prefer cursors. Table Storage cannot skip: page 3 reads past the matches of pages 1 and 2, and the total reads past all matches
(index rows only, where an index within the partition answers the whole query). `maxSkip` (default 10,000) limits how far
back a page may lie; `withTotal: false` stops after the page. Page numbers shift when records come and go between two calls.

### Reading only some properties

```csharp
var titles = await project.Query().Where(t => t.Status == "open")
    .Select(t => new { t.Id, t.Title, t.Priority })                 // call it last
    .PageAsync(50, cursor);
// titles.Items[0].Value.Title, titles.Items[0].ETag
```

`Select` transfers only the columns of the properties the selector reads (and those the conditions need) and does not fetch the
long values of the others from their blobs: use it for lists of records with large texts or JSON. The selector may only read
stored properties; the result is a class (an anonymous type, a record of yours, a string), and the record itself is not
constructed. Matches, order and cursors are those of the query without `Select`, so a cursor works for both. Expired records stay
invisible whatever is selected. `ToListAsync`, `FirstOrDefaultAsync`, `AsAsyncEnumerable` and `PageAtAsync` work as well; count and
delete on the query itself (SPEC Q-26 to Q-28).

### A budget for searches

```csharp
var page = await history.In(user).Query().NewestFirst()
    .Where(h => h.Prompt!.Contains(term)).AllowClientEvaluation()
    .MaxScanned(2000)                                               // examine at most 2,000 records per call
    .Select(h => new { h.Id, h.Prompt, h.CreatedAtUtc })
    .PageAsync(20, cursor);
// page.ScanBudgetEnded: the budget was used up first; page.Items may hold fewer than 20, even none.
// page.Cursor continues behind the last record examined; null is the end.
```

A condition that is evaluated after reading can make one call read a whole partition for a handful of matches. `MaxScanned(n)`
stops a call after `n` records, matching or not: `PageAsync` returns what it found with a cursor to continue, so a client can show
"searched so far, load more". Following the cursors returns every match once, however the budget changes between calls.
`ToListAsync`, `FirstOrDefaultAsync`, `AsAsyncEnumerable`, `CountAsync` and `PageAtAsync` cannot return a cursor: they throw
`ScanBudgetExceededException` instead of returning an incomplete result, which makes the budget a guard for them.
`DeleteAllAsync` stops with a cursor. Rows that the server filters out do not count (SPEC Q-29 to Q-31).

## Files

```csharp
var photo = await files.UploadImageAsync(stream, new FileUploadOptions("ann.png", MaxBytes: 10_000_000)); // width, height, real content type
await acme.ModifyAsync("3", u => u with { Photo = photo });         // the file now belongs to the record
await acme.DeleteAsync("3");                                        // and is deleted with it

await using var content = await files.OpenReadAsync(photo);
var link = await files.GetReadUrlAsync(photo, TimeSpan.FromMinutes(10), asDownload: true);
```

`UploadAsync`, `UploadTextAsync` and `UploadVideoAsync` work alike. A browser can upload directly:

```csharp
var ticket = await files.CreateUploadAsync("video/mp4", TimeSpan.FromHours(1));   // client: PUT ticket.Url with ticket.Headers
var video = await files.AsVideoAsync(await files.CompleteUploadAsync(ticket.UploadId));
```

Uploads that never reach a record, and what crashes leave behind, are removed by `CleanupAsync`. Call it from a timer:

```csharp
[Function("CleanupFiles")]
public Task Run([TimerTrigger("0 0 3 * * *")] TimerInfo timer, CancellationToken token) => files.CleanupAsync(token);
```

Register every store with file properties in the app that runs the cleanup. It keeps files of types it does not know.

### Folders, further containers and existing blobs

```csharp
services.AddSentinelStorage(o => o.FileContainers = ["videos"]);   // FilesContainer stays the default

var image = await files.UploadImageAsync(stream, new FileUploadOptions("a.png") { Folder = $"tenant/{tenant}/images", Container = "videos" });
// image.Name == "tenant/{tenant}/images/{random}", image.Container == "videos"

FileRef adopted = await files.AdoptAsync("tenant/t1/images/old.jpg", "image/jpeg", new FileAdoptOptions("old.jpg"));
ImageRef adoptedImage = await files.AsImageAsync(adopted);                 // reads width and height, as after a direct upload
await logs.In(key).ModifyAsync(id, l => l with { Images = [adoptedImage] });   // a property like IReadOnlyList<ImageRef> Images; attached like an upload
bool there = await files.ExistsAsync(adopted);
```

A container must be declared in `FileContainers`; references of before (without `Container`) keep pointing to `FilesContainer`.
`AdoptAsync` hands a blob that exists already over to the library. Until a record has it, the cleanup only forgets it and never
deletes it; once a record had it, it is deleted with the record, unless `DeleteWithRecord = false`.

### Listing files

```csharp
var folder = new FileListOptions { Prefix = $"tenant/{tenant}/images/", Container = "videos" };   // both optional

FilePage page = await files.ListAsync(100, cursor, folder);         // page.Cursor for the next page; null at the end
foreach (FileEntry entry in page.Items)                             // Name, Container, Size, ContentType, LastModified
    Console.WriteLine($"{entry.Name} {entry.Size}");

await foreach (var entry in files.ListAllAsync(folder, token))      // the same as a stream, loaded page by page
{
    await using var content = await files.OpenReadAsync(entry.ToFileRef());                           // read it, or hand out a link
    FileRef adopted = await files.AdoptAsync(entry.Name, entry.ContentType, new FileAdoptOptions { Container = entry.Container });
}
```

The listing shows every blob of the container in name order, whether a record has it or not, also blobs the library never
wrote: it reads the container, not the library's tracking, and does not tell who owns a file. A prefix is compared character
by character, so end a folder with `/` (`tenant/4` also matches `tenant/42/...`). A reference made with `ToFileRef()` reads the
file; to give a blob the library does not track to a record, adopt it first. Listing needs no role beyond Storage Blob Data
Contributor.

```csharp
var own = new FileListOptions { Prefix = $"tenant/{tenant}/", OnlyTracked = true };
await foreach (var entry in files.ListAllAsync(own, token))         // only files the library tracks
    total += entry.Size;
```

`OnlyTracked` leaves out what the library does not track: blobs other code wrote and nobody adopted, adopted blobs the
cleanup gave back, and files that are being deleted. What remains are the files of records, files not yet attached to one
(until the cleanup takes them), direct uploads once their content is there, and adopted blobs. The entries are the same, and
the listing still does not tell whether a record has a file. It reads every blob under the prefix as before and the tracking
rows of each page in one query, so it costs about twice the requests, and a page takes longer where few blobs are tracked:
keep the prefix narrow in a container that mostly holds blobs of other code. It also needs Storage Table Data Contributor,
which the app has anyway. A cursor continues only a listing with the same `OnlyTracked`.

### Raw files: by path, without tracking

For apps that choose blob names themselves, overwrite files or keep plain names in their data:

```csharp
services.AddSentinelStorage(o => o.RawFileContainers = ["exports", "pictures"]);

IRawFiles exports = files.Raw("exports");
await exports.PutAsync($"{exportId}/project.json", stream, "application/json");    // overwrites; overwrite: false throws IOException
await using Stream? content = await exports.OpenReadAsync($"{exportId}/project.json");                // null: not there
int deleted = await exports.DeleteFolderAsync(exportId);                           // "4" never touches "42/..." nor a file named "4"

// The same link all day, so that browsers can cache the picture; it works at least one more hour.
Uri link = await files.Raw("pictures").GetReadUrlAsync(path, new ReadUrlOptions(TimeSpan.FromHours(1), StableFor: TimeSpan.FromDays(1)));
```

- **Nobody cleans up.** Raw files belong to no record, and `CleanupAsync` never touches them: delete them yourself.
- **A container is raw or tracked, never both.** Declaring it as both is a `StoreConfigurationException`, and the other methods of
  `IFileStore` refuse a raw container, also through `FileEntry.ToFileRef()`.
- An overwrite is all or nothing, with content and content type. A stream that is open while the file is replaced throws an
  `IOException` instead of mixing versions.
- If `DeleteFolderAsync` throws an `AggregateException`, some files are left; call it again.
- **Stable links**: `MinimumLifetime` and `StableFor` are at most 7 days together. With an account key every instance gives the same
  link. With a managed identity it is the same within one instance until it restarts; other instances give other links. An
  overwritten file keeps its link, so browsers may show the old content.
- `NamePrefix` and `NameSuffix` apply to raw containers only with `NameScope.All`.

## Migrations

```csharp
public sealed class UserIndexes : IMigration
{
    public string Id => "2026-12-17-user-indexes";

    public Task UpAsync(IMigrationContext context, CancellationToken token) => context.ReindexAsync<User>(token);
}

builder.Services.AddMigration<UserIndexes>().AddMigrationsOnStartup();
```

**An index or `TrackAdded` declared after records exist finds the old records only after `ReindexAsync` in a migration.**
Until then queries over the index leave them out, and a unique index does not protect their values.

Each migration runs once per storage account, one instance at a time. After a failure it runs again, so it must tolerate that;
long ones save a checkpoint. A migration that works longer than `MigrationLease` (10 minutes) without a checkpoint can lose its
lock.

## Locks

```csharp
public sealed class Nightly(ILocks locks)
{
    [Function("Nightly")]
    public async Task Run([TimerTrigger("0 0 2 * * *")] TimerInfo timer, CancellationToken token)
    {
        // False without running the work if another instance holds the lock.
        await locks.RunExclusiveAsync("nightly-report", async (handle, lost) =>
        {
            await BuildReportAsync(handle.FencingToken, lost);   // lost: cancelled when the lock is lost or token is
        }, cancellationToken: token);
    }
}

await using var handle = await locks.AcquireAsync("tenant/acme/import", wait: TimeSpan.FromSeconds(10)); // LockUnavailableException
var maybe = await locks.TryAcquireAsync("tenant/acme/import");                                          // null if held

// Once per storage account, e.g. a backfill at startup; a failed run is not marked done and runs again next time.
await locks.RunOnceAsync("2026-12-18-backfill-v1", token => BackfillAsync(token));
```

A lock is a row in `sentinellocks` that is held for `LockLease` (1 minute). An open handle renews it every third of the lease
on its own; dispose it to release the lock at once. A crashed holder blocks the name for at most one lease. Watch
`handle.Lost` (or the token of `RunExclusiveAsync`) in long work: it is cancelled as soon as the lock may be held by someone
else. Store `FencingToken` with your writes and reject those with a smaller one, so that a holder that was paused past its
lease cannot overwrite the work of the next. Locks are not reentrant, also not within one instance. Names have 1 to 400
characters, any characters; `RunOnceAsync` ids are separate from lock names.

## Counters and limits

```csharp
// Per user and hour, per tenant and day: all or nothing.
var result = await counters.TryAddAllAsync(
[
    new CounterLimit(new CounterKey("images", $"{tenant}/{user}", CounterWindow.Hour), 20),
    new CounterLimit(new CounterKey("images", tenant, CounterWindow.Day), 500),
], amount: 1, operationId: requestId);
if (!result.Accepted)
    return TooManyRequests(retryAt: result.RetryAt);

await counters.AddAsync(new CounterKey("storage-bytes", tenant), bytes);           // Total: one counter for all time
await counters.AddAsync(new CounterKey("images", tenant, CounterWindow.Day), -1, at: reservedAt); // give back in its window
var history = await counters.GetHistoryAsync(new CounterKey("images", tenant, CounterWindow.Day), from, to);
await counters.PurgeAsync("images", DateTimeOffset.UtcNow.AddDays(-90));            // nightly, from a timer
await counters.DeleteAsync("images", $"{tenant}|{user}");                           // one scope, all windows and Total
await counters.DeleteByScopePrefixAsync("images", $"{tenant}|");                    // every scope that starts like this
```

Counters live in `sentinelcounters` and are safe across instances: no add is lost and no limit is exceeded. Values never go
below zero. Windows are in UTC: weeks start on Monday, months and years follow the calendar. Pass an `operationId` when a call
may be repeated (a retried HTTP request, a redelivered job): repeating it in the same window then changes nothing. Without
one, an error other than a conflict leaves open whether the add happened. `TryAddAllAsync` is not atomic across counters:
others can see the first counters raised until a refusal gives the amount back.

`DeleteAsync` and `DeleteByScopePrefixAsync` remove counters with their operation ids, per name; call them again after a
failure. End a prefix with your separator, so that `tenant-4|` does not match `tenant-42`. A very long scope with special
characters (hashed in the key) that was last written by 0.12.0 or earlier is found by its exact scope only (SPEC C-12).

## Sequences

```csharp
var id = $"cust-{await sequences.NextAsync("customers"):000}";                   // cust-001, cust-002, ...
var number = await sequences.NextAsync($"projects-{year}", operationId: requestId); // per year; safe to repeat
var block = await sequences.ReserveAsync("invoices", 50);                          // block.First .. block.Last
await sequences.EnsureAtLeastAsync("customers", highestImportedNumber);            // after an import: atomic, never lowers
await sequences.PurgeOperationIdsAsync("customers", DateTimeOffset.UtcNow.AddDays(-30)); // nightly, if you use ids
```

`ISequences` hands out increasing numbers per name, never one twice, also across instances (SPEC S). They live in
`sentinelcounters`. Values have no gaps as long as calls succeed; a call whose answer is lost may have used its values. Pass
an `operationId` and repeat the call after an error: it then returns the same values. `EnsureAtLeastAsync` replaces the
read-then-add seeding with counters, which can overshoot when two instances seed at once.

## Expiry

```csharp
services.AddStore<RefreshToken>("tokens", s => s.Partition(t => t.Hash).Key(t => t.Slot).ExpiresAt(t => t.ExpiresAtUtc));
services.AddStore<CacheEntry>("cache", s => s.Partition(c => c.Area).Key(c => c.Key).ExpireAfter(TimeSpan.FromHours(1)));

public Task Run([TimerTrigger("0 30 3 * * *")] TimerInfo timer, CancellationToken token) => expired.PurgeAsync(token); // IExpiredRecords
```

From its expiry on a record is gone for every read, query and count, and writes treat it as absent: its key and unique
values are free again. `ExpireAfter` without `from` counts from the last write. `PurgeAsync` removes expired records with
their index rows, claims, long values and files, and reads only what is due. Each instance decides by its own clock. Records
written before the declaration expire by their properties; `ReindexAsync` lets the purge find them (SPEC E).

If a record owns things the library does not track, such as blobs written past `IFileStore`, a handler removes them first:

```csharp
services.AddExpiryHandler<Attachment, DeleteAttachmentPictures>(); // one per type, resolved in a scope of its own

public sealed class DeleteAttachmentPictures(IPictureStore pictures) : IExpiryHandler<Attachment>
{
    // Repeatable: it can run more than once for a record. What is gone already counts as done.
    public Task BeforePurgeAsync(Attachment upload, CancellationToken token) => pictures.DeleteIfExistsAsync(upload.PictureNames, token);
}
```

It gets the whole record, also when a write removes an expired record that is in its way. If it throws, the record stays and the
next purge tries again; such a write fails and changes nothing. Delete what the record names, not what follows from its key: a new record may
have the same key by then (SPEC E-9).

`ExpiresAt(x => x.ExpiresAtUtc, o => o.PurgeByScan())` saves the extra call that lists each new record by its expiry. The purge
then looks through the store with a filter on the server, so use it for small tables. It also finds records that an older release
without the expiry wrote. Listing rows from before the switch do no harm: purges remove them as they come due. Switching back
needs `ReindexAsync`. Not together with `ExpireAfter` (SPEC E-10).

If an older release changes the `ExpiresAt` property, the property counts, not the expiry stored next to it. Moved earlier, the
record is invisible in time, but without `PurgeByScan` it is only purged at the time listed before (SPEC E-11).

To purge without a timer of your own, `services.AddExpiryPurge(TimeSpan.FromHours(6))` registers a hosted service that calls
`PurgeAsync()` once per interval (first one interval after start, by the registered `TimeProvider`). A failed purge is logged
and tried again at the next interval; a second call replaces the interval (SPEC E-8).

## Jobs and outbox

```csharp
public sealed record ResizeImage(string Tenant, string ImageId);

public sealed class ResizeHandler(IStore<Image> images) : IJobHandler<ResizeImage>
{
    public async Task HandleAsync(ResizeImage job, JobContext context, CancellationToken token)
    {
        // Delivery is at least once: make it repeatable, e.g. by checking a status first.
    }

    public Task GiveUpAsync(ResizeImage job, JobContext context, Exception exception, CancellationToken token) =>
        images.In(job.Tenant).ModifyAsync(job.ImageId, i => i with { Status = "failed" }, token);
}

builder.Services
    .AddJobQueue("images", q => q.Job<ResizeImage>("resize-image"))   // the kind stays the same across renames
    .AddJobHandler<ResizeImage, ResizeHandler>();

// One trigger per queue serves every kind of that queue.
public sealed class ImageQueue(IJobDispatcher dispatcher)
{
    [Function("ImageQueue")]
    public Task Run([QueueTrigger("images", Connection = SeedStorageOptions.ConnectionName)] QueueMessage message, CancellationToken token) =>
        dispatcher.DispatchAsync(message, token);
}
```

Send a job with `IJobQueue.EnqueueAsync(job, new JobOptions { Delay = ..., TimeToLive = ..., JobId = ... })`, or together with
a write in a unit of work, where it is sent only if the commit succeeds:

```csharp
await images.In(tenant).BeginUnitOfWork()
    .Add(image)
    .Enqueue(new ResizeImage(tenant, image.Id))
    .CommitAsync();
```

The job becomes an outbox row in the batch of the unit of work (it counts towards the 100 operations). Before the batch the
library sends a check message that arrives after `OutboxCheckDelay` (5 minutes); after the commit it sends the job and deletes
the row. If the process dies in between, the check message sends the job. Queries and `ReindexAsync` never see outbox rows.
`OutboxCheckDelay` must be positive and at most 7 days; otherwise `Enqueue` throws `InvalidOperationException`.

The dispatcher, not host.json, decides about retries: when a handler throws, it sends the job again with the next delay of
`JobRetryDelays` (30 s, 2 min, 10 min, 30 min) and returns, so the queue deletes the delivered message. After
`JobMaxAttempts` (5) attempts, or at once for `PermanentJobException`, it calls `GiveUpAsync` and records the job in
`IFailedJobs`, where an admin page can list, retry, delete and purge entries. If `GiveUpAsync` throws, the entry's `Error` tells
that too. A retry that would arrive only after the job's
time to live is not sent; the job counts as failed at once. Retrying an entry from `IFailedJobs` starts the job afresh:
attempt 1, the same job id, enqueued now and without a time to live. A crash during handling counts as an attempt
through the delivery count. Set `maxDequeueCount` in host.json at least as high as `JobMaxAttempts`:

```json
{
  "version": "2.0",
  "extensions": { "queues": { "maxDequeueCount": 5, "visibilityTimeout": "00:00:30" } }
}
```

`DispatchAsync` throws only when it could not record the outcome (a send or the failed-job entry failed) or on cancellation;
the queue then delivers the message again. Messages that are not jobs of this library, cannot be deserialized or have a kind
without a handler in this app are recorded as failed (`Unreadable`, `UnknownKind`); `UnknownKind` entries can be retried after
a deployment that knows the kind.

### Messages without the envelope

Messages of producers that do not use the library yet are run by a handler of a declared type, after the envelope failed:

```csharp
.AddJobQueue("images", q => q
    .Job<ResizeImage>("resize-image")
    .AcceptLegacy(text => JsonSerializer.Deserialize<ResizeImage>(text), job => job.ImageId))   // null: not this type
```

Parsers are tried in the order of declaration, on the text and on its Base64 decoding. Retries of a legacy job are sent in the
envelope; a failed one is retried from `IFailedJobs` with its original text. The other way round, `IJobQueue.SendRawAsync(queue, text)`
and `IUnitOfWork.EnqueueRaw(queue, text)` send a text as it is, e.g. for a consumer that is not switched yet; the outbox
guarantees hold for `EnqueueRaw`. For `EnqueueRaw` to a queue the app does not declare, set `OutboxCheckQueue` to a queue its
dispatcher serves; the check message goes there.

### Sharing a queue with a release without the library

While an older release without the library still reads the queue (two environments on one account, or a rollback), send jobs
additively. Then retries and new jobs keep the bare JSON it knows:

```csharp
.AddJobQueue("project-removals", q => q
    .Job<ProjectRemoval>("project-removal")
    .AcceptLegacy(Parse, job => job.TenantId)
    .SendAs(JobWireFormat.Additive))   // default: Envelope
```

The message is the job's own JSON object with one more property, `$job`, which holds the job id, the attempt and the like. The
dispatcher keeps its attempt count; other consumers ignore the property. It reads the envelope, additive and bare messages whatever is
set, so the format can be switched either way with messages waiting. Mind:

- The old release must be able to parse the JSON of **your job type**: a retry is written from the type with `JsonOptions`
  (camelCase by default), not copied from the original text. If it expects `TenantId`, declare `[JsonPropertyName("TenantId")]` or set
  `JsonOptions`. It must ignore unknown properties, which System.Text.Json does by default, except with
  `UnmappedMemberHandling.Disallow`, for polymorphic types and with `ReferenceHandler.Preserve`.
- The old release cannot read the check messages of units of work either. Set `OutboxCheckQueue` to a queue that only releases with the library
  read, and give it a trigger that calls the dispatcher; otherwise the check messages go to the shared queue.
- A job must serialize to a JSON object without a property `$job`; otherwise sending it is an `ArgumentException`. A bare message that
  yields such a job runs once; if that fails, it is in `IFailedJobs` with its text.
- Library releases up to 0.12.0 read additive messages only through `AcceptLegacy`, as bare ones that start at attempt 1. If one of them shares
  the queue, first deploy a release that reads all forms everywhere, then the one with `SendAs(Additive)`.
- Once no old release is left, remove `SendAs`.

## Existing tables: raw keys

By default the library encodes keys, so that any text works as a key. A table that other code already fills has keys like
`tu|{tenant}|{user}` or `user:{id}`; a store declared with `RawKeys()` reads and writes them as they are, in place:

```csharp
builder.Services.AddStore<Membership>("tenantmemberships", s => s
    .RawKeys()
    .PartitionFormat("user:{0}", m => m.UserId)   // PartitionKey "user:u-1"
    .Key(m => m.TenantId));                        // RowKey "t1"

builder.Services.AddStore<TimelineEntry>("imagelogtimeline", s => s
    .RawKeys()
    .PartitionFormat("tu|{0}|{1}", e => e.TenantId, e => e.UserId)
    .KeyFormat("{0:D19}|{1:N}", e => e.ReverseTicks, e => e.Id));

var newest = await timeline.In(Key.Of("t1", "u1")).Query().PageAsync(20);
```

A key of one property is its text; several properties, or text around one, need a format. `Guid` takes `N` or `D`, `int`
and `long` a width (`D19`), dates a custom format; everything is written culture-invariant. Keys order by their text, so
numbers need a width to order by value.

- A raw key must not contain `/ \ # ?` or control characters, must not start with `~` or a non-ASCII character, and has at
  most 1,024 characters. Such a key is an `ArgumentException` before anything is sent.
- A part followed by text in a format must not contain that text: with `"{0}|{1}"`, `"a|b"` is not a valid first part.
- Raw keys cannot be combined with `Kind`.
- **Switching a store with data between encoded and raw keys, or changing a format, is a data migration:** the keys differ,
  so the store does not find the old rows. Only single string keys of letters, digits and `- _ . @` are the same in both forms.

## Sharing a table

A store without a kind takes every row of its table for one of its records. `ConfineToPartitions()` restricts it to its
partitions, so that other stores and rows of other code can live in the same table:

```csharp
builder.Services
    .AddStore<User>("users", s => s.SinglePartition("global").Key(u => u.Id)
        .UniqueIndex(u => u.EMail, IndexScope.Global)
        .ConfineToPartitions())                                    // partition "global" only
    .AddStore<TenantUser>("users", s => s.RawKeys()
        .PartitionFormat("tenant:{0}", u => u.TenantId).Key(u => u.Id)
        .ConfineToPartitions());                                   // partitions starting with "tenant:"
```

Queries over all partitions, `CountAsync`, `ReindexAsync` and migrations then never read or change a row outside, and a key
outside is an `ArgumentException`. With raw keys, `ConfineToPartitions("tenant:")` names the prefix directly. Stores without
a kind (or with the same kind, or with raw keys) can share a table only if their partitions cannot overlap; `AddStore` reports
it otherwise. Confinement changes no stored key, so it can be added to an existing store without a migration.

## Names per environment

```csharp
builder.Services.AddSentinelStorage(o =>
{
    o.NamePrefix = "dev";               // devsentinelmigrations, devsentinel-files, ...
    o.NameScope = NameScope.All;        // also the tables of the stores and the queues: devusers, devmail-jobs
});
```

`NamePrefix` and `NameSuffix` (lower-case letters and digits) are put around the library's own tables and containers, with
`NameScope.All` also around store tables, job queues and `RawFileContainers`, so that several environments can share a storage account. The app
keeps using the declared names (`AddStore("users", ...)`, `JobContext.Queue`); only queue triggers and infrastructure need
the names in storage, which the manifest lists. Names that storage would refuse (too long after prefixing, two names that
become one) are reported at the first use. **Changing prefix or suffix means other tables; existing data is not moved.**

## Manifest

```csharp
var manifest = services.GetRequiredService<IStorageManifest>().Describe();
foreach (var table in manifest.Tables.Where(t => !t.OnDemand))
    Console.WriteLine($"{table.Name}: {string.Join(", ", table.Uses.Select(u => u.Description))}");
```

`Describe()` lists every table, container and queue of the app under its name in storage, with what it is for. It only reads
options and declarations: no storage account is needed, so a test can compare it with the infrastructure definition
(Terraform, `project.yaml`), and a backup can take from it what to copy. `OnDemand` marks what the declarations do not show
to be needed (locks, counters, the migrations table without a registered migration): create those if the app uses the feature.

## Health

```csharp
var report = await services.GetRequiredService<IStorageHealth>().CheckAsync(cancellationToken);
if (!report.IsHealthy)
    logger.LogError("Storage: {Description}", report.Description);   // "2 of 9 storage resources failed: table orders Missing; queue mail Forbidden"

foreach (var failure in report.Failures)
    Console.WriteLine($"{failure.Kind} {failure.Name}: {failure.Status} ({failure.Error})");
```

`CheckAsync()` asks every table, container and queue the registration needs (the manifest without `OnDemand`) whether it exists
and whether the app may use it, and tells per resource: `Healthy`, `Missing` (404: not created yet, or a wrong `NamePrefix`),
`Forbidden` (401, 403: a role assignment is missing), `TimedOut` or `Failed`. It is made for a new environment and for monitoring:
a missing table shows here by name instead of as a 404 in the first request that needs it.

- **It creates nothing and touches no data**, also locally, where the library otherwise creates what it uses. A table is asked
  with a query that finds nothing, a container with a listing that finds nothing, a queue for its properties. To learn whether
  the app may write, it deletes a row and a blob that do not exist; the service counts these as failed requests (404) in its
  metrics. `HealthChecksWrites = false` leaves them out. Sending to a queue cannot be asked without sending, so queues are only
  read, which Storage Queue Data Contributor covers.
- **It is cheap and bounded**: one or two requests per resource, eight resources at a time, no retries of its own, and everything
  together within `HealthTimeout` (5 seconds). Callers at the same time share one check; nothing is cached between checks, so
  let the caller decide how often it runs.
- Locks, counters and the migrations table without a registered migration are not checked, because the declarations do not show that
  the app uses them. Name them to have them checked: `options.HealthOnDemand = [StoragePurpose.Locks, StoragePurpose.Counters]`.
  Further `FileContainers` (read only), `RawFileContainers`, the `OutboxCheckQueue` and the state table of backups are checked when configured.
- Failures are logged as warnings (category `Bfs.Seed.Storage.Health`). `Error` can name the storage account: log it, but
  do not return it from a public endpoint.

The package has no reference to ASP.NET Core health checks. The adapter is a few lines in the app:

```csharp
public sealed class StorageHealthCheck(IStorageHealth storage) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var report = await storage.CheckAsync(cancellationToken);
        var data = report.Resources.ToDictionary(r => $"{r.Kind} {r.Name}", r => (object)r.Status.ToString());
        return report.IsHealthy
            ? HealthCheckResult.Healthy(report.Description, data)
            : new HealthCheckResult(context.Registration.FailureStatus, report.Description, data: data);
    }
}

builder.Services.AddHealthChecks().AddCheck<StorageHealthCheck>("storage", tags: ["dependency"]);
app.MapHealthChecks("/health/dependencies", new() { Predicate = c => c.Tags.Contains("dependency") }).RequireAuthorization();
```

Put it on an endpoint for monitoring, not on the liveness probe: if the platform restarts the app because storage does not
answer, the restart repairs nothing and all instances go down together.

## Column encodings

By default enums are stored by name, decimals as text and other types as JSON with `JsonOptions` (SPEC M-2). Tables that
other code reads or wrote can keep their own format per property (SPEC M-11 to M-15):

```csharp
public sealed class MoneyCodec : IColumnCodec<Money, long>            // any type to a native column type
{
    public ColumnComparisons Comparisons => ColumnComparisons.Order;  // conditions may go to the server
    public long Encode(Money value) => value.Cents;
    public Money Decode(long column) => new(column);
}

builder.Services.AddStore<Invitation>("tenantinvitations", s => s
    .Partition(x => x.Tenant).Key(x => x.Token)
    .Column(x => x.Role, ColumnEncoding.EnumAsInt)                    // int column, as Azure.Data.Tables writes it
    .Column(x => x.Fee, ColumnEncoding.DecimalAsDouble)               // double column; values must fit a double exactly
    .Column(x => x.Budget, new MoneyCodec())
    .Json(x => x.Settings, new JsonSerializerOptions()));             // this JSON column in PascalCase
```

Reads accept both encodings (names and numbers, text and doubles), writes use the declared one. Server-side conditions
only find rows in the declared encoding: rewrite old rows (e.g. a migration that modifies every record) before relying on
queries over them. Keys, partitions and file properties cannot have an encoding.

## Testing your app

The package `Bfs.Seed.Storage.Testing` runs the library on an account in memory: Azure's semantics and limits, a clock that moves
only when the test says so, fault injection and a job host. No Azurite, no `AddSeedStorage`.

```csharp
var services = new ServiceCollection()
    .AddSentinelStorage()
    .AddStore<User>("users", s => s.Partition(u => u.Tenant).Key(u => u.Id))
    .AddJobQueue("images", q => q.Job<ResizeImage>("resize-image"))
    .AddJobHandler<ResizeImage, ResizeHandler>()
    .AddSentinelStorageInMemory();               // replaces backends and TimeProvider, before or after AddSentinelStorage
await using var provider = services.BuildServiceProvider();
var storage = provider.GetRequiredService<InMemoryStorage>();

storage.Clock.Advance(TimeSpan.FromDays(1));    // what the library sees as now
await provider.GetRequiredService<IJobQueue>().EnqueueAsync(new ResizeImage("t1", "i1"), new JobOptions { Delay = TimeSpan.FromMinutes(5) });
var deliveries = await provider.CreateJobHost().RunUntilIdleAsync("images");   // moves the clock to each message, retries included

var faults = provider.GetRequiredService<InMemoryConnection>().Faults;
faults.FailAfter(call => call.IsRecordWrite, new IOException("connection reset"));   // the write happens, the answer is lost
```

`storage.Rows("users")`, `FileNames(...)`, `BlobNames` and `Messages(...)` show what was written. Several providers on one
`InMemoryStorage` act as several instances of the app; `new InMemoryStorage(paging: InMemoryPaging.ShortAndEmpty)` returns short and
empty pages as Azure may. Unlike Azurite, a filter compares only columns of the value's type, as Azure does (SPEC T-3).

## Backups

`IBackups` backs up everything the library stores (tables of all stores, long texts, files, migration history,
counters, locks) into a **repository** and restores a snapshot into empty storage. Every snapshot is a full restore
point; only what changed since the last one is written. Rules and reasons: [BACKUP-DESIGN.md](BACKUP-DESIGN.md) (section 17 says
what is built).

```csharp
services.AddSentinelStorage();
services.AddStore<Note>("notes", ...);

// Where backups go: another provider. Host, login and password come from secrets.
services.AddFtpsBackupRepository(o =>                 // package Bfs.Seed.Storage.Ftps, explicit FTPS
{
    o.Host = configuration["FTP_HOST"]!;              // as in the certificate, e.g. <login>.kasserver.com
    o.User = configuration["FTP_USER"]!;
    o.Password = configuration["FTP_PASS"]!;
    o.BasePath = "backups/customer";                  // one folder per source
});
// or: services.AddAzureBlobBackupRepository(new Uri("https://<other account>.blob.core.windows.net/backups"));
// or: services.AddLocalBackupRepository(@"D:\backups");    // drills and development

services.AddBackups(o =>                              // last: after AddSentinelStorage and the backends
{
    o.SourceId = "myapp-prod";                     // binds the repository to this storage
    o.Retention = new BackupRetention(KeepLast: 14, MaxAge: TimeSpan.FromDays(30));
});
```

`AddBackups()` must be called after every backend registration, including `AddSentinelStorageInMemory()`; a backend
registered afterwards makes resolving `IBackups` throw (BACKUP-DESIGN BK-65).

Nightly, e.g. from a timer trigger:

```csharp
var result = await backups.RunAsync(new BackupRunOptions { TimeBudget = TimeSpan.FromMinutes(8) });
// result.Status: Succeeded, SucceededWithWarnings, Incomplete (call again), Busy, Skipped (a migration runs)
// result.Snapshot?.Consistency: Consistent or Fuzzy; result.Warnings tells why
await backups.PruneAsync(new PruneOptions(DryRun: false));   // the default is a dry run
```

- **Consistency.** The tables are read in passes until two passes in a row are equal; then the snapshot is the state
  of one instant (`Consistent`). If two passes differ, the run stops the app's writes for a short time
  (`BackupOptions.Quiesce`: by default only when needed, at most 5 minutes; writes wait, they do not fail; reads,
  locks and counters go on). If the capture still does not converge, the snapshot is written anyway, marked `Fuzzy`,
  and the run returns and logs a warning.
- **Retention.** `KeepLast` (default 14) and `MaxAge`. The newest snapshot and the newest consistent one are kept
  beyond `MaxAge` with a warning, unless `KeepNewestBeyondMaxAge` is false.
- **Restore.** `await backups.RestoreAsync(snapshotId)` writes into empty storage only, compares every row and blob
  with the snapshot, and then lets the library complete large units of work and repair and check indexes. Locks come
  back free. **Jobs that were committed but not sent when the snapshot was taken are dropped, not sent**
  (`RestoreResult.OutboxRowsDropped`), also those of a large unit of work that the restore completes.
  After a crash or a cancellation, call it again with the same snapshot: it goes on where it was, also when it had
  begun to complete units or to repair. A `RestoreVerificationException` names what differs from the snapshot or
  which store cannot be made sound (for example two records with one unique value); remove the cause and call again.
  Until a call has returned a result, `GetStateAsync().Restore.IsCompleted` is false, a restore of another snapshot
  is a `RestoreInProgressException`, and nothing else may write to the storage. A warning `RestoreInterrupted` in
  the result says that an earlier attempt died while it repaired a store: the store is sound, but
  `Integrity.IndexRowsRepaired` may count too little (BACKUP-DESIGN BK-66). Queues are not backed up. Run a restore drill regularly;
  `VerifyAsync(id, VerifyDepth.Content)` checks a snapshot without restoring it.
- **What you must do.** Create the table `BackupOptions.StateTable` ("sentinelbackups") with the other tables; list
  tables and containers of your own with `IncludeTable`/`IncludeContainer` or leave them out with `Exclude` (a run
  warns about what it finds and nobody listed); alert on `GetStateAsync()`: the last outcome and the age of the newest
  consistent snapshot.
- **Shared accounts.** With `NamePrefix`/`NameSuffix` a backup reads and a restore writes the tables and containers
  of its own environment only, the state table included (`<prefix>sentinelbackups<suffix>`). A snapshot keeps the
  declared names, so a snapshot of prod can be restored by an app with the prefix of staging into staging.
- **Raw files.** `RawFileContainers` are backed up and restored whole. No record says which files must be there, so without
  the write stop a record can name a raw file that was replaced or deleted before it was copied.
- **Append blobs.** Logs written with `AppendBlobClient` come back as append blobs, as long as they were when the run listed them.
  Each snapshot stores a log that has grown as a whole again; rotate large ones. Page blobs are not backed up: a run warns
  with `BlobsLeftOut` and their number. Releases before 0.14.0 cannot read a snapshot with append blobs, and prune
  nothing while there is one: update every instance that uses the repository.
- **A long first backup.** With a `TimeBudget` it can take several nights. Until the first snapshot exists, a prune keeps what was copied
  (at most for `MaxAge`). If a later addition takes more than `SweepGrace` (48 hours) over several runs, raise that.
- **Sequences.** After a restore a sequence goes on beyond every number a restored record uses. Numbers handed out
  after the snapshot are handed out again unless you restore with `RestoreOptions.SequenceJump`.
- **Tests.** After `AddSentinelStorageInMemory()` (package Testing), `AddBackups()` works on the in-memory account;
  restore into a second `InMemoryStorage` to test your restore.
- **Other stores.** A repository only needs to create, read, list and delete files: implement `IBackupRepository`,
  or `IBackupFileSystem` for a file server, and run `BackupRepositoryConformanceTests` against it.

## Limits

- A key has at most 1,024 characters after encoding. Letters and digits count once, other ASCII characters three times, all
  others five times. A single string key without a kind also stores `- _ . @` unchanged. Azurite allows only 512.
- A unit of work has at most 100 row operations: one per record, one or two per index whose value changes, one for
  `TrackAdded` per record created or deleted. In a table with `LargeUnitsOfWork()` one batch holds 98, and a unit of work
  beyond that up to 5,000 operations and 32 MB (see "Large units of work").
- Values of a unique index have at most 256 characters, for several properties together.
- A record has at most 40 distinct elements in an `IndexEach`; within a partition each is a row operation of the unit of work.
- Rows of a global index that is no longer declared stay in the table until `ReindexAsync` runs; it removes those older than `ClaimTimeout`.
- An index over several properties is ascending or descending as a whole; there is no direction per property.
- `ReindexAsync` fails with `IndexElementLimitException` after it has finished if records have more than 40 distinct elements in an `IndexEach`; it lists them.
- `PageAtAsync`: a record deleted while the page is read is missing from `Items` but can still be counted in `TotalCount`.
- `MaxScanned` counts the rows the backend returns, not those the server skips for a condition it evaluates itself. A query that
  reads an index range and sorts it into key order (a range on an index without `OrderBy`) reads all index rows of the range first.
- `Select`: conditions are decided on the stored values, without constructing the record; a type that changes values in its
  constructor or accessors has them decided on what was stored. A type whose constructor rejects missing values, so that the library
  cannot learn what its initializers give, also gets the columns of its constructor parameters whenever a property outside the
  constructor is read: `Select` saves less there.
- Text over 32,768 characters and byte arrays over 64 KiB are kept in blobs. Reading them costs one more call each.
- Dates before 1601, NaN and infinity cannot be stored.
- A record must not be larger than 1 MiB without its strings, byte arrays and JSON values.
- A global unique value cannot move between two records in one unit of work.
- If a process dies while it writes a record with global unique values, these can stay taken for `ClaimTimeout` (5 minutes).
  The same can happen when several writes of the same record run at once and change or delete its global unique value.
- **Retried requests:** after a network error the Azure SDK repeats requests. A write that had taken effect the first time can
  then be reported as `DuplicateKeyException` or `ConcurrencyException`. The stored data is correct; read the record to find out.
- **Very slow commits:** if the request that commits a write takes longer than `ClaimTimeout` (for files:
  `FileGracePeriod`), another instance can take its global unique value, or the cleanup can delete its new file, just before it
  takes effect.
- **Orphaned overflow blobs:** if a process dies between writing a long value and its record, or deleting an old blob fails,
  the blob stays in the overflow container. Nothing refers to it and the library does not remove it.
- Uploads through the app hold up to 390 GiB, direct uploads 5,000 MiB.
- **Locks** rely on the clocks of the instances agreeing within a small part of `LockLease`. A holder that is paused (a long
  GC, a frozen VM) for longer than the lease can still believe it holds the lock until its next renewal fails; use the fencing
  token. A release whose answer gets lost is not repeated; the lock then expires after one lease.
- **Counters:** without an `operationId`, a write whose answer got lost or that the SDK retried can be counted twice or not at
  all. A counter in heavy use (more than about 20 parallel writers on one counter and window) can throw `CounterBusyException`.
  All windows of one counter name lie in neighbouring partitions; `PurgeAsync` reads only those.
- **Jobs:** delivery is at least once; handlers see repeated job ids after crashes and lost answers. A job has at most 30,000
  characters (40,000 bytes) as JSON; keep larger data in a record or file. Delays are at most 7 days; delays and times to live are rounded up to whole seconds. An outbox job can be lost
  only if a commit takes longer than `OutboxCheckDelay` and the send after it also fails. A unit of work with many large jobs
  can exceed the 4 MiB of a batch.
