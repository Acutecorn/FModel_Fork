using System.Text;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Material;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CUE4Parse_Conversion.Formats.Materials;

/// <summary>
/// Preserve the original material export and supplement it with parsed parent,
/// parameter and shader graph data without changing texture export settings.
/// </summary>
internal static class CombinedMaterialJsonFormat
{
    private const int MaxParentDepth = 128;
    private const int MaxGraphPackages = 512;

    internal static ExportFile Build(CMaterialParams2 parameters, UMaterialInterface material, CancellationToken ct = default)
    {
        var json = JObject.FromObject(parameters);
        IEnumerable<UObject> assetExports = material.Owner?.GetExports() ?? new UObject[] { material };
        var raw = JArray.FromObject(assetExports);
        json.Add("AssetExports", raw);

        var warnings = new JArray();
        var parents = new JArray();
        var graphSources = new List<(IPackage? Package, JArray Exports)> { (material.Owner, raw) };
        var layers = new List<JObject>();
        var seenParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { material.GetPathName() };
        var current = material;
        var status = "Complete";
        while (current is UMaterialInstance instance)
        {
            ct.ThrowIfCancellationRequested();
            if (parents.Count >= MaxParentDepth)
            {
                status = "DepthLimitReached";
                break;
            }

            UMaterialInterface? parent;
            try
            {
                if (instance.Parent == null || instance.Parent.IsNull ||
                    !instance.Parent.TryLoad<UMaterialInterface>(out parent) || parent == null)
                {
                    status = "ParentUnavailable";
                    warnings.Add($"Parent of {current.GetPathName()} could not be loaded.");
                    break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                status = "ParentUnavailable";
                warnings.Add($"Parent of {current.GetPathName()}: {ex.Message}");
                break;
            }

            if (!seenParents.Add(parent.GetPathName()))
            {
                status = "ParentCycleDetected";
                warnings.Add($"Repeated parent: {parent.GetPathName()}");
                break;
            }

            var parentRaw = ReadPackageExports(parent, warnings);
            var local = ReadLocalParameters(parent, warnings);
            if (local != null)
                layers.Add(local);
            parents.Add(new JObject
            {
                ["Name"] = parent.Name,
                ["Type"] = parent.ExportType,
                ["ObjectPath"] = parent.GetPathName(),
                ["AssetExports"] = parentRaw,
                ["LocalParameters"] = (JToken?)local ?? JValue.CreateNull(),
                ["ShaderGraph"] = BuildShaderGraph(parentRaw)
            });
            graphSources.Add((parent.Owner, parentRaw));
            current = parent;
        }

        var inherited = EmptyParameterMap();
        // The list is nearest-parent first; apply base defaults before nearer overrides.
        for (var i = layers.Count - 1; i >= 0; i--)
            ApplyParameters(inherited, layers[i]);
        var effective = (JObject)inherited.DeepClone();
        var childLocal = ReadLocalParameters(material, warnings);
        if (childLocal != null)
            ApplyParameters(effective, childLocal);

        json.Add("ParentChainStatus", status);
        json.Add("ParentMaterials", parents);
        json.Add("InheritedParameters", inherited);
        json.Add("EffectiveParameters", effective);
        json.Add("ShaderGraph", BuildShaderGraph(raw));
        json.Add("GraphDependencies", ReadGraphDependencies(graphSources, warnings, ct));
        json.Add("MaterialDataWarnings", warnings);
        return new ExportFile("json", Encoding.UTF8.GetBytes(json.ToString(Formatting.Indented)));
    }

    private static JArray ReadPackageExports(UObject material, JArray warnings)
    {
        try
        {
            return JArray.FromObject(material.Owner?.GetExports() ?? new UObject[] { material });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Do not discard already exported instance data if a parent package is partially unreadable.
            warnings.Add($"Could not serialize package of {material.GetPathName()}: {ex.Message}");
            try { return JArray.FromObject(new UObject[] { material }); }
            catch (Exception fallback) when (fallback is not OperationCanceledException)
            {
                warnings.Add($"Could not serialize {material.GetPathName()}: {fallback.Message}");
                return new JArray();
            }
        }
    }

    private static JObject EmptyParameterMap() => new()
    {
        ["Textures"] = new JObject(), ["Colors"] = new JObject(),
        ["Scalars"] = new JObject(), ["Switches"] = new JObject()
    };

    private static JObject? ReadLocalParameters(UMaterialInterface material, JArray warnings)
    {
        try
        {
            // Read one layer at a time: no recursive GetParams call on a malformed/cyclic parent chain.
            var data = new CMaterialParams2();
            material.GetParams(data, EMaterialDepth.TopLayerOnly);
            // Preserve the CUE4Parse name-based maps, including cached defaults and texture aliases.
            return JObject.FromObject(new { data.Textures, data.Colors, data.Scalars, data.Switches });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add($"Could not read parameters of {material.GetPathName()}: {ex.Message}");
            return null;
        }
    }

    private static void ApplyParameters(JObject destination, JObject layer)
    {
        foreach (var section in layer.Properties())
        {
            if (destination[section.Name] is not JObject target || section.Value is not JObject source)
                continue;
            foreach (var parameter in source.Properties())
                target[parameter.Name] = parameter.Value.DeepClone();
        }
    }

    internal static JObject BuildShaderGraph(JArray exports)
    {
        var nodes = new JArray();
        var editorData = new JArray();
        var outputs = new JArray();
        foreach (var entry in exports.OfType<JObject>())
        {
            var type = (string?)entry["Type"] ?? "";
            if (type.StartsWith("MaterialExpression", StringComparison.OrdinalIgnoreCase))
                nodes.Add(entry.DeepClone()); // Includes pin references, masks, indices, constants, and coordinates if serialized.
            else if (type.StartsWith("MaterialGraph", StringComparison.OrdinalIgnoreCase) ||
                     type.Contains("EditorOnlyData", StringComparison.OrdinalIgnoreCase))
                editorData.Add(entry.DeepClone());

            if (type is not "Material" && !type.Contains("EditorOnlyData", StringComparison.OrdinalIgnoreCase))
                continue;
            if (entry["Properties"] is not JObject properties)
                continue;
            var bindings = new JObject();
            foreach (var property in properties.Properties())
            {
                if (property.Value is JContainer container &&
                    container.Descendants().OfType<JProperty>().Any(p => p.Name is "Expression" or "ExpressionName"))
                    bindings.Add(property.Name, property.Value.DeepClone());
            }
            if (bindings.Count > 0)
                outputs.Add(new JObject { ["Owner"] = entry["Name"]?.DeepClone(), ["Inputs"] = bindings });
        }

        return new JObject
        {
            ["Status"] = nodes.Count > 0 ? "ExpressionsAvailable" :
                editorData.Count > 0 || outputs.Count > 0 ? "PartialGraphDataAvailable" : "NotAvailableInParsedPackage",
            ["ExpressionCount"] = nodes.Count,
            ["Nodes"] = nodes,
            ["EditorDataExports"] = editorData,
            ["MaterialOutputBindings"] = outputs
        };
    }

    private static bool IsGraphReference(string objectName)
    {
        var separator = objectName.IndexOf('\'');
        var type = separator >= 0 ? objectName[..separator] : objectName;
        return type.StartsWith("MaterialFunction", StringComparison.OrdinalIgnoreCase) ||
               type.StartsWith("MaterialLayer", StringComparison.OrdinalIgnoreCase) ||
               type.StartsWith("MaterialExpression", StringComparison.OrdinalIgnoreCase) ||
               type.StartsWith("MaterialGraph", StringComparison.OrdinalIgnoreCase) ||
               type.Contains("MaterialEditorOnlyData", StringComparison.OrdinalIgnoreCase) ||
               type.Equals("MaterialParameterCollection", StringComparison.OrdinalIgnoreCase);
    }

    private static JObject ReadGraphDependencies(List<(IPackage? Package, JArray Exports)> sources,
        JArray warnings, CancellationToken ct)
    {
        var packages = new JArray();
        var unresolved = new JArray();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
            if (source.Package != null)
                visited.Add(source.Package.Name);

        // Serialized hard references retain the package path and export index.
        // Follow only graph-related packages; textures and unrelated assets remain references.
        for (var i = 0; i < sources.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (package, exports) = sources[i];
            foreach (var reference in exports.Descendants().OfType<JObject>())
            {
                ct.ThrowIfCancellationRequested();
                if (reference["ObjectName"]?.Type != JTokenType.String || reference["ObjectPath"]?.Type != JTokenType.String)
                    continue;
                var name = (string)reference["ObjectName"]!;
                var path = (string)reference["ObjectPath"]!;
                if (!IsGraphReference(name) || path.StartsWith("/Script/", StringComparison.OrdinalIgnoreCase))
                    continue;
                var dot = path.LastIndexOf('.');
                var packagePath = dot > 0 && int.TryParse(path[(dot + 1)..], out _) ? path[..dot] : path;
                if (visited.Contains(packagePath) || !attempted.Add(packagePath))
                    continue;
                if (packages.Count >= MaxGraphPackages)
                {
                    warnings.Add($"Graph package limit reached ({MaxGraphPackages}). Remaining graph dependencies were not traversed.");
                    return new JObject { ["Packages"] = packages, ["UnresolvedReferences"] = unresolved, ["Status"] = "LimitReached" };
                }

                try
                {
                    if (package?.Provider == null || !package.Provider.TryLoadPackage(packagePath, out var dependency))
                    {
                        unresolved.Add(new JObject { ["ObjectName"] = name, ["ObjectPath"] = path, ["Reason"] = "Package unavailable" });
                        continue;
                    }
                    if (!visited.Add(dependency.Name))
                        continue;
                    var dependencyRaw = JArray.FromObject(dependency.GetExports());
                    packages.Add(new JObject
                    {
                        ["Package"] = dependency.Name,
                        ["ReferencedBy"] = package.Name,
                        ["AssetExports"] = dependencyRaw,
                        ["ShaderGraph"] = BuildShaderGraph(dependencyRaw)
                    });
                    sources.Add((dependency, dependencyRaw));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    unresolved.Add(new JObject { ["ObjectName"] = name, ["ObjectPath"] = path, ["Reason"] = ex.Message });
                }
            }
        }
        return new JObject
        {
            ["Packages"] = packages,
            ["UnresolvedReferences"] = unresolved,
            ["Status"] = unresolved.Count > 0 ? "SomeReferencesUnavailable" : "ParsedReferencesTraversed"
        };
    }
}
