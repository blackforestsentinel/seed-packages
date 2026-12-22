namespace Bfs.Seed.Storage.ImplementationTests.Robustness;

/// <summary>SPEC F-2, F-11, B-7: uploads that end in the middle, also when undoing them fails as well.</summary>
[Trait("Category", "Robustness")]
public sealed class FileRobustnessTests
{
    /// <summary>Gives its bytes in small parts and then throws, or cancels the token of the upload.</summary>
    private sealed class Breaking(int bytes, Exception? failure, CancellationTokenSource? cancel) : Stream
    {
        public int Given { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Given >= bytes)
            {
                cancel?.Cancel();
                cancel?.Token.ThrowIfCancellationRequested();
                return failure is null ? 0 : throw failure;
            }

            var part = Math.Min(Math.Min(count, 7_000), bytes - Given);
            Array.Fill(buffer, (byte)'x', offset, part);
            Given += part;
            return part;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static List<string> Tracked(Env env) => [.. env.Tables.Rows("sentinelfiles").Select(r => (string)r.Columns["Name"])];

    [Fact]
    [Trait("Rule", "F-2")]
    public async Task An_upload_with_the_largest_MaxBytes_keeps_its_content()
    {
        var env = new Env(Setup.Users);
        var content = new byte[20_000];
        Array.Fill(content, (byte)'x');

        var file = await env.Files.UploadAsync(new MemoryStream(content), "text/plain", new FileUploadOptions(MaxBytes: long.MaxValue));

        Assert.Equal(20_000, file.Size);
        Assert.Equal(content, await env.Files.ReadBytesAsync(file));
    }

    [Fact]
    [Trait("Rule", "F-2")]
    public async Task An_upload_with_MaxBytes_just_below_the_largest_keeps_its_content()
    {
        var env = new Env(Setup.Users);
        var file = await env.Files.UploadAsync(new MemoryStream(new byte[20_000]), "text/plain", new FileUploadOptions(MaxBytes: long.MaxValue - 1));
        Assert.Equal(20_000, file.Size);
        Assert.Equal(20_000, (await env.Files.ReadBytesAsync(file)).Length);
    }

    /// <summary>
    /// F-2: when the source throws, its exception passes through and no file remains. B-7: the same when the caller cancels,
    /// although undoing needs calls after the cancellation.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "F-2")]
    [Trait("Rule", "B-7")]
    public async Task An_upload_that_ends_in_the_middle_leaves_nothing(bool cancelled)
    {
        var env = new Env(Setup.Users);
        using var cancel = new CancellationTokenSource();
        var source = new Breaking(50_000, cancelled ? null : new InvalidDataException("broken"), cancelled ? cancel : null);

        var failure = await Record.ExceptionAsync(() => env.Files.UploadAsync(source, "text/plain", cancellationToken: cancel.Token));

        Assert.True(cancelled ? failure is OperationCanceledException : failure is InvalidDataException { Message: "broken" }, $"{failure}");
        Assert.Equal(50_000, source.Given);
        Assert.Empty(env.Blobs.Names);
        Assert.Empty(Tracked(env));
    }

    /// <summary>
    /// F-2 and F-11 together: the source throws or the caller cancels, and one call of the upload or of undoing it fails or loses
    /// its answer, or the process dies there. An exception comes out, never a reference; no content is ever stored without
    /// the row the cleanup needs; and once the grace period is over the cleanup leaves nothing.
    /// </summary>
    [Theory]
    [InlineData("source throws", "fails")]
    [InlineData("source throws", "answer lost")]
    [InlineData("source throws", "dies")]
    [InlineData("cancelled", "fails")]
    [InlineData("cancelled", "answer lost")]
    [InlineData("cancelled", "dies")]
    [InlineData("complete", "fails")]
    [InlineData("complete", "answer lost")]
    [InlineData("complete", "dies")]
    [Trait("Rule", "F-2")]
    [Trait("Rule", "F-11")]
    public async Task An_upload_that_ends_in_the_middle_and_cannot_be_undone_is_cleaned_up_later(string end, string fault)
    {
        for (var number = 0; ; number++)
        {
            var env = new Env(Setup.Users);
            using var cancel = new CancellationTokenSource();
            var source = new Breaking(50_000, end == "source throws" ? new InvalidDataException("broken") : null, end == "cancelled" ? cancel : null);
            var hit = false;
            string? untracked = null;
            env.Faults.Before = call =>
            {
                if (call.Number == number && fault == "fails" || call.Number > number && fault == "dies")
                {
                    hit = true;
                    return Task.FromException(new LostException("before"));
                }

                return Task.CompletedTask;
            };
            env.Faults.After = call =>
            {
                // F-11: the cleanup finds files by their rows.
                if (env.Blobs.Names.Except(Tracked(env)).FirstOrDefault() is { } name)
                    untracked ??= $"after {call.Method} {call.Table}: {name} is stored without a row";
                if (call.Number == number && fault != "fails")
                {
                    hit = true;
                    return Task.FromException(new LostException("after"));
                }

                return Task.CompletedTask;
            };

            FileRef? file = null;
            var failure = await Record.ExceptionAsync(async () => file = await env.Files.UploadAsync(source, "text/plain", cancellationToken: cancel.Token));
            var calls = $"{end}, {fault} at call {number}: {failure?.GetType().Name ?? "no exception"}\n" + string.Join("\n", env.Faults.Calls.Select(c => $"{c.Number} {c.Method} {c.Table} {c.Detail}"));
            env.Faults.Reset();
            if (!hit)
            {
                Assert.True(number > 1, calls);
                return;
            }

            Assert.True(untracked is null, untracked + "\n" + calls);
            if (end == "complete")
            {
                // An upload that returns has stored everything; one that throws passes the fault on.
                Assert.True(failure is null or LostException, calls);
                if (file is not null)
                {
                    Assert.True(file.Size == 50_000 && (await env.Files.ReadBytesAsync(file)).Length == 50_000, calls);
                    Assert.True(await env.Files.DeleteAsync(file), calls);
                }
            }
            else
            {
                // F-2: the exception of the source passes through; a fault before the source was read to its end comes first.
                Assert.True(file is null, calls);
                Assert.True(
                    failure is LostException || (end == "cancelled" ? failure is OperationCanceledException : failure is InvalidDataException { Message: "broken" }),
                    calls + "\n" + failure);
            }

            // F-11: whatever was left is deleted once it is older than the grace period, and not before by accident of a name.
            env.Time.Advance(TimeSpan.FromHours(25));
            await env.Another().Files.CleanupAsync();
            Assert.True(env.Blobs.Names.Count == 0, calls);
            Assert.True(Tracked(env).Count == 0, calls);
        }
    }
}
