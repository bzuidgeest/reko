using Reko.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Reko.Signatures;

/// <summary>A unique candidate library, together with the search root that supplied it.</summary>
public sealed record SignatureSource(string Path, string? Directory, bool Global, bool Enabled, string? Problem);

/// <summary>Common search policy for command-line projects and interactive hosts.</summary>
public static class SignatureSearch
{
    /// <summary>Explicit files take precedence over local folders, followed by the global root.</summary>
    public static IEnumerable<SignatureSource> Find(Project project, string? globalDirectory = null)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        var disabled = project.Signatures.Disabled.ToHashSet(comparer);
        var files = project.MetadataFiles.Select(m => m.Location?.FilesystemPath).OfType<string>()
            .Concat(project.Signatures.Files);
        foreach (var path in files.Where(FlirtLibrary.IsSignature).Select(Path.GetFullPath))
            if (seen.Add(path))
                yield return new(path, null, false, !disabled.Contains(path), null);

        var roots = new List<(string? Path, bool Global, bool Recursive)> { (project.SignatureDirectory, false, false) };
        roots.AddRange(project.Signatures.Directories.Select(dir => ((string?)dir, false, true)));
        roots.Add((globalDirectory, true, true));
        foreach (var (root, global, recursive) in roots)
        {
            if (root is null || !Directory.Exists(root)) continue;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = recursive, IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System
            };
            string[] paths;
            try
            {
                paths = Directory.EnumerateFiles(root, "*", options).Where(FlirtLibrary.IsSignature)
                    .Order(comparer).ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (string path in paths)
            {
                if (!seen.Add(path)) continue;
                var folders = Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar).SkipLast(1);
                bool supported = project.Programs.Any(p => folders.All(f => Supports(f, p)));
                yield return new(path, root, global, !disabled.Contains(path),
                    supported ? null : "Different architecture or platform");
            }
        }
    }

    private static bool Supports(string folder, Program program)
    {
        var arch = program.Architecture.Name;
        var platform = program.Platform.Name;
        return folder.ToLowerInvariant() switch
        {
            "dos" or "ms-dos" => platform == "ms-dos",
            "windows" => platform.StartsWith("win", StringComparison.OrdinalIgnoreCase),
            "linux" => platform.StartsWith("linux", StringComparison.OrdinalIgnoreCase) || platform == "elf-neutral",
            "x86" => arch.StartsWith("x86") && !arch.EndsWith("-64"),
            "x64" or "x86-64" => arch == "x86-protected-64",
            var f when f.StartsWith("arch=") => f[5..].Equals(arch, StringComparison.OrdinalIgnoreCase),
            var f when f.StartsWith("platform=") => f[9..].Equals(platform, StringComparison.OrdinalIgnoreCase),
            _ => true
        };
    }
}
