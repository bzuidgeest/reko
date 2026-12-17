using System.Text;
using System.Xml;
using Reko.Core;
using Reko.Core.Loading;
using Reko.Core.Serialization;
using Reko.Core.Services;
using Reko.Modern.Protocol;

namespace Reko.Modern.Host;

public sealed partial class SessionManager
{
    // A project folder can contain user files. Capture only products opened by
    // DecompiledFileService, never arbitrary C or assembly files in that folder.
    private sealed class ProductFiles : FileSystemService, IFileSystemService
    {
        public HashSet<string> Directories { get; } = new(PathComparer);
        public HashSet<string> Written { get; } = new(PathComparer);

        private void CheckDirectory(string directory)
        {
            if (!Directories.Contains(directory) || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Invalid project output directory: {directory}");
        }

        void IFileSystemService.CreateDirectory(string path) => CheckDirectory(Path.GetFullPath(path));

        Stream IFileSystemService.CreateFileStream(string filename, FileMode mode, FileAccess access)
        {
            var path = Path.GetFullPath(filename);
            CheckDirectory(Path.GetDirectoryName(path)!);
            if (new FileInfo(path).LinkTarget is not null)
                throw new IOException($"Cannot write a linked output file: {path}");
            var stream = CreateFileStream(path, mode, access);
            Written.Add(path);
            return stream;
        }
    }

    private string ProjectFilePath(string path)
    {
        path = AbsolutePath(path);
        if (!Path.GetExtension(path).Equals(".dcproject", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(path)))
            throw new RequestException("InvalidPath", "Choose a project name with the .dcproject extension.");
        var relative = Path.GetRelativePath(outputDirectory, path);
        if (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative))
            throw new RequestException("InvalidPath", "Choose a project location outside the host's session store.");
        return path;
    }

    private static string SafeName(string name)
    {
        var result = new string(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray()).Trim('.');
        return result.Length == 0 ? "Program" : result;
    }

    // Clients without a file picker can specify a destination or use a unique project folder.
    private string NewProjectPath(OpenBinaryRequest request)
    {
        if (request.ProjectPath is { } path)
        {
            path = ProjectFilePath(path);
            if (File.Exists(path) || Directory.Exists(path))
                throw new RequestException("ProjectExists", "This project already exists. Open the project or choose another name.");
            return path;
        }
        var root = Environment.GetEnvironmentVariable("REKO_PROJECTS_DIRECTORY")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Reko Projects");
        var stem = SafeName(Path.GetFileNameWithoutExtension(request.Path));
        for (var i = 1; ; ++i)
        {
            var name = i == 1 ? stem : $"{stem}-{i}";
            var folder = Path.Combine(root, name);
            if (!Directory.Exists(folder) && !File.Exists(folder))
                return ProjectFilePath(Path.Combine(folder, name + ".dcproject"));
        }
    }

    private static string Prepare(string path)
    {
        if (Directory.CreateDirectory(path).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new RequestException("InvalidPath", $"Output directories cannot be links: {path}");
        return path;
    }

    private static string ProgramDirectory(SessionInfo info, int index) =>
        Path.Combine(info.OutputDirectory!, $"{index + 1:D2}-{SafeName(info.Programs[index].Name)}");

    // Older builds stored all generated files beside the recovery manifest.
    // Recreate missing text products without loading the engine or editing the project.
    private static void RestoreLegacyProducts(Session session, string storeDirectory)
    {
        var info = session.Info;
        if (info.OutputDirectory is not { } root || Directory.Exists(root) || !File.Exists(info.ProjectPath)
            || !info.Programs.Any(p => Directory.Exists(Path.Combine(storeDirectory, p.Id.ToString("N")))))
            return;
        try
        {
            Prepare(root);
            for (var index = 0; index < info.Programs.Count; ++index)
            {
                var directory = Prepare(ProgramDirectory(info, index));
                foreach (var (output, text) in session.Outputs.Values.Where(x => x.Info.ProgramId == info.Programs[index].Id))
                {
                    var path = Path.Combine(directory, Path.GetFileName(output.Name));
                    if (!File.Exists(path)) WriteAtomically(path, Encoding.UTF8.GetBytes(text), overwrite: false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RequestException)
        {
            Console.Error.WriteLine($"Could not restore project output to {root}: {ex.Message}");
        }
    }

    private static void ConfigureOutputs(SessionInfo info, Project project, IServiceProvider services)
    {
        if (info.OutputDirectory is not { } root) return;
        var files = services.RequireService<ProductFiles>();
        files.Directories.Clear();
        files.Written.Clear();
        Prepare(root);
        services.RequireService<ITestGenerationService>().OutputDirectory = Prepare(Path.Combine(root, "debug"));
        for (int i = 0; i < project.Programs.Count; i++)
        {
            var program = project.Programs[i];
            var directory = Prepare(ProgramDirectory(info, i));
            files.Directories.Add(directory);
            program.SourceDirectory = program.IncludeDirectory = program.DisassemblyDirectory = directory;
            program.ResourcesDirectory = Prepare(Path.Combine(directory, "resources"));
        }
    }

    private static byte[] SerializeProject(Session session, string path)
    {
        var saver = new ProjectSaver(session.Services!);
        var serialized = saver.Serialize(ImageLocation.FromUri(path), session.Engine!.Project);
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true }))
            saver.Save(serialized, writer);
        return stream.ToArray();
    }
}
