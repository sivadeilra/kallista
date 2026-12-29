using System.Reflection;
using System.Runtime.Loader;
using Kallista.Canvas;
using Kallista.Gpu;

internal sealed class LoadedExhibit : IDisposable
{
    public required ExhibitEntry Entry { get; init; }
    public IGpuSketch? GpuSketch { get; init; }
    public ISketch? CpuSketch { get; init; }
    public AssemblyLoadContext? LoadContext { get; init; }

    public string Title => GpuSketch?.Title ?? CpuSketch?.Title ?? $"Kallista · {Entry.Title}";
    public IConfigurableSketch? Configurable => (GpuSketch as IConfigurableSketch) ?? (CpuSketch as IConfigurableSketch);

    public void Dispose(bool sketchAlreadyDisposed)
    {
        if (!sketchAlreadyDisposed)
        {
            try { GpuSketch?.Dispose(); } catch { }
            try { (CpuSketch as IDisposable)?.Dispose(); } catch { }
        }
        try { LoadContext?.Unload(); } catch { }
    }

    public void Dispose() => Dispose(sketchAlreadyDisposed: false);
}

/// <summary>
/// Dynamically loads standalone exhibit executables (<c>&lt;Name&gt;.dll</c>) into an isolated,
/// collectible <see cref="AssemblyLoadContext"/> while sharing <c>Kallista.Gpu</c>,
/// <c>Kallista.Canvas</c>, <c>Silk.NET</c>, <c>SkiaSharp</c>, and <c>NAudio</c> with the host.
/// </summary>
internal static class ExhibitLoader
{
    private sealed class ExhibitLoadContext : AssemblyLoadContext
    {
        private readonly string _exhibitBinDir;

        public ExhibitLoadContext(string name, string dllPath)
            : base($"Exhibit_{name}", isCollectible: true)
        {
            _exhibitBinDir = Path.GetDirectoryName(dllPath)!;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string? simple = assemblyName.Name;
            if (simple is null) return null;

            // Share host contracts and native/audio/graphics libraries with Default ALC
            foreach (var loaded in Default.Assemblies)
            {
                if (string.Equals(loaded.GetName().Name, simple, StringComparison.OrdinalIgnoreCase))
                    return loaded;
            }

            if (simple.StartsWith("Kallista.", StringComparison.OrdinalIgnoreCase) ||
                simple.StartsWith("Silk.NET", StringComparison.OrdinalIgnoreCase) ||
                simple.StartsWith("SkiaSharp", StringComparison.OrdinalIgnoreCase) ||
                simple.StartsWith("NAudio", StringComparison.OrdinalIgnoreCase) ||
                simple.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                simple.Equals("netstandard", StringComparison.OrdinalIgnoreCase))
            {
                try { return Default.LoadFromAssemblyName(assemblyName); }
                catch { /* fall through to exhibit bin folder */ }
            }

            string candidate = Path.Combine(_exhibitBinDir, simple + ".dll");
            if (File.Exists(candidate))
            {
                using var fs = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return LoadFromStream(fs);
            }

            return null;
        }
    }

    public static LoadedExhibit Load(ExhibitEntry entry)
    {
        string? dllPath = ResolveExhibitDll(entry);
        if (dllPath is null || !File.Exists(dllPath))
            throw new FileNotFoundException($"Could not locate compiled assembly for exhibit '{entry.Id}'. Build the solution first.");

        var alc = new ExhibitLoadContext(entry.Id, dllPath);
        Assembly asm;
        using (var fs = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            asm = alc.LoadFromStream(fs);
        }

        Type? gpuType = null;
        Type? cpuType = null;
        foreach (var t in asm.GetTypes())
        {
            if (t.IsAbstract || t.IsInterface) continue;
            if (typeof(IGpuSketch).IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) is not null)
            {
                gpuType = t;
                break;
            }
            if (typeof(ISketch).IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) is not null)
            {
                cpuType = t;
            }
        }

        if (gpuType is not null)
        {
            var gpuSketch = (IGpuSketch)Activator.CreateInstance(gpuType)!;
            return new LoadedExhibit { Entry = entry, GpuSketch = gpuSketch, LoadContext = alc };
        }

        if (cpuType is not null)
        {
            var cpuSketch = (ISketch)Activator.CreateInstance(cpuType)!;
            return new LoadedExhibit { Entry = entry, CpuSketch = cpuSketch, LoadContext = alc };
        }

        alc.Unload();
        throw new InvalidOperationException($"No parameterless IGpuSketch or ISketch found in '{dllPath}'.");
    }

    public static string? ResolveExhibitDll(ExhibitEntry entry)
    {
        string binRoot = Path.Combine(entry.DirectoryPath, "bin");
        if (!Directory.Exists(binRoot)) return null;

        // Prefer matching build configuration if available, otherwise newest built .dll
        string dllName = $"{entry.Id}.dll";
        var candidates = Directory.GetFiles(binRoot, dllName, SearchOption.AllDirectories);
        if (candidates.Length == 0) return null;

        return candidates
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .First();
    }
}
