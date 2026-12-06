using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using BepInEx;
using Newtonsoft.Json;
using ServerManager.Configuration;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace ServerManager;

// Owned by one server session. Only the serialized policy worker reads or updates
// the catalog. A live rule edit must never approve a replacement DLL on disk.
internal sealed class AutomaticRequiredPolicy : IAutomaticRequiredPolicy
{
    internal const string FileName = "required.yml";
    private const int MaxBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string _path;
    private readonly Func<CancellationToken, IntegrityManifestBuildResult> _plugins;
    private readonly string _patcherRoot;
    private readonly IntegrityLimits _limits;
    private Dictionary<string, SortedDictionary<string, ReferencePluginPolicyRecord>>? _installed;
    private bool _synchronized;

    internal bool BlockPruning { get; set; }

    internal AutomaticRequiredPolicy(string dataRoot, IEnumerable<PluginInfo> plugins,
        string patcherRoot, IntegrityLimits limits)
    {
        _path = Path.Combine(dataRoot, FileName);
        _plugins = PluginManifestScanner.CaptureServerPlugins(plugins, limits);
        _patcherRoot = patcherRoot;
        _limits = limits;
    }

    private Dictionary<string, SortedDictionary<string, ReferencePluginPolicyRecord>> Discover(CancellationToken token)
    {
        var plugins = _plugins(token);
        if (!plugins.Success) throw new InvalidDataException(plugins.Diagnostics.First().Message);
        var patchers = PatcherMetadata.ScanDirectory(_patcherRoot, _limits, token);
        if (!patchers.Success) throw new InvalidDataException(patchers.Diagnostics.First().Message);

        var result = new Dictionary<string, SortedDictionary<string, ReferencePluginPolicyRecord>>
        {
            ["plugins"] = new(StringComparer.OrdinalIgnoreCase),
            ["patchers"] = new(StringComparer.Ordinal)
        };
        foreach (var entry in plugins.Manifest!.Entries)
            result["plugins"].Add(entry.PluginGuid, new(IntegrityRequirement.Required, entry));
        foreach (var patcher in patchers.Records)
            result["patchers"].Add(patcher.PolicyKey,
                new(IntegrityRequirement.Required, patcher.Entry, patcher.Version));
        return result;
    }

    public IReadOnlyList<ReferencePluginPolicyRecord> Read(CancellationToken token, List<string> warnings)
    {
        var installed = _installed ??= Discover(token);
        string? original = ReadFile();
        if (_synchronized && original == null)
            throw new InvalidDataException("Missing file. Restore it or restart to regenerate defaults.");
        var root = original == null ? new YamlMappingNode() : Parse(original);
        var result = new List<ReferencePluginPolicyRecord>();
        var removed = new List<string>();
        bool changed = false;
        var output = new StringBuilder()
            .AppendLine("# Set each installed module to required (matching server DLL) or excluded (manual folders only).")
            .AppendLine("# Restart after installing or updating DLLs. Edit values only; the server maintains the keys.");

        foreach (var section in installed)
        {
            var modules = section.Value;
            var roles = new SortedDictionary<string, string>(modules.Comparer);
            if (root.Children.TryGetValue(new YamlScalarNode(section.Key), out var node))
            {
                if (node is not YamlMappingNode map) throw new InvalidDataException(section.Key + " must be a mapping.");
                foreach (var pair in map.Children)
                {
                    if (pair.Key is not YamlScalarNode key || string.IsNullOrWhiteSpace(key.Value) ||
                        pair.Value is not YamlScalarNode role || (role.Value != "required" && role.Value != "excluded"))
                        throw new InvalidDataException(section.Key + " entries must map a module to required or excluded.");
                    if (roles.ContainsKey(key.Value!)) throw new InvalidDataException("Duplicate module: " + key.Value);
                    roles.Add(key.Value!, role.Value!);
                    if (!modules.ContainsKey(key.Value!)) removed.Add(section.Key + ": " + key.Value);
                }
            }
            else changed = true;

            output.AppendLine(section.Key + (modules.Count == 0 ? ": {}" : ":"));
            foreach (var module in modules)
            {
                if (!roles.TryGetValue(module.Key, out string role))
                {
                    role = "required";
                    changed = true;
                }
                if (role == "required") result.Add(module.Value);
                output.Append("  ").Append(JsonConvert.ToString(module.Key)).Append(": ").AppendLine(role);
            }
        }

        if (_synchronized && (changed || removed.Count != 0))
            throw new InvalidDataException("Keep both sections and all generated keys. Edit only required/excluded values.");
        if (removed.Count != 0)
        {
            string missing = string.Join(", ", removed);
            if (BlockPruning)
                throw new InvalidDataException("BepInEx reported dependency issues. Check loading or manually remove missing entries: " + missing);
            warnings.Add("Removed missing modules from required.yml (previous file: required.yml.bak): " + missing);
        }
        if (changed || removed.Count != 0)
            Replace(original, output.ToString(), removed.Count != 0, token);
        _synchronized = true;
        return result;
    }

    private static YamlMappingNode Parse(string text)
    {
        var yaml = new YamlStream();
        try
        {
            using var reader = new StringReader(text);
            yaml.Load(new BoundedYamlParser(reader, 32768, 4, message => new InvalidDataException(message)));
        }
        catch (YamlException ex)
        {
            throw new InvalidDataException("Invalid YAML or duplicate key at line " + ex.Start.Line + ".");
        }
        if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode root ||
            root.Children.Count == 0 || root.Children.Keys.Any(key => key is not YamlScalarNode name ||
                (name.Value != "plugins" && name.Value != "patchers")))
            throw new InvalidDataException("Expected plugins and patchers mappings.");
        return root;
    }

    private string? ReadFile()
    {
        try
        {
            if ((File.GetAttributes(_path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Symbolic links are not supported.");
            using var file = File.OpenRead(_path);
            if (file.Length > MaxBytes) throw new InvalidDataException("File exceeds 1 MiB.");
            using var reader = new StreamReader(file, Utf8, detectEncodingFromByteOrderMarks: false);
            return reader.ReadToEnd().TrimStart('\uFEFF');
        }
        catch (FileNotFoundException) { return null; }
    }

    private void Replace(string? original, string updated, bool backup, CancellationToken token)
    {
        if (Utf8.GetByteCount(updated) > MaxBytes) throw new InvalidDataException("Generated file exceeds 1 MiB.");
        string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, updated, Utf8);
            token.ThrowIfCancellationRequested();
            if (ReadFile() != original) throw new IOException("File changed during discovery. Retry the reload.");
            if (original == null) File.Move(temporary, _path);
            else File.Replace(temporary, _path, backup ? _path + ".bak" : null);
        }
        finally { File.Delete(temporary); }
    }
}
