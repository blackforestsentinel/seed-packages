using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using FluentFTP;
using FluentFTP.Exceptions;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage;

/// <summary>Where and how backups go to a file server over explicit FTPS.</summary>
public sealed class FtpsBackupOptions
{
    /// <summary>Host name as in the certificate of the server, optionally with <c>:port</c> (default 21). At All-Inkl: <c>&lt;login&gt;.kasserver.com</c>.</summary>
    public string Host { get; set; } = "";

    /// <summary>The login.</summary>
    public string User { get; set; } = "";

    /// <summary>The password. From a secret; it is never logged or put into a message.</summary>
    public string Password { get; set; } = "";

    /// <summary>Folder of the repository, relative to the folder of the login, e.g. <c>backups/customer</c>. One repository per source (BK-20).</summary>
    public string BasePath { get; set; } = "";

    /// <summary>For connecting, for every answer of the server, and for every block of a transfer.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// TLS versions to offer. The default is TLS 1.2 alone: under TLS 1.3, FTP servers and clients disagree about the end
    /// of a data connection and about resuming the session of the control connection, and uploads then hang until the
    /// timeout (seen with the test server of this library; other FTPS clients fall back to TLS 1.2 for the same kind of
    /// reason). <see cref="SslProtocols.None"/> leaves the choice to the operating system.
    /// </summary>
    public SslProtocols TlsVersions { get; set; } = SslProtocols.Tls12;

    /// <summary>
    /// For a test server on this machine only: accepts a certificate that cannot be verified. Refused for every host
    /// that is not a loopback address.
    /// </summary>
    public bool AllowUntrustedLoopbackCertificate { get; set; }

    /// <summary>Last changes to the client before it connects, e.g. another TLS implementation for servers that need one.</summary>
    public Action<AsyncFtpClient>? ConfigureClient { get; set; }

    /// <summary>Without the password.</summary>
    public override string ToString() => $"ftps://{User}@{Host}/{BasePath.Trim('/')}";
}

/// <summary>
/// <see cref="IBackupFileSystem"/> on a file server over explicit FTPS (AUTH TLS). Use it with
/// <see cref="FileSystemBackupRepository"/>, or register both with <see cref="FtpsBackupExtensions.AddFtpsBackupRepository"/>.
/// <para>
/// The control connection is protected before the password is sent, the certificate and its host name are verified,
/// and data connections are protected too. There is no fallback to plain FTP: a server or certificate that does not
/// fit fails the call. One connection is used for everything, one command at a time: every login costs time, and
/// hosts refuse logins that pile up. A connection that drops is replaced with the next call; repeating calls is the
/// library's part (BK-42).
/// </para>
/// <para>
/// Nothing is assumed to be atomic (BK-54). A file is uploaded under its own name and its size then asked from the
/// server; a size that does not fit fails the write, and the library removes what is there and writes again (BK-17).
/// Before its first use in a process the server is tested: a probe file is uploaded, listed, read back and deleted,
/// so that a host that does not behave as backups need fails at once and with the step that failed.
/// </para>
/// </summary>
public sealed class FtpsBackupFileSystem : IBackupFileSystem, IAsyncDisposable
{
    private const string ProbeFolder = "probe";
    private const int SpillAt = 4 * 1024 * 1024;
    private static readonly string[] Loopback = ["127.0.0.1", "localhost", "::1", "[::1]"];

    private readonly FtpsBackupOptions options;
    private readonly string host;
    private readonly int port;
    private readonly SemaphoreSlim gate = new(1);
    private readonly HashSet<string> knownFolders = new(StringComparer.Ordinal);
    private AsyncFtpClient? client;
    private string root = "";
    private bool tested;

    /// <summary>Creates the file system; nothing connects before the first call.</summary>
    /// <exception cref="ArgumentException">host, login or password are missing, or a certificate would not be verified for a host that is not this machine</exception>
    public FtpsBackupFileSystem(FtpsBackupOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Host) || string.IsNullOrWhiteSpace(options.User) || string.IsNullOrEmpty(options.Password))
            throw new ArgumentException("Host, User and Password of the FTPS server must be set.", nameof(options));
        if (options.BasePath.Split('/', '\\').Any(part => part is "." or ".."))
            throw new ArgumentException($"The base path '{options.BasePath}' must not contain '.' or '..'.", nameof(options));

        var parts = options.Host.Split(':');
        (host, port) = parts.Length == 2 && int.TryParse(parts[1], out var given) ? (parts[0], given) : (options.Host, 21);
        if (options.AllowUntrustedLoopbackCertificate && !Loopback.Contains(host, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Certificates are verified for every host but a test server on this machine.", nameof(options));
        this.options = options;
    }

    /// <summary>
    /// The test of the server that precedes the first use: uploads a probe file as backups are uploaded, lists it, reads
    /// it back and deletes it, and checks every step. It only touches files of its own in the folder <c>probe</c>.
    /// </summary>
    /// <exception cref="BackupRepositoryException">names the first step that did not behave</exception>
    public Task CheckHostAsync(CancellationToken cancellationToken = default) => RunAsync(
        ftp =>
        {
            tested = false;
            return TestAsync(ftp, cancellationToken);
        },
        cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<BackupFileEntry>> ListAsync(string folder, CancellationToken cancellationToken = default) => RunAsync<IReadOnlyList<BackupFileEntry>>(
        async ftp =>
        {
            FtpListItem[] items;
            try
            {
                items = await ftp.GetListing(PathOf(folder), FtpListOption.Auto, cancellationToken);
            }
            catch (FtpCommandException exception) when (exception.ResponseType == FtpResponseType.PermanentNegativeCompletion)
            {
                // Servers disagree on the answer to a listing of a folder that does not exist (550, 501); CWD tells.
                if (await ftp.DirectoryExists(PathOf(folder), cancellationToken))
                    throw;
                return [];
            }

            return [.. items.Where(i => i.Type is FtpObjectType.File or FtpObjectType.Directory && i.Name is not ("." or "..")).Select(i => new BackupFileEntry(
                i.Name, i.Type == FtpObjectType.Directory, i.Type == FtpObjectType.File ? Math.Max(0, i.Size) : 0,
                i.Modified == DateTime.MinValue ? null : new DateTimeOffset(DateTime.SpecifyKind(i.Modified, DateTimeKind.Utc))))];
        },
        cancellationToken);

    /// <inheritdoc />
    public Task<Stream?> OpenReadAsync(string path, CancellationToken cancellationToken = default) => RunAsync(
        ftp => DownloadAsync(ftp, PathOf(path), cancellationToken),
        cancellationToken);

    /// <inheritdoc />
    public Task WriteAsync(string path, Stream content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var start = content.CanSeek ? content.Position : -1;
        return RunAsync(
            async ftp =>
            {
                // A repeated attempt after a dropped connection sends everything again.
                if (start >= 0)
                    content.Position = start;
                await UploadAsync(ftp, PathOf(path), content, cancellationToken);
                return true;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task CreateFolderAsync(string folder, CancellationToken cancellationToken = default) => RunAsync(
        async ftp =>
        {
            var path = PathOf(folder);
            if (knownFolders.Contains(path))
                return true;
            await ftp.CreateDirectory(path, true, cancellationToken);
            knownFolders.Add(path);
            return true;
        },
        cancellationToken);

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default) => RunAsync(
        async ftp =>
        {
            try
            {
                await ftp.DeleteFile(PathOf(path), cancellationToken);
                return true;
            }
            catch (FtpCommandException exception) when (IsMissing(exception))
            {
                return false;
            }
        },
        cancellationToken);

    /// <summary>Says goodbye to the server and closes the connection.</summary>
    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (client is { IsConnected: true })
            {
                try
                {
                    await client.Disconnect();
                }
                catch (Exception exception) when (exception is IOException or FtpException or TimeoutException or System.Net.Sockets.SocketException)
                {
                    // Closing anyway.
                }
            }

            await DropAsync();
        }
        finally
        {
            gate.Release();
        }
    }

    private static bool IsMissing(FtpCommandException exception) => exception.CompletionCode == "550";

    /// <summary>The absolute path on the server; paths never depend on the current folder.</summary>
    private string PathOf(string relative)
    {
        var parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(part => part is "." or ".." || part.AsSpan().ContainsAny('\r', '\n', '\\')))
            throw new ArgumentException($"'{relative}' is not a path below the folder of the repository.", nameof(relative));
        return parts.Length == 0 ? root : $"{root.TrimEnd('/')}/{string.Join('/', parts)}";
    }

    /// <summary>
    /// One command at a time on the one connection. An answer of the server that refuses a command (5xx) passes to the
    /// caller as it is; after anything else the connection is dropped, so that the next call starts with a new one.
    /// </summary>
    private async Task<T> RunAsync<T>(Func<AsyncFtpClient, Task<T>> work, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var ftp = client ??= await ConnectAsync(cancellationToken);
            if (!tested)
            {
                await TestAsync(ftp, cancellationToken);
            }

            return await work(ftp);
        }
        catch (Exception exception) when (exception is not FtpCommandException { ResponseType: FtpResponseType.PermanentNegativeCompletion } and not ArgumentException and not BackupRepositoryException)
        {
            await DropAsync();
            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    private Task RunAsync(Func<AsyncFtpClient, Task> work, CancellationToken cancellationToken) => RunAsync(
        async ftp =>
        {
            await work(ftp);
            return true;
        },
        cancellationToken);

    private async Task<AsyncFtpClient> ConnectAsync(CancellationToken cancellationToken)
    {
        var milliseconds = (int)Math.Clamp(options.Timeout.TotalMilliseconds, 1000, int.MaxValue);
        var ftp = new AsyncFtpClient(host, new NetworkCredential(options.User, options.Password), port);

        // Explicit, not Auto: Auto would go on in plain text when the server refuses AUTH TLS.
        ftp.Config.EncryptionMode = FtpEncryptionMode.Explicit;
        ftp.Config.DataConnectionEncryption = true;
        ftp.Config.ValidateAnyCertificate = false;
        ftp.Config.SslProtocols = options.TlsVersions;
        ftp.Config.DataConnectionType = FtpDataConnectionType.AutoPassive;
        ftp.Config.ConnectTimeout = milliseconds;
        ftp.Config.ReadTimeout = milliseconds;
        ftp.Config.DataConnectionConnectTimeout = milliseconds;
        ftp.Config.DataConnectionReadTimeout = milliseconds;
        ftp.Config.RetryAttempts = 1;
        ftp.Config.TimeConversion = FtpDate.UTC;
        ftp.Config.LogPassword = false;
        ftp.Config.LogUserName = false;
        ftp.ValidateCertificate += (_, e) => e.Accept = e.PolicyErrors == SslPolicyErrors.None || options.AllowUntrustedLoopbackCertificate;
        options.ConfigureClient?.Invoke(ftp);
        try
        {
            await ftp.Connect(cancellationToken);
            if (!ftp.IsEncrypted)
                throw new BackupRepositoryException($"The connection to {host} is not encrypted. Backups go over explicit FTPS only.");
            var loginFolder = await ftp.GetWorkingDirectory(cancellationToken);
            root = $"{loginFolder.TrimEnd('/')}/{string.Join('/', options.BasePath.Split('/', '\\', StringSplitOptions.RemoveEmptyEntries))}".TrimEnd('/');
            if (root.Length == 0)
                root = "/";
        }
        catch
        {
            await ftp.DisposeAsync();
            throw;
        }

        knownFolders.Clear();
        return ftp;
    }

    private async Task DropAsync()
    {
        if (client is not null)
        {
            try
            {
                await client.DisposeAsync();
            }
            catch (Exception exception) when (exception is IOException or FtpException or System.Net.Sockets.SocketException or ObjectDisposedException)
            {
                // The connection is being discarded anyway.
            }
        }

        client = null;
    }

    private async Task TestAsync(AsyncFtpClient ftp, CancellationToken cancellationToken)
    {
        var name = $"{Guid.NewGuid():N}.probe";
        var folder = PathOf(ProbeFolder);
        var path = $"{folder}/{name}";
        var content = Guid.NewGuid().ToByteArray();
        var step = "creating the folder";
        try
        {
            await ftp.CreateDirectory(folder, true, cancellationToken);
            step = "uploading a file and asking its size (STOR, SIZE)";
            await UploadAsync(ftp, path, new MemoryStream(content), cancellationToken);
            step = "listing the folder";
            var listed = (await ftp.GetListing(folder, FtpListOption.Auto, cancellationToken)).FirstOrDefault(i => i.Name == name);
            if (listed is null || listed.Size != content.Length)
                throw new BackupRepositoryException(Failed($"the listing {(listed is null ? "does not show the file that was uploaded" : $"gives {listed.Size} bytes for a file of {content.Length}")}"));
            step = "reading the file back (RETR)";
            await using (var read = await DownloadAsync(ftp, path, cancellationToken) ?? throw new BackupRepositoryException(Failed("the file that was uploaded cannot be read")))
            {
                using var buffer = new MemoryStream();
                await read.CopyToAsync(buffer, cancellationToken);
                if (!buffer.ToArray().AsSpan().SequenceEqual(content))
                    throw new BackupRepositoryException(Failed("the file came back with another content"));
            }

            step = "deleting the file (DELE)";
            await ftp.DeleteFile(path, cancellationToken);
            step = "listing the folder after the delete";
            if ((await ftp.GetListing(folder, FtpListOption.Auto, cancellationToken)).Any(i => i.Name == name))
                throw new BackupRepositoryException(Failed("the file is still listed after it was deleted"));
        }
        catch (FtpException exception)
        {
            throw new BackupRepositoryException(Failed($"{step}: {exception.Message}{(exception.InnerException is { } inner ? $" ({inner.Message})" : "")}"), exception);
        }

        tested = true;

        string Failed(string what) =>
            $"The FTPS server {host} does not behave as backups need it: {what}. Nothing was backed up. If data connections fail, the server may want the TLS session of the control connection resumed: check TlsVersions, or use another TLS implementation with ConfigureClient.";
    }

    /// <summary>STOR, then SIZE: without atomic writes the size is what tells a whole file from a part (BK-17).</summary>
    private static async Task UploadAsync(AsyncFtpClient ftp, string path, Stream content, CancellationToken cancellationToken)
    {
        var counted = new CountingStream(content);
        var status = await ftp.UploadStream(counted, path, FtpRemoteExists.Overwrite, false, null, cancellationToken);
        if (status == FtpStatus.Failed)
            throw new IOException($"The upload of {path} failed.");
        var stored = await ftp.GetFileSize(path, -1, cancellationToken);
        if (stored != counted.Count)
            throw new IOException($"The server reports {stored} bytes for {path}, {counted.Count} were uploaded.");
    }

    /// <summary>The whole file, in memory or, when large, in a temporary file: the one connection is free again when the caller reads.</summary>
    private static async Task<Stream?> DownloadAsync(AsyncFtpClient ftp, string path, CancellationToken cancellationToken)
    {
        var target = new SpillStream();
        try
        {
            if (!await ftp.DownloadStream(target, path, 0, null, cancellationToken))
            {
                await target.DisposeAsync();
                return await ftp.FileExists(path, cancellationToken) ? throw new IOException($"The download of {path} failed.") : null;
            }
        }
        catch (Exception exception)
        {
            await target.DisposeAsync();
            if (exception is FtpMissingObjectException || (exception is FtpCommandException command && IsMissing(command))
                || (exception.InnerException is FtpCommandException inner && IsMissing(inner)))
                return null;
            throw;
        }

        return target.ToReadable();
    }

    private sealed class CountingStream(Stream inner) : Stream
    {
        public long Count { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => Count;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            Count += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            Count += read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Takes a download: in memory up to 4 MiB, beyond that in a temporary file that goes away when closed.</summary>
    private sealed class SpillStream : Stream
    {
        private Stream store = new MemoryStream();

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => store.Length;

        public override long Position
        {
            get => store.Position;
            set => throw new NotSupportedException();
        }

        public Stream ToReadable()
        {
            store.Position = 0;
            return store;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (store is MemoryStream memory && memory.Length + count > SpillAt)
            {
                var file = new FileStream(
                    Path.Combine(Path.GetTempPath(), $"sentinel-ftps-{Guid.NewGuid():N}.tmp"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920,
                    FileOptions.DeleteOnClose | FileOptions.Asynchronous);
                memory.WriteTo(file);
                memory.Dispose();
                store = file;
            }

            store.Write(buffer, offset, count);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.ToArray(), 0, buffer.Length);
            return ValueTask.CompletedTask;
        }

        public override void Flush() => store.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                store.Dispose();
            base.Dispose(disposing);
        }
    }
}

/// <summary>Registration of backups on an FTPS server.</summary>
public static class FtpsBackupExtensions
{
    /// <summary>
    /// Registers a repository on a file server over explicit FTPS. Read host, login and password from secrets, e.g. the
    /// settings FTP_HOST, FTP_USER and FTP_PASS, and give every source a base path of its own.
    /// </summary>
    public static IServiceCollection AddFtpsBackupRepository(this IServiceCollection services, Action<FtpsBackupOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        return services.AddFileSystemBackupRepository(_ =>
        {
            var options = new FtpsBackupOptions();
            configure(options);
            return new FtpsBackupFileSystem(options);
        });
    }
}
