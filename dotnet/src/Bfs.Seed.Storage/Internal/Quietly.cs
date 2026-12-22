namespace Bfs.Seed.Storage.Internal;

/// <summary>For work after a write that must not change its outcome: cleaning up and finding out what happened.</summary>
internal static class Quietly
{
    public static async Task RunAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception)
        {
            // Claims time out and CleanupAsync catches up with files; the caller has the result of the write.
        }
    }

    public static async Task<T?> GetAsync<T>(Func<Task<T?>> action) where T : class
    {
        try
        {
            return await action();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
