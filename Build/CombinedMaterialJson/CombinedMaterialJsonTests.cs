using System.Text;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Objects.UObject;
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
        // The fixture mesh's original references may target engine content not
        // shipped in the minimal fixture archives. Bind the known fixture material
        // explicitly so this test exercises the automatic mesh -> material path.
        var material = LoadExport<UMaterialInstanceConstant>(
            provider, "CUE4ParseFixtures/Content/Fixtures/Materials/MI_Fixture.uasset", "MI_Fixture");
        var package = material.Owner!;
        var exportIndex = package.GetExportIndex(material.Name);
        Assert.True(exportIndex >= 0, "Fixture material export was not found.");
        var materialReference = new FPackageIndex(package, exportIndex + 1);
        Assert.Same(material, materialReference.Load());
        Assert.NotEmpty(mesh.StaticMaterials);
        mesh.StaticMaterials[0].MaterialInterface = materialReference;

        var directory = Directory.CreateTempSubdirectory("combined-material-json-");
        try
        {
            var session = new ExportSession();
            session.Add(mesh);
            var ct = TestContext.Current.CancellationToken;
            var results = await session.RunAsync(directory.FullName,
                new ExportOptions(exportMaterials: true), ct: ct);
            var diagnostic = string.Join(Environment.NewLine,
                results.Select(result => $"{result.ObjectPath}: success={result.Success}, {result.Error}"));
            var meshResult = results.SingleOrDefault(result =>
                result.ObjectPath.EndsWith("." + mesh.Name, StringComparison.OrdinalIgnoreCase));
            Assert.True(meshResult is { Success: true }, "Mesh export failed:" + Environment.NewLine + diagnostic);

            var materialResult = results.SingleOrDefault(result =>
                result.ObjectPath.EndsWith("." + material.Name, StringComparison.OrdinalIgnoreCase));
            Assert.True(materialResult is { Success: true },
                "Mesh did not successfully export the assigned material:" + Environment.NewLine + diagnostic);
            var path = Assert.Single(materialResult!.DiskFilePaths!,
                file => file.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(material.Name + ".json", Path.GetFileName(path));
            var json = JObject.Parse(await File.ReadAllTextAsync(path, ct));
            Assert.IsType<JObject>(json["Textures"]);
            var rawExports = Assert.IsType<JArray>(json["AssetExports"]);
            Assert.Contains(rawExports.OfType<JObject>(), export => (string?)export["Name"] == material.Name);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
