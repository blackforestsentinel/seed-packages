using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC M-11 to M-15: encodings, codecs and JSON options per property, on every backend.</summary>
[Trait("Area", "Mapping")]
public abstract class ColumnEncodingTests(StorageEnvironment environment) : StorageTest(environment)
{
    // Round trips (M-12, M-3)

    [StorageFact]
    [Trait("Rule", "M-12")]
    public async Task Enums_as_int_survive_a_round_trip_in_int_and_long_columns()
    {
        var store = Contracts();
        var values = new[]
        {
            new Contract("t", "a") { Role = Role.Owner, Small = Tiny.Max, Large = Wide.Low, Positive = Unsigned.Top },
            new Contract("t", "b") { Role = (Role)42, Small = (Tiny)0, Large = Wide.High, Positive = (Unsigned)0 },
            new Contract("t", "c") { Role = (Role)(-7), Small = Tiny.B, Large = Wide.Zero, Positive = Unsigned.One },
        };

        foreach (var value in values)
        {
            await store.AddAsync(value);
            var read = Check.NotNull(await store.In("t").GetAsync(value.Id), "The record.").Value;
            Check.Equal((value.Role, value.Small, value.Large, value.Positive), (read.Role, read.Small, read.Large, read.Positive), $"Enums of {value.Id}, undefined values included.");
            var row = await RowAsync("t", value.Id);
            Check.Equal((typeof(int), (int)value.Role), (row["Role"].GetType(), row["Role"]), "An int enum is an int column with its value.");
            Check.Equal((typeof(int), (int)value.Small), (row["Small"].GetType(), row["Small"]), "A byte enum is an int column.");
            Check.Equal((typeof(long), (long)value.Large), (row["Large"].GetType(), row["Large"]), "A long enum is a long column.");
            Check.Equal((typeof(long), (long)value.Positive), (row["Positive"].GetType(), row["Positive"]), "A uint enum is a long column, so that values above int.MaxValue fit.");
        }
    }

    [StorageFact]
    [Trait("Rule", "M-5")]
    public async Task A_nullable_enum_as_int_keeps_null_against_its_default_and_a_missing_column_reads_as_the_default()
    {
        var store = Contracts();

        await store.AddAsync(new Contract("t", "null") { Preferred = null, State = null });
        await store.AddAsync(new Contract("t", "set") { Preferred = Role.Admin, State = Status.Archived });
        await WriteRawAsync("t", "legacy", ("Tenant", "t"), ("Id", "legacy"), ("Role", 1));

        var nulls = Check.NotNull(await store.In("t").GetAsync("null"), "Null record.").Value;
        Check.Equal(((Role?)null, (Status?)null), (nulls.Preferred, nulls.State), "Null survives although the initializer is Editor (M-5).");
        Check.Equal(false, (await RowAsync("t", "null")).ContainsKey("Preferred"), "Null is no column.");
        var set = Check.NotNull(await store.In("t").GetAsync("set"), "Set record.").Value;
        Check.Equal(((Role?)Role.Admin, (Status?)Status.Archived), (set.Preferred, set.State), "Values of nullable enums.");
        Check.Equal(3, (await RowAsync("t", "set"))["State"], "Status.Archived as its value.");
        var legacy = Check.NotNull(await store.In("t").GetAsync("legacy"), "Legacy row.").Value;
        Check.Equal(((Role?)Role.Editor, Tiny.A, Unsigned.One), (legacy.Preferred, legacy.Small, legacy.Positive), "Missing columns read as the initializer values.");
    }

    [StorageFact]
    [Trait("Rule", "M-12")]
    public async Task Decimals_as_double_survive_a_round_trip_without_their_scale()
    {
        var store = Contracts();
        decimal[] values = [0m, 1.5m, -1234567.89m, 0.1m, 123456789012345m, 0.000000000000001m, 1.50m, -0.0m, 9007199254740992m];

        for (var i = 0; i < values.Length; i++)
        {
            await store.AddAsync(new Contract("t", $"k{i}") { Price = values[i], Discount = i % 2 == 0 ? values[i] : null });
            var read = Check.NotNull(await store.In("t").GetAsync($"k{i}"), "The record.").Value;
            Check.Equal(values[i], read.Price, $"The value {values[i]} comes back equal.");
            Check.Equal(i % 2 == 0 ? values[i] : null, read.Discount, "Nullable decimal.");
            var column = (await RowAsync("t", $"k{i}"))["Price"];
            Check.Equal((typeof(double), (double)values[i]), (column.GetType(), column), "A double column.");
        }

        var scaled = Check.NotNull(await store.In("t").GetAsync("k6"), "1.50").Value.Price;
        Check.Equal("1.5", scaled.ToString(System.Globalization.CultureInfo.InvariantCulture), "The scale is not kept (M-12).");
        Check.Equal(false, double.IsNegative((double)(await RowAsync("t", "k7"))["Price"]), "A negative zero is stored as 0.0.");
    }

    [StorageTheory]
    [InlineData("0.1234567890123456789")]
    [InlineData("12345678901234567")]
    [InlineData("79228162514264337593543950335")]
    [InlineData("-79228162514264337593543950335")]
    [InlineData("1.0000000000000000000000000001")]
    [Trait("Rule", "M-12")]
    public async Task A_decimal_that_a_double_does_not_hold_is_an_ArgumentException_and_nothing_is_written(string text)
    {
        var value = decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        var store = Contracts();

        var error = await Check.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Contract("t", "k") { Price = value }), "Not representable.");

        Check.Equal("Price", error.ParamName, "The exception names the property.");
        Check.Null(await Raw.GetRowAsync(Table, "t", "k"), "Nothing is written.");
    }

    [StorageFact]
    [Trait("Rule", "M-13")]
    public async Task Codecs_survive_a_round_trip_and_write_their_column_type()
    {
        var store = Contracts();
        var value = new Contract("t", "a")
        {
            Budget = new Money(-12_345), Limit = new Money(long.MaxValue), Label = new Tag("vip 😀 '\""), Spot = new Point(-3, 4), Since = new Era(1601),
        };

        await store.AddAsync(value);

        var read = Check.NotNull(await store.In("t").GetAsync("a"), "The record.").Value;
        Check.Equal(value, read with { }, "All values come back.");
        var row = await RowAsync("t", "a");
        Check.Equal(-12_345L, row["Budget"], "Money as a long of cents.");
        Check.Equal("T|vip 😀 '\"", row["Label"], "Tag as prefixed text.");
        Check.Equal("-3;4", row["Spot"], "Point as text.");
        Check.Equal(new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero), row["Since"], "Era as a date column.");
        Check.Equal(false, row.ContainsKey("Label_") || row.ContainsKey("_null"), "No library columns for values whose default is null.");
    }

    [StorageFact]
    [Trait("Rule", "M-5")]
    public async Task A_codec_never_sees_null_and_null_values_are_no_columns()
    {
        var store = Contracts();

        await store.AddAsync(new Contract("t", "a"));

        var read = Check.NotNull(await store.In("t").GetAsync("a"), "The record.").Value;
        Check.Equal(((Money?)null, (Tag?)null, (Point?)null, (Era?)null, default(Money)), (read.Limit, read.Label, read.Spot, read.Since, read.Budget), "Nulls and the default.");
        var row = await RowAsync("t", "a");
        Check.Sequence([], new[] { "Limit", "Label", "Spot", "Since" }.Where(row.ContainsKey), "Null is no column.");
        Check.Equal(0L, row["Budget"], "A default that is not null is encoded like any value.");
    }

    [StorageFact]
    [Trait("Rule", "M-13")]
    public async Task A_codec_that_returns_null_or_throws_is_an_ArgumentException_and_nothing_is_written()
    {
        var store = Host<Contract>(s => s.Partition(x => x.Tenant).Key(x => x.Id).Column(x => x.Note, new FragileCodec("null", returnNull: true))).Store<Contract>();
        var other = Host<Contract>(s => s.Partition(x => x.Tenant).Key(x => x.Id).Column(x => x.Note, new FragileCodec("bad"))).Store<Contract>();

        var returnsNull = await Check.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Contract("t", "a") { Note = "null" }), "Encode returned null.");
        var throws = await Check.ThrowsAsync<ArgumentException>(() => other.AddAsync(new Contract("t", "b") { Note = "bad" }), "Encode threw.");

        Check.Equal("Note", returnsNull.ParamName, "The exception names the property.");
        Check.Contains("rejected", throws.Message, "The exception of the codec passes through.");
        Check.Sequence([], (await RawRowsAsync()).Select(r => r.RowKey), "Nothing is written.");
    }

    [StorageFact]
    [Trait("Rule", "M-7")]
    public async Task A_codec_column_is_checked_as_M7_says_for_its_type()
    {
        var store = Contracts();

        var error = await Check.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Contract("t", "a") { Since = new Era(1600) }), "Before 1601.");

        Check.Equal("Since", error.ParamName, "The exception names the property.");
        Check.Null(await Raw.GetRowAsync(Table, "t", "a"), "Nothing is written.");
    }

    [StorageFact]
    [Trait("Rule", "M-13")]
    public async Task A_column_a_codec_cannot_read_is_an_InvalidOperationException_naming_the_property()
    {
        var store = Contracts();
        await WriteRawAsync("t", "tag", ("Tenant", "t"), ("Id", "tag"), ("Label", "no prefix"));
        await WriteRawAsync("t", "money", ("Tenant", "t"), ("Id", "money"), ("Budget", "12 Euro"));
        await WriteRawAsync("t", "point", ("Tenant", "t"), ("Id", "point"), ("Spot", "x"));

        var tag = await Check.ThrowsAsync<InvalidOperationException>(() => store.In("t").GetAsync("tag"), "Decode throws FormatException.");
        var money = await Check.ThrowsAsync<InvalidOperationException>(() => store.In("t").GetAsync("money"), "Text where a long is needed.");
        var point = await Check.ThrowsAsync<InvalidOperationException>(() => store.In("t").GetAsync("point"), "Decode throws the FormatException of int.Parse.");

        Check.Contains("Label", tag.Message, "Names the property.");
        Check.Contains("Budget", money.Message, "Names the property.");
        Check.Contains("Spot", point.Message, "Names the property.");
    }

    [StorageFact]
    [Trait("Rule", "M-6")]
    public async Task Long_text_of_a_codec_overflows_into_a_blob_and_comes_back()
    {
        var store = Contracts();
        var label = new Tag(new string('ä', 40_000));

        await store.AddAsync(new Contract("t", "a") { Label = label });
        await store.In("t").ModifyAsync("a", c => c with { Note = "changed" });

        var read = Check.NotNull(await store.In("t").GetAsync("a"), "The record.").Value;
        Check.Equal((label, "changed"), (read.Label, read.Note), "The long label and a later change.");
        var row = await RowAsync("t", "a");
        Check.Equal(false, row.ContainsKey("Label"), "The label is in a blob.");
        Check.Equal(true, row.ContainsKey("_overflow"), "The row names its blob.");
    }

    // JSON options of a property (M-14)

    [StorageFact]
    [Trait("Rule", "M-14")]
    public async Task Json_options_of_a_property_apply_to_it_only()
    {
        var store = Contracts();
        var value = new Contract("t", "a") { Home = new Place("Hauptstraße 1", 79098), Others = [new Place("Nebenweg", 1)] };

        await store.AddAsync(value);

        var row = await RowAsync("t", "a");
        Check.Equal("""{"Street":"Hauptstra\u00DFe 1","Zip":79098}""", row["Home"], "PascalCase with the options of the property (and their escaping).");
        Check.Equal("""[{"street":"Nebenweg","zip":1}]""", row["Others"], "Other JSON properties keep the library's options.");
        var read = Check.NotNull(await store.In("t").GetAsync("a"), "The record.").Value;
        Check.Equal(value.Home, read.Home, "Round trip of the document.");
        Check.Sequence(value.Others, read.Others!, "Round trip of the list.");
    }

    [StorageFact]
    [Trait("Rule", "M-14")]
    public async Task A_json_document_with_its_own_options_overflows_and_comes_back()
    {
        var store = Contracts();
        var home = new Place(new string('x', 40_000), 1);

        await store.AddAsync(new Contract("t", "a") { Home = home });

        Check.Equal(home, Check.NotNull(await store.In("t").GetAsync("a"), "The record.").Value.Home, "The document from the blob.");
        Check.Equal(false, (await RowAsync("t", "a")).ContainsKey("Home"), "The document is in a blob.");
    }

    [StorageFact]
    [Trait("Rule", "M-14")]
    public async Task A_json_document_written_by_other_code_in_PascalCase_is_read_with_the_options_of_the_property()
    {
        var store = Contracts();
        await WriteRawAsync("t", "a", ("Tenant", "t"), ("Id", "a"), ("Home", """{"Street":"Alt","Zip":7}"""));

        Check.Equal(new Place("Alt", 7), Check.NotNull(await store.In("t").GetAsync("a"), "The record.").Value.Home, "PascalCase document.");
    }

    [StorageFact]
    [Trait("Rule", "M-14")]
    [Trait("Rule", "M-7")]
    public async Task Json_options_of_a_property_reject_half_a_surrogate_pair_like_the_library_options()
    {
        // Merge regression: per-property options must go through the same strict encoder as JsonOptions (M-7).
        var store = Contracts();
        foreach (var text in new[] { "\ud800", "a\udc00b", "\ud83d\ude00\ud83d" })
        {
            var exception = await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Contract("t", "a") { Home = new Place(text, 1) }));
            Check.Equal("Home", exception.ParamName, "The exception names the property with its own JSON options.");
            Check.Null(await store.In("t").GetAsync("a"), "Nothing is written.");
        }

        await store.AddAsync(new Contract("t", "a") { Home = new Place("\ud83d\ude00", 1) });
        Check.Equal(new Place("\ud83d\ude00", 1), Check.NotNull(await store.In("t").GetAsync("a"), "The record.").Value.Home, "A whole pair survives.");
    }

    [StorageFact]
    [Trait("Rule", "M-11")]
    public async Task A_column_name_and_an_encoding_combine()
    {
        var store = Host<Invitation>(s => s.Partition(x => x.Tenant).Key(x => x.Token).Column(x => x.Role, "Rolle").Column(x => x.Role, ColumnEncoding.EnumAsInt)).Store<Invitation>();

        await store.AddAsync(new Invitation("t", "a", Role.Admin, 1m));

        var row = await RowAsync("t", "a");
        Check.Equal(((object)3, false), (row["Rolle"], row.ContainsKey("Role")), "The value in the named column.");
        Check.Equal(Role.Admin, Check.NotNull(await store.In("t").GetAsync("a"), "The record.").Value.Role, "Round trip.");
    }

    // The other encoding (M-15)

    [StorageFact]
    [Trait("Rule", "M-15")]
    public async Task Rows_in_the_other_encoding_are_read_and_a_write_converts_them()
    {
        var store = Host<Invitation>(Invitation.DeclareEncoded).Store<Invitation>();
        await WriteRawAsync("t", "names", ("Tenant", "t"), ("Token", "names"), ("Role", "admin"), ("State", "Archived"), ("Fee", "12.50"), ("Legacy", "kept"));
        await WriteRawAsync("t", "numbers", ("Tenant", "t"), ("Token", "numbers"), ("Role", "2"), ("Fee", 3), ("State", 1L));

        var names = Check.NotNull(await store.In("t").GetAsync("names"), "Names.").Value;
        var numbers = Check.NotNull(await store.In("t").GetAsync("numbers"), "Numbers.").Value;
        Check.Equal((Role.Admin, (Status?)Status.Archived, 12.5m), (names.Role, names.State, names.Fee), "Names (any case) and decimal text.");
        Check.Equal((Role.Editor, (Status?)Status.Closed, 3m), (numbers.Role, numbers.State, numbers.Fee), "A number in text, an int for a decimal, a long for an int enum.");

        await store.In("t").ModifyAsync("names", i => i with { Token = "names" });

        var row = await RowAsync("t", "names");
        Check.Equal(((object)3, (object)3, (object)12.5, (object)"kept"), (row["Role"], row["State"], row["Fee"], row["Legacy"]), "The write uses the declared encoding and keeps foreign columns (W-4).");
    }

    [StorageFact]
    [Trait("Rule", "M-15")]
    public async Task Two_versions_of_an_app_read_each_others_rows_during_a_rolling_deployment()
    {
        var plain = Host<Invitation>(Invitation.DeclarePlain).Store<Invitation>();
        var encoded = Host<Invitation>(Invitation.DeclareEncoded).Store<Invitation>();

        await plain.AddAsync(new Invitation("t", "old", Role.Owner, 9.99m) { State = Status.Open });
        await encoded.AddAsync(new Invitation("t", "new", Role.Viewer, 0.5m) { State = Status.Closed });

        Check.Equal(new Invitation("t", "old", Role.Owner, 9.99m) { State = Status.Open }, Check.NotNull(await encoded.In("t").GetAsync("old"), "Old row, new code.").Value, "The new version reads names and text.");
        Check.Equal(new Invitation("t", "new", Role.Viewer, 0.5m) { State = Status.Closed }, Check.NotNull(await plain.In("t").GetAsync("new"), "New row, old code.").Value, "The old version reads numbers (M-10, M-15).");
    }

    // Interaction with indexes, units of work, migrations

    [StorageFact]
    [Trait("Rule", "M-11")]
    public async Task An_index_on_an_enum_as_int_orders_by_name_as_keys_do()
    {
        var store = Host<Invitation>(s => Invitation.DeclareEncoded(s.Index(x => x.Role))).Store<Invitation>();
        foreach (var (token, role) in new[] { ("a", Role.Owner), ("b", Role.Viewer), ("c", Role.Admin), ("d", Role.Editor) })
            await store.AddAsync(new Invitation("t", token, role, 1m));

        var ordered = await store.In("t").Query().OrderBy(x => x.Role).ToListAsync();
        var admins = store.In("t").Query().Where(x => x.Role == Role.Admin);

        Check.Sequence([Role.Admin, Role.Editor, Role.Owner, Role.Viewer], ordered.Select(x => x.Value.Role), "Index order is that of the names (K-4, I-2), not of the column.");
        Check.Equal((AccessPath.Index, "Role"), (admins.Explain().Path, admins.Explain().IndexName), "The index serves the condition.");
        Check.Sequence(["c"], (await admins.ToListAsync()).Select(x => x.Value.Token), "Found through the index.");
    }

    [StorageFact]
    [Trait("Rule", "M-11")]
    public async Task A_unique_index_on_a_property_with_a_codec_compares_values_not_columns()
    {
        var store = Host<Contract>(s => s.Partition(x => x.Tenant).Key(x => x.Id).Column(x => x.Email, new ReversedCodec()).UniqueIndex(x => x.Email, IndexScope.Global)).Store<Contract>();

        await store.AddAsync(new Contract("t", "a") { Email = "a@example.com" });
        await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Contract("u", "b") { Email = "a@example.com" }), "Taken across partitions (I-10).");

        Check.Equal("moc.elpmaxe@a", (await RowAsync("t", "a"))["Email"], "The column is encoded.");
        Check.Equal("a", Check.NotNull(await store.FindByUniqueAsync("Email", "a@example.com"), "Found by value.").Value.Id, "FindByUniqueAsync takes the value.");
    }

    [StorageFact]
    [Trait("Rule", "U-1")]
    public async Task A_unit_of_work_writes_encoded_values()
    {
        var store = Contracts();
        var created = await store.AddAsync(new Contract("t", "a") { Role = Role.Admin });

        await store.In("t").BeginUnitOfWork()
            .Add(new Contract("t", "b") { Role = Role.Owner, Price = 2.25m, Budget = new Money(5), Label = new Tag("b") })
            .Replace(created.Value with { Role = Role.Viewer, Spot = new Point(1, 2) }, created.ETag)
            .CommitAsync();

        var all = await store.In("t").Query().ToListAsync();
        Check.Sequence([Role.Viewer, Role.Owner], all.Select(x => x.Value.Role), "Roles.");
        Check.Equal((2.25m, new Money(5), new Tag("b")), (all[1].Value.Price, all[1].Value.Budget, all[1].Value.Label), "Values of b.");
        Check.Equal(4, (await RowAsync("t", "b"))["Role"], "Encoded in the batch too.");
    }

    [StorageFact]
    [Trait("Rule", "G-5")]
    public async Task Reindex_builds_index_rows_for_rows_that_other_code_wrote_with_int_enums()
    {
        await WriteRawAsync("t", "a", ("Role", 3), ("Fee", 1.0));
        await WriteRawAsync("t", "b", ("Role", "Owner"), ("Fee", "2"));
        var host = Host(s => s
            .AddStore<Invitation>(Table, b => Invitation.DeclareEncoded(b.Index(x => x.Role)))
            .AddSingleton(new MigrationScript().On(FirstMigration.Name, c => c.ReindexAsync<Invitation>())).AddMigration<FirstMigration>());
        var store = host.Store<Invitation>();

        await host.MigrateAsync();

        Check.Sequence(["a"], (await store.In("t").Query().Where(x => x.Role == Role.Admin).ToListAsync()).Select(x => x.Value.Token), "An int column is indexed by its value.");
        Check.Sequence(["b"], (await store.In("t").Query().Where(x => x.Role == Role.Owner).ToListAsync()).Select(x => x.Value.Token), "A name column is indexed too.");
    }

    // Conditions (M-12, M-13, Q-2): same results as C# on every backend

    public static TheoryData<string> ConditionNames => [.. Conditions.Keys];

    private static readonly Dictionary<string, Expression<Func<Contract, bool>>> Conditions = new()
    {
        ["enum as int equality"] = x => x.Role == Role.Admin,
        ["enum as int inequality"] = x => x.Role != Role.Admin,
        ["enum as int range"] = x => x.Role >= Role.Admin,
        ["enum as int range below the default"] = x => x.Role < Role.Editor,
        ["nullable enum as int range"] = x => x.State > Status.Closed,
        ["nullable enum as int is null"] = x => x.State == null,
        ["enum as int Contains"] = x => new[] { Role.Viewer, Role.Owner }.Contains(x.Role),
        ["long enum range"] = x => x.Large > Wide.Zero,
        ["uint enum range"] = x => x.Positive > Unsigned.One,
        ["decimal as double equality"] = x => x.Price == 2.5m,
        ["decimal as double range"] = x => x.Price > 2.5m && x.Price <= 7.5m,
        ["decimal as double with a constant a double does not hold"] = x => x.Price > 2.5000000000000000001m,
        ["nullable decimal as double range"] = x => x.Discount < 3m,
        ["codec with order: range"] = x => x.Budget > new Money(300),
        ["codec with order: nullable range"] = x => x.Limit <= new Money(500),
        ["codec with order: equality"] = x => x.Budget == new Money(400),
        ["codec with equality: equality"] = x => x.Label == new Tag("l3"),
        ["codec with equality: inequality"] = x => x.Label != new Tag("l3"),
        ["codec with equality: Contains"] = x => new[] { new Tag("l1"), new Tag("l5") }.Contains(x.Label!),
        ["codec without comparisons: equality"] = x => x.Spot == new Point(2, 2),
        ["codec to a date: range"] = x => x.Since >= new Era(2003),
        ["StartsWith on a string with a codec"] = x => x.Email != null && x.Email.StartsWith("ab"),
        ["equality on a string with a codec"] = x => x.Email == "abc",
        ["string range on a string with a codec"] = x => string.CompareOrdinal(x.Email, "b") < 0,
    };

    [StorageTheory, MemberData(nameof(ConditionNames))]
    [Trait("Rule", "Q-2")]
    public async Task Conditions_on_encoded_properties_have_the_results_of_csharp(string what)
    {
        var store = Host<Contract>(s => Contract.Declare(s.Column(x => x.Email, new ReversedCodec()))).Store<Contract>();
        foreach (var contract in Sample())
            await store.AddAsync(contract);
        var condition = Conditions[what];

        var result = await store.In("t").Query().Where(condition).ToListAsync();

        Check.Sequence(Sample().Where(condition.Compile()).Select(x => x.Id), result.Select(x => x.Value.Id), $"{what}: {condition}.");
    }

    /// <summary>Ten records with values around the constants of <see cref="Conditions"/>, defaults and nulls included.</summary>
    internal static IEnumerable<Contract> Sample() => Enumerable.Range(0, 10).Select(i => new Contract("t", $"k{i}")
    {
        Role = (Role)(i % 5),
        State = i % 3 == 0 ? null : (Status)(i % 4),
        Large = i % 2 == 0 ? Wide.Low : i % 3 == 0 ? Wide.High : Wide.Zero,
        Positive = i % 4 == 0 ? Unsigned.Top : Unsigned.One,
        Price = i * 1.25m,
        Discount = i % 2 == 0 ? null : i * 0.75m,
        Budget = new Money(i * 100),
        Limit = i % 3 == 1 ? null : new Money(i * 100),
        Label = i % 4 == 2 ? null : new Tag($"l{i}"),
        Spot = i % 3 == 2 ? null : new Point(i % 3, 2),
        Since = i % 5 == 4 ? null : new Era(2000 + i),
        Email = i % 3 == 0 ? null : new[] { "abc", "abd", "b", "a" }[i % 4],
    });

    private IStore<Contract> Contracts() => Host<Contract>(Contract.Declare).Store<Contract>();

    private async Task<IReadOnlyDictionary<string, object>> RowAsync(string partitionKey, string rowKey) =>
        Check.NotNull(await Raw.GetRowAsync(Table, partitionKey, rowKey), $"Row ({partitionKey}, {rowKey}).").Columns;
}

public sealed class ColumnEncodingTests_Fake() : ColumnEncodingTests(new FakeEnvironment());

public sealed class ColumnEncodingTests_FakeWithShortPages() : ColumnEncodingTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class ColumnEncodingTests_Azurite() : ColumnEncodingTests(new AzuriteEnvironment());

/// <summary>
/// SPEC M-15 where the fake of this project differs from Azure: a filter whose constant has another type than the column throws in
/// <see cref="FakeStorage"/> but matches nothing on Azure. The in-memory backend of Bfs.Seed.Storage.Testing behaves like Azure
/// and runs the same case in its own tests.
/// </summary>
[Trait("Area", "Mapping")]
[Trait("Backend", "Azurite")]
public sealed class ColumnEncodingAzuriteTests() : StorageTest(new AzuriteEnvironment())
{
    [StorageFact]
    [Trait("Rule", "M-15")]
    public async Task Rows_in_the_other_encoding_are_missed_by_server_conditions_until_rewritten()
    {
        await WriteRawAsync("t", "old", ("Tenant", "t"), ("Token", "old"), ("Role", "Admin"), ("Fee", "2.5"));
        var store = Host<Invitation>(Invitation.DeclareEncoded).Store<Invitation>();
        await store.AddAsync(new Invitation("t", "new", Role.Admin, 2.5m));
        var admins = store.In("t").Query().Where(x => x.Role == Role.Admin && x.Fee > 1m);

        Check.Sequence(["new"], (await admins.ToListAsync()).Select(x => x.Value.Token), "The name column does not match the number filter.");

        await store.In("t").ModifyAsync("old", i => i);

        Check.Sequence(["new", "old"], (await admins.ToListAsync()).Select(x => x.Value.Token), "Rewritten in the declared encoding, the row is found.");
    }
}
