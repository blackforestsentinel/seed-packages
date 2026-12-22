using Azure.Core;
using Azure.Storage.Blobs;
using Bfs.Seed.Storage;
using Bfs.Seed.Storage.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Bfs.Seed.Storage;

/// <summary>Registration of backups.</summary>
public static class BackupExtensions
{
    /// <summary>
    /// Registers <see cref="IBackups"/>. Call it last: after AddSentinelStorage() and after the backends are registered, also
    /// those of AddSentinelStorageInMemory() of the Testing package. It puts the write stop of <see cref="BackupOptions.Quiesce"/>
    /// in front of <see cref="IStorageBackend"/> and <see cref="IFileBackend"/>; if either is registered again afterwards,
    /// <see cref="IBackups"/> cannot be resolved (<see cref="InvalidOperationException"/>, BK-65).
    /// An <see cref="IBackupRepository"/> must be registered too, e.g. with <see cref="AddLocalBackupRepository"/>;
    /// <see cref="IBackupSource"/> is only registered when missing.
    /// </summary>
    /// <exception cref="InvalidOperationException">AddSentinelStorage() was not called before</exception>
    public static IServiceCollection AddBackups(this IServiceCollection services, Action<BackupOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        services.AddOptions<BackupOptions>().Configure(configure);
        if (services.Any(s => s.ServiceType == typeof(InnerPorts)))
            return services;

        var backend = Take<IStorageBackend>(services);
        var files = Take<IFileBackend>(services);
        services.AddSingleton(provider => new InnerPorts(Create<IStorageBackend>(provider, backend), Create<IFileBackend>(provider, files)));
        services.AddSingleton<BackupGate>();
        services.AddSingleton<IStorageBackend>(provider => new GatedStorageBackend(provider.GetRequiredService<InnerPorts>().Backend, provider.GetRequiredService<BackupGate>()));
        services.AddSingleton<IFileBackend>(provider => new GatedFileBackend(provider.GetRequiredService<InnerPorts>().Files, provider.GetRequiredService<BackupGate>()));
        services.TryAddSingleton<IBackupSource>(provider => new AzureBackupSource(provider.GetRequiredService<SeedStorageClients>()));
        services.TryAddSingleton<IBackups>(BackupService.Create);
        return services;
    }

    /// <summary>Registers the repository backups go to.</summary>
    public static IServiceCollection AddBackupRepository(this IServiceCollection services, Func<IServiceProvider, IBackupRepository> create)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(create);
        return services.AddSingleton(create);
    }

    /// <summary>A repository in a folder of this machine or a mounted share: for drills, tests and development.</summary>
    public static IServiceCollection AddLocalBackupRepository(this IServiceCollection services, string folder) =>
        services.AddBackupRepository(_ => new FileSystemBackupRepository(new LocalBackupFileSystem(folder)));

    /// <summary>A repository on a file server, through an <see cref="IBackupFileSystem"/> for its protocol (SFTP, FTPS).</summary>
    public static IServiceCollection AddFileSystemBackupRepository(this IServiceCollection services, Func<IServiceProvider, IBackupFileSystem> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        return services.AddBackupRepository(provider => new FileSystemBackupRepository(create(provider)));
    }

    /// <summary>A repository in a blob container of another storage account.</summary>
    /// <param name="services">The services.</param>
    /// <param name="container">The URI of the container.</param>
    /// <param name="credential">Null: the identity of the app, as AddSeedStorage() uses it.</param>
    /// <param name="prefix">Folder within the container.</param>
    public static IServiceCollection AddAzureBlobBackupRepository(this IServiceCollection services, Uri container, TokenCredential? credential = null, string prefix = "")
    {
        ArgumentNullException.ThrowIfNull(container);
        return services.AddBackupRepository(provider => new AzureBlobBackupRepository(
            new BlobContainerClient(container, credential ?? SeedStorageClientFactory.CreateCredential(provider.GetRequiredService<IOptions<SeedStorageOptions>>().Value)), prefix));
    }

    private static ServiceDescriptor Take<TService>(IServiceCollection services)
    {
        var descriptor = services.LastOrDefault(s => s.ServiceType == typeof(TService) && !s.IsKeyedService)
            ?? throw new InvalidOperationException($"No {typeof(TService).Name} is registered. Call AddSentinelStorage() before AddBackups().");
        services.RemoveAll<TService>();
        return descriptor;
    }

    private static TService Create<TService>(IServiceProvider provider, ServiceDescriptor descriptor) where TService : class =>
        (TService)(descriptor.ImplementationInstance
            ?? descriptor.ImplementationFactory?.Invoke(provider)
            ?? ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!));
}
