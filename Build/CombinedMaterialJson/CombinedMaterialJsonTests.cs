using System.Text;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse_Conversion;
using CUE4Parse_Conversion.Formats.Materials;
using CUE4Parse_Conversion.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using static CUE4Parse.Tests.Fixtures.FixtureTestUtilities;

namespace CUE4Parse.Tests.Fixtures;

public class CombinedMaterialJsonTests
{
    [Theory]
    [InlineData(FixtureSerialization.Tagged)]
    [InlineData(FixtureSerialization.Unversioned)]
    public void CombinedJsonRetainsBothFormats(FixtureSerialization serialization)
    {
        using var provider = CreateMountedIoStoreProvider(serialization);
        var material = LoadExport<UMaterialInstanceConstant>(
            provider,
            "CUE4ParseFixtures/Content/Fixtures/Materials/MI_Fixture.uasset",
            "MI_Fixture");
        var parameters = new CMaterialParams2();
        material.GetParams(parameters, EMaterialDepth.TopLayerOnly);

        var original = new JsonMaterialFormat().Build(material.Name, parameters);
        var combined = CombinedMaterialJsonFormat.Build(parameters, material);
        Assert.Equal(original.Extension, combined.Extension);
        Assert.Equal(original.NameSuffix, combined.NameSuffix);

        var actual = JObject.Parse(Encoding.UTF8.GetString(combined.Data));
        var rawExports = Assert.IsType<JArray>(actual["AssetExports"]);
        Assert.True(JToken.DeepEquals(
            JArray.Parse(JsonConvert.SerializeObject(material.Owner!.GetExports())),
            rawExports));
        Assert.NotNull(rawExports.OfType<JObject>().Single(export =>
            (string?)export["Name"] == material.Name)["Properties"]?["Parent"]);

        Assert.True(actual.Remove("AssetExports"));
        Assert.True(JToken.DeepEquals(
            JObject.Parse(Encoding.UTF8.GetString(original.Data)), actual));
    }

    [Theory]
    [InlineData(FixtureSerialization.Tagged)]
    [InlineData(FixtureSerialization.Unversioned)]
    public async Task MeshExportWritesCombinedMaterialJson(FixtureSerialization serialization)
    {
        using var provider = CreateMountedIoStoreProvider(serialization);
        var mesh = LoadExport<UStaticMesh>(
            provider, "CUE4ParseFixtures/Content/Fixtures/Meshes/SM_Fixture.uasset", "SM_Fixture");
        var directory = Directory.CreateTempSubdirectory("combined-material-json-");
        try
        {
            var session = new ExportSession();
            session.Add(mesh);
            var results = await session.RunAsync(directory.FullName,
                new ExportOptions(exportMaterials: true));
            var jsonFiles = results.Where(result => result.Success)
                .SelectMany(result => result.DiskFilePaths ?? [])
                .Where(path => path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            Assert.NotEmpty(jsonFiles);
            foreach (var path in jsonFiles)
            {
                var json = JObject.Parse(await File.ReadAllTextAsync(path));
                Assert.IsType<JObject>(json["Textures"]);
                Assert.NotEmpty(Assert.IsType<JArray>(json["AssetExports"]));
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
