namespace Bfs.Seed.Storage.ImplementationTests;

/// <summary>Every page costs about as much as the first, wherever it starts (N-4, Q-11).</summary>
public sealed class PagingTests
{
    private const int Size = 10;

    public sealed record Row(string Pk, string Id, int Number, string Group, string Text);

    private readonly Env env = new(s => s
        .AddStore<Row>("rows", b => b.Partition(r => r.Pk).Key(r => r.Id)
            .Index(r => r.Number).Index(r => r.Number, descending: true, name: "Down").Index(r => r.Group).Index(r => r.Text)
            .TrackAdded(acrossPartitions: true)));

    private IStore<Row> Rows => env.Store<Row>();

    private async Task FillAsync(int partitions, string keyEnd, string textStart)
    {
        for (var i = 0; i < 240; i++)
            await Rows.AddAsync(new Row($"p{i % partitions:D3}", $"{i:D4}{keyEnd}", i * 7 % 240, i % 2 == 0 ? "a" : "b", $"{i * 11 % 240:D4}{textStart}"));
    }

    private async Task<int> CheckAsync(string name, IStoreQuery<Row> query, int expected, int mostRows)
    {
        var ids = new List<string>();
        string? cursor = null;
        for (var number = 1; ; number++)
        {
            env.Faults.Reset();
            var page = await query.PageAsync(Size, cursor);
            Assert.True(env.Faults.RowsReturned <= mostRows, $"{name}, page {number}: {env.Faults.RowsReturned} rows, {env.Faults.Calls.Count(c => c.Method.StartsWith("Query"))} queries");
            ids.AddRange(page.Items.Select(i => i.Value.Id));
            cursor = page.Cursor;
            if (cursor is null)
                break;
            Assert.Equal(Size, page.Items.Count);
        }

        Assert.Equal((await query.AllowScan().ToListAsync()).Select(i => i.Value.Id), ids);
        Assert.Equal(expected, ids.Distinct().Count());
        Assert.Equal(expected, ids.Count);
        return ids.Count;
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, 150)]
    [InlineData(60, 0)]
    [InlineData(60, 150)]
    public async Task Following_pages_read_as_much_as_the_first(int partitions, int keyLength)
    {
        var end = new string('k', keyLength);
        await FillAsync(partitions, end, "");

        // Where keys are cut, the row at the cursor and the one behind the last are read too, some of them more than once.
        var extra = keyLength == 0 ? 0 : 3;
        const int Records = Size + 1;
        const int WithIndex = 2 * Records;
        await CheckAsync("newest across", Rows.QueryAllPartitions().NewestFirst(), 240, WithIndex + extra);
        await CheckAsync("scan", Rows.QueryAllPartitions().AllowScan(), 240, Records);
        var one = Rows.In("p000").Query();
        var count = 240 / partitions;
        await CheckAsync("key order", one, count, Records);
        await CheckAsync("key range", one.Where(r => string.Compare(r.Id, "0") >= 0), count, Records);
        await CheckAsync("key prefix", one.Where(r => r.Id.StartsWith("0")), count, Records);
        await CheckAsync("newest", one.NewestFirst(), count, WithIndex + extra);
        await CheckAsync("ascending", one.OrderBy(r => r.Number), count, WithIndex + extra);
        await CheckAsync("descending", one.OrderByDescending(r => r.Number), count, WithIndex + extra);
        await CheckAsync("same values", one.OrderBy(r => r.Group), count, WithIndex + extra);
        int[] some = [.. Enumerable.Range(0, 120)];
        await CheckAsync("several ranges", one.Where(r => some.Contains(r.Number)).OrderBy(r => r.Number), partitions == 1 ? 120 : await one.Where(r => some.Contains(r.Number)).CountAsync(), WithIndex + extra);
        await CheckAsync("one value in key order", one.Where(r => r.Group == "a"), partitions == 1 ? 120 : count, WithIndex + extra);
        string[] groups = ["a", "b"];
        await CheckAsync("two values in key order", one.Where(r => groups.Contains(r.Group)), count, WithIndex + Records + 2 * extra);
    }

    [Fact]
    public async Task Long_values()
    {
        await FillAsync(1, "", new string('x', 600));

        // The place of a cut value is in the record, so that of the row at the cursor is read as well.
        await CheckAsync("long values", Rows.In("p000").Query().OrderBy(r => r.Text), 240, 2 * (Size + 1) + 4);
    }

    [Fact]
    public async Task Larger_pages_load_no_more_records_than_needed()
    {
        await FillAsync(1, "", "");
        var query = Rows.In("p000").Query().OrderBy(r => r.Number);
        env.Faults.Reset();
        var page = await query.PageAsync(50);
        Assert.Equal(102, env.Faults.RowsReturned);
        env.Faults.Reset();
        await query.PageAsync(50, page.Cursor);
        Assert.Equal(102, env.Faults.RowsReturned);
    }
}
