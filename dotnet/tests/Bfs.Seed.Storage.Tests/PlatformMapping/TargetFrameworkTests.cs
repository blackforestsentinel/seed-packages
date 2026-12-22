using System.Reflection;
using System.Runtime.Versioning;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC P-1: the package targets net10.0, and this suite runs on it.</summary>
[Trait("Area", "Platform")]
public sealed class TargetFrameworkTests
{
    [Fact]
    [Trait("Rule", "P-1")]
    public void The_library_under_test_is_built_for_the_runtime_it_runs_on()
    {
        var library = typeof(IStorageBackend).Assembly.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName;
        var suite = typeof(TargetFrameworkTests).Assembly.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName;

        Check.Equal(suite, library, "The test project references the library build of its own target framework.");
        Check.Equal($".NETCoreApp,Version=v{Environment.Version.Major}.0", library, "The suite runs on the runtime of its target framework, not rolled forward.");
        Assert.Equal(".NETCoreApp,Version=v10.0", library);
    }

    [Fact]
    [Trait("Rule", "P-1")]
    public void The_library_references_no_assembly_newer_than_its_target_framework()
    {
        var major = Environment.Version.Major;

        var newer = typeof(IStorageBackend).Assembly.GetReferencedAssemblies()
            .Where(a => a.Name!.StartsWith("System", StringComparison.Ordinal) || a.Name.StartsWith("Microsoft.", StringComparison.Ordinal))
            .Where(a => a.Version!.Major > major)
            .Select(a => a.FullName);

        Check.Sequence([], newer, $"Framework assemblies of a version above {major}.");
    }
}
