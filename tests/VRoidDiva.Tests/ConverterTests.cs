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

        // The torso, neck and head keep the avatar's own rest shape; the limbs turn to the stock rest pose.
        string[] limbs = { "Arm", "Hand", "Leg", "Foot", "Toes", "Thumb", "Index", "Middle", "Ring", "Little" };
        // (Physics bones, vrd_s.., rest in their draped shape; tested separately.)
        foreach (var bone in result.Body.Skin.Bones.Where(x => x.Name.StartsWith("vrd_") && !x.Name.StartsWith("vrd_s") &&
                                                             !limbs.Any(l => x.Name.Contains(l))))
            EulerTests.AssertMatrix(Matrix4x4.Identity, simulator.SkinMatrix(bone), 2e-3f, bone.Name);

        Assert.True(result.MappedBones > 20, $"only {result.MappedBones} bones mapped");
    }

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void LimbsTakeTheStockRestDirectionInsteadOfTheTPose(string sample)
    {
        var (model, game, result) = Convert(sample);
        var simulator = new GameSimulator(result.Body.Skin, RestPose(game));
        Vector3 P(string name) => simulator.World(name).Translation;

        foreach (var (avatarFrom, avatarTo, stockFrom, stockTo) in new[]
                 {
                     ("vrd_leftUpperArm", "vrd_leftLowerArm", "j_kata_l_wj_cu", "j_ude_l_wj"),
                     ("vrd_leftLowerArm", "vrd_leftHand", "j_ude_l_wj", "kl_te_l_wj"),
                     ("vrd_rightUpperArm", "vrd_rightLowerArm", "j_kata_r_wj_cu", "j_ude_r_wj"),
                     ("vrd_leftUpperLeg", "vrd_leftLowerLeg", "j_momo_l_wj", "j_sune_l_wj")
                 })
        {
            var avatar = Vector3.Normalize(P(avatarTo) - P(avatarFrom));
            var stock = Vector3.Normalize(game.Bones[stockTo].Position - game.Bones[stockFrom].Position);
            float angle = MathF.Acos(Math.Clamp(Vector3.Dot(avatar, stock), -1, 1)) * 180 / MathF.PI;
            Assert.True(angle < 1, $"{avatarFrom} points {angle:0.0} degrees away from the stock limb");
        }

        // The avatar's arm in the file is a T-pose: at the stock rest pose it hangs lower.
        var vrmArm = model.Nodes[model.Human("leftLowerArm")].World.Translation - model.Nodes[model.Human("leftUpperArm")].World.Translation;
        Assert.True(MathF.Abs(vrmArm.Y) < 0.5f * vrmArm.Length(), "sample arm is not a T-pose");
        Assert.True(P("vrd_leftLowerArm").Y < P("vrd_leftUpperArm").Y - 0.02f, "arm does not hang lower than a T-pose");

        // Lengths stay the avatar's own.
        Assert.Equal(Vector3.Distance(model.Nodes[model.Human("leftUpperArm")].World.Translation,
                model.Nodes[model.Human("leftLowerArm")].World.Translation) * result.Scale,
            Vector3.Distance(P("vrd_leftUpperArm"), P("vrd_leftLowerArm")), 3);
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
        // A vertex bound to the upper arm: first the rest-pose turn, then exactly the stock rotation delta.
        var atRest = Vector3.Transform(point, restSimulator.SkinMatrix(upperArm));
        var moved = Vector3.Transform(point, posed.SkinMatrix(upperArm));
        Assert.True(Vector3.Distance(shoulder + Vector3.Transform(atRest - shoulder, delta), moved) < 2e-3f);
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
    public void ProgramPathConvertsAndWritesTheSharedTables(string sample)
    {
        var game = SyntheticGame.Create();
        string mod = Path.Combine(Path.GetTempPath(), "vroiddiva-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(mod);
            var settings = new AvatarSettings { Name = "Test", MaxTextureSize = 256 };
            string vrm = Path.Combine(mod, Path.GetFileName(Samples.PathOf(sample))); // the converter writes beside it
            File.Copy(Samples.PathOf(sample), vrm);
            var manifest = Program.ConvertAvatar(vrm, settings, 3, game, mod);
            Assert.True(File.Exists(MaterialSettings.PathFor(vrm)));
            Assert.NotNull(manifest.ItemTableEntryName);
            Assert.NotEmpty(manifest.CoverItems);
            Assert.All(manifest.CoverItems, x => Assert.True(x.Number > 0));
            Assert.NotEmpty(ModOutput.WriteShared(mod, new[] { manifest }));

            // Stock-like encoding: triangle strips with restarts, one segment per triangle.
            Assert.Equal(2, manifest.Objects.Count);
            Assert.Null(manifest.BodyObjectName);

            // Reconverting with the same IDs keeps the placeholder item numbers.
            var again = Program.ConvertAvatar(vrm, settings, 3, game, mod, null, manifest);
            Assert.Equal(manifest.CoverItems.Select(x => x.Number), again.CoverItems.Select(x => x.Number));
        }
        finally
        {
            if (Directory.Exists(mod))
                Directory.Delete(mod, true);
        }
    }

    [Fact]
    public void SkirtsGetLighterPhysicsAndCollideWithTheHipsAndLegs()
    {
        const string sample = "VRM1_Constraint_Twist_Sample.vrm"; // the sample with a skirt
        if (!Samples.All().Any(x => (string)x[0] == sample))
            return;
        var model = VrmModel.Load(Samples.PathOf(sample));
        var game = SyntheticGame.Create();
        ConvertResult Run(PhysicsSettings physics) =>
            new AvatarConverter(model, game, new ConvertOptions { ObjectSetName = "MIKITM8003", MaxTextureSize = 64, Physics = physics }).Convert();

        var result = Run(new PhysicsSettings());
        var skirtParameters = result.SkinParameters.Parameters
            .Where(x => x.Collisions.Any(c => c.Bone0.Name == "vrd_leftUpperLeg")).ToList();
        Assert.NotEmpty(skirtParameters);

        foreach (var parameter in skirtParameters)
        {
            // The hips and both thighs are among the collisions, with a sensible size.
            foreach (string bone in new[] { "vrd_hips", "vrd_leftUpperLeg", "vrd_rightUpperLeg" })
            {
                var capsule = parameter.Collisions.FirstOrDefault(c => c.Bone0.Name == bone && c.Type == 2);
                Assert.NotNull(capsule);
                Assert.InRange(capsule.Radius / result.Scale, 0.03f, 0.25f);
            }
        }

        // Hair chains don't get the body capsules.
        Assert.Contains(result.SkinParameters.Parameters, x => x.Collisions.All(c => c.Bone0.Name != "vrd_leftUpperLeg"));

        // The settings scale weight, stiffness and collision size.
        var tuned = Run(new PhysicsSettings { SkirtWeight = 0.5f, SkirtStiffness = 1.5f, CollisionSize = 0.5f });
        var before = skirtParameters[0];
        var after = tuned.SkinParameters.Parameters.Single(x => x.Name == before.Name);
        Assert.Equal(before.Force * 0.5f, after.Force, 5);
        Assert.True(after.Stiffness > before.Stiffness || after.Stiffness == 0.9f);
        Assert.True(after.Collisions[0].Radius < before.Collisions[0].Radius);
    }

    [Fact]
    public void SkirtRestShapeIsDrapedOverItsCollisionsWithoutSplayingFlat()
    {
        const string sample = "VRM1_Constraint_Twist_Sample.vrm";
        if (!Samples.All().Any(x => (string)x[0] == sample))
            return;
        var model = VrmModel.Load(Samples.PathOf(sample));
        var game = SyntheticGame.Create();
        ConvertResult Run(PhysicsSettings physics) =>
            new AvatarConverter(model, game, new ConvertOptions { ObjectSetName = "MIKITM8003", MaxTextureSize = 64, Physics = physics }).Convert();

        var normal = Run(new PhysicsSettings());
        var big = Run(new PhysicsSettings { CollisionSize = 1.5f });
        Assert.True(big.BodyCapsules.Sum(x => x.Radius) > normal.BodyCapsules.Sum(x => x.Radius) * 1.4f);
        Assert.True(big.DrapedSegments > 0);

        static float Distance(Vector3 p, Vector3 a, Vector3 b)
        {
            var ab = b - a;
            float t = ab.LengthSquared() > 1e-10f ? Math.Clamp(Vector3.Dot(p - a, ab) / ab.LengthSquared(), 0, 1) : 0;
            return Vector3.Distance(p, a + t * ab);
        }

        int checks = 0, clear = 0;
        for (int c = 0; c < big.SkirtRest.Count; c++)
        {
            var chain = big.SkirtRest[c];
            for (int i = 0; i + 1 < chain.Count; i++)
            {
                // Never turned out flat: every segment still points down.
                var segment = Vector3.Normalize(chain[i + 1] - chain[i]);
                Assert.True(segment.Y < -0.2f, $"skirt segment {i} of chain {c} points {segment}");

                foreach (var (a, b, radius) in big.SkirtShapes[c].Where(x => Distance(chain[i], x.A, x.B) >= x.Radius))
                {
                    checks++;
                    if (Distance(chain[i + 1], a, b) >= radius)
                        clear++;
                }
            }
        }
        Assert.True(checks > 0);
        Assert.True(clear >= checks * 0.9f, $"{clear} of {checks} skirt joints rest outside the shapes they start outside of");

        // The mesh stays bound where it was modelled: only the physics rest shape changes.
        var bind = normal.Body.Skin.Bones.Where(x => x.Name.StartsWith("vrd_s")).ToDictionary(x => x.Name, x => x.InverseBindPoseMatrix);
        foreach (var bone in big.Body.Skin.Bones.Where(x => x.Name.StartsWith("vrd_s")))
            EulerTests.AssertMatrix(bind[bone.Name], bone.InverseBindPoseMatrix, 1e-4f, bone.Name);

        // A flare turns the whole skirt further out.
        var flared = Run(new PhysicsSettings { SkirtFlare = 20 });
        float Spread(ConvertResult r) => r.SkirtRest.Average(c => new Vector2(c[^1].X - c[0].X, c[^1].Z - c[0].Z).Length());
        Assert.True(Spread(flared) > Spread(normal) + 0.01f);
    }

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void VrmCollidersAreRecreatedAsTheyAre(string sample)
    {
        var model = VrmModel.Load(Samples.PathOf(sample));
        var game = SyntheticGame.Create();
        ConvertResult Run(float size) => new AvatarConverter(model, game,
            new ConvertOptions { ObjectSetName = "MIKITM8003", MaxTextureSize = 64, Physics = new PhysicsSettings { CollisionSize = size } }).Convert();
        var result = Run(1);
        var doubled = Run(2);

        var radii = model.SpringChains.SelectMany(x => x.Colliders).Select(x => x.Radius * result.Scale).Distinct().ToList();
        var fitted = result.BodyCapsules.Select(x => x.Radius).Concat(result.BustSpheres.Select(x => x.Radius)).ToList();
        foreach (var parameter in result.SkinParameters.Parameters)
        {
            Assert.InRange(parameter.Collisions.Count, 0, 12);
            foreach (var collision in parameter.Collisions)
            {
                // Each collision is one of the VRM's colliders (same size), a fitted hips/leg capsule or a breast.
                Assert.True(radii.Any(r => MathF.Abs(r - collision.Radius) < 1e-4f) || fitted.Any(r => MathF.Abs(r - collision.Radius) < 1e-4f),
                    $"{parameter.Name}: collision of radius {collision.Radius} is not one of the avatar's");
                Assert.True(collision.Type is 1u or 2u);
            }
        }

        // collision_size scales every shape (bigger shapes can also come into reach of more chains).
        var all = result.SkinParameters.Parameters.SelectMany(x => x.Collisions).ToList();
        if (all.Count > 0)
            Assert.Equal(all.Max(x => x.Radius) * 2, doubled.SkinParameters.Parameters.SelectMany(x => x.Collisions).Max(x => x.Radius), 3);
    }

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void MaterialSettingsFileControlsEachTexturesLook(string sample)
    {
        var model = VrmModel.Load(Samples.PathOf(sample));
        string dir = Path.Combine(Path.GetTempPath(), "vroiddiva-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "avatar.materials.txt");
            Assert.True(MaterialSettings.WriteMissing(path, model));
            Assert.False(MaterialSettings.WriteMissing(path, model)); // nothing new to add
            var defaults = MaterialSettings.Load(path);
            var keys = model.Materials.Select(x => MaterialSettings.KeyFor(model, x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            Assert.Equal(keys.Count, defaults.Looks.Count);

            // The written values are tuned to the model, and the conversion uses them.
            var game = SyntheticGame.Create();
            var plain = new AvatarConverter(model, game, new ConvertOptions { ObjectSetName = "MIKITM8003", MaxTextureSize = 64 }).Convert();
            var withFile = new AvatarConverter(model, game, new ConvertOptions { ObjectSetName = "MIKITM8003", MaxTextureSize = 64, Materials = defaults }).Convert();
            var tunedGloss = withFile.Body.Materials.Select(x => x.Specular.X).ToHashSet();
            foreach (var material in model.Materials.Where(m => m.BaseColorImage >= 0))
            {
                var look = defaults.For(MaterialSettings.KeyFor(model, material));
                Assert.Contains(tunedGloss, g => MathF.Abs(g - look.Gloss) < 1e-4f);
            }
            Assert.Equal(plain.Body.Materials.Select(x => x.ShaderName), withFile.Body.Materials.Select(x => x.ShaderName));

            // Edit the first texture's section: matte, darker, hair shader.
            string key = keys[0];
            string text = File.ReadAllText(path);
            int start = text.IndexOf($"[{key}]", StringComparison.Ordinal);
            int end = text.IndexOf("\n[", start + 1, StringComparison.Ordinal);
            string section = end < 0 ? text[start..] : text[start..end];
            string edited = System.Text.RegularExpressions.Regex.Replace(section, "gloss = .*", "gloss = 0  # matte");
            edited = edited.Replace("brightness = 1", "brightness = 0.5").Replace("shader = auto", "shader = hair");
            File.WriteAllText(path, text.Replace(section, edited));

            var changed = MaterialSettings.Load(path);
            Assert.NotEqual(defaults.Canonical(), changed.Canonical());
            var result = new AvatarConverter(model, game, new ConvertOptions { ObjectSetName = "MIKITM8003", MaxTextureSize = 64, Materials = changed }).Convert();
            var affected = model.Materials.Select((m, i) => (m, i)).Where(x => MaterialSettings.KeyFor(model, x.m).Equals(key, StringComparison.OrdinalIgnoreCase))
                .Select(x => x.m.Name).ToHashSet();
            foreach (var material in result.Body.Materials)
            {
                var before = withFile.Body.Materials.Single(x => x.Name == material.Name);
                if (affected.Contains(material.Name))
                {
                    Assert.Equal("HAIR", material.ShaderName);
                    Assert.Equal(0, material.Specular.X);
                    Assert.Equal(before.Diffuse.X * 0.5f, material.Diffuse.X, 4);
                }
                else
                    Assert.Equal((before.ShaderName, before.Specular, before.Diffuse), (material.ShaderName, material.Specular, material.Diffuse));
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void SettingsLinesCopiedFromTheReadmeWithTheirDescriptionsStillWork()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vroiddiva-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // A player's file, pasted from avatars/README.txt with the descriptions left in.
            File.WriteAllText(Path.Combine(dir, "2B.txt"), string.Join("\n",
                "",
                "",
                "    character = LUKA          which character the module belongs to:",
                "                              MIKU, RIN, LEN, LUKA, NERU, HAKU, KAITO, MEIKO, SAKINE, TETO",
                "",
                "Physics (1 = default, 0.5 = half, 2 = double):",
                "    skirt_weight = 0.3          how strongly skirts are pulled down",
                "    skirt_stiffness = 0.3       how strongly skirts spring back to their shape",
                "    hair_weight = 1",
                "    hair_stiffness = 1",
                "    collision_size = 1.4        size of the hip and leg collisions skirts slide over",
                "                              (raise it if the skirt passes through the body)",
                "    name = My Avatar          the module name shown in the game",
                "    lip_sync = 0.8\t# a bit less",
                "    texture_size = 1024 # saves memory"));
            var settings = AvatarSettings.Load(Path.Combine(dir, "2B.vrm"), "2B");

            Assert.Equal("LUKA", settings.Character);
            Assert.Equal(0.3f, settings.Physics.SkirtWeight);
            Assert.Equal(0.3f, settings.Physics.SkirtStiffness);
            Assert.Equal(1.4f, settings.Physics.CollisionSize);
            Assert.Equal("My Avatar", settings.Name);
            Assert.Equal(0.8f, settings.LipSync);
            Assert.Equal(1024, settings.MaxTextureSize);
            // "Physics (1 = default, ...)" is a heading, reported rather than silently dropped.
            Assert.Contains(settings.Warnings, x => x.Contains("physics (1"));

            File.WriteAllText(Path.Combine(dir, "2B.txt"), "character = LUCA\nskirt_weight = light\n");
            var bad = AvatarSettings.Load(Path.Combine(dir, "2B.vrm"), "2B");
            Assert.Equal("MIKU", bad.Character);
            Assert.Contains(bad.Warnings, x => x.Contains("LUCA"));
            Assert.Contains(bad.Warnings, x => x.Contains("light"));

            // Material settings copied the same way.
            File.WriteAllText(Path.Combine(dir, "2B.materials.txt"), "[Body]\n    gloss = 0.3          shiny highlight\n    shader = hair     auto, skin...\n");
            var look = MaterialSettings.Load(Path.Combine(dir, "2B.materials.txt")).For("Body");
            Assert.Equal(0.3f, look.Gloss);
            Assert.Equal("hair", look.Shader);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void MaterialSettingsIgnoreBadValues()
    {
        string path = Path.Combine(Path.GetTempPath(), "vroiddiva-test-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(path, "gloss = 0.3\n[a]\nshader = plastic\ngloss = 5\nsharpness = x\nbrightness=0.8 # darker\n[b]\n");
        try
        {
            var settings = MaterialSettings.Load(path);
            Assert.Equal(2, settings.Looks.Count);
            var a = settings.For("A");
            Assert.Equal("auto", a.Shader);
            Assert.Equal(1, a.Gloss);
            Assert.Equal(0.5f, a.Sharpness);
            Assert.Equal(0.8f, a.Brightness);
            Assert.Equal(-1, settings.For("missing").Gloss);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void MouthBlendShapesAreExportedForTheRuntime(string sample)
    {
        var (model, game, result) = Convert(sample);
        Assert.DoesNotContain(result.Body.Skin.Bones, x => x.Name.Contains("jaw", StringComparison.OrdinalIgnoreCase));
        if (!model.Expressions.TryGetValue("aa", out var binds) || binds.Count == 0)
        {
            Assert.False(result.LipSync);
            return; // sample without mouth shapes
        }

        Assert.True(result.LipSync);
        Assert.NotEmpty(result.Morphs);
        foreach (var morph in result.Morphs)
        {
            // The runtime finds the mesh by its exact positions.
            Assert.Single(result.Body.Meshes, x => ReferenceEquals(x.Positions, morph.Positions));
            Assert.Equal(MorphMesh.ShapeCount, morph.Deltas.Length);
            Assert.All(morph.Deltas.Where(d => d != null), d => Assert.Equal(morph.Vertices.Length, d.Length));
        }

        // Every expression the avatar has is carried along (VRoid avatars have blink and joy at least).
        for (int k = 0; k < MorphMesh.ShapeCount; k++)
        {
            bool has = model.Expressions.TryGetValue(MorphMesh.Shapes[k], out var shapeBinds) && shapeBinds.Count > 0;
            if (k >= MorphMesh.VisemeCount && has &&
                result.Morphs.Any(m => m.Deltas[k] != null))
                Assert.True((result.ShapeMask & (1u << k)) != 0, MorphMesh.Shapes[k]);
            if ((result.ShapeMask & (1u << k)) != 0)
                Assert.Contains(result.Morphs, m => m.Deltas[k] != null);
        }

        // The stock face at rest: lips and eyelids at least, in the head's frame (a few cm from it).
        Assert.Contains(result.FaceRest, x => x.MotionIndex == 0x37);
        Assert.Contains(result.FaceRest, x => x.MotionIndex == 0x1D);
        Assert.All(result.FaceRest, x => Assert.InRange(new Vector3(x.Relative.M41, x.Relative.M42, x.Relative.M43).Length(), 0.001f, 0.25f));
        Assert.InRange(Vector3.Dot(result.HeadUp, result.HeadForward), -0.01f, 0.01f);

        // Stock eye bones to follow: the eye bones turn by themselves, no eye vertices.
        Assert.False(result.HasEyeVertices);
        Assert.All(result.Morphs, m => Assert.Empty(m.Eyes));

        // The 'A' deltas are the avatar's own blend shape, converted to DIVA space and scale.
        float largestA = result.Morphs.Where(x => x.Deltas[0] != null).SelectMany(x => x.Deltas[0]).Max(x => x.Length());
        var aBind = binds[0];
        var primitive = model.Primitives.First(x => x.Mesh == aBind.Mesh && aBind.MorphIndex < x.MorphDeltas.Count);
        float largestVrm = model.Primitives.Where(x => x.Mesh == aBind.Mesh)
            .SelectMany(x => x.MorphDeltas[aBind.MorphIndex]).Max(x => x.Length()) * aBind.Weight;
        Assert.InRange(largestA, largestVrm * result.Scale * 0.5f, largestVrm * result.Scale * binds.Count * 1.01f + 1e-6f);
    }

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void EyesWithoutStockEyeBonesTurnTheirVertices(string sample)
    {
        var model = VrmModel.Load(Samples.PathOf(sample));
        var game = SyntheticGame.Create();
        foreach (string eye in new[] { "kl_eye_l_wj", "kl_eye_r_wj" })
            game.Bones.Remove(eye);
        var result = new AvatarConverter(model, game, new ConvertOptions { ObjectSetName = "MIKITM8001", MaxTextureSize = 256 },
            mOutput.WriteLine).Convert();

        // The vertices skinned to the VRM eye bones turn at runtime, about the eye centres
        // (a few centimetres apart, at head height).
        if (model.Human("leftEye") >= 0 && !model.LooksWithExpressions)
        {
            Assert.True(result.HasEyeVertices);
            var eyes = result.Morphs.SelectMany(m => m.Eyes.Select(e => (m, e))).ToList();
            Assert.Contains(eyes, x => x.e.Side == 0);
            Assert.Contains(eyes, x => x.e.Side == 1);
            float apart = Vector3.Distance(result.EyeCenters[0], result.EyeCenters[1]);
            Assert.InRange(apart, 0.015f, 0.12f);
            Assert.InRange(result.EyeCenters[0].Y, 1.2f, 1.7f);
            foreach (var (m, e) in eyes)
            {
                Assert.InRange(e.Weight, 0.01f, 1.0001f);
                var p = m.Positions[m.Vertices[e.Slot]];
                Assert.True(Vector3.Distance(p, result.EyeCenters[e.Side]) < 0.1f, $"eye vertex {p} far from {result.EyeCenters[e.Side]}");
            }
            // The head's rest rotation is a rotation.
            var h = result.HeadRotation;
            var x = new Vector3(h[0], h[1], h[2]);
            var y = new Vector3(h[3], h[4], h[5]);
            Assert.InRange(x.Length(), 0.999f, 1.001f);
            Assert.InRange(Vector3.Dot(x, y), -0.001f, 0.001f);
        }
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
            Assert.Single(manifest.CoverItems);
            manifest.CoverItems[0].Number = 8404;
            var result = new AvatarConverter(model, game, new ConvertOptions { ObjectSetName = manifest.ObjectSetName, MaxTextureSize = 256 }).Convert();
            Assert.All(result.Body.Meshes.SelectMany(x => x.SubMeshes), sub =>
            {
                Assert.Equal(PrimitiveType.TriangleStrip, sub.PrimitiveType);
                Assert.Equal(0, (sub.Indices.Length + 1) % 4);
                for (int i = 3; i < sub.Indices.Length; i += 4)
                    Assert.Equal(0xFFFFFFFFu, sub.Indices[i]);
            });
            Assert.All(result.Body.Meshes, mesh =>
            {
                Assert.NotNull(mesh.Tangents);
                Assert.All(mesh.Tangents, t => Assert.InRange(new Vector3(t.X, t.Y, t.Z).Length(), 0.99f, 1.01f));
            });
            var ids = new IdAllocator();
            var stockDb = new ObjectDatabase();
            var stockSet = new ObjectSetInfo { Name = "MIKITM000", Id = 4000 };
            stockSet.Objects.Add(new ObjectInfo { Name = "MIKITM000_BODY", Id = 30000 });
            stockDb.ObjectSets.Add(stockSet);
            ids.AddObjectDatabase(stockDb, true);
            var stockTex = new TextureDatabase();
            stockTex.Textures.Add(new TextureInfo { Name = "T", Id = 50000 });
            ids.AddTextureDatabase(stockTex, true);
            IdAllocator.AssignObjectIds(result, manifest, ids, 3);
            Assert.Equal(4001u, manifest.ObjectSetId);
            Assert.Equal(new uint[] { 30001, 30002 }, result.ObjectSet.Objects.Select(x => x.Id).ToArray());
            Assert.All(result.ObjectSet.TextureSet.Textures, t => Assert.True(t.Id > 50000 && t.Id < 50000 + 1000));
            Assert.All(result.ObjectSet.Objects.SelectMany(x => x.Materials).SelectMany(x => x.MaterialTextures)
                    .Where(t => t.TextureId != 0xFFFFFFFF), // empty slots
                t => Assert.Contains(t.TextureId, result.ObjectSet.TextureIds));
            ModOutput.WriteAvatarFiles(mod, manifest, result);
            ModOutput.WriteShared(mod, new[] { manifest });

            using var farc = BinaryFile.Load<FarcArchive>(Path.Combine(mod, "rom/objset/mikitm8003.farc"));
            Assert.Contains("mikitm8003_obj.bin", farc.FileNames);
            using var objStream = farc.Open("mikitm8003_obj.bin", EntryStreamMode.MemoryStream);
            var objBytes = ((MemoryStream)objStream.Source).ToArray();
            var set = BinaryFile.Load<ObjectSet>(new MemoryStream(objBytes));

            // The runtime recognises the face by its float positions as stored in the object file.
            foreach (var morph in result.Morphs)
                Assert.True(FindStrided(objBytes, morph.Positions), $"positions of {morph.Name} are not stored as plain floats");
            Assert.Equal(2, set.Objects.Count);
            Assert.Equal(result.Body.Skin.Bones.Count, set.Objects[0].Skin.Bones.Count);
            Assert.Equal(result.Body.Skin.Blocks.Count, set.Objects[0].Skin.Blocks.Count);

            var objDb = BinaryFile.Load<ObjectDatabase>(Path.Combine(mod, "rom/objset/mod_obj_db.bin"));
            Assert.Equal("MIKITM8003", objDb.ObjectSets.Single().Name);
            Assert.Equal(4001u, objDb.ObjectSets.Single().Id);
            Assert.Equal(new uint[] { 30001, 30002 }, objDb.ObjectSets.Single().Objects.Select(x => x.Id).ToArray());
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
            Assert.Equal("2", items.Get("cos.0.item.length"));
            Assert.Equal("8404", items.Get("cos.0.item.1"));
            Assert.Equal("8404", items.Get("item.1.no"));
            Assert.Equal("0", items.Get("item.1.sub_id")); // same item type as the stock head item it mirrors
            Assert.Equal("1", items.Get("item.1.data.obj.0.rpk"));
            Assert.Equal("MIKITM8003", items.Get("item.1.objset.0"));
            Assert.Equal(result.Dummy.Name, items.Get("item.1.data.obj.0.uid"));
            Assert.Equal("2", items.Get("item.length"));

            using var gm = BinaryFile.Load<FarcArchive>(Path.Combine(mod, "rom/mod_gm_module_tbl.farc"));
            using var moduleStream = gm.Open("gm_module_id.bin", EntryStreamMode.MemoryStream);
            var modules = TextTable.Parse(new BinaryReader(moduleStream.Source).ReadBytes((int)moduleStream.Source.Length));
            Assert.Equal("COS_504", modules.Get("module.0.cos"));
            Assert.Equal("8003", modules.Get("module.0.id"));
            Assert.Equal("1", modules.Get("module.data_list.length"));

            {
                Assert.Contains(ModOutput.MorphPath(manifest), manifest.Files);
                using var morph = new BinaryReader(File.OpenRead(Path.Combine(mod, ModOutput.MorphPath(manifest))));
                Assert.Equal(ModOutput.MorphMagic, morph.ReadUInt32());
                Assert.Equal(ModOutput.MorphVersion, morph.ReadInt32());
                Assert.Equal(8003, morph.ReadInt32());
                Assert.Equal(0, morph.ReadInt32()); // MIKU
                morph.ReadSingle();
                morph.ReadSingle();
                Assert.Equal(manifest.ObjectSetId, morph.ReadUInt32());
                Assert.Equal(MorphMesh.ShapeCount, morph.ReadInt32());
                morph.ReadBytes(9 * 4);
                Assert.Equal(result.HasEyeVertices ? 1 : 0, morph.ReadInt32());
                morph.ReadBytes(15 * 4);
                Assert.Equal(result.FaceRest.Count, morph.ReadInt32());
                morph.ReadBytes(result.FaceRest.Count * 13 * 4);
                var morphs = result.LipSync ? result.Morphs : new List<MorphMesh>();
                Assert.Equal(morphs.Count, morph.ReadInt32());
                foreach (var m in morphs)
                {
                    Assert.Equal(m.Positions.Length, morph.ReadInt32());
                    morph.ReadBytes(m.Positions.Length * 12);
                    Assert.Equal(m.Vertices.Length, morph.ReadInt32());
                    morph.ReadBytes(m.Vertices.Length * 4);
                    uint mask = morph.ReadUInt32();
                    Assert.Equal(m.Deltas.Select((d, k) => d != null ? 1u << k : 0u).Aggregate(0u, (a, b) => a | b), mask);
                    morph.ReadBytes(m.Vertices.Length * 12 * System.Numerics.BitOperations.PopCount(mask));
                    Assert.Equal(m.Eyes.Count, morph.ReadInt32());
                    morph.ReadBytes(m.Eyes.Count * 12);
                }

                Assert.Equal(result.Body.Id, morph.ReadUInt32());
                Assert.Equal(result.ExTableCount, morph.ReadInt32());
                Assert.Equal(0, morph.ReadInt32()); // no runtime retargeting
                Assert.Equal(morph.BaseStream.Length, morph.BaseStream.Position);

                // CI hands the file to the native lip sync test (tests/native/morph_test.c).
                string copyTo = Environment.GetEnvironmentVariable("VROIDDIVA_MORPH_OUT");
                if (!string.IsNullOrEmpty(copyTo))
                {
                    Directory.CreateDirectory(copyTo);
                    File.Copy(Path.Combine(mod, ModOutput.MorphPath(manifest)),
                        Path.Combine(copyTo, Path.GetFileNameWithoutExtension(sample) + ".vdm"), true);
                }
            }

            string names = File.ReadAllText(Path.Combine(mod, "rom/lang2/mod_str_array.toml"));
            Assert.Contains("module.8003 = \"テスト Avatar\"", names);
        }
        finally
        {
            if (Directory.Exists(mod))
                Directory.Delete(mod, true);
        }
    }

    /// <summary>True if the positions appear in the bytes as float3 at a fixed stride.</summary>
    private static bool FindStrided(byte[] bytes, Vector3[] positions)
    {
        byte[] Bytes(Vector3 v) => BitConverter.GetBytes(v.X).Concat(BitConverter.GetBytes(v.Y)).Concat(BitConverter.GetBytes(v.Z)).ToArray();
        bool At(int offset, Vector3 v) => offset >= 0 && offset + 12 <= bytes.Length && bytes.AsSpan(offset, 12).SequenceEqual(Bytes(v));

        for (int first = 0; first + 12 <= bytes.Length; first += 4)
        {
            if (!At(first, positions[0]))
                continue;
            for (int stride = 12; stride <= 256; stride += 4)
            {
                if (Enumerable.Range(0, positions.Length).All(i => At(first + i * stride, positions[i])))
                    return true;
            }
        }

        return false;
    }
}

public class GameArchiveTests
{
    [Fact]
    public void FilesInPlatformFoldersAreFoundByTheirRomPath()
    {
        var game = SyntheticGame.Create();
        game.AddFile("rom_ps4/rom/chritm_prop.farc", null);
        game.AddFile("rom_steam/rom/chritm_prop.farc", null);
        game.AddFile("rom_steam_dlc/rom/chritm_prop.farc", null);
        game.AddFile("rom_steam/rom/objset/obj_db.bin", null);
        game.AddFile("rom_steam_region/rom/lang2/str_array.toml", null);
        game.AddFile("rom_steam/rom/lang2/str_array.toml", null);
        game.AddFile("rom_steam/rom/skin_param/ext_skp_mikitm000.txt", null);

        Assert.Equal("rom_steam/rom/chritm_prop.farc", game.EntryOf("rom/chritm_prop.farc"));
        Assert.Equal("rom_steam_region/rom/lang2/str_array.toml", game.EntryOf("rom/lang2/str_array.toml"));
        Assert.True(game.HasFile("rom/skin_param/ext_skp_mikitm000.txt"));
        Assert.Equal("rom/objset/obj_db.bin", game.FindRomPath("obj_db.bin", "fallback"));
    }
}

public class DivaFileTests
{
    [Fact]
    public void DivaFileRoundTripsAndMatchesMikuMikuLibrary()
    {
        var plain = System.Text.Encoding.UTF8.GetBytes("module.0.chara=MIKU\nmodule.0.id=0\nmodule.data_list.length=1\n");
        var wrapped = GameData.Wrap(plain);
        Assert.True(GameData.IsWrapped(wrapped));
        Assert.Equal(plain, GameData.Unwrap(wrapped));

        // MikuMikuLibrary's own DIVAFILE reader agrees.
        using var decrypted = MikuMikuLibrary.Cryptography.DivafileDecryptor.DecryptToMemoryStream(new MemoryStream(wrapped));
        Assert.Equal(plain, decrypted.ToArray().Take(plain.Length).ToArray());
        Assert.Same(plain, GameData.Unwrap(plain));
    }
}

public class TextTableTests
{
    [Fact]
    public void TablesWithALongCommentHeaderAreText()
    {
        var header = string.Concat(Enumerable.Repeat("#---------------------------------------------\n# comment\n", 40));
        var bytes = System.Text.Encoding.UTF8.GetBytes("\uFEFF" + header + "module.0.chara=MIKU\nmodule.data_list.length=1\n");
        Assert.True(TextTable.LooksLikeText(bytes));
        var table = TextTable.Parse(bytes);
        Assert.Equal("MIKU", table.Get("module.0.chara"));
        Assert.Equal(1, table.GetInt("module.data_list.length"));

        Assert.False(TextTable.LooksLikeText(System.Text.Encoding.UTF8.GetBytes(header)));
        Assert.False(TextTable.LooksLikeText(new byte[] { 0x46, 0x41, 0, 0, 0x3D }));
    }
}

public class IdAllocatorTests
{
    private static byte[] Text(string s) => System.Text.Encoding.UTF8.GetBytes(s);

    [Fact]
    public void NewIdsAreFreeAndModuleIdsStayBelow2000()
    {
        var ids = new IdAllocator();
        ids.AddTable("gm_module_id.bin", Text("#header\nmodule.0.id=0\nmodule.1.id=1000\nmodule.2.id=1001\nmodule.data_list.length=3\n"), true);
        ids.AddTable("mdata_gm_module_id.bin", Text("module.0.id=1003\n"), false); // another mod
        ids.AddTable("mikitm_tbl.txt", Text("item.0.no=1\nitem.1.no=700\nitem.1.data.obj.0.rpk=1\ncos.0.id=0\ncos.1.id=150\ncos.1.item.0=700\n"), true);
        ids.AddTable("mikitm_tbl.txt", Text("item.0.no=701\ncos.0.id=151\n"), false);

        Assert.Equal(1002, ids.TakeModule());
        Assert.Equal(1004, ids.TakeModule());
        Assert.Equal(702, ids.TakeItem("MIK"));
        Assert.Equal(152, ids.TakeCostume("MIK"));
        Assert.Equal(1, ids.TakeItem("RIN"));

        Assert.False(ids.IsModuleFree(8003));
        Assert.False(ids.IsModuleFree(1003));
        Assert.True(ids.IsModuleFree(1500));
        Assert.False(ids.IsCostumeFree("MIK", 999));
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
