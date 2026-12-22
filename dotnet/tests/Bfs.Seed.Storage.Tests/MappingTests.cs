using System.Linq.Expressions;
using System.Text.Json;
using Azure;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC M: how values become columns and come back.</summary>
[Trait("Area", "Mapping")]
public abstract class MappingTests(StorageEnvironment environment) : StorageTest(environment)
{
    // Round trips (M-2, M-3)

    [StorageFact]
    [Trait("Rule", "M-3")]
    public async Task Strings_survive_a_round_trip() =>
        await RoundTripAsync<string?, string>("a", "", " ", null, "true", "42", "null", "'\"<>&\\/%", "line\r\nbreak\ttab", "äöüß 😀 \u00a0\uffee", new string('x', 32_768));

    [StorageFact]
    [Trait("Rule", "M-2")]
    public async Task Numbers_and_bools_are_native_columns_and_survive_a_round_trip()
    {
        await RoundTripAsync<bool, bool>(true, false);
        await RoundTripAsync<int, int>(0, 1, -1, int.MinValue, int.MaxValue);
        await RoundTripAsync<long, long>(0, 1, -1, long.MinValue, long.MaxValue);
        await RoundTripAsync<double, double>(0, 1, -0.1, 1e-300, double.MinValue, double.MaxValue, Math.PI);
        await RoundTripAsync<Guid, Guid>(Guid.Empty, Guid.Parse("01234567-89ab-cdef-0123-456789abcdef"));
    }

    [StorageFact]
    [Trait("Rule", "M-2")]
    public async Task Nullable_forms_survive_a_round_trip()
    {
        await RoundTripAsync<bool?, bool>(null, false, true);
        await RoundTripAsync<int?, int>(null, 0, 5);
        await RoundTripAsync<long?, long>(null, 0, 5);
        await RoundTripAsync<double?, double>(null, 0, 5.5);
        await RoundTripAsync<Guid?, Guid>(null, Guid.Empty);
        await RoundTripAsync<DateTimeOffset?, DateTimeOffset>(null, Start);
        await RoundTripAsync<DateOnly?, string>(null, new DateOnly(2026, 2, 28));
        await RoundTripAsync<decimal?, string>(null, 0m, 1.5m);
        await RoundTripAsync<Status?, string>(null, Status.Closed);
        await RoundTripAsync<TimeSpan?, long>(null, TimeSpan.Zero, TimeSpan.FromMinutes(90));
    }

    [StorageFact]
    [Trait("Rule", "M-2")]
    public async Task Decimals_enums_dates_and_time_spans_survive_a_round_trip()
    {
        await RoundTripAsync<decimal, string>(0m, 0.1m, -1234567.89m, decimal.MaxValue, decimal.MinValue, 0.0000000000000000000000000001m);
        await RoundTripAsync<Status, string>(Status.Open, Status.Archived, (Status)42);
        await RoundTripAsync<DateOnly, string>(new DateOnly(2026, 12, 16), DateOnly.MinValue, DateOnly.MaxValue);
        await RoundTripAsync<TimeSpan, long>(TimeSpan.Zero, TimeSpan.FromTicks(1), TimeSpan.FromDays(-3), TimeSpan.MaxValue, TimeSpan.MinValue);
    }

    [StorageFact]
    [Trait("Rule", "M-2")]
    public async Task Text_forms_of_decimal_enum_and_DateOnly_are_as_specified()
    {
        Check.Equal("1234.50", await StoredColumnAsync(1234.50m), "A decimal is stored as invariant text with all its digits.");
        Check.Equal("Archived", await StoredColumnAsync(Status.Archived), "An enum is stored as its member name.");
        Check.Equal("2026-03-04", await StoredColumnAsync(new DateOnly(2026, 3, 4)), "A DateOnly is stored as yyyy-MM-dd.");
        Check.Equal(TimeSpan.FromSeconds(2).Ticks, await StoredColumnAsync(TimeSpan.FromSeconds(2)), "A TimeSpan is stored as ticks in a long column.");
    }

    [StorageFact]
    [Trait("Rule", "M-3")]
    public async Task Byte_arrays_survive_a_round_trip()
    {
        var store = Host<Cell<byte[]?>>(Declare).Store<Cell<byte[]?>>();
        byte[]?[] values = [[], [0], [1, 2, 255], new byte[65_536], null];
        for (var i = 0; i < values.Length; i++)
        {
            await store.AddAsync(new Cell<byte[]?>("g", $"k{i}") { Value = values[i] });
            var read = (await store.In("g").GetAsync($"k{i}"))!.Value.Value;
            Check.Equal(values[i] is null, read is null, $"An array of {values[i]?.Length.ToString() ?? "null"} bytes must stay (not) null.");
            Check.Sequence(values[i] ?? [], read ?? [], "Content of the array.");
        }
    }

    [StorageFact]
    [Trait("Rule", "M-3")]
    public async Task DateTimeOffset_returns_the_same_instant_with_offset_zero()
    {
        var value = new DateTimeOffset(2026, 7, 1, 1, 30, 0, TimeSpan.FromHours(2)).AddTicks(1234567);

        var read = await StoreAndReadAsync(value);

        Check.Equal(value.UtcTicks, read.UtcTicks, "The instant must be the same to the tick.");
        Check.Equal(TimeSpan.Zero, read.Offset, "The offset of a DateTimeOffset read from storage is zero.");
    }

    [StorageTheory]
    [InlineData(DateTimeKind.Utc)]
    [InlineData(DateTimeKind.Unspecified)]
    [InlineData(DateTimeKind.Local)]
    [Trait("Rule", "M-3")]
    public async Task DateTime_returns_as_UTC(DateTimeKind kind)
    {
        var value = new DateTime(2026, 7, 1, 12, 0, 0, kind).AddTicks(1234567);
        var expected = kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);

        var read = await StoreAndReadAsync(value);

        Check.Equal(expected, read, $"A DateTime of kind {kind}: local times are converted, unspecified ones are taken as UTC.");
        Check.Equal(DateTimeKind.Utc, read.Kind, "Kind of a DateTime read from storage.");
    }

    [StorageFact]
    [Trait("Rule", "M-3")]
    public async Task Earliest_and_latest_dates_survive_a_round_trip()
    {
        var earliest = new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await RoundTripAsync<DateTimeOffset, DateTimeOffset>(earliest, DateTimeOffset.MaxValue);
        await RoundTripAsync<DateTime, DateTimeOffset>(earliest.UtcDateTime, DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc));
    }

    [StorageFact]
    [Trait("Rule", "M-2")]
    public async Task Other_types_are_stored_as_JSON_text()
    {
        await RoundTripAsync<float, string>(1.5f);
        await RoundTripAsync<short, string>(-7);
        await RoundTripAsync<char, string>('ü');
        await RoundTripAsync<Address?, string>(new Address("Hauptstraße 1", 79098, Status.Open), null);

        var tags = await StoreAndReadAsync<List<string>>(["a", "", "ü\"'"]);
        Check.Sequence(["a", "", "ü\"'"], tags, "A list comes back with its elements.");
        var map = await StoreAndReadAsync(new Dictionary<string, int[]> { ["one"] = [1], ["none"] = [] });
        Check.Sequence(["none:", "one:1"], map.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}:{string.Join(',', p.Value)}"), "A dictionary comes back with its entries.");
    }

    [StorageFact]
    [Trait("Rule", "M-2")]
    public async Task JSON_uses_web_defaults_enum_names_and_relaxed_escaping()
    {
        var text = (string)(await StoredColumnAsync(new Address("Straße <1>", 79098, Status.Archived)))!;

        using var json = JsonDocument.Parse(text);
        Check.Sequence(["city", "state", "street"], json.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal), $"Property names are camelCase: {text}");
        Check.Equal("Archived", json.RootElement.GetProperty("state").ToString(), $"Enums in JSON are strings: {text}");
        Check.Contains("Straße <1>", text, "Characters are not escaped without need.");
    }

    [StorageFact]
    [Trait("Rule", "M-2")]
    public async Task JsonOptions_replace_the_defaults()
    {
        var store = Host<Cell<Address>>(Declare, o => o.JsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseUpper }).Store<Cell<Address>>();
        var value = new Address("Weg", 1, Status.Open);
        await store.AddAsync(new Cell<Address>("g", "k") { Value = value });

        Check.Contains("\"STREET\"", (string)(await Raw.GetRowAsync(Table, "g", "k"))!.Columns["Value"], "The naming policy of JsonOptions applies.");
        Check.Equal(value, (await store.In("g").GetAsync("k"))!.Value.Value, "The value comes back.");
    }

    // Shapes of types (M-1, M-4, M-5)

    [StorageFact]
    [Trait("Rule", "M-1")]
    public async Task Classes_with_settable_properties_work()
    {
        var store = Host<Settable>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<Settable>();
        await store.AddAsync(new Settable { Group = "g", Id = "k", Count = 3 });

        var read = (await store.In("g").GetAsync("k"))!.Value;

        Check.Equal(("g", "k", 3), (read.Group, read.Id, read.Count), "Values of a class with settable properties.");
    }

    [StorageFact]
    [Trait("Rule", "M-1")]
    public async Task Constructor_parameters_match_properties_ignoring_case()
    {
        var store = Host<ViaConstructor>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<ViaConstructor>();
        await store.AddAsync(new ViaConstructor("g", "k", 3) { Comment = "c" });

        var read = (await store.In("g").GetAsync("k"))!.Value;

        Check.Equal(("g", "k", 3, "c"), (read.Group, read.Id, read.Count, read.Comment), "Values of a class with constructor parameters in camelCase and a settable property.");
    }

    [StorageFact]
    [Trait("Rule", "M-1")]
    public async Task Computed_properties_are_not_stored()
    {
        var store = Host<ViaConstructor>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<ViaConstructor>();
        await store.AddAsync(new ViaConstructor("g", "k", 3));

        var columns = (await Raw.GetRowAsync(Table, "g", "k"))!.Columns;

        Assert.False(columns.ContainsKey("Summary"), $"Summary is computed and must not be a column. Columns: {string.Join(", ", columns.Keys)}");
    }

    [StorageFact]
    [Trait("Rule", "M-4")]
    public async Task Columns_have_the_property_name_or_the_declared_one()
    {
        var store = Host<Note>(s => s.Partition(x => x.Folder).Key(x => x.Id).Column(x => x.Text, "Body")).Store<Note>();
        await store.AddAsync(new Note("f", "k", "hello", 7));

        var columns = (await Raw.GetRowAsync(Table, "f", "k"))!.Columns;

        Check.Equal("hello", columns.GetValueOrDefault("Body"), "Text is declared with the column Body.");
        Assert.False(columns.ContainsKey("Text"), "There must be no second column with the property name.");
        Check.Equal(7, columns.GetValueOrDefault("Count"), "Count has no declaration, so its column is Count.");
        Check.Equal("hello", (await store.In("f").GetAsync("k"))!.Value.Text, "The value comes back from the column.");
        Check.Equal(1, await store.In("f").Query().Where(x => x.Text == "hello").CountAsync(), "Conditions use the declared column too.");
    }

    [StorageFact]
    [Trait("Rule", "M-5")]
    public async Task Null_is_stored_as_no_column()
    {
        await Host<Note>(Note.Declare).Store<Note>().AddAsync(new Note("f", "k", Text: null));

        Assert.False((await Raw.GetRowAsync(Table, "f", "k"))!.Columns.ContainsKey("Text"), "A null must not be stored as a column.");
    }

    [StorageFact]
    [Trait("Rule", "M-5")]
    public async Task A_missing_column_reads_as_the_default_of_parameter_property_or_type()
    {
        await WriteRawAsync("g", "k");
        var store = Host<WithDefaults>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<WithDefaults>();

        var read = (await store.In("g").GetAsync("k"))!.Value;

        Check.Equal(0, read.Plain, "Constructor parameter without a default: default of the type.");
        Check.Equal(3, read.Retries, "Constructor parameter with a default value.");
        Check.Equal("auto", read.Mode, "Constructor parameter with a default value.");
        Check.Equal("red", read.Color, "Property with an initializer.");
        Check.Equal(Status.Archived, read.Status, "Property with an initializer.");
        Check.Sequence(["x"], read.Tags, "List property with an initializer.");
        Check.Null(read.Nothing, "Nullable property without an initializer.");
    }

    [StorageFact]
    [Trait("Rule", "M-5")]
    [Trait("Rule", "M-3")]
    public async Task Null_survives_where_the_default_is_not_null()
    {
        var store = Host<Optional>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<Optional>();
        var nulls = new Optional("g", "k", Mode: null, Retries: null) { Color = null, Status = null, Tags = null, Day = null };

        var added = await store.AddAsync(nulls);
        var read = Check.NotNull(await store.In("g").GetAsync("k"), "The record was written.");

        Check.Equal(Describe(nulls), Describe(read.Value), "A record whose properties are all null, although their defaults are not (constructor parameters with default values, properties with initializers): what GetAsync returns.");
        Check.Equal(Describe(nulls), Describe(added.Value), "The same record as AddAsync returns it.");
        Check.Equal(Describe(nulls), Describe((await store.In("g").Query().ToListAsync())[0].Value), "The same record from a query.");
        var columns = (await Raw.GetRowAsync(Table, "g", "k"))!.Columns;
        string[] stored = [.. new[] { "Mode", "Retries", "Color", "Status", "Tags", "Day" }.Where(columns.ContainsKey)];
        Check.Sequence([], stored, $"Columns of properties that are null: a null is stored as no column, also where the default is not null. All columns: {string.Join(", ", columns.Keys)}");
    }

    [StorageFact]
    [Trait("Rule", "M-5")]
    public async Task A_property_can_change_between_null_default_and_other_values()
    {
        var store = Host<Optional>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<Optional>();
        var partition = store.In("g");
        var defaults = new Optional("g", "k");
        Check.Equal(("auto", 3, "red"), (defaults.Mode, defaults.Retries, defaults.Color), "The defaults of the test type.");

        var stored = await store.AddAsync(defaults);
        Check.Equal(Describe(defaults), Describe((await partition.GetAsync("k"))!.Value), "A record with the default values.");

        stored = await store.ReplaceAsync(defaults with { Mode = null, Color = null, Tags = null }, stored.ETag);
        Check.Equal(Describe(defaults with { Mode = null, Color = null, Tags = null }), Describe((await partition.GetAsync("k"))!.Value), "After ReplaceAsync set Mode, Color and Tags to null.");

        await partition.ModifyAsync("k", x => x with { Mode = "manual", Retries = null });
        Check.Equal(Describe(defaults with { Mode = "manual", Retries = null, Color = null, Tags = null }), Describe((await partition.GetAsync("k"))!.Value), "After ModifyAsync set Mode to a value and Retries to null; Color and Tags stay null.");

        await partition.ModifyAsync("k", x => x with { Mode = null, Retries = 3, Color = "red" });
        Check.Equal(Describe(defaults with { Mode = null, Tags = null }), Describe((await partition.GetAsync("k"))!.Value), "After ModifyAsync set Mode back to null, and Retries and Color to their default values.");

        await partition.BeginUnitOfWork().Upsert(defaults with { Status = null, Day = null }).CommitAsync();
        Check.Equal(Describe(defaults with { Status = null, Day = null }), Describe((await partition.GetAsync("k"))!.Value), "After an upsert in a unit of work: Mode and Tags have their defaults again, Status and Day are null.");

        await store.UpsertAsync(defaults);
        Check.Equal(Describe(defaults), Describe((await partition.GetAsync("k"))!.Value), "After UpsertAsync with all defaults again: no null may be left over.");
    }

    [StorageFact]
    [Trait("Rule", "M-5")]
    [Trait("Rule", "Q-2")]
    public async Task Conditions_see_a_null_where_the_default_is_not_null()
    {
        var store = Host<Optional>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<Optional>();
        await store.AddAsync(new Optional("g", "default"));
        await store.AddAsync(new Optional("g", "null", Mode: null, Retries: null));
        await store.AddAsync(new Optional("g", "other", Mode: "manual", Retries: 5));
        var query = store.In("g").Query();

        Check.Sequence(["null"], Ids(await query.Where(x => x.Mode == null).ToListAsync()), "Mode == null.");
        Check.Sequence(["default"], Ids(await query.Where(x => x.Mode == "auto").ToListAsync()), "Mode == \"auto\", the default: the record whose Mode is null does not match.");
        Check.Sequence(["default", "null"], Ids(await query.Where(x => x.Mode != "manual").ToListAsync()), "Mode != \"manual\".");
        Check.Sequence(["default", "other"], Ids(await query.Where(x => x.Mode != null).ToListAsync()), "Mode != null.");
        Check.Sequence(["null"], Ids(await query.Where(x => x.Retries == null).ToListAsync()), "Retries == null.");
        Check.Sequence(["default"], Ids(await query.Where(x => x.Retries == 3).ToListAsync()), "Retries == 3, the default.");
        Check.Sequence(["default", "other"], Ids(await query.Where(x => x.Retries >= 3).ToListAsync()), "Retries >= 3.");

        static IEnumerable<string> Ids(IReadOnlyList<Stored<Optional>> records) => records.Select(x => x.Value.Id);
    }

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "M-5")]
    [Trait("Rule", "Q-2")]
    [Trait("Rule", "Q-4")]
    public async Task Rows_that_lack_a_column_are_found_by_conditions_on_the_value_they_read_as(bool indexes)
    {
        // Three rows lack columns: one from before the library, one with some columns, one written before the properties were added.
        await WriteRawAsync("g", "bare", ("Foreign", "x"));
        await WriteRawAsync("g", "partly", ("Plain", 7), ("Mode", "manual"), ("Hidden", true));
        await Host<SettingsBefore>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<SettingsBefore>().AddAsync(new SettingsBefore("g", "older", 5));
        var full = new Settings("g", "full", 5, Retries: 9, Mode: "manual")
        {
            Color = "blue", Status = Status.Open, Hidden = true, Enabled = false, Factor = 2.5, Limit = 4, Day = new DateOnly(2026, 2, 2), Owner = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef"),
        };
        Settings[] expected = [new("g", "bare", 0), new("g", "defaults", 0), full, new("g", "older", 5), new("g", "partly", 7, Mode: "manual") { Hidden = true }];
        var host = Host(
            s => s.AddStore<Settings>(Table, b =>
                {
                    b.Partition(x => x.Group).Key(x => x.Id);
                    if (indexes)
                    {
                        b.Index(x => x.Retries).Index(x => x.Mode).Index(x => x.Limit);
                    }
                })
                .AddSingleton(new MigrationScript().On(FirstMigration.Name, c => c.ReindexAsync<Settings>())).AddMigration<FirstMigration>(),
            o => o.MigrationsTable = Env.NewTable());
        var store = host.Store<Settings>();
        await store.AddAsync(expected[1]);
        await store.AddAsync(full);
        if (indexes)
        {
            await host.MigrateAsync();
        }

        var rows = "Rows 'bare' (from before the library), 'older' (written before the properties were added) and 'partly' (only Plain 7, Mode manual, Hidden true) lack columns, which read as the defaults (M-5): Plain 0, Retries 3, Mode auto, Color red, Status Archived, Hidden false, Enabled true, Factor 1.5, Limit null, Day 2026-01-01, Owner empty. 'defaults' was written with these values, 'full' with others."
            + (indexes ? " The store has indexes on Retries, Mode and Limit, and ReindexAsync ran after the rows were there." : "");
        Check.Sequence(expected, (await store.In("g").Query().ToListAsync()).Select(x => x.Value), $"All records as they read. {rows}");
        foreach (var condition in SettingsConditions)
        {
            var matches = expected.Where(condition.Compile()).Select(x => x.Id).ToArray();

            Check.Sequence(matches, (await store.In("g").Query().Where(condition).ToListAsync()).Select(x => x.Value.Id), $"Where({condition}). {rows}");
            Check.Equal(matches.Length, await store.QueryAllPartitions().AllowScan().Where(condition).CountAsync(), $"CountAsync over all partitions with Where({condition}). {rows}");
        }
    }

    [StorageFact]
    [Trait("Rule", "M-5")]
    public async Task An_ignored_property_is_not_stored_and_reads_as_its_default()
    {
        var store = Host<WithDefaults>(s => s.Partition(x => x.Group).Key(x => x.Id).Ignore(x => x.Color).Ignore(x => x.Retries)).Store<WithDefaults>();
        await store.AddAsync(new WithDefaults("g", "k", 1, Retries: 9) { Color = "blue" });

        var columns = (await Raw.GetRowAsync(Table, "g", "k"))!.Columns;
        var read = (await store.In("g").GetAsync("k"))!.Value;

        Assert.False(columns.ContainsKey("Color") || columns.ContainsKey("Retries"), $"Ignored properties are not stored. Columns: {string.Join(", ", columns.Keys)}");
        Check.Equal(("red", 3), (read.Color, read.Retries), "Ignored properties have their default values when read.");
    }

    [StorageFact]
    [Trait("Rule", "M-10")]
    public async Task Enums_are_read_ignoring_case()
    {
        await WriteRawAsync("g", "k", ("Value", "aRCHIVED"));

        var read = (await Host<Cell<Status>>(Declare).Store<Cell<Status>>().In("g").GetAsync("k"))!.Value;

        Check.Equal(Status.Archived, read.Value, "Enum names match ignoring case.");
    }

    // Dates before 1601 (M-7)

    [StorageFact]
    [Trait("Rule", "M-7")]
    public async Task A_date_before_1601_is_an_ArgumentException_and_nothing_is_written()
    {
        await RejectsAsync(default(DateTime));
        await RejectsAsync(new DateTime(1600, 12, 31, 23, 59, 59, DateTimeKind.Utc));
        await RejectsAsync(default(DateTimeOffset));
        await RejectsAsync<DateTimeOffset?>(DateTimeOffset.MinValue);
    }

    [StorageFact]
    [Trait("Rule", "M-7")]
    public async Task NaN_and_infinities_are_an_ArgumentException_and_nothing_is_written()
    {
        await RejectsAsync(double.NaN);
        await RejectsAsync(double.PositiveInfinity);
        await RejectsAsync(double.NegativeInfinity);
        await RejectsAsync<double?>(double.NaN);
        await RejectsAsync<double?>(double.NegativeInfinity);

        var store = Host<Cell<double>>(Declare).Store<Cell<double>>();
        await store.AddAsync(new Cell<double>("g", "k") { Value = 1.5 });
        var exception = await Check.ThrowsAsync<ArgumentException>(() => store.In("g").ModifyAsync("k", x => x with { Value = double.NaN }), "ModifyAsync whose callback sets a double property to NaN.");
        Check.Contains("Value", exception.Message, "The exception must name the property, here Value.");
        Check.Equal(1.5, (await store.In("g").GetAsync("k"))!.Value.Value, "The value after the rejected ModifyAsync.");
    }

    private async Task RejectsAsync<T>(T value)
    {
        var store = Host<Cell<T>>(Declare).Store<Cell<T>>();
        var cell = new Cell<T>("g", "k") { Value = value };
        foreach (var (write, action) in new (string, Func<Task>)[]
        {
            ("AddAsync", () => store.AddAsync(cell)),
            ("UpsertAsync", () => store.UpsertAsync(cell)),
            ("ReplaceAsync", () => store.ReplaceAsync(cell, ETag.All)),
            ("a unit of work", () => store.In("g").BeginUnitOfWork().Add(cell).CommitAsync()),
        })
        {
            var exception = await Check.ThrowsAsync<ArgumentException>(action, $"{write} with {value} in a {typeof(T)} property.");
            Check.Contains("Value", exception.Message, "The exception must name the property, here Value.");
        }

        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing may be written.");
    }

    // Key columns (M-8)

    [StorageFact]
    [Trait("Rule", "M-8")]
    public async Task Keys_are_stored_as_columns_too()
    {
        await Host<Note>(Note.Declare).Store<Note>().AddAsync(new Note("f", "k"));

        var columns = (await Raw.GetRowAsync(Table, "f", "k"))!.Columns;

        Check.Equal(("f", "k"), (columns.GetValueOrDefault("Folder"), columns.GetValueOrDefault("Id")), "Columns Folder and Id.");
    }

    [StorageFact]
    [Trait("Rule", "M-8")]
    public async Task Missing_key_columns_are_restored_from_the_key()
    {
        await RestoresAsync("plain", "key");
        await RestoresAsync("a/b|c~ü%2F", "~😀\n#?");
        await RestoresAsync(-5, 1_000_000);
        await RestoresAsync(long.MinValue, -3L);
        await RestoresAsync(Guid.Parse("01234567-89ab-cdef-0123-456789abcdef"), true);
        await RestoresAsync(Status.Archived, new DateOnly(1500, 2, 3));
        await RestoresAsync(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero).AddTicks(7), new DateTime(1999, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(7));

        async Task RestoresAsync<TPartition, TKey>(TPartition partition, TKey key)
        {
            var host = Host(s => s.AddStore<Keyed<TPartition, TKey>>(Env.OtherTable, b => b.Partition(x => x.Part).Key(x => x.Id)));
            var store = host.Store<Keyed<TPartition, TKey>>();
            var record = new Keyed<TPartition, TKey>(partition, key, "text");
            await store.AddAsync(record);
            var row = (await RawRowsAsync(Env.OtherTable)).Single();
            await Raw.ExecuteAsync(Env.OtherTable, [new RowOperation(RowOperationKind.Replace, row.PartitionKey, row.RowKey,
                row.Columns.Where(c => c.Key is not ("Part" or "Id")).ToDictionary(), ETag.All)]);

            var read = await store.QueryAllPartitions().AllowScan().ToListAsync();

            Check.Sequence([record], read.Select(r => r.Value), $"Record with partition {partition} ({typeof(TPartition).Name}) and key {key} ({typeof(TKey).Name}) after its columns Part and Id were removed.");
            await Raw.ExecuteAsync(Env.OtherTable, [new RowOperation(RowOperationKind.Delete, row.PartitionKey, row.RowKey, IfMatch: ETag.All)]);
        }
    }

    // Overflow (M-6)

    [StorageTheory]
    [InlineData(32_768)]
    [InlineData(32_769)]
    [InlineData(700_000)]
    [InlineData(3_000_000)]
    [Trait("Rule", "M-6")]
    public async Task Long_text_survives_every_way_to_read_it(int length)
    {
        var store = Host<Member>(Member.Declare).Store<Member>();
        var partition = store.In("t");
        var member = new Member("t", "a") { City = "Ulm", Email = "a@x", Passport = "P", Biography = Text(length) };

        var added = await store.AddAsync(member);

        Check.Equal(member, added.Value, "Value returned by AddAsync.");
        Check.Equal(added, await partition.GetAsync("a"), "GetAsync.");
        Check.Sequence([added], await partition.GetManyAsync(["a"]), "GetManyAsync.");
        Check.Sequence([added], await partition.Query().ToListAsync(), "A partition query.");
        Check.Sequence([added], await partition.Query().Where(x => x.City == "Ulm").ToListAsync(), "An index query.");
        Check.Sequence([added], (await partition.Query().PageAsync(10)).Items, "PageAsync.");
        Check.Sequence([added], await store.QueryAllPartitions().AllowScan().ToListAsync(), "A table scan.");
        Check.Equal(added, await partition.FindByUniqueAsync("Email", "a@x"), "FindByUniqueAsync of the partition.");
        Check.Equal(added, await store.FindByUniqueAsync("Passport", "P"), "FindByUniqueAsync of the store.");
        Check.Sequence([added], await partition.Query().Where(x => x.Biography!.Contains("END")).AllowClientEvaluation().ToListAsync(), "A condition on the long text itself.");
        Check.Sequence([added], await partition.Query().Where(x => x.Biography!.StartsWith("xxx")).ToListAsync(), "StartsWith on the long text: the server does not see a text in a blob.");
        Check.Sequence([added], await partition.Query().Where(x => x.Biography != null && x.Biography != "y").ToListAsync(), "The long text is neither null nor y.");
        Check.Sequence([], await partition.Query().Where(x => x.Biography == null).ToListAsync(), "The long text is not null.");
    }

    [StorageFact]
    [Trait("Rule", "M-6")]
    public async Task Long_text_survives_every_way_to_write_it()
    {
        var store = Host<Member>(Member.Declare).Store<Member>();
        var partition = store.In("t");
        var current = await store.UpsertAsync(new Member("t", "a") { Biography = Text(40_000) });
        await ExpectAsync(40_000, "UpsertAsync of a new record");
        current = await store.ReplaceAsync(current.Value with { Biography = Text(50_000) }, current.ETag);
        await ExpectAsync(50_000, "ReplaceAsync");
        await store.UpsertAsync(current.Value with { Biography = Text(60_000) });
        await ExpectAsync(60_000, "UpsertAsync of an existing record");
        await partition.ModifyAsync("a", m => m with { Biography = m.Biography + Text(10_000) });
        await ExpectAsync(70_000, "ModifyAsync of the text");
        await partition.ModifyAsync("a", m => m with { Visits = 5 });
        await ExpectAsync(70_000, "ModifyAsync of another property");
        await partition.BeginUnitOfWork().Upsert(current.Value with { Biography = Text(80_000) }).CommitAsync();
        await ExpectAsync(80_000, "an upsert in a unit of work");
        await partition.ModifyAsync("a", m => m with { Biography = "short" });
        await ExpectAsync(5, "making it short again");

        async Task ExpectAsync(int length, string what) =>
            Check.Equal(length, (await partition.GetAsync("a"))?.Value.Biography?.Length, $"Characters of the text after {what}.");
    }

    [StorageFact]
    [Trait("Rule", "M-6")]
    public async Task Large_arrays_and_JSON_survive_a_round_trip()
    {
        var bytes = new byte[1_500_000];
        new Random(1).NextBytes(bytes);

        Check.Sequence(bytes[..65_537], await StoreAndReadAsync(bytes[..65_537]), "A byte[] one over the limit.");
        Check.Sequence(bytes, await StoreAndReadAsync(bytes), "A large byte[].");
        var list = Enumerable.Range(0, 20_000).Select(i => $"Eintrag {i}").ToList();
        Check.Sequence(list, await StoreAndReadAsync(list), "A list with long JSON.");
    }

    [StorageFact]
    [Trait("Rule", "M-6")]
    public async Task A_row_over_1_MiB_overflows_its_largest_columns()
    {
        var store = Host<Wide>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<Wide>();
        var value = new Wide
        {
            Group = "g", Id = "k", T01 = Text(100), T02 = Text(32_000),
            T03 = Text(29003), T04 = Text(29004), T05 = Text(29005), T06 = Text(29006), T07 = Text(29007), T08 = Text(29008),
            T09 = Text(29009), T10 = Text(29010), T11 = Text(29011), T12 = Text(29012), T13 = Text(29013), T14 = Text(29014),
            T15 = Text(29015), T16 = Text(29016), T17 = Text(29017), T18 = Text(29018), T19 = Text(29019), T20 = Text(29020),
        };

        await store.AddAsync(value);

        Check.Equal(value, (await store.In("g").GetAsync("k"))!.Value, "Twenty texts that each fit a column, but not together into a row of 1 MiB.");
        var columns = (await Raw.GetRowAsync(Table, "g", "k"))!.Columns;
        Check.Equal(value.T01, columns.GetValueOrDefault("T01"), "The smallest text must still be in its column: the largest overflow first.");
        Assert.False(Equals(value.T02, columns.GetValueOrDefault("T02")), "T02 is the largest text, so it must be the first to leave the row.");
    }

    [StorageFact]
    [Trait("Rule", "M-6")]
    [Trait("Rule", "B-3")]
    public async Task Byte_arrays_count_four_thirds_towards_the_size_of_a_row()
    {
        var store = Host<Chunks>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<Chunks>();
        var random = new Random(7);
        byte[] Bytes()
        {
            var bytes = new byte[65_000];
            random.NextBytes(bytes);
            return bytes;
        }

        var value = new Chunks("g", "k")
        {
            B01 = Bytes(), B02 = Bytes(), B03 = Bytes(), B04 = Bytes(), B05 = Bytes(), B06 = Bytes(), B07 = Bytes(),
            B08 = Bytes(), B09 = Bytes(), B10 = Bytes(), B11 = Bytes(), B12 = Bytes(), B13 = Bytes(), B14 = Bytes(),
        };

        var exception = await Check.Capture(() => store.AddAsync(value));

        Assert.True(exception is null, $"14 byte arrays of 65,000 bytes each fit a column, and they are 910,000 bytes together. But B-3 counts 4/3 of their length for the size of the row, which makes more than 1 MiB, so some must go to blobs. AddAsync threw: {exception}");
        var read = (await store.In("g").GetAsync("k"))!.Value;
        byte[]?[] expected = [value.B01, value.B02, value.B03, value.B04, value.B05, value.B06, value.B07, value.B08, value.B09, value.B10, value.B11, value.B12, value.B13, value.B14];
        byte[]?[] actual = [read.B01, read.B02, read.B03, read.B04, read.B05, read.B06, read.B07, read.B08, read.B09, read.B10, read.B11, read.B12, read.B13, read.B14];
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.True(actual[i] is not null && expected[i].AsSpan().SequenceEqual(actual[i]), $"Byte array {i + 1} of 14 must come back unchanged.");
        }
    }

    /// <summary>Conditions that the defaults of <see cref="Settings"/> fulfil, and some they do not.</summary>
    private static readonly Expression<Func<Settings, bool>>[] SettingsConditions =
    [
        x => x.Plain == 0,
        x => x.Plain < 10,
        x => x.Plain != 7,
        x => x.Plain > 0,
        x => x.Retries == 3,
        x => x.Retries > 3,
        x => x.Retries <= 3 && x.Plain < 6,
        x => new[] { 3, 4 }.Contains(x.Retries),
        x => x.Mode == "auto",
        x => x.Mode != "manual",
        x => x.Mode == "manual",
        x => x.Mode.StartsWith("au"),
        x => string.CompareOrdinal(x.Mode, "b") < 0,
        x => new[] { "auto", "other" }.Contains(x.Mode),
        x => x.Color == "red",
        x => x.Color != "red",
        x => x.Status == Status.Archived,
        x => x.Status != Status.Open,
        x => !x.Hidden,
        x => x.Hidden == false,
        x => x.Hidden,
        x => x.Enabled,
        x => !x.Enabled,
        x => x.Factor == 1.5,
        x => x.Factor < 2,
        x => x.Factor > 2,
        x => x.Limit == null,
        x => x.Limit != 4,
        x => x.Limit < 10,
        x => x.Day == new DateOnly(2026, 1, 1),
        x => x.Day <= new DateOnly(2026, 1, 15),
        x => x.Owner == Guid.Empty,
        x => x.Owner != Guid.Empty,
        x => x.Plain == 5 || x.Retries == 3,
        x => x.Color == "blue" || x.Mode == "auto",
        x => x.Plain == 7 && x.Enabled && x.Color == "red",
    ];

    private static string Describe(Optional x) =>
        $"Mode={x.Mode ?? "null"} Retries={x.Retries?.ToString() ?? "null"} Color={x.Color ?? "null"} Status={x.Status?.ToString() ?? "null"} Tags={(x.Tags is null ? "null" : $"[{string.Join(",", x.Tags)}]")} Day={x.Day?.ToString("yyyy-MM-dd") ?? "null"}";

    private static string Text(int length) => length < 10 ? new string('x', length) : new string('x', length - 3) + "END";

    private static void Declare<T>(StoreBuilder<Cell<T>> store) => store.Partition(x => x.Group).Key(x => x.Id);

    /// <summary>Stores each value in a record of its own, checks the type of the column, and compares what is read.</summary>
    private async Task RoundTripAsync<T, TColumn>(params T[] values)
    {
        var store = Host<Cell<T>>(Declare).Store<Cell<T>>();
        for (var i = 0; i < values.Length; i++)
        {
            var key = $"k{i}";
            await store.UpsertAsync(new Cell<T>("g", key) { Value = values[i] });

            var read = Check.NotNull(await store.In("g").GetAsync(key), "The record was written.").Value.Value;
            Check.Equal(values[i], read, $"Round trip of a {typeof(T)}.");
            var column = (await Raw.GetRowAsync(Table, "g", key))!.Columns.GetValueOrDefault("Value");
            Check.Equal(values[i] is null ? null : typeof(TColumn), column?.GetType(), $"Type of the column for the {typeof(T)} '{values[i]}'.");
        }
    }

    private async Task<T> StoreAndReadAsync<T>(T value)
    {
        var store = Host<Cell<T>>(Declare).Store<Cell<T>>();
        await store.UpsertAsync(new Cell<T>("g", "k") { Value = value });
        return Check.NotNull(await store.In("g").GetAsync("k"), "The record was written.").Value.Value;
    }

    private async Task<object?> StoredColumnAsync<T>(T value)
    {
        await StoreAndReadAsync(value);
        return (await Raw.GetRowAsync(Table, "g", "k"))!.Columns.GetValueOrDefault("Value");
    }

    /// <summary>A record with one property of any type.</summary>
    public sealed record Cell<T>(string Group, string Id)
    {
        public T Value { get; init; } = default!;
    }

    public sealed record Keyed<TPartition, TKey>(TPartition Part, TKey Id, string Text);

    public sealed record Address(string Street, int City, Status State);

    public sealed class Settable
    {
        public string Group { get; set; } = "";

        public string Id { get; set; } = "";

        public int Count { get; set; }
    }

    public sealed class ViaConstructor(string group, string id, int count)
    {
        public string Group { get; } = group;

        public string Id { get; } = id;

        public int Count { get; } = count;

        public string? Comment { get; set; }

        public string Summary => $"{Group}/{Id}: {Count}";
    }

    public sealed record WithDefaults(string Group, string Id, int Plain, int Retries = 3, string Mode = "auto")
    {
        public string Color { get; init; } = "red";

        public Status Status { get; init; } = Status.Archived;

        public List<string> Tags { get; init; } = ["x"];

        public int? Nothing { get; init; }
    }

    /// <summary><see cref="Settings"/> before most of its properties were added.</summary>
    public sealed record SettingsBefore(string Group, string Id, int Plain);

    /// <summary>Defaults of every source: the type, a constructor parameter, an initializer.</summary>
    public sealed record Settings(string Group, string Id, int Plain, int Retries = 3, string Mode = "auto")
    {
        public string Color { get; init; } = "red";

        public Status Status { get; init; } = Status.Archived;

        public bool Hidden { get; init; }

        public bool Enabled { get; init; } = true;

        public double Factor { get; init; } = 1.5;

        public int? Limit { get; init; }

        public DateOnly Day { get; init; } = new(2026, 1, 1);

        public Guid Owner { get; init; }
    }

    /// <summary>Every property is nullable, and none has null as its default.</summary>
    public sealed record Optional(string Group, string Id, string? Mode = "auto", int? Retries = 3)
    {
        public string? Color { get; init; } = "red";

        public Status? Status { get; init; } = Tests.Status.Archived;

        public List<string>? Tags { get; init; } = ["x"];

        public DateOnly? Day { get; init; } = new DateOnly(2026, 1, 1);
    }

    public sealed record Chunks(string Group, string Id)
    {
        public byte[]? B01 { get; init; }

        public byte[]? B02 { get; init; }

        public byte[]? B03 { get; init; }

        public byte[]? B04 { get; init; }

        public byte[]? B05 { get; init; }

        public byte[]? B06 { get; init; }

        public byte[]? B07 { get; init; }

        public byte[]? B08 { get; init; }

        public byte[]? B09 { get; init; }

        public byte[]? B10 { get; init; }

        public byte[]? B11 { get; init; }

        public byte[]? B12 { get; init; }

        public byte[]? B13 { get; init; }

        public byte[]? B14 { get; init; }
    }

    public sealed record Wide
    {
        public string Group { get; init; } = "";

        public string Id { get; init; } = "";

        public string? T01 { get; init; }

        public string? T02 { get; init; }

        public string? T03 { get; init; }

        public string? T04 { get; init; }

        public string? T05 { get; init; }

        public string? T06 { get; init; }

        public string? T07 { get; init; }

        public string? T08 { get; init; }

        public string? T09 { get; init; }

        public string? T10 { get; init; }

        public string? T11 { get; init; }

        public string? T12 { get; init; }

        public string? T13 { get; init; }

        public string? T14 { get; init; }

        public string? T15 { get; init; }

        public string? T16 { get; init; }

        public string? T17 { get; init; }

        public string? T18 { get; init; }

        public string? T19 { get; init; }

        public string? T20 { get; init; }
    }
}

public sealed class MappingTests_Fake() : MappingTests(new FakeEnvironment());

public sealed class MappingTests_FakeWithShortPages() : MappingTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class MappingTests_Azurite() : MappingTests(new AzuriteEnvironment());
