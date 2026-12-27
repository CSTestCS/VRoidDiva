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

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void UnusualStockPhysicsCannotMakeChainsRunAway(string sample)
    {
        // A belt-like stock chain (Rin's baseline made hair and skirts stretch without end).
        var wild = new MikuMikuLibrary.Objects.Extra.Parameters.OsageSkinParameter
        {
            Name = "c_belt_osg", Force = 1.5f, ForceGain = 4, AirResistance = 0, Friction = 0, Stiffness = 0,
            HingeY = 0, HingeZ = 0, MoveCancel = 3, RotationY = 2, RotationZ = 2, CollisionType = 3, CollisionRadius = 5
        };
        for (int i = 0; i < 4; i++)
            wild.Nodes.Add(new MikuMikuLibrary.Objects.Extra.Parameters.OsageNodeParameter
                { Weight = 500, InertialCancel = -2, HingeYMin = 0, HingeYMax = 0, HingeZMin = 0, HingeZMax = 0 });
        Assert.False(VRoidDiva.Game.GameData.IsPlausibleOsage(wild));

        var result = new AvatarConverter(VrmModel.Load(Samples.PathOf(sample)), SyntheticGame.Create(wild),
            new ConvertOptions { ObjectSetName = "MIKITM8001", MaxTextureSize = 64 }, mOutput.WriteLine).Convert();
        Assert.All(result.SkinParameters.Parameters, p =>
        {
            Assert.InRange(p.Force, 0.002f, 0.05f);
            Assert.InRange(p.AirResistance, 0.05f, 1);
            Assert.InRange(p.Friction, 0.1f, 1);
            Assert.InRange(p.MoveCancel, 0, 0.5f);
            Assert.Equal(0, p.RotationY);
            Assert.Equal(0u, p.CollisionType);
            Assert.All(p.Nodes, n =>
            {
                Assert.InRange(n.Weight, 0.01f, 3 * 3);
                Assert.InRange(n.InertialCancel, 0, 1);
                Assert.True(n.HingeYMax >= 1 && n.HingeZMax >= 1, $"{p.Name} hinge {n.HingeYMax}");
            });
        });
    }
}
