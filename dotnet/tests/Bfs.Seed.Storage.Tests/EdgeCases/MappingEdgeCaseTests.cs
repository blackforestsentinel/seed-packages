using System.Linq.Expressions;
using Azure;

namespace Bfs.Seed.Storage.Tests.EdgeCases;

/// <summary>SPEC M and B-3: boundaries of mapping, of columns and of rows, on the fake.</summary>
[Trait("Area", "Mapping")]
[Trait("Category", "EdgeCase")]
public abstract class MappingEdgeCaseTests(FakePaging? paging) : FakeStorageTest(paging)
{
    private static readonly DateTime Earliest = new(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // M-5: defaults of constructor parameters of every type

    [StorageFact]
    [Trait("Rule", "M-5")]
    public async Task A_missing_column_reads_as_the_constructor_default_of_every_type()
    {
        await WriteRawAsync("g", "k");
        var store = Host<ParameterDefaults>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<ParameterDefaults>();

        var read = Check.NotNull(await store.In("g").GetAsync("k"), "The row exists under its verbatim keys (K-3).").Value;

        Check.Equal(new ParameterDefaults("g", "k"), read, "A row with nothing but its keys: every property must have the default value its constructor parameter declares (enum, nullable enum, decimal, nullable decimal, long, nullable long, double, bool, nullable int, char, string, and default for Guid, DateTime, TimeSpan and DateOnly).");
    }

    [StorageFact]
    [Trait("Rule", "M-5")]
    public async Task A_constructor_default_wins_over_an_initializer()
    {
        await WriteRawAsync("g", "k");
        var store = Host<Precedence>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<Precedence>();

        var read = Check.NotNull(await store.In("g").GetAsync("k"), "The row exists.").Value;

        Check.Equal((3, "initial"), (read.Retries, read.Label), "Retries has a constructor parameter with default 3 and an initializer of 9: the constructor default comes first (M-5). Label has only an initializer.");
    }

    [StorageFact]
    [Trait("Rule", "M-5")]
    [Trait("Rule", "M-3")]
    public async Task Null_survives_for_every_type_whose_default_is_not_null()
    {
        var store = Host<NullableDefaults>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<NullableDefaults>();
        var nulls = new NullableDefaults("g", "nulls", State: null, Price: null, Big: null, Ratio: null, Flag: null, Count: null, Letter: null)
        {
            Reference = null, At = null, When = null, Span = null, Day = null, Data = null, Tags = null,
        };
        var defaults = new NullableDefaults("g", "defaults");

        await store.AddAsync(nulls);
        await store.AddAsync(defaults);

        Check.Equal(Describe(nulls), Describe((await store.In("g").GetAsync("nulls"))!.Value), "A record whose properties are all null, although none of them has null as its default (constructor parameters with defaults, initializers).");
        Check.Equal(Describe(defaults), Describe((await store.In("g").GetAsync("defaults"))!.Value), "A record with all the defaults.");
        var columns = (await Raw.GetRowAsync(Table, "g", "nulls"))!.Columns;
        string[] properties = ["State", "Price", "Big", "Ratio", "Flag", "Count", "Letter", "Reference", "At", "When", "Span", "Day", "Data", "Tags"];
        Check.Sequence([], properties.Where(columns.ContainsKey), $"A null is stored as no column (M-5). All columns: {string.Join(", ", columns.Keys)}");
    }

    [StorageFact]
    [Trait("Rule", "M-5")]
    [Trait("Rule", "Q-2")]
    [Trait("Rule", "Q-4")]
    public async Task Conditions_tell_null_from_a_default_of_every_type()
    {
        await WriteRawAsync("g", "bare");
        var store = Host<NullableDefaults>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<NullableDefaults>();
        var nulls = new NullableDefaults("g", "nulls", State: null, Price: null, Big: null, Ratio: null, Flag: null, Count: null, Letter: null)
        {
            Reference = null, At = null, When = null, Span = null, Day = null, Data = null, Tags = null,
        };
        var others = new NullableDefaults("g", "others", Status.Open, 7m, 1, 2.5, false, 4, 'y')
        {
            Reference = Guid.Empty, At = Start, When = Start.UtcDateTime, Span = TimeSpan.Zero, Day = new DateOnly(2027, 1, 1),
        };
        await store.AddAsync(nulls);
        await store.AddAsync(new NullableDefaults("g", "defaults"));
        await store.AddAsync(others);
        NullableDefaults[] records = [new("g", "bare"), new("g", "defaults"), nulls, others];
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var when = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var reference = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");
        Expression<Func<NullableDefaults, bool>>[] conditions =
        [
            x => x.State == null, x => x.State == Status.Closed, x => x.State != Status.Closed, x => x.State != null,
            x => x.Price == null, x => x.Price == -2.25m, x => x.Price != -2.25m, x => x.Price < 0m,
            x => x.Big == null, x => x.Big == 5_000_000_000, x => x.Big > 1,
            x => x.Ratio == null, x => x.Ratio == 0.5, x => x.Ratio < 1,
            x => x.Flag == null, x => x.Flag == true, x => x.Flag != true,
            x => x.Count == null, x => x.Count == -1, x => x.Count >= -1,
            x => x.Reference == null, x => x.Reference == reference, x => x.Reference != Guid.Empty,
            x => x.At == null, x => x.At == at, x => x.At < Start,
            x => x.When == null, x => x.When == when, x => x.When >= when,
            x => x.Span == null, x => x.Span == TimeSpan.FromMinutes(5),
            x => x.Day == null, x => x.Day == new DateOnly(2026, 1, 1), x => x.Day > new DateOnly(2026, 6, 1),
        ];

        foreach (var condition in conditions)
        {
            var expected = records.Where(condition.Compile()).Select(x => x.Id).ToArray();
            IReadOnlyList<Stored<NullableDefaults>>? actual = null;

            var exception = await Check.Capture(async () => actual = await store.In("g").Query().Where(condition).ToListAsync());

            Assert.True(exception is null, $"Where({condition}) is a comparison of a property with a constant (Q-1) and must work: {exception}");
            Check.Sequence(expected, actual!.Select(x => x.Value.Id), $"Where({condition}). Records: 'bare' (a row with nothing but its keys, which reads as the defaults), 'defaults', 'nulls' (every property null) and 'others'.");
        }
    }

    // M-7: the earliest instant, to the tick

    [StorageFact]
    [Trait("Rule", "M-7")]
    [Trait("Rule", "M-3")]
    public async Task The_earliest_storable_instant_is_1601_01_01_to_the_tick()
    {
        await AcceptsAsync("utc", Earliest);
        await AcceptsAsync("unspecified", DateTime.SpecifyKind(Earliest, DateTimeKind.Unspecified));
        await AcceptsAsync<DateTime?>("nullable", Earliest);
        await AcceptsAsync("offset", new DateTimeOffset(Earliest));
        await AcceptsAsync("west", new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.FromHours(-1)));

        await RejectsAsync("utc", Earliest.AddTicks(-1));
        await RejectsAsync("unspecified", DateTime.SpecifyKind(Earliest.AddTicks(-1), DateTimeKind.Unspecified));
        await RejectsAsync<DateTime?>("nullable", Earliest.AddTicks(-1));
        await RejectsAsync("offset", new DateTimeOffset(Earliest).AddTicks(-1));
        await RejectsAsync<DateTimeOffset?>("nullable offset", new DateTimeOffset(Earliest).AddTicks(-1));
    }

    [StorageFact]
    [Trait("Rule", "M-7")]
    public async Task A_date_whose_instant_is_before_1601_is_rejected_whatever_its_offset_says()
    {
        // 1601-01-01 00:30 at +01:00 is 1600-12-31 23:30 UTC: the date it shows is allowed, the instant is not.
        await RejectsAsync("east", new DateTimeOffset(1601, 1, 1, 0, 30, 0, TimeSpan.FromHours(1)));
        await RejectsAsync<DateTimeOffset?>("east nullable", new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.FromHours(14)));
    }

    [StorageFact]
    [Trait("Rule", "M-7")]
    [Trait("Rule", "M-8")]
    public async Task Key_and_index_properties_before_1601_are_rejected_too()
    {
        var store = Host<Dated>(s => s.Partition(x => x.Group).Key(x => x.Day).Index(x => x.Seen)).Store<Dated>();

        var key = await Check.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Dated("g", Earliest.AddTicks(-1))), "A DateTime key one tick before 1601-01-01: key properties are stored as columns too (M-8), so M-7 applies.");
        Check.Contains("Day", key.Message, "The exception must name the property, here Day.");
        var index = await Check.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Dated("g", Earliest, new DateTimeOffset(Earliest).AddTicks(-1))), "An indexed DateTimeOffset one tick before 1601-01-01.");
        Check.Contains("Seen", index.Message, "The exception must name the property, here Seen.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing may be written, no index row either.");

        var added = await store.AddAsync(new Dated("g", Earliest, new DateTimeOffset(Earliest)));
        Check.Equal(added, await store.In("g").GetAsync(Key.Of(Earliest)), "The record whose key is the earliest instant, by GetAsync.");
        Check.Sequence([added], await store.In("g").Query().OrderBy(x => x.Seen).ToListAsync(), "The record by its index on Seen.");
    }

    // M-6 and B-3: the limit of a column

    [StorageTheory]
    [InlineData("", "😀", 16_384, false)]
    [InlineData("", "😀", 16_385, true)]
    [InlineData("", "ü", 32_768, false)]
    [InlineData("", "ü", 32_769, true)]
    [InlineData("x", "😀", 16_384, true)]
    [InlineData("x", "😀", 16_383, false)]
    [Trait("Rule", "M-6")]
    [Trait("Rule", "B-3")]
    public async Task The_limit_of_a_text_column_counts_UTF16_characters(string prefix, string unit, int times, bool overflows)
    {
        var text = prefix + string.Concat(Enumerable.Repeat(unit, times));
        var store = Host<Note>(Note.Declare).Store<Note>();

        await store.AddAsync(new Note("f", "k", text));

        Check.Equal(overflows ? 1 : 0, Storage.BlobNames.Count, $"A text of {text.Length:N0} UTF-16 characters ({times:N0} times '{unit}'): a column holds 32,768 UTF-16 characters (B-3), and only longer text goes to a blob (M-6).");
        Check.Equal(text, (await store.In("f").GetAsync("k"))?.Value.Text, "The text must come back unchanged, every surrogate pair whole.");
    }

    [StorageTheory]
    [InlineData(65_536, false)]
    [InlineData(65_537, true)]
    [Trait("Rule", "M-6")]
    [Trait("Rule", "B-3")]
    public async Task The_limit_of_a_byte_array_column_is_65536_bytes(int length, bool overflows)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        var store = Host<Chunk>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<Chunk>();

        await store.AddAsync(new Chunk("g", "k", bytes));

        Check.Equal(overflows ? 1 : 0, Storage.BlobNames.Count, $"A byte[] of {length:N0} bytes: a column holds 65,536 (B-3), only larger arrays go to a blob (M-6).");
        Check.Sequence(bytes, (await store.In("g").GetAsync("k"))!.Value.Data ?? [], "The bytes must come back unchanged.");
    }

    // M-6 and B-3: the limit of a row, swept across 1 MiB

    [StorageFact]
    [Trait("Rule", "M-6")]
    [Trait("Rule", "B-3")]
    public async Task Rows_of_text_around_1_MiB_are_written_and_read_back()
    {
        // 15 columns of 32,000 umlauts and one column whose length puts the row, as B-3 counts it (two bytes per character
        // of keys, names and text), 48 KB under 1 MiB, just under, at, just over and 100 bytes over it. The library may add
        // columns of its own; whatever it adds, no row may be rejected and every value must come back.
        var store = Host<Wide>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<Wide>();
        var full = new string('ü', 32_000);
        var stem = new Wide { Group = "g", Id = "k", T01 = full, T02 = full, T03 = full, T04 = full, T05 = full, T06 = full, T07 = full, T08 = full, T09 = full, T10 = full, T11 = full, T12 = full, T13 = full, T14 = full, T15 = full };

        // Keys "g" and "k", key columns Group = g and Id = k, 15 columns T01..T15 of 32,000 characters, the name T17.
        const int Counted = (2 * (1 + 1)) + (2 * (5 + 1)) + (2 * (2 + 1)) + (15 * 2 * (3 + 32_000)) + (2 * 3);
        const int Exact = ((1024 * 1024) - Counted) / 2;
        foreach (var length in new[] { Exact - 24_300, Exact - 1, Exact, Exact + 1, Exact + 50 })
        {
            var value = stem with { T17 = new string('a', length) };

            var exception = await Check.Capture(() => store.UpsertAsync(value));

            Assert.True(exception is null, $"A row whose 17th text has {length:N0} characters, {(length - Exact) * 2:+#;-#;0} bytes from exactly 1 MiB by the count of B-3: {exception}");
            Check.Equal(value, (await store.In("g").GetAsync("k"))?.Value, $"The record whose 17th text has {length:N0} characters comes back unchanged.");
        }
    }

    [StorageFact]
    [Trait("Rule", "M-6")]
    [Trait("Rule", "B-3")]
    public async Task Rows_of_byte_arrays_around_1_MiB_are_written_and_read_back()
    {
        // 11 arrays of 65,536 bytes count 87,381 each (4/3, B-3); the 12th is swept across the rest of 1 MiB.
        var store = Host<Chunks>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<Chunks>();
        var random = new Random(12);
        byte[] Bytes(int length)
        {
            var bytes = new byte[length];
            random.NextBytes(bytes);
            return bytes;
        }

        var full = Bytes(65_536);
        var stem = new Chunks("g", "k") { B01 = full, B02 = full, B03 = full, B04 = full, B05 = full, B06 = full, B07 = full, B08 = full, B09 = full, B10 = full, B11 = full };
        const int Counted = (2 * (1 + 1)) + (2 * (5 + 1)) + (2 * (2 + 1)) + (11 * ((2 * 3) + 87_381)) + (2 * 3);
        const int Exact = ((1024 * 1024) - Counted) * 3 / 4;
        var last = Bytes(Exact + 100);
        foreach (var length in new[] { Exact - 36_500, Exact - 3, Exact - 1, Exact, Exact + 1, Exact + 2, Exact + 3, Exact + 70 })
        {
            var value = stem with { Id = $"k{length}", B12 = last[..length] };

            var exception = await Check.Capture(() => store.AddAsync(value));

            Assert.True(exception is null, $"A row whose 12th byte[] has {length:N0} bytes, about {(length - Exact) * 4 / 3:+#;-#;0} bytes from exactly 1 MiB by the count of B-3: {exception}");
            var read = (await store.In("g").GetAsync($"k{length}"))!.Value;
            Assert.True(read.B12 is not null && read.B12.AsSpan().SequenceEqual(last.AsSpan(0, length)) && read.B01 is not null && read.B01.AsSpan().SequenceEqual(full), $"The arrays of the record whose 12th array has {length:N0} bytes must come back unchanged.");
        }
    }

    // B-3: a batch is counted with 6 bytes for every character JSON may escape

    [StorageTheory]
    [InlineData('ü')]
    [InlineData('@')]
    [InlineData('!')]
    [InlineData('"')]
    [InlineData('~')]
    [InlineData('+')]
    [Trait("Rule", "B-3")]
    [Trait("Rule", "U-3")]
    public async Task Batches_around_4_MiB_by_the_count_for_JSON_are_written(char character)
    {
        // Three records of 8 texts of 29,000 characters: each row is far below 1 MiB at two bytes per character, but in a
        // batch every character that is not an ASCII letter, digit, space or one of - _ . , : ; / ( ) = counts 6 bytes
        // (B-3), also those JSON does not escape. The last text puts the batch just under, at and just over 4 MiB.
        var store = Host<Wide>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<Wide>();
        var text = new string(character, 29_000);

        // Per record: keys of 4 and 2 letters and digits, Group and Id with these values, 8 names of 3 letters with 8 texts;
        // the third record has one more name of 3 letters and the swept text.
        const int PerRecord = (2 * (4 + 2)) + (2 * (5 + 4)) + (2 * (2 + 2)) + (8 * ((2 * 3) + (6 * 29_000)));
        const int Exact = ((4 * 1024 * 1024) - (3 * PerRecord) - (2 * 3)) / 6;
        foreach (var length in new[] { Exact - 300, Exact - 1, Exact, Exact + 1, Exact + 100 })
        {
            var partition = $"b{length - Exact + 300:D3}";
            Wide Record(string id) => new() { Group = partition, Id = id, T01 = text, T02 = text, T03 = text, T04 = text, T05 = text, T06 = text, T07 = text, T08 = text };
            var unit = store.In(partition).BeginUnitOfWork().Add(Record("r1")).Add(Record("r2")).Add(Record("r3") with { T09 = new string(character, length) });

            var exception = await Check.Capture(() => unit.CommitAsync());

            Assert.True(exception is null, $"A unit of work of three records of '{character}' whose last text has {length:N0} characters, about {(length - Exact) * 6:+#;-#;0} bytes from 4 MiB by the count of B-3 for a batch: {exception}");
            Check.Equal(length, (await store.In(partition).GetAsync("r3"))?.Value.T09?.Length, $"Length of the last text of the batch at {length:N0} characters.");
        }
    }

    // M-2, M-3, M-10: enums

    [StorageFact]
    [Trait("Rule", "M-3")]
    [Trait("Rule", "M-10")]
    [Trait("Rule", "Q-4")]
    public async Task Combinations_of_flags_survive_and_are_found_by_equality()
    {
        var store = Host<Permit>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<Permit>();
        Rights[] values = [Rights.None, Rights.Read, Rights.Read | Rights.Write, Rights.Read | Rights.Write | Rights.Delete, (Rights)16, Rights.Write | (Rights)16];
        for (var i = 0; i < values.Length; i++)
        {
            await store.AddAsync(new Permit("g", $"{i}", values[i]));
        }

        Check.Sequence(values, (await store.In("g").Query().ToListAsync()).Select(x => x.Value.Rights), "Every combination of flags, also with an undefined bit, must come back (M-3).");
        Check.Sequence(["2"], (await store.In("g").Query().Where(x => x.Rights == (Rights.Read | Rights.Write)).ToListAsync()).Select(x => x.Value.Id), "Rights == Read | Write.");
        Check.Sequence(["0", "2", "3", "4", "5"], (await store.In("g").Query().Where(x => x.Rights != Rights.Read).ToListAsync()).Select(x => x.Value.Id), "Rights != Read.");
        Check.Sequence(["4"], (await store.In("g").Query().Where(x => x.Rights == (Rights)16).ToListAsync()).Select(x => x.Value.Id), "Rights == 16, which has no name.");

        await WriteRawAsync("g", "raw", ("Rights", "write, READ"));
        Check.Equal(Rights.Read | Rights.Write, (await store.In("g").GetAsync("raw"))?.Value.Rights, "Names of a combination match ignoring case (M-10).");
    }

    [StorageFact]
    [Trait("Rule", "M-2")]
    [Trait("Rule", "M-3")]
    [Trait("Rule", "M-7")]
    public async Task Text_inside_JSON_with_half_a_surrogate_pair_is_rejected_and_nothing_is_written()
    {
        // JSON text has no form for half a surrogate pair: the serializer would write U+FFFD and the value would come
        // back changed (M-3). M-7: such a write is an ArgumentException that names the property, in every place of a
        // value stored as JSON (M-2): strings in lists, keys and values of dictionaries, a char, nested records.
        string[] halves = ["\ud800", "a\udc00b", "\udbff", "\udc00\ud800", "\ud83d\ude00\ud83d"];
        var store = Host<Bag>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<Bag>();
        var good = new Bag("g", "k", ["x"], new Dictionary<string, string> { ["x"] = "x" }, 'x', new Inner("x"));
        foreach (var text in halves)
        {
            var what = $"The text '{string.Concat(text.Select(c => $"\\u{(int)c:x4}"))}'";
            foreach (var (property, bag) in new (string, Bag)[]
            {
                ("List", good with { List = ["x", text] }),
                ("Map", good with { Map = new Dictionary<string, string> { [text] = "x" } }),
                ("Map", good with { Map = new Dictionary<string, string> { ["x"] = text } }),
                ("Letter", good with { Letter = text.First(char.IsSurrogate) }),
                ("Nested", good with { Nested = new Inner(text) }),
            })
            {
                foreach (var (write, action) in new (string, Func<Task>)[]
                {
                    ("AddAsync", () => store.AddAsync(bag)),
                    ("UpsertAsync", () => store.UpsertAsync(bag)),
                    ("ReplaceAsync", () => store.ReplaceAsync(bag, ETag.All)),
                    ("a unit of work", () => store.In("g").BeginUnitOfWork().Add(bag).CommitAsync()),
                })
                {
                    var exception = await Check.ThrowsAsync<ArgumentException>(action, $"{what} in {property}, written with {write} (M-7).");
                    Check.Contains(property, exception.Message, $"The exception must name the property, here {property}.");
                }
            }
        }

        Check.Null(await Raw.GetRowAsync(Table, "g", "k"), "Nothing may be written for a rejected value.");
    }

    [StorageFact]
    [Trait("Rule", "M-2")]
    [Trait("Rule", "M-3")]
    public async Task Well_formed_text_inside_JSON_survives_a_round_trip()
    {
        // The neighbours of the rejected texts (M-7): a whole surrogate pair, U+FFFD itself, the ends of the range.
        string[] texts = ["\ud83d\ude00", "\ufffd", "\0", "\uffff", "\ud7ff\ue000", "\udbff\udfff", ""];
        var store = Host<Bag>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<Bag>();
        for (var i = 0; i < texts.Length; i++)
        {
            var text = texts[i];
            var bag = new Bag("g", $"{i}", [text, "x"], new Dictionary<string, string> { [text] = text }, text.FirstOrDefault(c => !char.IsSurrogate(c), 'x'), new Inner(text));
            var what = $"The text '{string.Concat(text.Select(c => $"\\u{(int)c:x4}"))}'";

            await store.UpsertAsync(bag);

            var read = Check.NotNull(await store.In("g").GetAsync($"{i}"), $"{what}: the record was written.").Value;
            Check.Sequence(bag.List.Select(Codes), read.List.Select(Codes), $"{what} in a List<string>.");
            Check.Sequence(bag.Map.Select(p => $"{Codes(p.Key)}={Codes(p.Value)}"), read.Map.Select(p => $"{Codes(p.Key)}={Codes(p.Value)}"), $"{what} as key and value of a Dictionary<string, string>.");
            Check.Equal((int)bag.Letter, (int)read.Letter, $"{what}: its first character in a char property.");
            Check.Equal(Codes(bag.Nested.Text), Codes(read.Nested.Text), $"{what} in a property of a nested record.");
        }

        static string Codes(string text) => string.Join(" ", text.Select(c => $"{(int)c:x4}"));
    }

    [StorageFact]
    [Trait("Rule", "M-7")]
    public async Task NaN_and_infinities_inside_JSON_are_rejected_and_nothing_is_written()
    {
        // M-7 for numbers stored as JSON (M-2): a float property, and a double inside a list.
        foreach (var value in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            await RejectsJsonAsync($"f{float.IsNaN(value)}{value > 0}", value);
            await RejectsJsonAsync<List<double>>($"d{float.IsNaN(value)}{value > 0}", [1.5, value]);
        }

        // The neighbours: the largest and the smallest float.
        foreach (var (key, value) in new[] { ("max", float.MaxValue), ("min", float.MinValue), ("epsilon", float.Epsilon), ("zero", -0f) })
        {
            var store = Host<MappingTests.Cell<float>>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<MappingTests.Cell<float>>();
            await store.UpsertAsync(new MappingTests.Cell<float>("ok", key) { Value = value });
            Check.Equal(BitConverter.SingleToInt32Bits(value), BitConverter.SingleToInt32Bits((await store.In("ok").GetAsync(key))!.Value.Value), $"The float {value:R} is finite and survives a round trip (M-3).");
        }
    }

    private async Task RejectsJsonAsync<T>(string key, T value)
    {
        var store = Host<MappingTests.Cell<T>>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<MappingTests.Cell<T>>();
        var cell = new MappingTests.Cell<T>("no", key) { Value = value };
        foreach (var (write, action) in new (string, Func<Task>)[]
        {
            ("AddAsync", () => store.AddAsync(cell)),
            ("UpsertAsync", () => store.UpsertAsync(cell)),
            ("ReplaceAsync", () => store.ReplaceAsync(cell, ETag.All)),
            ("a unit of work", () => store.In("no").BeginUnitOfWork().Add(cell).CommitAsync()),
        })
        {
            var exception = await Check.ThrowsAsync<ArgumentException>(action, $"{write} with a {typeof(T).Name} that holds NaN or an infinity, stored as JSON (M-7).");
            Check.Contains("Value", exception.Message, "The exception must name the property, here Value.");
        }

        Check.Null(await Raw.GetRowAsync(Table, "no", key), "Nothing may be written for a rejected value.");
    }

    private async Task AcceptsAsync<T>(string key, T value)
    {
        var store = Host<MappingTests.Cell<T>>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<MappingTests.Cell<T>>();

        var exception = await Check.Capture(() => store.UpsertAsync(new MappingTests.Cell<T>("ok", key) { Value = value }));

        Assert.True(exception is null, $"{value} ({typeof(T).Name}) is not before 1601-01-01 and must be stored: {exception}");
        var read = (await store.In("ok").GetAsync(key))!.Value.Value;
        Check.Equal(Instant(value), Instant(read), $"The instant of {value} ({typeof(T).Name}) must come back (M-3).");
    }

    private async Task RejectsAsync<T>(string key, T value)
    {
        var store = Host<MappingTests.Cell<T>>(s => s.Partition(x => x.Group).Key(x => x.Id)).Store<MappingTests.Cell<T>>();
        var cell = new MappingTests.Cell<T>("no", key) { Value = value };
        foreach (var (write, action) in new (string, Func<Task>)[]
        {
            ("AddAsync", () => store.AddAsync(cell)),
            ("UpsertAsync", () => store.UpsertAsync(cell)),
            ("ReplaceAsync", () => store.ReplaceAsync(cell, ETag.All)),
            ("a unit of work", () => store.In("no").BeginUnitOfWork().Add(cell).CommitAsync()),
        })
        {
            var exception = await Check.ThrowsAsync<ArgumentException>(action, $"{write} with {value} ({typeof(T).Name}), whose instant is before 1601-01-01 (M-7).");
            Check.Contains("Value", exception.Message, "The exception must name the property, here Value.");
        }

        Check.Null(await Raw.GetRowAsync(Table, "no", key), $"Nothing may be written for {value}.");
    }

    private static long? Instant(object? value) => value switch
    {
        DateTime date => (date.Kind == DateTimeKind.Local ? date.ToUniversalTime() : date).Ticks,
        DateTimeOffset date => date.UtcTicks,
        _ => null,
    };

    private static string Describe(NullableDefaults x) =>
        $"State={x.State?.ToString() ?? "null"} Price={x.Price?.ToString() ?? "null"} Big={x.Big?.ToString() ?? "null"} Ratio={x.Ratio?.ToString() ?? "null"} Flag={x.Flag?.ToString() ?? "null"} Count={x.Count?.ToString() ?? "null"} Letter={x.Letter?.ToString() ?? "null"} "
        + $"Reference={x.Reference?.ToString() ?? "null"} At={x.At?.UtcTicks.ToString() ?? "null"} When={x.When?.Ticks.ToString() ?? "null"} Span={x.Span?.Ticks.ToString() ?? "null"} Day={x.Day?.ToString("O") ?? "null"} "
        + $"Data={(x.Data is null ? "null" : Convert.ToHexString(x.Data))} Tags={(x.Tags is null ? "null" : $"[{string.Join(",", x.Tags)}]")}";

    /// <summary>Constructor parameters with defaults of every type M-2 knows.</summary>
    public sealed record ParameterDefaults(
        string Group,
        string Id,
        Status State = Status.Archived,
        Status? MaybeState = Status.Closed,
        decimal Price = 1.5m,
        decimal? MaybePrice = -2.25m,
        long Big = 5_000_000_000,
        long? MaybeBig = -7,
        double Ratio = 0.5,
        bool Flag = true,
        int? MaybeCount = 3,
        char Letter = 'x',
        string Text = "auto",
        Guid Reference = default,
        DateTime At = default,
        TimeSpan Span = default,
        DateOnly Day = default);

    /// <summary>A constructor parameter with a default and an initializer of the same property.</summary>
    public sealed class Precedence
    {
        public Precedence(string group, string id, int retries = 3)
        {
            Group = group;
            Id = id;
            Retries = retries;
        }

        public string Group { get; }

        public string Id { get; }

        public int Retries { get; init; } = 9;

        public string Label { get; init; } = "initial";
    }

    /// <summary>Every property is nullable, and none has null as its default.</summary>
    public sealed record NullableDefaults(string Group, string Id, Status? State = Status.Closed, decimal? Price = -2.25m, long? Big = 5_000_000_000, double? Ratio = 0.5, bool? Flag = true, int? Count = -1, char? Letter = 'x')
    {
        public Guid? Reference { get; init; } = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");

        public DateTimeOffset? At { get; init; } = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public DateTime? When { get; init; } = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public TimeSpan? Span { get; init; } = TimeSpan.FromMinutes(5);

        public DateOnly? Day { get; init; } = new(2026, 1, 1);

        public byte[]? Data { get; init; } = [1, 2];

        public List<string>? Tags { get; init; } = ["x"];
    }

    public sealed record Dated(string Group, DateTime Day, DateTimeOffset? Seen = null);

    public sealed record Chunk(string Group, string Id, byte[]? Data);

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
    }

    [Flags]
    public enum Rights
    {
        None = 0,
        Read = 1,
        Write = 2,
        Delete = 4,
    }

    public sealed record Permit(string Group, string Id, Rights Rights);

    public sealed record Bag(string Group, string Id, List<string> List, Dictionary<string, string> Map, char Letter, Inner Nested);

    public sealed record Inner(string Text);
}

public sealed class MappingEdgeCaseTests_Fake() : MappingEdgeCaseTests(null);
