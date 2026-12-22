using System.Security.Authentication;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// A local FTPS server for tests, never a real host: set SENTINEL_STORAGE_FTPS to its address on this machine, e.g.
/// <c>127.0.0.1:2121</c>. It must require TLS on control and data connections and know the user below. Without the
/// variable the tests that need a server are skipped.
/// </summary>
public static class FtpsTestServer
{
    public const string Variable = "SENTINEL_STORAGE_FTPS";
    public const string User = "backup";
    public const string Password = "local-test-only";

    public static string Address
    {
        get
        {
            var address = Environment.GetEnvironmentVariable(Variable);
            Assert.SkipWhen(string.IsNullOrWhiteSpace(address), $"Needs a local FTPS test server: start one and set {Variable}=127.0.0.1:<port>.");
            Assert.True(address!.StartsWith("127.0.0.1:", StringComparison.Ordinal) || address.StartsWith("localhost:", StringComparison.Ordinal), $"{Variable} must name a server on this machine, not {address}.");
            return address;
        }
    }

    public static FtpsBackupOptions Options(string basePath) => new()
    {
        Host = Address,
        User = User,
        Password = Password,
        BasePath = basePath,
        Timeout = TimeSpan.FromSeconds(20),
        AllowUntrustedLoopbackCertificate = true,
    };
}

/// <summary>The repository contract (BK-54) on a server over explicit FTPS (BK-57).</summary>
[Trait("Backend", "Ftps")]
public sealed class BackupRepositoryConformanceTests_Ftps : BackupRepositoryConformanceTests
{
    private FtpsBackupFileSystem? files;

    protected override Task<IBackupRepository> CreateAsync()
    {
        files = new FtpsBackupFileSystem(FtpsTestServer.Options($"tests/conformance/{Guid.NewGuid():N}"));
        return Task.FromResult<IBackupRepository>(new FileSystemBackupRepository(files));
    }

    protected override async ValueTask CleanUpAsync()
    {
        if (files is not null)
        {
            await files.DisposeAsync();
        }
    }
}

/// <summary>The restore drill with the repository on a server over explicit FTPS.</summary>
[Trait("Backend", "Ftps")]
public sealed class RestoreDrillTests_FakeToFtps : RestoreDrillTests
{
    private readonly List<FtpsBackupFileSystem> connections = [];
    private readonly string basePath = $"tests/drill/{Guid.NewGuid():N}";

    public RestoreDrillTests_FakeToFtps()
        : base(new FakeEnvironment())
    {
        // The server stamps files with its own clock; the grace period of a prune compares it with the library's (BK-28).
        Time.SetUtcNow(DateTimeOffset.UtcNow);
    }

    protected override IBackupRepository CreateRepository()
    {
        var files = new FtpsBackupFileSystem(FtpsTestServer.Options(basePath));
        connections.Add(files);
        return new FileSystemBackupRepository(files);
    }

    protected override async Task CleanUpAsync()
    {
        foreach (var files in connections)
        {
            await files.DisposeAsync();
        }
    }
}

[Trait("Area", "Backups")]
[Trait("Rule", "BK-57")]
public sealed class FtpsBackupTests
{
    private static FtpsBackupOptions Valid() => new() { Host = "login.example.invalid", User = "login", Password = "s3cret-pass", BasePath = "backups/customer" };

    [Fact]
    public void Host_login_and_password_are_required_and_the_password_is_never_told()
    {
        foreach (var change in new Action<FtpsBackupOptions>[] { o => o.Host = "", o => o.User = " ", o => o.Password = "" })
        {
            var options = Valid();
            change(options);
            var exception = Check.Throws<ArgumentException>(() => _ = new FtpsBackupFileSystem(options), "A file system without host, login or password.");
            Assert.DoesNotContain("s3cret-pass", exception.Message);
        }

        Assert.DoesNotContain("s3cret-pass", Valid().ToString());
        Check.Equal("ftps://login@login.example.invalid/backups/customer", Valid().ToString(), "ToString of the options, for logs.");
    }

    [Theory]
    [InlineData("login.example.invalid")]
    [InlineData("login.example.invalid:21")]
    [InlineData("10.0.0.5")]
    [InlineData("localhost.example.invalid")]
    public void Certificates_are_verified_for_every_host_but_this_machine(string host)
    {
        var options = Valid();
        options.Host = host;
        options.AllowUntrustedLoopbackCertificate = true;

        Check.Throws<ArgumentException>(() => _ = new FtpsBackupFileSystem(options), $"BK-57: skipping the verification of the certificate of {host}.");
    }

    [Theory]
    [InlineData("../other-customer")]
    [InlineData("backups/../../x")]
    [InlineData("./x")]
    public void A_base_path_cannot_leave_the_folder_of_the_login(string basePath)
    {
        var options = Valid();
        options.BasePath = basePath;

        Check.Throws<ArgumentException>(() => _ = new FtpsBackupFileSystem(options), $"The base path {basePath}.");
    }

    [StorageFact]
    [Trait("Backend", "Ftps")]
    public async Task A_certificate_that_cannot_be_verified_fails_the_call_and_nothing_is_sent_in_plain_text()
    {
        var options = FtpsTestServer.Options($"tests/strict/{Guid.NewGuid():N}");
        options.AllowUntrustedLoopbackCertificate = false;
        await using var files = new FtpsBackupFileSystem(options);

        var exception = await Check.Capture(() => files.ListAsync(""));

        Assert.True(exception is not null, "BK-57: the test server has a self-signed certificate; with verification the connection must fail.");
        Assert.True(exception is AuthenticationException || exception!.InnerException is AuthenticationException || exception.ToString().Contains("certificate", StringComparison.OrdinalIgnoreCase), $"The failure is about the certificate: {exception}");
        Assert.DoesNotContain(FtpsTestServer.Password, exception!.ToString());
    }

    [StorageFact]
    [Trait("Backend", "Ftps")]
    public async Task A_wrong_password_fails_the_call_without_telling_the_password()
    {
        var options = FtpsTestServer.Options("tests/login");
        options.Password = "wrong-pass-7781";
        await using var files = new FtpsBackupFileSystem(options);

        var exception = await Check.Capture(() => files.ListAsync(""));

        Assert.True(exception is not null, "A login with a wrong password.");
        Assert.DoesNotContain("wrong-pass-7781", exception!.ToString());
    }

    [StorageFact]
    [Trait("Backend", "Ftps")]
    public async Task The_server_is_tested_before_its_first_use_and_the_test_leaves_nothing_behind()
    {
        var basePath = $"tests/probe/{Guid.NewGuid():N}";
        await using var files = new FtpsBackupFileSystem(FtpsTestServer.Options(basePath));

        await files.CheckHostAsync();
        await files.WriteAsync("a.txt", new MemoryStream([1, 2, 3]));

        Check.Sequence(["a.txt:False:3", "probe:True:0"], (await files.ListAsync("")).Select(e => $"{e.Name}:{e.IsFolder}:{e.Size}").Order(StringComparer.Ordinal), "The folder of the repository after the test of the server and one write.");
        Check.Sequence([], (await files.ListAsync("probe")).Select(e => e.Name), "BK-57: the probe file is deleted.");
        var age = (await files.ListAsync("")).Single(e => e.Name == "a.txt").LastModified;
        Assert.True(age is { } modified && (DateTimeOffset.UtcNow - modified).Duration() < TimeSpan.FromMinutes(5), $"BK-28: the server tells when a file was written, in UTC: {age:O} (now {DateTimeOffset.UtcNow:O}).");
    }

    [StorageFact]
    [Trait("Backend", "Ftps")]
    public async Task Two_repositories_with_different_base_paths_do_not_see_each_other()
    {
        var id = Guid.NewGuid().ToString("N");
        await using var first = new FtpsBackupFileSystem(FtpsTestServer.Options($"tests/isolation/{id}/customer-a"));
        await using var second = new FtpsBackupFileSystem(FtpsTestServer.Options($"tests/isolation/{id}/customer-b"));
        await new FileSystemBackupRepository(first).WriteAsync("segments/aa/x", new MemoryStream([1]));

        Check.Sequence([], await new FileSystemBackupRepository(second).ListAsync("").Select(o => o.Name).ToListAsync(), "BK-20: the base path separates the repositories of two sources on one server.");
        await Check.ThrowsAsync<ArgumentException>(() => second.OpenReadAsync("../customer-a/segments/aa/x"), "A path that leaves the base path.");
    }
}
