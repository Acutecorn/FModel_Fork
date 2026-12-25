using System.Text;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Material;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CUE4Parse_Conversion.Formats.Materials;

/// <summary>
/// Preserve the resolved material JSON and append the original package exports
/// that FModel serializes for a right-click Properties export.
/// </summary>
internal static class CombinedMaterialJsonFormat
{
    internal static ExportFile Build(CMaterialParams2 parameters, UMaterialInterface material)
    {
        var json = JObject.FromObject(parameters);
        IEnumerable<UObject> assetExports = material.Owner?.GetExports() ?? new UObject[] { material };
        json.Add("AssetExports", JArray.FromObject(assetExports));
        return new ExportFile("json", Encoding.UTF8.GetBytes(json.ToString(Formatting.Indented)));
    }
}
