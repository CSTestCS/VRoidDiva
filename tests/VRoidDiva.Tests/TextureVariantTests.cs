using VRoidDiva.Convert;
using VRoidDiva.Vrm;
using Xunit;
using Xunit.Abstractions;

namespace VRoidDiva.Tests;

public class TextureVariantTests
{
    private readonly ITestOutputHelper mOutput;

    public TextureVariantTests(ITestOutputHelper output) => mOutput = output;

    private static string TempCopy(string sample, out string vrmPath)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vroiddiva-tex-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        vrmPath = Path.Combine(dir, sample);
        File.Copy(Samples.PathOf(sample), vrmPath);
        return dir;
    }

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void TextureFoldersHoldTheModelsTexturesAndPickAlternatives(string sample)
    {
        string dir = TempCopy(sample, out string vrmPath);
        try
        {
            var model = VrmModel.Load(vrmPath);
            var textures = TextureVariants.TexturesOf(model);
            if (textures.Count == 0)
                return;

            // First load: one folder per texture, each holding the model's own texture.
            Assert.Equal(textures.Count, TextureVariants.Prepare(vrmPath, model));
            Assert.Equal(0, TextureVariants.Prepare(vrmPath, model)); // never written twice
            string root = TextureVariants.FolderFor(vrmPath);
            foreach (var (image, key) in textures)
            {
                var files = Directory.GetFiles(Path.Combine(root, TextureVariants.FolderName(key)));
                Assert.Single(files);
                Assert.Equal(model.Document.GetImage(image).Data, File.ReadAllBytes(files[0]));
            }

            // Unchanged folders: nothing to replace, and the same signature every time.
            var materials = new MaterialSettings();
            Assert.Empty(TextureVariants.Choose(vrmPath, model, materials, new Random(1), mOutput.WriteLine));
            var (signature, random) = TextureVariants.Scan(vrmPath);
            Assert.False(random);
            Assert.Equal(signature, TextureVariants.Scan(vrmPath).Signature);

            // A second picture with its own material settings: both get picked over many starts.
            var (firstImage, firstKey) = textures[0];
            string folder = Path.Combine(root, TextureVariants.FolderName(firstKey));
            string original = Directory.GetFiles(folder)[0];
            string extra = Path.Combine(folder, "alternative" + Path.GetExtension(original));
            File.WriteAllBytes(extra, File.ReadAllBytes(original));
            File.WriteAllText(Path.Combine(folder, "alternative.txt"), "gloss = 0.7\ntransparency = opaque   # solid\nopacity = 0.5\n");

            var (changed, nowRandom) = TextureVariants.Scan(vrmPath);
            Assert.True(nowRandom);
            Assert.NotEqual(signature, changed);

            var picked = new HashSet<string>();
            var rng = new Random(7);
            for (int i = 0; i < 40; i++)
            {
                var choices = TextureVariants.Choose(vrmPath, model, materials, rng, null);
                Assert.True(choices.ContainsKey(firstImage));
                var choice = choices[firstImage];
                picked.Add(Path.GetFileName(choice.File));
                if (choice.File == extra)
                {
                    Assert.NotNull(choice.Look);
                    Assert.Equal(0.7f, choice.Look.Gloss);
                    Assert.Equal("opaque", choice.Look.Transparency);
                    Assert.Equal(0.5f, choice.Look.Opacity);
                }
                else
                    Assert.Null(choice.Look);
            }
            Assert.Equal(2, picked.Count);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void TransparencySettingsChangeTheMaterials(string sample)
    {
        var model = VrmModel.Load(Samples.PathOf(sample));
        var textures = TextureVariants.TexturesOf(model);
        if (textures.Count == 0)
            return;

        var path = Path.Combine(Path.GetTempPath(), "vroiddiva-mat-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            // Every texture: half see-through; one forced opaque.
            File.WriteAllText(path, string.Join("\n", textures.Select((t, i) =>
                $"[{t.Key}]\nopacity = 0.5\n" + (i == 0 ? "transparency = opaque\n" : ""))));
            var materials = MaterialSettings.Load(path);
            Assert.Equal(0.5f, materials.For(textures[0].Key).Opacity);
            Assert.Equal("opaque", materials.For(textures[0].Key).Transparency);

            var result = new AvatarConverter(model, SyntheticGame.Create(),
                new ConvertOptions { ObjectSetName = "MIKITM8001", MaxTextureSize = 64, Materials = materials }, mOutput.WriteLine).Convert();
            var textured = result.Body.Materials.Where(x => x.MaterialTextures[0].TextureId != 0xFFFFFFFF).ToList();
            Assert.NotEmpty(textured);
            Assert.All(textured, m =>
            {
                Assert.True(m.AlphaMaterial, m.Name);
                Assert.InRange(m.Diffuse.W, 0.49f, 0.51f);
                Assert.False(m.PunchThrough);
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void BreastsSwingOnlyWithinTheirRange(string sample)
    {
        var model = VrmModel.Load(Samples.PathOf(sample));
        var physics = new PhysicsSettings { BustRange = 12 };
        Assert.Equal(0.3f, new PhysicsSettings().HairWeight);
        Assert.Equal(0f, new PhysicsSettings().HairStiffness);

        var result = new AvatarConverter(model, SyntheticGame.Create(),
            new ConvertOptions { ObjectSetName = "MIKITM8001", MaxTextureSize = 64, Physics = physics }, mOutput.WriteLine).Convert();
        bool hasBust = model.SpringChains.Any(c => (c.Name + " " + string.Join(" ", c.Joints.Take(2).Select(j => model.Nodes[j.Node].Name)))
            .Contains("bust", StringComparison.OrdinalIgnoreCase));
        var limited = result.SkinParameters.Parameters.Where(p => p.Nodes.All(n => n.HingeYMax == 12 && n.HingeZMin == -12)).ToList();
        if (hasBust)
            Assert.NotEmpty(limited);
        else
            Assert.Empty(limited);
    }

    [Fact]
    public void PhysicsBaselineIsASkirtFromAnyModule()
    {
        static MikuMikuLibrary.Objects.Extra.Parameters.OsageSkinParameter Chain(string name, int nodes = 4)
        {
            var p = new MikuMikuLibrary.Objects.Extra.Parameters.OsageSkinParameter
                { Name = name, Force = 0.01f, AirResistance = 0.5f, Friction = 1, Stiffness = 0.1f };
            for (int i = 0; i < nodes; i++)
                p.Nodes.Add(new MikuMikuLibrary.Objects.Extra.Parameters.OsageNodeParameter { Weight = 1 });
            return p;
        }

        // Rin: the default costume has only a belt; another module has a skirt.
        var rin = new[]
        {
            ("ext_skp_rinitm001.txt", new List<MikuMikuLibrary.Objects.Extra.Parameters.OsageSkinParameter> { Chain("c_belt_osg"), Chain("c_hair_osg") }),
            ("ext_skp_rinitm010.txt", new List<MikuMikuLibrary.Objects.Extra.Parameters.OsageSkinParameter> { Chain("c_skirt_f_osg", 3), Chain("c_skirt_b_osg", 5) }),
            ("ext_skp_rinitm020.txt", new List<MikuMikuLibrary.Objects.Extra.Parameters.OsageSkinParameter> { Chain("c_skirt_osg", 9) }),
        };
        var (chosen, file) = VRoidDiva.Game.GameData.ChooseOsageBaseline(rin);
        Assert.Equal("c_skirt_b_osg", chosen.Name);
        Assert.Equal("ext_skp_rinitm010.txt", file);

        // No skirt anywhere: an ordinary chain, never the belt.
        var (other, _) = VRoidDiva.Game.GameData.ChooseOsageBaseline(rin.Take(1));
        Assert.Equal("c_hair_osg", other.Name);
    }

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void PhysicsNodesStayWithinWhatTheGameHandles(string sample)
    {
        var model = VrmModel.Load(Samples.PathOf(sample));
        var full = new AvatarConverter(model, SyntheticGame.Create(),
            new ConvertOptions { ObjectSetName = "MIKITM8001", MaxTextureSize = 64, MaxPhysicsNodes = 100000 }, null).Convert();
        int nodes = full.SkinParameters.Parameters.Sum(p => p.Nodes.Count);
        if (nodes < 8)
            return;

        int limit = nodes * 2 / 3;
        var capped = new AvatarConverter(model, SyntheticGame.Create(),
            new ConvertOptions { ObjectSetName = "MIKITM8001", MaxTextureSize = 64, MaxPhysicsNodes = limit }, mOutput.WriteLine).Convert();
        int kept = capped.SkinParameters.Parameters.Sum(p => p.Nodes.Count);
        mOutput.WriteLine($"{nodes} nodes, limit {limit}, kept {kept}");
        Assert.InRange(kept, 1, limit);
        Assert.Equal(full.OsageChains, capped.OsageChains); // chains are shortened, never dropped
        Assert.True(capped.Body.Skin.Bones.Count < full.Body.Skin.Bones.Count);
    }
}

public class StockMaterialTests
{
    [Fact]
    public void StockTextureSlotsNeverDropTheAvatarsAlpha()
    {
        var stock = new MikuMikuLibrary.Materials.Material { Name = "body", ShaderName = "SKIN" };
        stock.MaterialTextures[0] = new MikuMikuLibrary.Materials.MaterialTexture
            { Type = MikuMikuLibrary.Materials.MaterialTextureType.Color, TextureId = 5, IgnoreAlpha = true, AlphaBlend = 3 };
        var converted = new MikuMikuLibrary.Materials.Material { Name = "brow", ShaderName = "SKIN", PunchThrough = true };
        converted.MaterialTextures[0] = new MikuMikuLibrary.Materials.MaterialTexture
            { Type = MikuMikuLibrary.Materials.MaterialTextureType.Color, TextureId = 9 };

        var finished = VRoidDiva.Convert.MeshFinisher.FromStock(stock, converted);
        var slot = finished.MaterialTextures.First(x => x.TextureId == 9);
        Assert.False(slot.IgnoreAlpha);
        Assert.Equal(0u, slot.AlphaBlend);
        Assert.True(finished.PunchThrough);
    }
}

public class TunedMaterialTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper mOutput;
    public TunedMaterialTests(Xunit.Abstractions.ITestOutputHelper output) => mOutput = output;

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void NewMaterialSettingsMatchTheModel(string sample)
    {
        var model = VRoidDiva.Vrm.VrmModel.Load(Samples.PathOf(sample));
        string path = Path.Combine(Path.GetTempPath(), "vroiddiva-tuned-" + Guid.NewGuid().ToString("N") + ".materials.txt");
        try
        {
            Assert.True(VRoidDiva.Convert.MaterialSettings.WriteMissing(path, model));
            mOutput.WriteLine(File.ReadAllText(path));
            var settings = VRoidDiva.Convert.MaterialSettings.Load(path);
            foreach (var material in model.Materials)
            {
                var look = settings.For(VRoidDiva.Convert.MaterialSettings.KeyFor(model, material));
                Assert.InRange(look.Gloss, 0, 1);
                Assert.InRange(look.Opacity, 0, 1);
                Assert.True(look.OpacitySet);
            }

            // A material without shine (black or no matcap, rough) keeps the plain default.
            foreach (var material in model.Materials.Where(m => m.IsToon && m.MatcapImage < 0))
            {
                string shader = VRoidDiva.Convert.MaterialSettings.AutoShader(material.Name);
                Assert.Equal(VRoidDiva.Convert.MaterialLook.DefaultGloss(shader),
                    VRoidDiva.Convert.MaterialLook.FromModel(model, material, shader).Gloss, 2);
            }
            // See-through base colours become the opacity.
            foreach (var material in model.Materials.Where(m => m.BaseColor.W < 0.99f))
                Assert.Equal(material.BaseColor.W, VRoidDiva.Convert.MaterialLook.FromModel(model, material, "CLOTH").Opacity, 2);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public class BodyCollisionTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper mOutput;
    public BodyCollisionTests(Xunit.Abstractions.ITestOutputHelper output) => mOutput = output;

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void SkirtsFollowTheBodyAndTiesCollideWithTheBreasts(string sample)
    {
        var model = VRoidDiva.Vrm.VrmModel.Load(Samples.PathOf(sample));
        var result = new VRoidDiva.Convert.AvatarConverter(model, SyntheticGame.Create(),
            new VRoidDiva.Convert.ConvertOptions { ObjectSetName = "MIKITM8001", MaxTextureSize = 64 }, mOutput.WriteLine).Convert();

        // Skirt chains (those given the fitted hips capsule) follow the body and have thick joints.
        var hips = result.BodyCapsules.Select(c => c.Radius).ToList();
        foreach (var p in result.SkinParameters.Parameters.Where(p => p.Collisions.Any(c => hips.Any(r => MathF.Abs(r - c.Radius) < 1e-4f))))
        {
            Assert.True(p.MoveCancel >= 0.5f, $"{p.Name} move cancel {p.MoveCancel}");
            Assert.All(p.Nodes, n => Assert.True(n.Radius >= 0.025f * result.Scale - 1e-5f));
        }

        // Breasts get a collision sphere, which a chain hanging over the chest collides with,
        // but never the breasts themselves (their chains are limited by their swing range instead).
        if (result.BustSpheres.Count > 0)
        {
            var spheres = result.BustSpheres.Select(b => b.Radius).ToList();
            var bustChains = result.SkinParameters.Parameters.Where(p => p.Nodes.Count > 0 && p.Nodes.All(n => n.HingeYMax == 15)).ToList();
            Assert.NotEmpty(bustChains);
            Assert.All(bustChains, p => Assert.DoesNotContain(p.Collisions, c => spheres.Any(r => MathF.Abs(r - c.Radius) < 1e-4f)));
            Assert.All(result.BustSpheres, b => Assert.InRange(b.Radius, 0.01f, 0.2f));
            var bustRadii = result.BustSpheres.Select(b => b.Radius).ToList();
            mOutput.WriteLine($"chains colliding with the breasts: {result.SkinParameters.Parameters.Count(p => p.Collisions.Any(c => bustRadii.Any(r => MathF.Abs(r - c.Radius) < 1e-4f)))}");
        }
    }
}
