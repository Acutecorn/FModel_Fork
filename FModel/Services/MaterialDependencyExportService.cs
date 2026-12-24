using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Engine;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Assets.Objects.Properties;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse_Conversion;
using CUE4Parse_Conversion.Exporters;
using CUE4Parse_Conversion.Options;
using FModel.Settings;
using Newtonsoft.Json;
using Serilog;

namespace FModel.Services;

/// <summary>
/// Exports original packages and property JSON separately from the conversion queue.
/// Traverses parsed material references first; known material-related package imports
/// are used as a conservative fallback for cooked data and native serialization.
/// </summary>
public sealed class MaterialDependencyExportService(
    string outputDirectory, MaterialDependencyOptions options, CancellationToken cancellationToken)
{
    private readonly string _outputDirectory = Path.GetFullPath(outputDirectory);
    private readonly Dictionary<string, AssetEntry> _assets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PackageEntry> _packages = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<DependencyEntry> _relationships = [];
    private readonly List<MissingEntry> _missing = [];
    private readonly HashSet<MissingEntry> _missingKeys = [];
    private readonly HashSet<(string Source, string Target, string Property)> _relationshipKeys = [];
    private readonly HashSet<string> _roots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<UObject> _pending = new();
    private readonly Dictionary<string, UObject> _discovered = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _scannedImports = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ExportResult> _results = [];

    public async Task<IReadOnlyList<ExportResult>> ExportAsync(IEnumerable<UObject> roots,
        ExportOptions conversionOptions, IReadOnlyList<ExportResult> previousResults)
    {
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = root.GetPathName();
            _roots.Add(source);
            try
            {
                switch (root)
                {
                    case UMaterialInterface material:
                        Discover(material);
                        break;
                    case UStaticMesh mesh:
                        foreach (var reference in mesh.StaticMaterials.Select(slot => slot.MaterialInterface))
                            Follow(source, "AssignedMaterial", reference, "assigned_material");
                        break;
                    case USkinnedAsset mesh:
                        foreach (var reference in (mesh.SkeletalMaterials ?? []).Select(slot => slot.MaterialInterface))
                            Follow(source, "AssignedMaterial", reference, "assigned_material");
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Missing(source, source, "root", ex.Message);
                _results.Add(ExportResult.Failure(source, ex));
            }
        }

        // Use a work queue instead of recursive calls so circular references
        // and deeply nested material functions cannot exhaust the stack.
        while (_pending.TryDequeue(out var asset))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = _assets[asset.GetPathName()];
            var log = AssetLog(entry.Asset, entry.Class);
            try
            {
                SavePackage(asset, entry);
                if (IsGraph(asset.ExportType, asset.GetType()))
                {
                    ScanGraph(asset);
                    if (_scannedImports.Add(entry.Package)) ScanKnownImports(asset);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Missing(entry.Asset, entry.Asset, "package_or_graph", ex.Message);
                log.Warning(ex, "Material dependency export failed");
                _results.Add(ExportResult.Failure(entry.Asset, ex));
            }
        }

        // Package-level exports are shared by every object in that package.
        foreach (var asset in _assets.Values)
        {
            if (_packages.TryGetValue(asset.Package, out var package))
            {
                asset.ExportedFiles.AddRange(package.Files);
                asset.Status = package.Status;
            }
        }

        if (_roots.Count == 0) return _results;

        await ExportAdditionalTextures(conversionOptions, previousResults).ConfigureAwait(false);

        if (options.WriteManifest)
        {
            WriteReport("material_dependencies.json", new
            {
                schema_version = 1,
                roots = _roots.OrderBy(path => path).ToArray(),
                assets = _assets.Values.OrderBy(asset => asset.Asset).ToArray(),
                dependencies = _relationships.Select(edge => new
                {
                    source = edge.Source,
                    asset = edge.Asset,
                    property = edge.Property,
                    relationship = edge.Relationship,
                    status = _assets.TryGetValue(edge.Asset, out var target) ? target.Status : "unresolved"
                }).ToArray(),
                unresolved_dependencies = _missing,
                options
            });
        }

        if (options.WriteMissingReport)
            WriteReport("missing_material_dependencies.json", new { schema_version = 1, unresolved_dependencies = _missing });

        return _results;
    }

    private void Discover(UObject asset)
    {
        var path = asset.GetPathName();
        var owner = asset.Owner;
        var package = owner?.Provider?.FixPath(owner.Name) ?? owner?.Name ?? string.Empty;

        if (_assets.TryAdd(path, new AssetEntry(path, asset.ExportType, package)))
        {
            _discovered.Add(path, asset);
            _pending.Enqueue(asset);
        }
    }

    private void SavePackage(UObject asset, AssetEntry entry)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_packages.ContainsKey(entry.Package)) return;
        var package = new PackageEntry();
        _packages.Add(entry.Package, package);
        var owner = asset.Owner;
        var provider = owner?.Provider;
        var logger = AssetLog(entry.Asset, entry.Class);

        if (owner == null || provider == null || string.IsNullOrWhiteSpace(entry.Package))
        {
            var ex = new InvalidOperationException("Material dependency has no readable package/provider.");
            Missing(entry.Asset, entry.Asset, "package", ex.Message);
            package.Status = "failed";
            _results.Add(ExportResult.Failure(entry.Asset, ex));
            return;
        }

        Exception? firstError = null;
        if (options.ExportOriginalAssets)
        {
            try
            {
                // Same API as CUE4Parse's RawDataExporter; keeps file bytes and
                // all payloads provided by PAK/IoStore (uexp, ubulk, uptnl, etc.).
                var files = provider.SavePackage(owner.Name);
                if (files.Count == 0) throw new IOException("Provider returned no package files.");
                foreach (var (name, bytes) in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var diskPath = OutputPath(name, entry.Package);
                    File.WriteAllBytes(diskPath, bytes);
                    package.Files.Add(RelativePath(diskPath));
                    logger.ForContext("FilePath", diskPath).Information("Writing original dependency package {FileName}", Path.GetFileName(diskPath));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                firstError = ex;
                Missing(entry.Asset, entry.Package, "original_package", ex.Message);
                logger.Error(ex, "Could not save original material dependency package");
            }
        }

        if (options.ExportProperties)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Match FModel's asset properties JSON: serialize the package exports,
                // not the processed material parameter dictionary.
                var packagePath = entry.Package;
                if (Path.HasExtension(packagePath)) packagePath = Path.ChangeExtension(packagePath, null);
                var diskPath = OutputPath(packagePath + ".properties.json", entry.Package);
                var exports = owner.GetExports().Select(export =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return export;
                });
                File.WriteAllText(diskPath, JsonConvert.SerializeObject(exports, Formatting.Indented));
                package.Files.Add(RelativePath(diskPath));
                logger.ForContext("FilePath", diskPath).Information("Writing dependency properties JSON");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                firstError ??= ex;
                Missing(entry.Asset, entry.Package, "properties_json", ex.Message);
                logger.Error(ex, "Could not save material dependency properties");
            }
        }

        package.Status = firstError == null ? "exported" : package.Files.Count > 0 ? "partial" : "failed";
        _results.Add(firstError == null
            ? new ExportResult(true, entry.Asset, package.Files.Select(path => Path.Combine(_outputDirectory, path)).ToArray())
            : ExportResult.Failure(entry.Asset, firstError));
    }

    // Reuse the conversion export session for discovered textures missing from
    // the original mesh/material pass. Formats and compression stay unchanged.
    private async Task ExportAdditionalTextures(ExportOptions conversionOptions, IReadOnlyList<ExportResult> previousResults)
    {
        var prior = previousResults.Where(result => result.Success)
            .GroupBy(result => result.ObjectPath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.SelectMany(result => result.DiskFilePaths ?? []).ToArray(),
                StringComparer.OrdinalIgnoreCase);
        var session = new ExportSession();
        var queued = new Dictionary<string, AssetEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var (path, asset) in _discovered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ExporterBase? exporter = asset switch
            {
                UTexture texture => new TextureExporter(texture),
                UMaterialInterface material => new MaterialExporter(material),
                _ => null
            };
            if (exporter == null) continue;
            var entry = _assets[path];
            if (prior.TryGetValue(exporter.ObjectPath, out var files))
            {
                AddConvertedFiles(entry, files);
                continue;
            }
            if (options.IncludeTextures && asset is UTexture && queued.TryAdd(exporter.ObjectPath, entry))
                session.Add(exporter);
        }

        if (session.TotalQueued == 0) return;
        var results = await session.RunAsync(_outputDirectory, conversionOptions, ct: cancellationToken).ConfigureAwait(false);
        foreach (var result in results)
        {
            _results.Add(result);
            if (!queued.TryGetValue(result.ObjectPath, out var entry)) continue;
            if (result.Success)
            {
                AddConvertedFiles(entry, result.DiskFilePaths ?? []);
            }
            else
            {
                Missing(entry.Asset, entry.Asset, "texture_conversion", result.Error?.Message ?? "Texture conversion failed");
                if (entry.Status == "exported") entry.Status = "partial";
            }
        }
    }

    private void AddConvertedFiles(AssetEntry entry, IEnumerable<string> files)
    {
        foreach (var file in files)
        {
            var relative = RelativePath(file);
            if (!entry.ExportedFiles.Contains(relative, StringComparer.OrdinalIgnoreCase))
                entry.ExportedFiles.Add(relative);
        }
    }

    private void ScanGraph(UObject asset)
    {
        var source = asset.GetPathName();
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        Walk(source, "", asset.Properties, visited, 0);

        // These members may be populated by native serialization, not the
        // tagged properties list (especially with cooked UE5 packages).
        if (asset is UMaterialInterface material)
        {
            Walk(source, "CachedExpressionData", material.CachedExpressionData, visited, 0);
            Follow(source, "FlattenedTexture", material.FlattenedTexture, "texture");
            Follow(source, "MobileBaseTexture", material.MobileBaseTexture, "texture");
            Follow(source, "MobileNormalTexture", material.MobileNormalTexture, "texture");
            Follow(source, "MobileMaskTexture", material.MobileMaskTexture, "texture");
        }
        if (asset is UMaterial master)
        {
            Walk(source, "Expressions", master.Expressions, visited, 0);
            Walk(source, "ReferencedTextures", master.ReferencedTextures, visited, 0);
        }
        if (asset is UMaterialInstance instance)
        {
            Follow(source, "Parent", instance.Parent, "parent");
            Walk(source, "StaticParameters", instance.StaticParameters, visited, 0);
            Walk(source, "CachedData", instance.CachedData, visited, 0);
        }
        if (asset is UMaterialInstanceConstant constant)
        {
            foreach (var parameter in constant.TextureParameterValues)
                Follow(source, "TextureParameterValues." + parameter.Name, parameter.ParameterValue, "texture");
        }
    }

    // Restrict package-map fallback to shader-related classes. In particular,
    // never recursively walk all imports of arbitrary meshes, worlds or textures.
    private void ScanKnownImports(UObject asset)
    {
        var owner = asset.Owner;
        if (owner == null) return;
        var source = asset.GetPathName();
        for (var i = 0; i < owner.ImportMapLength; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var reference = new FPackageIndex(owner, -i - 1);
                var resolved = reference.ResolvedObject;
                if (resolved == null) continue;
                var category = Classify(resolved.Class?.Name.Text ?? "", resolved.GetObjectType(), "");
                if (category is "parent" or "function" or "texture" or "other_material")
                    Follow(source, "PackageImport[" + i + "]", reference, category);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Missing(source, owner.Name + "#" + (-i - 1), "package_import", ex.Message);
            }
        }
    }

    private void Walk(string source, string property, object? value, HashSet<object> visited, int depth)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (value == null || value is string) return;
        if (depth > 64)
        {
            Missing(source, source, property, "Serialized property traversal depth limit");
            return;
        }
        if (value is Array primitiveArray && primitiveArray.GetType().GetElementType() is { } element &&
            (element.IsPrimitive || element.IsEnum)) return;
        switch (value)
        {
            case FPackageIndex reference:
                Follow(source, property, reference);
                return;
            case FSoftObjectPath reference:
                FollowSoft(source, property, reference);
                return;
            case UObject:
            case IPackage:
            case ResolvedObject:
                // Reference traversal is always explicit; never walk a package,
                // object graph, provider or class metadata by reflection.
                return;
        }

        var type = value.GetType();
        if (type.IsPrimitive || type.IsEnum || (!type.IsValueType && !visited.Add(value))) return;

        void Child(string name, object? child) =>
            Walk(source, string.IsNullOrEmpty(property) ? name : property + "." + name, child, visited, depth + 1);

        switch (value)
        {
            case FPropertyTag tag:
                Child(tag.Name.Text, tag.Tag);
                break;
            case FPropertyTagType tagType:
                Walk(source, property, tagType.GenericValue, visited, depth + 1);
                break;
            case IPropertyHolder holder:
                Walk(source, property, holder.Properties, visited, depth + 1);
                break;
            case FScriptStruct scriptStruct:
                Walk(source, property, scriptStruct.StructType, visited, depth + 1);
                break;
            case UScriptArray array:
                Walk(source, property, array.Properties, visited, depth + 1);
                break;
            case UScriptSet set:
                Walk(source, property, set.Properties, visited, depth + 1);
                break;
            case UScriptMap map:
                foreach (var (key, item) in map.Properties)
                {
                    Child("Key", key);
                    Child("Value", item);
                }
                break;
            case IDictionary dictionary:
                foreach (DictionaryEntry item in dictionary)
                {
                    Child("Key", item.Key);
                    Child("Value", item.Value);
                }
                break;
            case IEnumerable enumerable:
                var index = 0;
                foreach (var item in enumerable)
                    Child((index++).ToString(), item);
                break;
            default:
                // Native UE struct types can store object references in public
                // fields. Do not invoke arbitrary getters or inspect internals.
                if (type.Assembly == typeof(UObject).Assembly &&
                    (type.IsValueType || type.GetInterfaces().Any(t => t.Name == "IUStruct") ||
                     type.Namespace?.StartsWith("CUE4Parse.UE4.Assets.Exports.Material", StringComparison.Ordinal) == true))
                {
                    foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public))
                        Child(field.Name, field.GetValue(value));
                }
                break;
        }
    }

    private void Follow(string source, string property, FPackageIndex? reference, string? forcedCategory = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (reference == null || reference.IsNull) return;
        var targetPath = (reference.Owner?.Name ?? source) + "#" + reference.Index;
        try
        {
            var resolved = reference.ResolvedObject;
            if (resolved == null)
            {
                if (forcedCategory == null || Included(forcedCategory))
                    Missing(source, targetPath, property, "Unresolved package index");
                return;
            }
            targetPath = resolved.GetPathName();
            if (IsScript(targetPath)) return;
            var category = forcedCategory ?? Classify(resolved.Class?.Name.Text ?? "", resolved.GetObjectType(), property);
            if (!Included(category)) return;
            // Only deserialize relevant referenced objects. Package objects and
            // Unreal class metadata are not dependencies to be exported.
            if (resolved.Class?.Name.Text is "Package" or "Class" or "ScriptStruct" or "Function") return;

            if (!resolved.TryLoad(out var target))
            {
                Missing(source, targetPath, property, "Could not load referenced object");
                return;
            }
            if (forcedCategory == "assigned_material" && target is not UMaterialInterface)
            {
                Missing(source, targetPath, property, "Mesh slot did not resolve to a material interface");
                return;
            }
            Record(source, property, target, category);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Missing(source, targetPath, property, ex.Message);
        }
    }

    private void FollowSoft(string source, string property, FSoftObjectPath reference)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var targetPath = reference.ToString();
        if (string.IsNullOrWhiteSpace(targetPath) || IsScript(targetPath)) return;
        try
        {
            var category = Classify("", reference.GetObjectType(), property);
            if (!Included(category)) return;
            if (!reference.TryLoad(out var target))
            {
                Missing(source, targetPath, property, "Could not load soft object reference");
                return;
            }
            category = Classify(target.ExportType, target.GetType(), property);
            if (Included(category)) Record(source, property, target, category);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Missing(source, targetPath, property, ex.Message);
        }
    }

    private void Record(string source, string property, UObject target, string category)
    {
        var path = target.GetPathName();
        if (_relationshipKeys.Add((source, path, property)))
            _relationships.Add(new DependencyEntry(source, path, property, category));
        Discover(target);
    }

    private bool Included(string category) => category switch
    {
        "assigned_material" or "graph" => true,
        "parent" => options.IncludeParents,
        "function" => options.IncludeFunctions,
        "texture" => options.IncludeTextures,
        "other_material" or "other" => options.IncludeOther,
        _ => false
    };

    private static string Classify(string className, Type? type, string property)
    {
        if (className.StartsWith("MaterialExpression", StringComparison.OrdinalIgnoreCase) ||
            className.EndsWith("EditorOnlyData", StringComparison.OrdinalIgnoreCase) && className.StartsWith("Material", StringComparison.OrdinalIgnoreCase))
            return "graph";
        if (className.StartsWith("Texture", StringComparison.OrdinalIgnoreCase) ||
            type != null && typeof(UTexture).IsAssignableFrom(type)) return "texture";
        if (className.StartsWith("MaterialFunction", StringComparison.OrdinalIgnoreCase) ||
            className.StartsWith("MaterialLayer", StringComparison.OrdinalIgnoreCase) ||
            type != null && typeof(UMaterialFunction).IsAssignableFrom(type)) return "function";
        if (className.StartsWith("MaterialInstance", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("Material", StringComparison.OrdinalIgnoreCase) ||
            type != null && typeof(UMaterialInterface).IsAssignableFrom(type)) return "parent";
        if (className.Equals("MaterialParameterCollection", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("SubsurfaceProfile", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("SpecularProfile", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("NeuralProfile", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("RuntimeVirtualTexture", StringComparison.OrdinalIgnoreCase)) return "other_material";

        // A property relationship is useful when mappings do not know the
        // target class; it is not the main way references are discovered.
        if (property.Equals("Parent", StringComparison.OrdinalIgnoreCase) ||
            property.EndsWith(".Parent", StringComparison.OrdinalIgnoreCase)) return "parent";
        if (property.Contains("Texture", StringComparison.OrdinalIgnoreCase)) return "texture";
        if (property.Contains("Function", StringComparison.OrdinalIgnoreCase) ||
            property.Contains("Layer", StringComparison.OrdinalIgnoreCase)) return "function";
        return "other";
    }

    private static bool IsGraph(string className, Type type) =>
        Classify(className, type, "") is "parent" or "function" or "graph";

    private static bool IsScript(string path) =>
        path.StartsWith("/Script/", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("Script/", StringComparison.OrdinalIgnoreCase);

    private void Missing(string source, string target, string property, string reason)
    {
        var entry = new MissingEntry(source, target, property, reason);
        if (!_missingKeys.Add(entry)) return;
        _missing.Add(entry);
        AssetLog(source, "MaterialDependency").Warning("Unresolved {Property}: {Target} ({Reason})", property, target, reason);
    }

    private void WriteReport(string name, object data)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            Directory.CreateDirectory(_outputDirectory);
            var path = Path.Combine(_outputDirectory, name);
            File.WriteAllText(path, JsonConvert.SerializeObject(data, Formatting.Indented));
            AssetLog(name, "MaterialDependency").ForContext("FilePath", path).Information("Writing material dependency report");
            _results.Add(new ExportResult(true, name, [path]));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AssetLog(name, "MaterialDependency").Error(ex, "Could not write dependency report");
            _results.Add(ExportResult.Failure(name, ex));
        }
    }

    private string OutputPath(string unrealPath, string packagePath)
    {
        var relative = unrealPath.Replace('\\', '/').TrimStart('/');
        if (!options.PreservePaths)
        {
            // Group each package with its payloads without risking collisions
            // between identically-named assets in different original folders.
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(packagePath.ToUpperInvariant())));
            relative = Path.Combine("material_assets", hash, Path.GetFileName(relative));
        }
        var diskPath = Path.GetFullPath(Path.Combine(_outputDirectory, relative));
        var fromRoot = Path.GetRelativePath(_outputDirectory, diskPath);
        if (Path.IsPathRooted(fromRoot) || fromRoot == ".." ||
            fromRoot.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new IOException("Unsafe package output path: " + unrealPath);
        Directory.CreateDirectory(Path.GetDirectoryName(diskPath)!);
        return diskPath;
    }

    private string RelativePath(string diskPath) => Path.GetRelativePath(_outputDirectory, diskPath).Replace('\\', '/');

    private static ILogger AssetLog(string path, string className) =>
        Log.ForContext<MaterialDependencyExportService>()
            .ForContext("ExporterV2", true)
            .ForContext("ObjectPath", path)
            .ForContext("ClassName", className);

    private sealed class PackageEntry
    {
        public List<string> Files { get; } = [];
        public string Status { get; set; } = "failed";
    }

    // Explicit names keep the report stable without altering FModel's global JSON settings.
    private sealed record AssetEntry(
        [property: JsonProperty("asset")] string Asset,
        [property: JsonProperty("class")] string Class,
        [property: JsonProperty("package")] string Package)
    {
        [JsonProperty("exported_files")] public List<string> ExportedFiles { get; } = [];
        [JsonProperty("status")] public string Status { get; set; } = "failed";
    }

    private sealed record DependencyEntry(
        [property: JsonProperty("source")] string Source,
        [property: JsonProperty("asset")] string Asset,
        [property: JsonProperty("property")] string Property,
        [property: JsonProperty("relationship")] string Relationship);

    private sealed record MissingEntry(
        [property: JsonProperty("source")] string Source,
        [property: JsonProperty("asset")] string Asset,
        [property: JsonProperty("property")] string Property,
        [property: JsonProperty("reason")] string Reason);
}
