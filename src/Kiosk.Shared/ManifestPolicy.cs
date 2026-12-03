using System.IO;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;
using Version = System.Version;

namespace Kiosk.SetupHelper;

/// <summary>WinGet's API doesn't expose InstallModes. Validate the official manifest, not guessed EXE flags.</summary>
public static class ManifestPolicy
{
    public const string VisualCppX64 = "Microsoft.VCRedist.2015+.x64";
    public static string RelativeDirectory(string id, string version)
    {
        if (!Regex.IsMatch(id, "^[A-Za-z0-9][A-Za-z0-9._+-]{1,199}$") || version is "." or ".." || version.IndexOfAny(['/', '\\', '\r', '\n']) >= 0)
            throw new InvalidDataException("Identificador o versión no válido.");
        return "manifests/" + char.ToLowerInvariant(id[0]) + "/" + id.Replace('.', '/') + "/" + version;
    }
    private static YamlMappingNode? Parse(string yaml)
    {
        var parser = new Parser(new StringReader(yaml));
        int depth = 0;
        while (parser.MoveNext())
        {
            if (parser.Current is AnchorAlias) return null;
            if (parser.Current is MappingStart or SequenceStart && ++depth > 32) return null;
            if (parser.Current is MappingEnd or SequenceEnd) depth--;
        }
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return stream.Documents.Count == 1 ? stream.Documents[0].RootNode as YamlMappingNode : null;
    }

    public static bool MatchesIdentity(string yaml, string id, string version)
    {
        var root = Parse(yaml);
        return root is not null && Scalar(root, "PackageIdentifier").Equals(id, StringComparison.OrdinalIgnoreCase) &&
            Scalar(root, "PackageVersion") == version && Scalar(root, "ManifestType") is "installer" or "singleton" &&
            Node(root, "Installers") is YamlSequenceNode { Children.Count: > 0 } installers &&
            installers.Children.All(node => node is YamlMappingNode);
    }

    public static bool SupportsSilentMachine(string yaml, string? architecture = null, string? installerType = null)
    {
        var root = Parse(yaml);
        if (root is null) return false;
        var installers = Node(root, "Installers") as YamlSequenceNode;
        IEnumerable<YamlMappingNode> candidates = installers == null ? [root] : installers.Children.OfType<YamlMappingNode>();
        var applicable = candidates.Where(installer =>
        {
            string Value(string name) => ((Node(installer, name) ?? Node(root, name)) as YamlScalarNode)?.Value ?? "";
            string type = Value("NestedInstallerType"); if (type == "") type = Value("InstallerType");
            return Value("Scope") == "machine" &&
                (architecture == null || Value("Architecture").Equals(architecture, StringComparison.OrdinalIgnoreCase)) &&
                (installerType == null || type.Equals(installerType, StringComparison.OrdinalIgnoreCase));
        }).ToList();
        return applicable.Count > 0 && applicable.All(installer =>
        {
            YamlNode? Field(string name) => Node(installer, name) ?? Node(root, name);
            string Value(string name) => (Field(name) as YamlScalarNode)?.Value ?? "";
            string type = Value("NestedInstallerType"); if (type == "") type = Value("InstallerType");
            if (Value("Scope") != "machine" || Field("Authentication") != null ||
                type is "msstore" or "msix" or "appx" or "portable" ||
                (architecture != null && !Value("Architecture").Equals(architecture, StringComparison.OrdinalIgnoreCase)) ||
                (installerType != null && !type.Equals(installerType, StringComparison.OrdinalIgnoreCase))) return false;
            if (Field("InstallModes") is YamlSequenceNode modes)
                return modes.Children.OfType<YamlScalarNode>().Any(x => x.Value == "silent");
            // Documented WinGet technology defaults, not per-application patches.
            if (type is "msi" or "wix" or "inno" or "nullsoft" or "burn") return true;
            return Field("InstallerSwitches") is YamlMappingNode switches && Node(switches, "Silent") is YamlScalarNode { Value.Length: > 0 };
        });
    }
    public static string? VisualCppDependency(string yaml, string architecture, string installerType)
    {
        var ids = VisualCppDependencies(yaml, architecture, installerType)
            .Select(package => Scalar(package, "PackageIdentifier")).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return ids.Length == 1 ? ids[0] : null;
    }

    public static (string Id, Version Minimum)? VisualCppX64Prerequisite(string yaml, string architecture, string installerType)
    {
        Version? minimum = null;
        foreach (var package in VisualCppDependencies(yaml, architecture, installerType))
        {
            if (!Scalar(package, "PackageIdentifier").Equals(VisualCppX64, StringComparison.OrdinalIgnoreCase)) continue;
            var field = Node(package, "MinimumVersion");
            var version = field is null ? new Version(14, 0, 0, 0) : VisualCppVersion(Scalar(package, "MinimumVersion"))
                ?? throw new InvalidDataException("La versión mínima de Visual C++ x64 no es válida.");
            if (minimum is null || version > minimum) minimum = version;
        }
        return minimum is null ? null : (VisualCppX64, minimum);
    }

    public static Version? VisualCppVersion(string? value) =>
        Version.TryParse(value?.TrimStart('v', 'V'), out var version)
            ? new Version(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision)) : null;

    private static IEnumerable<YamlMappingNode> VisualCppDependencies(string yaml, string architecture, string installerType)
    {
        var root = Parse(yaml);
        if (root is null || Node(root, "Installers") is not YamlSequenceNode installers) yield break;
        foreach (var installer in installers.Children.OfType<YamlMappingNode>())
        {
            string Value(string key) => ((Node(installer, key) ?? Node(root, key)) as YamlScalarNode)?.Value ?? "";
            string type = Value("NestedInstallerType");
            if (type == "") type = Value("InstallerType");
            if (Value("Scope") != "machine" || Value("Architecture") != architecture || type != installerType) continue;
            var dependencies = (Node(installer, "Dependencies") ?? Node(root, "Dependencies")) as YamlMappingNode;
            if (dependencies is null || Node(dependencies, "PackageDependencies") is not YamlSequenceNode packages) continue;
            foreach (var package in packages.Children.OfType<YamlMappingNode>())
            {
                string id = Scalar(package, "PackageIdentifier");
                if (Regex.IsMatch(id, @"\AMicrosoft\.VCRedist\.[A-Za-z0-9.+-]{1,60}\z", RegexOptions.IgnoreCase)) yield return package;
            }
        }
    }
    private static string Scalar(YamlMappingNode map, string key) => (Node(map, key) as YamlScalarNode)?.Value ?? "";
    private static YamlNode? Node(YamlMappingNode map, string key) => map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;
    public static bool ValidateLocal(string repository, string id, string version)
    {
        string directory = Path.Combine(repository, RelativeDirectory(id, version).Replace('/', Path.DirectorySeparatorChar));
        foreach (string name in new[] { id + ".installer.yaml", id + ".yaml" })
        {
            string path = Path.Combine(directory, name);
            if (File.Exists(path)) return SupportsSilentMachine(File.ReadAllText(path));
        }
        return false;
    }
}
