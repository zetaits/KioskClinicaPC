using System.IO;
using System.Text.RegularExpressions;
using KioskClinicaPC.Core.Sync;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Kiosk.SetupHelper;

/// <summary>WinGet's API doesn't expose InstallModes. Validate the official manifest, not guessed EXE flags.</summary>
public static class ManifestPolicy
{
    public static bool IsPackageId(string id) =>
        Regex.IsMatch(id, @"\A[A-Za-z0-9][A-Za-z0-9._+-]{1,199}\z") && !id.Contains("..") && !id.EndsWith('.');

    public static string RelativeDirectory(string id, string version)
    {
        if (!IsPackageId(id) || version is "." or ".." || version.IndexOfAny(['/', '\\', '\r', '\n']) >= 0)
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

    public static bool SupportsSilentMachine(string yaml, string? architecture = null, string? installerType = null,
        string? locale = null, string? archiveType = null)
    {
        var root = Parse(yaml);
        if (root is null) return false;
        var installers = Node(root, "Installers") as YamlSequenceNode;
        IEnumerable<YamlMappingNode> candidates = installers == null ? [root] : installers.Children.OfType<YamlMappingNode>();
        var applicable = candidates.Where(x => Applicable(root, x, architecture, installerType, locale, archiveType)).ToList();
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
    private static bool Applicable(YamlMappingNode root, YamlMappingNode installer, string? architecture,
        string? installerType, string? locale, string? archiveType)
    {
        string Value(string name) => ((Node(installer, name) ?? Node(root, name)) as YamlScalarNode)?.Value ?? "";
        string outerType = Value("InstallerType");
        string type = Value("NestedInstallerType") is { Length: > 0 } nested ? nested : outerType;
        return Value("Scope") == "machine" &&
            (architecture is null || Value("Architecture").Equals(architecture, StringComparison.OrdinalIgnoreCase)) &&
            (installerType is null || type.Equals(installerType, StringComparison.OrdinalIgnoreCase)) &&
            (archiveType is null || outerType.Equals(archiveType, StringComparison.OrdinalIgnoreCase)) &&
            (locale is null || Value("InstallerLocale").Equals(locale, StringComparison.OrdinalIgnoreCase));
    }

    public static PackRequirements Requirements(string yaml, string architecture, string installerType,
        string? locale = null, string? archiveType = null)
    {
        var root = Parse(yaml) ?? throw new InvalidDataException("Manifiesto no válido.");
        var matches = Installers(root).Where(x => Applicable(root, x, architecture, installerType, locale, archiveType))
            .Select(x => EffectiveRequirements(root, x)).ToList();
        if (matches.Count == 0) throw new InvalidDataException("El manifiesto no identifica el instalador aplicable.");
        var first = matches[0];
        if (matches.Skip(1).Any(x =>
            !first.Packages.Select(PackageKey).ToHashSet().SetEquals(x.Packages.Select(PackageKey)) ||
            !Equal(first.WindowsFeatures, x.WindowsFeatures) || !Equal(first.WindowsLibraries, x.WindowsLibraries) ||
            !Equal(first.External, x.External)))
            throw new PackRequirementException("AmbiguousRequirements", "Los instaladores compatibles declaran requisitos distintos y WinGet no los distingue.");
        return first;

        static (string, string?) PackageKey(PackRequirement package) => (package.Id.ToUpperInvariant(), package.Minimum);
        static bool Equal(IEnumerable<string> a, IEnumerable<string> b) =>
            a.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(b);
    }

    public static IEnumerable<string> ReferencedPackages(string yaml)
    {
        var root = Parse(yaml) ?? throw new InvalidDataException("Manifiesto no válido.");
        return Installers(root).SelectMany(x => EffectiveRequirements(root, x).Packages)
            .Select(x => x.Id).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<YamlMappingNode> Installers(YamlMappingNode root) =>
        Node(root, "Installers") is YamlSequenceNode installers ? installers.Children.OfType<YamlMappingNode>() : [root];

    private static PackRequirements EffectiveRequirements(YamlMappingNode root, YamlMappingNode installer)
    {
        var local = ReadRequirements(Node(installer, "Dependencies"));
        return local.Any || root == installer ? local : ReadRequirements(Node(root, "Dependencies"));
    }

    private static bool IsNull(YamlNode? node) =>
        node is null or YamlScalarNode { Style: ScalarStyle.Plain, Value: null or "" or "~" or "null" or "Null" or "NULL" };

    private static PackRequirements ReadRequirements(YamlNode? node)
    {
        if (IsNull(node)) return PackRequirements.Empty;
        if (node is not YamlMappingNode dependencies || dependencies.Children.Keys.Any(x =>
            x is not YamlScalarNode { Value: "PackageDependencies" or "WindowsFeatures" or "WindowsLibraries" or "ExternalDependencies" }))
            throw new InvalidDataException("El manifiesto declara requisitos no reconocidos.");
        IEnumerable<YamlNode> Entries(string key) => Node(dependencies, key) switch
        {
            var value when IsNull(value) => [],
            YamlSequenceNode entries => entries.Children,
            _ => throw new InvalidDataException($"Lista de requisitos no válida: {key}.")
        };
        string[] Names(string key) => Entries(key).Select(x => x is YamlScalarNode { Value: { Length: > 0 and <= 256 } value } &&
            !value.Any(char.IsControl) ? value : throw new InvalidDataException($"Requisito no válido: {key}.")).ToArray();
        var packages = new List<PackRequirement>();
        foreach (var entry in Entries("PackageDependencies"))
        {
            if (entry is not YamlMappingNode package || !IsPackageId(Scalar(package, "PackageIdentifier")))
                throw new InvalidDataException("Identificador de paquete requerido no válido.");
            string? minimum = Node(package, "MinimumVersion") switch
            {
                null => null,
                YamlScalarNode { Value: { Length: > 0 and <= 128 } value } when !value.Any(char.IsControl) => value,
                _ => throw new InvalidDataException("Versión mínima de paquete requerido no válida.")
            };
            packages.Add(new(Scalar(package, "PackageIdentifier"), minimum));
        }
        return new(packages, Names("WindowsFeatures"), Names("WindowsLibraries"), Names("ExternalDependencies"));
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
