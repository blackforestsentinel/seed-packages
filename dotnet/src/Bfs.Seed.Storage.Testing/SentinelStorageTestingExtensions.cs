using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

namespace Bfs.Seed.Storage.Testing;

/// <summary>Registration of the in-memory account for tests.</summary>
public static class SentinelStorageTestingExtensions
{
    /// <summary>
    /// Puts the library on an in-memory account: registers <paramref name="storage"/> (a new one if null), one
    /// <see cref="InMemoryConnection"/> to it, its <see cref="IStorageBackend"/>, <see cref="IFileBackend"/> and
    /// <see cref="IQueueBackend"/>, its <see cref="IBackupSource"/> for backups, and its clock as <see cref="TimeProvider"/> and
    /// <see cref="FakeTimeProvider"/>.
    /// Registrations of these services made before are replaced, so the call may come before or after
    /// <c>AddSentinelStorage</c>; it needs no AddSeedStorage and no Azurite. The service provider does not dispose a
    /// storage that was passed in.
    /// </summary>
    /// <returns>The services, for chaining.</returns>
    public static IServiceCollection AddSentinelStorageInMemory(this IServiceCollection services, InMemoryStorage? storage = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (storage is null)
            services.Replace(ServiceDescriptor.Singleton(_ => new InMemoryStorage()));
        else
            services.Replace(ServiceDescriptor.Singleton(storage));

        services.Replace(ServiceDescriptor.Singleton(provider => provider.GetRequiredService<InMemoryStorage>().Connect()));
        services.Replace(ServiceDescriptor.Singleton(provider => provider.GetRequiredService<InMemoryConnection>().Tables));
        services.Replace(ServiceDescriptor.Singleton(provider => provider.GetRequiredService<InMemoryConnection>().Files));
        services.Replace(ServiceDescriptor.Singleton(provider => provider.GetRequiredService<InMemoryConnection>().Queues));
        services.Replace(ServiceDescriptor.Singleton(provider => provider.GetRequiredService<InMemoryStorage>().Clock));
        services.Replace(ServiceDescriptor.Singleton<TimeProvider>(provider => provider.GetRequiredService<InMemoryStorage>().Clock));

        // For AddBackups(), which must be called after this (BACKUP-DESIGN BK-65).
        services.Replace(ServiceDescriptor.Singleton<IBackupSource>(provider =>
            new InMemoryBackupSource(provider.GetRequiredService<InMemoryStorage>(), provider.GetService<IStorageManifest>())));
        return services;
    }

    /// <summary>A host that delivers the messages of <paramref name="storage"/> to the <see cref="IJobDispatcher"/> of the provider.</summary>
    public static InMemoryJobHost CreateJobHost(this IServiceProvider services, InMemoryStorage? storage = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        return new InMemoryJobHost(storage ?? services.GetRequiredService<InMemoryStorage>(), services.GetRequiredService<IJobDispatcher>());
    }
}
