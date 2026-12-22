using Bfs.Seed.Storage.Testing;

namespace Bfs.Seed.Storage.Tests;

// SPEC T-2: the shipped in-memory account passes the same suites as Azurite. Each class runs an existing suite unchanged on
// InMemoryStorage; the suites take the path they take on Azurite there, since the account has no FakeConnection.

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class BackendConformanceTests_InMemory() : BackendConformanceTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class FileBackendConformanceTests_InMemory() : FileBackendConformanceTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class CombinedTests_InMemory() : CombinedTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class CounterTests_InMemory() : CounterTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class CursorTests_InMemory() : CursorTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class FileRecordTests_InMemory() : FileRecordTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class FileStoreTests_InMemory() : FileStoreTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class IndexTests_InMemory() : IndexTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class JobTests_InMemory() : JobTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class KeyTests_InMemory() : KeyTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class LockTests_InMemory() : LockTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class MappingTests_InMemory() : MappingTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class MediaTests_InMemory() : MediaTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class MigrationTests_InMemory() : MigrationTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class NewestFirstTests_InMemory() : NewestFirstTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class PagingTests_InMemory() : PagingTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class QueryTests_InMemory() : QueryTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class RandomizedTests_InMemory() : RandomizedTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class SingleWriteTests_InMemory() : SingleWriteTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class TenantIsolationTests_InMemory() : TenantIsolationTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class UnitOfWorkTests_InMemory() : UnitOfWorkTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class ColumnEncodingTests_InMemory() : ColumnEncodingTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class BackendConformanceTests_InMemoryWithShortPages() : BackendConformanceTests(new InMemoryEnvironment(InMemoryPaging.ShortAndEmpty));

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class PagingTests_InMemoryWithShortPages() : PagingTests(new InMemoryEnvironment(InMemoryPaging.ShortAndEmpty));

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class QueryTests_InMemoryWithShortPages() : QueryTests(new InMemoryEnvironment(InMemoryPaging.ShortAndEmpty));

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class CursorTests_InMemoryWithShortPages() : CursorTests(new InMemoryEnvironment(InMemoryPaging.ShortAndEmpty));

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class NewestFirstTests_InMemoryWithShortPages() : NewestFirstTests(new InMemoryEnvironment(InMemoryPaging.ShortAndEmpty));

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class QueueBackendConformanceTests_InMemory() : QueueBackendConformanceTests(new InMemoryEnvironment())
{
    protected override Task<DateTimeOffset?> ExpiryAsync(string queue) =>
        Task.FromResult(Assert.Single(((InMemoryEnvironment)Env).Storage.Messages(queue)).ExpiresAt);
}
