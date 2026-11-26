using System.Reflection;
using System.Runtime.Loader;
using System.Runtime.InteropServices;
using Reko.Core.Services;

namespace Reko.Modern.Host;

public sealed class EngineRuntime : IPluginLoaderService, IDisposable
{
    private readonly AssemblyDependencyResolver resolver;
    public string DirectoryPath { get; }

    public EngineRuntime(string directory)
    {
        DirectoryPath = Path.GetFullPath(directory);
        foreach (var file in new[] { "reko.config", "reko.dll", "reko.deps.json" })
        {
            if (!File.Exists(Path.Combine(DirectoryPath, file)))
                throw new FileNotFoundException($"The engine directory must contain {file}. Build the existing command-line driver first.");
        }
        resolver = new AssemblyDependencyResolver(Path.Combine(DirectoryPath, "reko.dll"));
        AssemblyLoadContext.Default.Resolving += Resolve;
        AssemblyLoadContext.Default.ResolvingUnmanagedDll += ResolveNative;
    }

    public Type GetType(string fullyQualifiedName) =>
        Type.GetType(fullyQualifiedName, ResolveAssembly, null, throwOnError: true)
            ?? throw new TypeLoadException($"Cannot load plugin type {fullyQualifiedName}.");

    private Assembly ResolveAssembly(AssemblyName name)
    {
        var existing = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(
            assembly => AssemblyName.ReferenceMatchesDefinition(assembly.GetName(), name));
        if (existing is not null)
            return existing;
        var path = ResolvePath(name)
            ?? throw new FileNotFoundException($"Plugin assembly {name.Name} is absent from the engine runtime.");
        return AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
    }

    private string? ResolvePath(AssemblyName name)
    {
        var resolved = resolver.ResolveAssemblyToPath(name);
        if (resolved is not null)
            return resolved;
        var local = Path.Combine(DirectoryPath, $"{name.Name}.dll");
        return File.Exists(local) ? local : null;
    }

    private Assembly? Resolve(AssemblyLoadContext context, AssemblyName name)
    {
        var path = ResolvePath(name);
        return path is null ? null : context.LoadFromAssemblyPath(path);
    }

    private nint ResolveNative(Assembly assembly, string name)
    {
        var path = resolver.ResolveUnmanagedDllToPath(name);
        if (path is null)
        {
            var candidates = OperatingSystem.IsWindows() ? new[] { name, name + ".dll" }
                : OperatingSystem.IsMacOS() ? [name, "lib" + name + ".dylib"]
                : [name, "lib" + name + ".so"];
            path = candidates.Select(candidate => Path.Combine(DirectoryPath, candidate)).FirstOrDefault(File.Exists);
        }
        return path is null ? 0 : NativeLibrary.Load(path);
    }

    public void Dispose()
    {
        AssemblyLoadContext.Default.Resolving -= Resolve;
        AssemblyLoadContext.Default.ResolvingUnmanagedDll -= ResolveNative;
    }
}
