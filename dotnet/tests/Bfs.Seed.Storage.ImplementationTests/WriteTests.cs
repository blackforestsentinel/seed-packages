using Azure;

namespace Bfs.Seed.Storage.ImplementationTests;

public sealed class WriteTests
{
    private readonly Env env = new(s => { Setup.Users(s); Setup.Plain(s); Setup.Everything(s); });

    private IStore<User> Users => env.Store<User>();

    [Fact]
    public async Task Round_trip_of_every_type()
    {
        var store = env.Store<Everything>();
        var value = new Everything
        {
            Id = -5, Text = "ü\ud83d\ude00'", Flag = true, MaybeFlag = null, Int = int.MinValue, Double = double.Epsilon, Guid = Guid.NewGuid(),
            DateTime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Unspecified), Offset = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.FromHours(5)),
            Bytes = [1, 2], Decimal = 1.50m, MaybeDecimal = decimal.MinValue, Color = Color.Blue, Date = new DateOnly(1, 1, 1), Span = TimeSpan.MinValue,
            Address = new Address("a", 1), Numbers = [1, 2], Tags = ["x"], Preset = null!,
        };
        await store.AddAsync(value);
        var read = (await store.In("p").GetAsync(-5))!.Value;
        Assert.Equal(value.Text, read.Text);
        Assert.Null(read.Preset);
        Assert.Null(read.MaybeFlag);
        Assert.Equal(DateTimeKind.Utc, read.DateTime.Kind);
        Assert.Equal(value.DateTime.Ticks, read.DateTime.Ticks);
        Assert.Equal(value.Offset, read.Offset);
        Assert.Equal(TimeSpan.Zero, read.Offset.Offset);
        Assert.Equal("1.50", read.Decimal.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(value.MaybeDecimal, read.MaybeDecimal);
        Assert.Equal(value.Address, read.Address);
        Assert.Equal(value.Numbers, read.Numbers);
        Assert.Equal(["x"], read.Tags);
        Assert.Equal((value.Date, value.Span, value.Color, value.Double, value.Guid), (read.Date, read.Span, read.Color, read.Double, read.Guid));
        Assert.Equal([1, 2], read.Bytes);
    }

    [Fact]
    public async Task Invalid_values_name_the_property()
    {
        var store = env.Store<Everything>();
        Assert.Contains("Offset", (await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Everything { Offset = new(1600, 1, 1, 0, 0, 0, default) }))).Message);
        Assert.Contains("Double", (await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Everything { Double = double.NaN }))).Message);
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.AddAsync(null!));
        Assert.Empty(env.Faults.Calls);
    }

    [Theory]
    [InlineData(40_000, 'a')]
    [InlineData(40_000, 'ü')]
    [InlineData(40_000, '\ud800')]
    [InlineData(10, '\ud800')]
    public async Task Long_text_goes_to_a_blob(int length, char c)
    {
        var store = env.Store<Everything>();
        var text = new string(c, length);
        var added = await store.AddAsync(new Everything { Text = text });
        Assert.Equal(text, (await store.In("p").GetAsync(0))!.Value.Text);
        Assert.Single(env.Tables.Blobs);
        Assert.Single(await store.In("p").Query().Where(e => e.Text == text).ToListAsync());
        Assert.Single(await store.In("p").Query().Where(e => e.Text!.StartsWith(text.Substring(0, 3))).ToListAsync());
        await store.ReplaceAsync(new Everything { Text = "short" }, added.ETag);
        Assert.Empty(env.Tables.Blobs);
    }

    public sealed record Wide(string Pk, string Id, string A, string B, string C, string D, string E, string F, string G, string H, string I, string J, string K, string L, string M, string N, string O, string P, string Q);

    [Fact]
    public async Task Row_over_one_megabyte_overflows_largest_first()
    {
        var other = env.Another(s => s.AddStore<Wide>("wide", b => b.Partition(x => x.Pk).Key(x => x.Id)));
        string T(int n) => new('x', n);
        var wide = new Wide("p", "i", T(32768), T(32768), T(32768), T(32768), T(32768), T(32768), T(32768), T(32768), T(32768), T(32768), T(32768), T(32768), T(32768), T(32768), T(32768), T(32768), T(32000));
        await other.Store<Wide>().AddAsync(wide);
        Assert.InRange(env.Tables.Blobs.Count, 1, 3);
        Assert.Equal(wide, (await other.Store<Wide>().In("p").GetAsync("i"))!.Value);
    }

    [Fact]
    public async Task Big_batches_overflow_until_they_fit()
    {
        var work = Users.In("t").BeginUnitOfWork();
        for (var i = 0; i < 50; i++)
            work.Add(new Note("t", $"n{i}", new string('ü', 32_000)));
        await work.CommitAsync();
        Assert.Equal(50, await env.Store<Note>().In("t").Query().CountAsync());
        Assert.NotEmpty(env.Tables.Blobs);
        Assert.All(await env.Store<Note>().In("t").Query().ToListAsync(), n => Assert.Equal(32_000, n.Value.Text.Length));
    }

    [Fact]
    public async Task Plain_writes_are_one_call()
    {
        var store = env.Store<Plain>();
        var one = await store.AddAsync(new Plain("p", "1"));
        Assert.Single(env.Faults.Calls);
        await store.ReplaceAsync(new Plain("p", "1", 2), one.ETag);
        Assert.Equal(2, env.Faults.Calls.Count);
        await Assert.ThrowsAsync<ConcurrencyException>(() => store.ReplaceAsync(new Plain("p", "1", 2), one.ETag));
        await Assert.ThrowsAsync<DuplicateKeyException>(() => store.AddAsync(new Plain("p", "1", 2)));
        Assert.True((await Assert.ThrowsAsync<ConcurrencyException>(() => store.ReplaceAsync(new Plain("p", "x"), ETag.All))).Deleted);
        Assert.True(await store.In("p").DeleteAsync("1"));
        Assert.False(await store.In("p").DeleteAsync("1"));
        Assert.False(await store.In("p").DeleteAsync("1", one.ETag));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ReplaceAsync(new Plain("p", "1"), default));
        await Assert.ThrowsAsync<ArgumentException>(() => store.In("p").DeleteAsync("1", default(ETag)));
    }

    [Fact]
    public async Task Verbatim_keys()
    {
        await env.Store<Plain>().AddAsync(new Plain("Part-1.@_", "key_1"));
        Assert.Equal(("Part-1.@_", "key_1"), env.Tables.Rows("plain").Select(r => (r.PartitionKey, r.RowKey)).Single());
    }

    [Fact]
    public async Task Any_text_is_a_key()
    {
        string[] keys = ["a/b", "a%2Fb", "a\\b", "#", "?", "%", "'", "|", "~", "~x", "a\nb", "ü", "\ud83d\ude00", "a|b", "(x)", "a b", "\0", "\ud800", "!", "-", "(User)x"];
        var store = env.Store<Plain>();
        foreach (var pk in keys)
        {
            foreach (var id in keys)
                await store.AddAsync(new Plain(pk, id));
        }

        foreach (var pk in keys)
            Assert.Equal(keys.Order(StringComparer.Ordinal), (await store.In(pk).Query().ToListAsync()).Select(s => s.Value.Id).Order(StringComparer.Ordinal));
        foreach (var bad in new[] { "", " ", "\t", null! })
            await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Plain("p", bad)));
        await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Plain("p", new string('a', 1025))));
        await store.AddAsync(new Plain("p", new string('a', 1024)));
        await Assert.ThrowsAsync<ArgumentException>(() => store.In("p").GetAsync(Key.Of("a", "b")));
        await Assert.ThrowsAsync<ArgumentException>(() => store.In("p").GetAsync(5));
        await Assert.ThrowsAsync<ArgumentException>(() => store.In("p").GetAsync(default));
    }

    [Fact]
    public async Task Unique_values()
    {
        await Users.AddAsync(new User("t", "1", "A@x", "n"));
        Assert.Equal("Email", (await Assert.ThrowsAsync<UniqueConstraintException>(() => Users.AddAsync(new User("u", "2", " a@X ")))).IndexName);
        var violation = await Assert.ThrowsAsync<UniqueConstraintException>(() => Users.AddAsync(new User("t", "2", null, "n")));
        Assert.Equal("Name", violation.IndexName);
        await Assert.ThrowsAsync<DuplicateKeyException>(() => Users.AddAsync(new User("t", "1", "A@x", "n")));
        await Users.AddAsync(new User("u", "2", "b@x", "n"));
        Assert.Equal("1", (await Users.FindByUniqueAsync("Email", "a@x"))!.Value.Id);
        Assert.Null(await Users.FindByUniqueAsync("Email", " "));
        Assert.Null(await Users.In("u").FindByUniqueAsync("Email", "a@x"));
        Assert.Equal("2", (await Users.In("u").FindByUniqueAsync("Name", "n"))!.Value.Id);
        await Assert.ThrowsAsync<ArgumentException>(() => Users.FindByUniqueAsync("Name", "n"));
        await Assert.ThrowsAsync<ArgumentException>(() => Users.FindByUniqueAsync("Email", 5));
        await Assert.ThrowsAsync<ArgumentException>(() => Users.FindByUniqueAsync("Email", null!));
        await Users.In("t").ModifyAsync("1", u => u with { Email = "c@x", Name = null });
        await Users.AddAsync(new User("t", "3", "a@x", "n"));
        Assert.True(await Users.In("t").DeleteAsync("3"));
        await Users.UpsertAsync(new User("t", "4", "a@x", "n"));
        Invariants.Check(env);
    }

    [Fact]
    public async Task Swap_and_hand_over_in_a_unit_of_work()
    {
        var a = await Users.AddAsync(new User("t", "a", null, "A"));
        var b = await Users.AddAsync(new User("t", "b", null, "B"));
        await Users.In("t").BeginUnitOfWork().Replace(a.Value with { Name = "B" }, a.ETag).Replace(b.Value with { Name = "A" }, b.ETag).CommitAsync();
        Assert.Equal("a", (await Users.In("t").FindByUniqueAsync("Name", "B"))!.Value.Id);
        await Users.In("t").BeginUnitOfWork().Delete<User>("a").Add(new User("t", "c", null, "B")).Delete<User>("missing").CommitAsync();
        Assert.Equal("c", (await Users.In("t").FindByUniqueAsync("Name", "B"))!.Value.Id);
        Invariants.Check(env);

        await Users.AddAsync(new User("t", "e", "e@x"));
        await Assert.ThrowsAsync<UniqueConstraintException>(() =>
            Users.In("t").BeginUnitOfWork().Delete<User>("e").Add(new User("t", "f", "e@x")).CommitAsync());
        Invariants.Check(env);
    }

    [Fact]
    public async Task Unit_of_work_rules()
    {
        var work = Users.In("t").BeginUnitOfWork();
        Assert.Throws<ArgumentException>(() => work.Add(new User("x", "1")));
        Assert.Throws<InvalidOperationException>(() => work.Add(new Plain("t", "1")));
        work.Add(new User("t", "1"));
        Assert.Throws<InvalidOperationException>(() => work.Delete<User>("1"));
        work.Add(new Note("t", "1", "x"));
        await work.CommitAsync();
        Assert.Single(env.Faults.Calls, c => c.Method == "Execute" && c.Operations![0].PartitionKey == "t");
        await Assert.ThrowsAsync<InvalidOperationException>(() => work.CommitAsync());
        Assert.Throws<InvalidOperationException>(() => work.Upsert(new Note("t", "2", "x")));
        await Users.In("t").BeginUnitOfWork().CommitAsync();

        var big = Users.In("t").BeginUnitOfWork();
        for (var i = 0; i < 34; i++)
            big.Add(new User("t", $"b{i}", null, $"n{i}"));
        var before = env.Faults.Calls.Count(c => c.Method == "Execute");
        Assert.Equal(34 * 5, (await Assert.ThrowsAsync<UnitOfWorkTooLargeException>(() => big.CommitAsync())).OperationCount);
        Assert.Equal(before, env.Faults.Calls.Count(c => c.Method == "Execute"));
    }

    [Fact]
    public async Task Modify_retries_and_keeps_foreign_columns()
    {
        await Users.AddAsync(new User("t", "1", "a@x"));
        var row = env.Tables.Rows("users").Single(r => r.RowKey == "(User)1");
        await env.Tables.ExecuteAsync("users", [new RowOperation(RowOperationKind.Replace, row.PartitionKey, row.RowKey, new Dictionary<string, object>(row.Columns) { ["Foreign"] = 7 }, ETag.All)]);
        var rounds = 0;
        var result = await Users.In("t").ModifyAsync("1", u =>
        {
            if (rounds++ < 4)
                Users.UpsertAsync(u with { Age = rounds }).GetAwaiter().GetResult();
            return u with { Bio = "b" };
        });
        Assert.Equal(4, result!.Value.Age);
        Assert.Equal(5, rounds);
        await Assert.ThrowsAsync<ConcurrencyException>(() => Users.In("t").ModifyAsync("1", u =>
        {
            Users.UpsertAsync(u with { Age = u.Age + 1 }).GetAwaiter().GetResult();
            return u with { Bio = "c" };
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Users.In("t").ModifyAsync("1", u => u with { Id = "2" }));
        Assert.Null(await Users.In("t").ModifyAsync("nope", u => u));
        var calls = 0;
        await Users.AddAsync(new User("t", "gone"));
        Assert.Null(await Users.In("t").ModifyAsync("gone", u =>
        {
            if (++calls < 5)
                Users.UpsertAsync(u with { Age = calls }).GetAwaiter().GetResult();
            else
                Users.In("t").DeleteAsync("gone").GetAwaiter().GetResult();
            return u with { Bio = "c" };
        }));
        Assert.Equal("b", (await Users.In("t").ModifyAsync("1", _ => null))!.Value.Bio);
        Invariants.Check(env);
    }

    [Fact]
    public async Task Parallel_adds_of_one_value()
    {
        for (var round = 0; round < 20; round++)
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
            {
                try
                {
                    await env.Another().Store<User>().AddAsync(new User($"t{i}", $"r{round}", $"same{round}@x"));
                    return true;
                }
                catch (UniqueConstraintException)
                {
                    return false;
                }
            }));
            Assert.Equal(1, results.Count(r => r));
        }

        Invariants.Check(env);
    }

    [Fact]
    public async Task Parallel_upserts_and_deletes()
    {
        var random = new Random(1);
        await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(async () =>
        {
            try
            {
                var store = env.Another().Store<User>();
                int n, kind;
                lock (random)
                    (n, kind) = (random.Next(3), random.Next(4));
                if (kind == 0)
                    await store.In("t").DeleteAsync($"{n}");
                else
                    await store.UpsertAsync(new User("t", $"{n}", $"{i % 5}@x", $"{i % 4}", i % 7, i) { Bio = new string('x', i % 2 * 40_000) });
            }
            catch (StorageConflictException)
            {
            }
        })));
        Invariants.Check(env, spareClaims: true);

        // Claims that are left over only block their values for a while, those in use for good.
        env.Time.Advance(TimeSpan.FromMinutes(6));
        var taken = (await env.Store<User>().In("t").Query().ToListAsync()).Select(u => u.Value.Email).ToHashSet();
        for (var i = 0; i < 5; i++)
        {
            var failure = await Record.ExceptionAsync(() => env.Store<User>().AddAsync(new User("other", $"{i}", $"{i}@x")));
            if (taken.Contains($"{i}@x"))
                Assert.IsType<UniqueConstraintException>(failure);
            else
                Assert.Null(failure);
        }

        Invariants.Check(env);
    }
}
