using System.Numerics;
using MikuMikuLibrary.Archives;
using MikuMikuLibrary.Databases;
using MikuMikuLibrary.Extensions;
using MikuMikuLibrary.IO;
using MikuMikuLibrary.Objects;
using MikuMikuLibrary.Objects.Extra.Blocks;
using MikuMikuLibrary.Objects.Extra.Parameters;
using VRoidDiva.Convert;
using VRoidDiva.Game;
using VRoidDiva.Mod;
using VRoidDiva.Vrm;
using Xunit;
using Xunit.Abstractions;

namespace VRoidDiva.Tests;

public static class Samples
{
    // Real sample avatars; set VROIDDIVA_SAMPLES to a folder with .vrm files.
    public static string Directory =>
        Environment.GetEnvironmentVariable("VROIDDIVA_SAMPLES") ??
        Path.Combine(AppContext.BaseDirectory, "samples");

    public static IEnumerable<object[]> All()
    {
        if (!System.IO.Directory.Exists(Directory))
            yield break;
        foreach (string path in System.IO.Directory.GetFiles(Directory, "*.vrm").OrderBy(x => x))
            yield return new object[] { Path.GetFileName(path) };
    }

    public static string PathOf(string name) => Path.Combine(Directory, name);
}

public class EulerTests
{
    [Fact]
    public void ToEulerAnglesRoundTripsWithXyzOrder()
    {
        var random = new Random(1);
        for (int i = 0; i < 200; i++)
        {
            var axis = Vector3.Normalize(new Vector3((float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.5f,
                (float)random.NextDouble() - 0.5f));
            var q = Quaternion.CreateFromAxisAngle(axis, (float)(random.NextDouble() * 6 - 3));
            var rebuilt = GameSimulator.Euler(q.ToEulerAngles());
            var expected = Matrix4x4.CreateFromQuaternion(q);
            AssertMatrix(expected, rebuilt, 1e-4f);
        }
    }

    internal static void AssertMatrix(Matrix4x4 expected, Matrix4x4 actual, float tolerance, string what = "")
    {
        for (int r = 0; r < 4; r++)
        for (int c = 0; c < 4; c++)
        {
            float e = expected[r, c], a = actual[r, c];
            Assert.True(Math.Abs(e - a) <= tolerance, $"{what} [{r},{c}] expected {e} got {a}");
        }
    }
}

public class ConverterTests
{
    private readonly ITestOutputHelper mOutput;

    public ConverterTests(ITestOutputHelper output) => mOutput = output;

    private (VrmModel Model, GameData Game, ConvertResult Result) Convert(string sample)
    {
        var model = VrmModel.Load(Samples.PathOf(sample));
        var game = SyntheticGame.Create();
        var result = new AvatarConverter(model, game, new ConvertOptions { ObjectSetName = "MIKITM8001", MaxTextureSize = 256 },
            mOutput.WriteLine).Convert();
        foreach (string note in result.Notes)
            mOutput.WriteLine("note: " + note);
        return (model, game, result);
    }

    private static Dictionary<string, Matrix4x4> RestPose(GameData game) =>
        game.Bones.Where(x => !x.Value.IsEx).ToDictionary(x => x.Key, x => x.Value.BindPose, StringComparer.OrdinalIgnoreCase);

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void RestPoseLeavesTheMeshUnchanged(string sample)
    {
        var (_, game, result) = Convert(sample);
        var simulator = new GameSimulator(result.Body.Skin, RestPose(game));

        foreach (var bone in result.Body.Skin.Bones)
            EulerTests.AssertMatrix(Matrix4x4.Identity, simulator.SkinMatrix(bone), 2e-3f, bone.Name);

        Assert.True(result.MappedBones > 20, $"only {result.MappedBones} bones mapped");
    }

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void AvatarIsScaledToTheStockHeadHeightAndKeepsItsProportions(string sample)
    {
        var (model, game, result) = Convert(sample);
        var skin = result.Body.Skin;
        var simulator = new GameSimulator(skin, RestPose(game));

        Vector3 Position(string name) => simulator.World(name).Translation;

        Assert.Equal(game.Bones["j_kao_wj"].Position.Y, Position("vrd_head").Y, 3);

        // Upper arm length is the avatar's own (scaled), not the stock character's.
        float vrmArm = Vector3.Distance(model.Nodes[model.Human("leftUpperArm")].Position, model.Nodes[model.Human("leftLowerArm")].Position);
        float divaArm = Vector3.Distance(Position("vrd_leftUpperArm"), Position("vrd_leftLowerArm"));
        Assert.Equal(vrmArm * result.Scale, divaArm, 3);
    }

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void ArmFollowsTheStockArmRotationAroundTheAvatarsOwnShoulder(string sample)
    {
        var (_, game, result) = Convert(sample);
        var rest = RestPose(game);
        var restSimulator = new GameSimulator(result.Body.Skin, rest);

        // Rotate the stock upper arm (and everything below it) by 50° around its own joint.
        var delta = Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(0.3f, 0.2f, 1)), 50 * MathF.PI / 180);
        var pivot = game.Bones["j_kata_l_wj_cu"].Position;
        var deltaMatrix = Matrix4x4.CreateTranslation(-pivot) * Matrix4x4.CreateFromQuaternion(delta) * Matrix4x4.CreateTranslation(pivot);
        var pose = new Dictionary<string, Matrix4x4>(rest, StringComparer.OrdinalIgnoreCase);
        foreach (string name in new[] { "j_kata_l_wj_cu", "j_ude_l_wj", "kl_te_l_wj" })
            pose[name] = rest[name] * deltaMatrix;

        var posed = new GameSimulator(result.Body.Skin, pose);

        var shoulder = restSimulator.World("vrd_leftUpperArm").Translation;
        var hand = restSimulator.World("vrd_leftHand").Translation;
        var expectedHand = shoulder + Vector3.Transform(hand - shoulder, delta);

        Assert.True(Vector3.Distance(shoulder, posed.World("vrd_leftUpperArm").Translation) < 1e-4f, "shoulder moved");
        Assert.True(Vector3.Distance(expectedHand, posed.World("vrd_leftHand").Translation) < 2e-3f,
            $"hand at {posed.World("vrd_leftHand").Translation}, expected {expectedHand}");

        // A vertex bound to the upper arm moves with exactly the stock rotation delta.
        var upperArm = result.Body.Skin.Bones.First(x => x.Name == "vrd_leftUpperArm");
        var point = shoulder + new Vector3(0.05f, -0.02f, 0.01f);
        var moved = Vector3.Transform(point, posed.SkinMatrix(upperArm));
        Assert.True(Vector3.Distance(shoulder + Vector3.Transform(point - shoulder, delta), moved) < 2e-3f);
    }

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void SpringBonesBecomeOsageChainsThatStartAtTheJoints(string sample)
    {
        var (model, game, result) = Convert(sample);
        Assert.True(result.OsageChains > 0, "no physics chains");

        var simulator = new GameSimulator(result.Body.Skin, RestPose(game));
        var osage = result.Body.Skin.Blocks.OfType<OsageBlock>().ToList();
        Assert.Equal(osage.Count, result.SkinParameters.Parameters.Count);

        foreach (var block in osage)
        {
            var parameter = result.SkinParameters.Parameters.Single(x => x.Name == block.ExternalName);
            Assert.Equal(block.Nodes.Count, parameter.Nodes.Count);
            Assert.All(block.Nodes, node => Assert.True(node.Length > 0));

            // Root and first node coincide.
            Assert.True(Vector3.Distance(simulator.World(block.Name).Translation, simulator.World(block.Nodes[0].Name).Translation) < 1e-4f);
        }
    }

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void JawOpeningReproducesTheMouthBlendShape(string sample)
    {
        var (model, game, result) = Convert(sample);
        if (!model.Expressions.TryGetValue("aa", out var binds) || binds.Count == 0)
            return; // sample without mouth shapes

        Assert.True(result.LipSync);
        var jaw = result.Body.Skin.Bones.First(x => x.Name == "vrd_jaw");
        Assert.Contains(result.Body.Meshes, mesh => mesh.SubMeshes.Any(s => s.BoneIndices.Any(b => result.Body.Skin.Bones[b] == jaw)));
    }

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void WritesAModThatReadsBack(string sample)
    {
        var model = VrmModel.Load(Samples.PathOf(sample));
        var game = SyntheticGame.Create();
        string mod = Path.Combine(Path.GetTempPath(), "vroiddiva-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var manifest = new AvatarManifest
            {
                Version = ModOutput.ManifestVersion, DisplayName = "テスト Avatar", Character = "MIKU", Slot = 3,
                ModuleId = 8003, ItemNumber = 8003, CostumeId = 503, ObjectSetName = "MIKITM8003"
            };
            ModOutput.FillTemplates(manifest, game);
            var result = new AvatarConverter(model, game, new ConvertOptions { ObjectSetName = manifest.ObjectSetName, MaxTextureSize = 256 }).Convert();
            ModOutput.WriteAvatarFiles(mod, manifest, result);
            ModOutput.WriteShared(mod, new[] { manifest });

            using var farc = BinaryFile.Load<FarcArchive>(Path.Combine(mod, "rom/objset/mikitm8003.farc"));
            Assert.Contains("mikitm8003_obj.bin", farc.FileNames);
            using var objStream = farc.Open("mikitm8003_obj.bin", EntryStreamMode.MemoryStream);
            var set = BinaryFile.Load<ObjectSet>(objStream.Source);
            Assert.Equal(2, set.Objects.Count);
            Assert.Equal(result.Body.Skin.Bones.Count, set.Objects[0].Skin.Bones.Count);
            Assert.Equal(result.Body.Skin.Blocks.Count, set.Objects[0].Skin.Blocks.Count);

            var objDb = BinaryFile.Load<ObjectDatabase>(Path.Combine(mod, "rom/objset/mod_obj_db.bin"));
            Assert.Equal("MIKITM8003", objDb.ObjectSets.Single().Name);
            var texDb = BinaryFile.Load<TextureDatabase>(Path.Combine(mod, "rom/objset/mod_tex_db.bin"));
            Assert.Equal(set.TextureIds.Count, texDb.Textures.Count);

            var skp = BinaryFile.Load<OsageSkinParameterSet>(Path.Combine(mod, $"rom/skin_param/ext_skp_{result.Body.Name.ToLowerInvariant()}.txt"));
            Assert.Equal(result.SkinParameters.Parameters.Count, skp.Parameters.Count);

            using var chritm = BinaryFile.Load<FarcArchive>(Path.Combine(mod, "rom/mod_chritm_prop.farc"));
            using var itemStream = chritm.Open("mikitm_tbl.txt", EntryStreamMode.MemoryStream);
            var items = TextTable.Parse(new BinaryReader(itemStream.Source).ReadBytes((int)itemStream.Source.Length));
            Assert.Equal("8003", items.Get("item.0.no"));
            Assert.Equal("MIKITM8003", items.Get("item.0.objset.0"));
            Assert.Equal("3", items.Get("item.0.data.obj.0.rpk"));
            Assert.Equal(result.Body.Name, items.Get("item.0.data.obj.0.uid"));
            Assert.Equal("503", items.Get("cos.0.id"));

            using var gm = BinaryFile.Load<FarcArchive>(Path.Combine(mod, "rom/mod_gm_module_tbl.farc"));
            using var moduleStream = gm.Open("gm_module_id.bin", EntryStreamMode.MemoryStream);
            var modules = TextTable.Parse(new BinaryReader(moduleStream.Source).ReadBytes((int)moduleStream.Source.Length));
            Assert.Equal("COS_504", modules.Get("module.0.cos"));
            Assert.Equal("8003", modules.Get("module.0.id"));
            Assert.Equal("1", modules.Get("module.data_list.length"));

            string names = File.ReadAllText(Path.Combine(mod, "rom/lang2/mod_str_array.toml"));
            Assert.Contains("module.8003 = \"テスト Avatar\"", names);
        }
        finally
        {
            if (Directory.Exists(mod))
                Directory.Delete(mod, true);
        }
    }
}

public class SettingsTests
{
    [Fact]
    public void ReadsTheOptionalSettingsFile()
    {
        string folder = Path.Combine(Path.GetTempPath(), "vroiddiva-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string vrm = Path.Combine(folder, "Sakura.vrm");
            Assert.Equal("Sakura", AvatarSettings.Load(vrm, "Sakura").Name);

            File.WriteAllText(Path.Combine(folder, "Sakura.txt"),
                "# comment\nname = Sakura (Summer)\ncharacter = rin\nlip_sync = off\ntexture_size = 1024\n");
            var settings = AvatarSettings.Load(vrm, "Sakura");
            Assert.Equal("Sakura (Summer)", settings.Name);
            Assert.Equal("RIN", settings.Character);
            Assert.Equal(0, settings.LipSync);
            Assert.Equal(1024, settings.MaxTextureSize);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
