namespace Bfs.Seed.Storage.ImplementationTests;

/// <summary>What must hold for the rows of <see cref="Setup.Users"/> whenever no write runs.</summary>
public static class Invariants
{
    private const string Prefix = "(User)";

    /// <param name="env">Storage.</param>
    /// <param name="strict">False right after a crash: leftovers outside the partition of the record may remain.</param>
    /// <param name="spareClaims">Parallel writes of one record may leave claims that nobody needs until they time out (I-9).</param>
    public static void Check(Env env, bool strict = true, bool spareClaims = false)
    {
        var rows = env.Tables.Rows("users");
        var users = rows.Where(r => r.RowKey.StartsWith(Prefix)).ToList();
        var index = rows.Where(r => r.RowKey.StartsWith("~(User)") && !r.PartitionKey.StartsWith('~')).ToList();
        Assert.All(index, i => Assert.Contains(users, u => u.PartitionKey == i.PartitionKey && u.RowKey == (string)i.Columns["_rk"]));
        foreach (var user in users)
        {
            var own = index.Where(i => i.PartitionKey == user.PartitionKey && (string)i.Columns["_rk"] == user.RowKey).ToList();
            Assert.Equal(user.Columns.ContainsKey("Name") ? 4 : 3, own.Count);
            if (user.Columns.TryGetValue("Name", out var name))
                Assert.Contains(own, o => o.RowKey.StartsWith("~(User)uName,") && o.RowKey.EndsWith("," + name));
            if (user.Columns.TryGetValue("Email", out var email))
                Assert.Contains(rows, r => r.PartitionKey == "~u(User)Email," + ((string)email).Trim().ToLowerInvariant().Replace("@", ":40") && Owns(r, user));

            Assert.Contains(rows, r => r.PartitionKey == "~n(User)" && Owns(r, user));
        }

        var notes = rows.Where(u => u.Columns.ContainsKey("_overflow")).SelectMany(u => ((string)u.Columns["_overflow"]).Split(';')).Select(n => n.Split(':')[1]).ToList();
        Assert.All(notes, n => Assert.Contains("sentinel-overflow/" + n, env.Tables.Blobs.Keys));
        if (!strict)
            return;
        if (!spareClaims)
            Assert.Equal(users.Count(u => u.Columns.ContainsKey("Email")), rows.Count(r => r.PartitionKey.StartsWith("~u")));
        Assert.Equal(users.Count, rows.Count(r => r.PartitionKey.StartsWith("~n")));
        Assert.Equal(notes.Count, env.Tables.Blobs.Count);
    }

    private static bool Owns(TableRow row, TableRow user) =>
        (string)row.Columns["_pk"] == user.PartitionKey && (string)row.Columns["_rk"] == user.RowKey;
}
