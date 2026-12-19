using System.IO;
using System.Linq;
using System.Xml.Serialization;

namespace Reko.Core.Serialization;

/// <summary>Project signature paths are relative on disk and absolute in memory.</summary>
public sealed class SignatureSettings
{
    /// <summary>Additional directories to search recursively.</summary>
    [XmlElement("directory")]
    public string[] Directories { get; set; } = [];

    /// <summary>Individual files outside the search directories.</summary>
    [XmlElement("file")]
    public string[] Files { get; set; } = [];

    /// <summary>Files excluded in this project, including global libraries.</summary>
    [XmlElement("disabled")]
    public string[] Disabled { get; set; } = [];

    /// <summary>Use complete byte patterns to identify additional procedure starts.</summary>
    [XmlAttribute("discoverProcedures")]
    public bool DiscoverProcedures { get; set; }

    internal SignatureSettings ConvertPaths(string project, bool relative)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(project))!;
        string Convert(string path) => relative ? Path.GetRelativePath(directory, path) : Path.GetFullPath(path, directory);
        // XmlSerializer sets omitted repeated elements to null when only some
        // kinds of path are present in the project.
        return new()
        {
            Directories = (Directories ?? []).Select(Convert).ToArray(),
            Files = (Files ?? []).Select(Convert).ToArray(),
            Disabled = (Disabled ?? []).Select(Convert).ToArray(),
            DiscoverProcedures = DiscoverProcedures
        };
    }
}
