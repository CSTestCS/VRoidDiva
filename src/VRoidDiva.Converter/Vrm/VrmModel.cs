using System.Numerics;
using System.Text.Json.Nodes;

namespace VRoidDiva.Vrm;

public sealed class VrmNode
{
    public int Index;
    public string Name;
    public int Parent = -1;
    public List<int> Children = new();
    public Matrix4x4 Local = Matrix4x4.Identity;

    /// <summary>Rest-pose world transform (row-vector convention: world = local * parentWorld).</summary>
    public Matrix4x4 World = Matrix4x4.Identity;

    public Vector3 Position => World.Translation;
}

public enum AlphaMode
{
    Opaque,
    Mask,
    Blend
}

public sealed class VrmMaterial
{
    public string Name;
    public Vector4 BaseColor = Vector4.One;
    public int BaseColorImage = -1;
    public AlphaMode AlphaMode;
    public float AlphaCutoff = 0.5f;
    public bool DoubleSided;

    // Shine, for tuning the material settings: toon (MToon/unlit) materials shine through their
    // matcap texture; standard glTF materials through roughness and metalness.
    public bool IsToon;
    public int MatcapImage = -1;
    public Vector3 MatcapFactor = Vector3.One;
    public float Metallic = 1, Roughness = 1; // glTF defaults
}

/// <summary>A triangle list in rest-pose world space with up to 4 influences per vertex.</summary>
public sealed class VrmPrimitive
{
    public int Mesh; // glTF mesh index
    public int PrimitiveIndex; // index of the primitive inside its glTF mesh
    public int Node; // node that instantiates the mesh
    public string Name;
    public int Material;
    public Vector3[] Positions;
    public Vector3[] Normals;
    public Vector2[] TexCoords;
    public Vector4[] Colors;
    public int[] Joints; // 4 per vertex, node indices (-1 = unused)
    public float[] Weights; // 4 per vertex
    public uint[] Indices;

    /// <summary>Morph target position deltas (rest-pose world space), by morph index.</summary>
    public List<Vector3[]> MorphDeltas = new();
}

public sealed class MorphBind
{
    public int Mesh; // glTF mesh index
    public int MorphIndex;
    public float Weight; // 0..1
}

public sealed class SpringCollider
{
    public int Node;
    public Vector3 Offset; // in the collider node's local space
    public float Radius;
    public bool IsCapsule;
    public Vector3 Tail; // capsule end, collider node local space
}

public sealed class SpringJoint
{
    public int Node;
    public float Stiffness = 1;
    public float GravityPower;
    public Vector3 GravityDir = new(0, -1, 0);
    public float DragForce = 0.4f;
    public float HitRadius = 0.02f;
}

/// <summary>One linear chain of spring joints (VRM 0.x branching groups are split into chains).</summary>
public sealed class SpringChain
{
    public string Name;
    public List<SpringJoint> Joints = new();
    public List<SpringCollider> Colliders = new();
}

/// <summary>
/// The parts of a VRM (0.x or 1.0) avatar the converter needs: node hierarchy, humanoid map,
/// skinned geometry in rest pose, materials, blend shapes (expressions) and spring bones.
/// </summary>
public sealed class VrmModel
{
    public GltfDocument Document { get; private set; }
    public string SpecVersion { get; private set; } = "0.0";
    public string Title { get; private set; }
    public List<VrmNode> Nodes { get; } = new();
    public Dictionary<string, int> HumanBones { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<VrmMaterial> Materials { get; } = new();
    public List<VrmPrimitive> Primitives { get; } = new();

    /// <summary>Expressions by normalised name: "aa", "ih", "ou", "ee", "oh", "blink", ...</summary>
    public Dictionary<string, List<MorphBind>> Expressions { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<SpringChain> SpringChains { get; } = new();

    /// <summary>The avatar's eyes look around with blend shapes (lookAt type "expression"/"BlendShape") rather than eye bones.</summary>
    public bool LooksWithExpressions { get; private set; }

    public bool IsVrm0 => SpecVersion.StartsWith("0", StringComparison.Ordinal);

    public int Human(string name) => HumanBones.TryGetValue(name, out int node) ? node : -1;

    public static VrmModel Load(string filePath) => Load(GltfDocument.Load(filePath));

    public static VrmModel Load(GltfDocument document)
    {
        var model = new VrmModel { Document = document };
        var extensions = document.Json["extensions"] as JsonObject;

        if (extensions?["VRMC_vrm"] is JsonObject vrm1)
        {
            model.SpecVersion = vrm1["specVersion"]?.GetValue<string>() ?? "1.0";
            model.Title = vrm1["meta"]?["name"]?.GetValue<string>();
            model.LooksWithExpressions = string.Equals(vrm1["lookAt"]?["type"]?.GetValue<string>(), "expression", StringComparison.OrdinalIgnoreCase);
        }
        else if (extensions?["VRM"] is JsonObject vrm0)
        {
            model.SpecVersion = vrm0["specVersion"]?.GetValue<string>() ?? "0.0";
            model.Title = vrm0["meta"]?["title"]?.GetValue<string>();
            model.LooksWithExpressions = string.Equals(vrm0["firstPerson"]?["lookAtTypeName"]?.GetValue<string>(), "BlendShape", StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            throw new InvalidDataException("This file has no VRM extension. Export the model from VRoid Studio as .vrm.");
        }

        model.ReadNodes();
        model.ReadHumanoid(extensions);
        model.ReadMaterials();
        model.ReadPrimitives();
        model.ReadExpressions(extensions);
        model.ReadSprings(extensions);
        return model;
    }

    private void ReadNodes()
    {
        var nodes = Document.GetArray("nodes");
        for (int i = 0; i < nodes.Count; i++)
        {
            var json = nodes[i]!.AsObject();
            var node = new VrmNode { Index = i, Name = json["name"]?.GetValue<string>() ?? $"node{i}" };

            if (json["matrix"] is JsonArray matrix)
            {
                node.Local = GltfDocument.ReadMatrix(matrix.Select(x => x!.GetValue<float>()).ToArray(), 0);
            }
            else
            {
                var t = ReadVector3(json["translation"] as JsonArray, Vector3.Zero);
                var s = ReadVector3(json["scale"] as JsonArray, Vector3.One);
                var r = Quaternion.Identity;
                if (json["rotation"] is JsonArray rotation)
                {
                    r = new Quaternion(rotation[0]!.GetValue<float>(), rotation[1]!.GetValue<float>(),
                        rotation[2]!.GetValue<float>(), rotation[3]!.GetValue<float>());
                }

                node.Local = Matrix4x4.CreateScale(s) * Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(r)) *
                             Matrix4x4.CreateTranslation(t);
            }

            if (json["children"] is JsonArray children)
                node.Children.AddRange(children.Select(x => x!.GetValue<int>()));

            Nodes.Add(node);
        }

        foreach (var node in Nodes)
        foreach (int child in node.Children)
            Nodes[child].Parent = node.Index;

        foreach (var node in Nodes.Where(x => x.Parent < 0))
            ComputeWorld(node, Matrix4x4.Identity);

        void ComputeWorld(VrmNode node, Matrix4x4 parent)
        {
            node.World = node.Local * parent;
            foreach (int child in node.Children)
                ComputeWorld(Nodes[child], node.World);
        }
    }

    private static Vector3 ReadVector3(JsonArray array, Vector3 fallback) =>
        array == null
            ? fallback
            : new Vector3(array[0]!.GetValue<float>(), array[1]!.GetValue<float>(), array[2]!.GetValue<float>());

    private static Vector3 ReadVector3Object(JsonNode node, Vector3 fallback) =>
        node is JsonObject o
            ? new Vector3(o["x"]?.GetValue<float>() ?? 0, o["y"]?.GetValue<float>() ?? 0, o["z"]?.GetValue<float>() ?? 0)
            : fallback;

    private void ReadHumanoid(JsonObject extensions)
    {
        if (extensions["VRMC_vrm"]?["humanoid"]?["humanBones"] is JsonObject bones1)
        {
            foreach (var (name, value) in bones1)
            {
                int? node = value?["node"]?.GetValue<int>();
                if (node.HasValue)
                    HumanBones[name] = node.Value;
            }
        }
        else if (extensions["VRM"]?["humanoid"]?["humanBones"] is JsonArray bones0)
        {
            foreach (var bone in bones0.OfType<JsonObject>())
            {
                string name = bone["bone"]?.GetValue<string>();
                int? node = bone["node"]?.GetValue<int>();
                if (name != null && node is >= 0)
                    HumanBones[name] = node.Value;
            }
        }

        foreach (string required in new[] { "hips", "head", "leftUpperArm", "rightUpperArm" })
        {
            if (!HumanBones.ContainsKey(required))
                throw new InvalidDataException($"The VRM humanoid has no '{required}' bone.");
        }
    }

    private void ReadMaterials()
    {
        var textures = Document.GetArray("textures");
        foreach (var json in Document.GetArray("materials").OfType<JsonObject>())
        {
            var material = new VrmMaterial
            {
                Name = json["name"]?.GetValue<string>() ?? $"material{Materials.Count}",
                DoubleSided = json["doubleSided"]?.GetValue<bool>() ?? false,
                AlphaCutoff = json["alphaCutoff"]?.GetValue<float>() ?? 0.5f,
                AlphaMode = (json["alphaMode"]?.GetValue<string>() ?? "OPAQUE") switch
                {
                    "MASK" => AlphaMode.Mask,
                    "BLEND" => AlphaMode.Blend,
                    _ => AlphaMode.Opaque
                }
            };

            if (json["pbrMetallicRoughness"] is JsonObject pbr)
            {
                material.Metallic = pbr["metallicFactor"]?.GetValue<float>() ?? 1;
                material.Roughness = pbr["roughnessFactor"]?.GetValue<float>() ?? 1;
                if (pbr["baseColorFactor"] is JsonArray factor)
                {
                    material.BaseColor = new Vector4(factor[0]!.GetValue<float>(), factor[1]!.GetValue<float>(),
                        factor[2]!.GetValue<float>(), factor[3]!.GetValue<float>());
                }

                int? texture = pbr["baseColorTexture"]?["index"]?.GetValue<int>();
                if (texture is >= 0 && texture < textures.Count)
                    material.BaseColorImage = textures[texture.Value]?["source"]?.GetValue<int>() ?? -1;
            }

            var extensions = json["extensions"] as JsonObject;
            if (extensions?["KHR_materials_unlit"] != null)
                material.IsToon = true;
            if (extensions?["VRMC_materials_mtoon"] is JsonObject mtoon)
            {
                material.IsToon = true;
                if (mtoon["matcapFactor"] is JsonArray mc && mc.Count >= 3)
                    material.MatcapFactor = new Vector3(mc[0]!.GetValue<float>(), mc[1]!.GetValue<float>(), mc[2]!.GetValue<float>());
                int? matcap = mtoon["matcapTexture"]?["index"]?.GetValue<int>();
                if (matcap is >= 0 && matcap < textures.Count)
                    material.MatcapImage = textures[matcap.Value]?["source"]?.GetValue<int>() ?? -1;
            }

            // VRM 0.x: MToon settings live in the VRM extension, matched by material name.
            var vrm0 = (Document.Json["extensions"]?["VRM"]?["materialProperties"] as JsonArray)?
                .OfType<JsonObject>().FirstOrDefault(x => x["name"]?.GetValue<string>() == material.Name);
            if (vrm0 != null && (vrm0["shader"]?.GetValue<string>() ?? "").Contains("MToon", StringComparison.OrdinalIgnoreCase))
            {
                material.IsToon = true;
                int? sphere = vrm0["textureProperties"]?["_SphereAdd"]?.GetValue<int>();
                if (sphere is >= 0 && sphere < textures.Count)
                    material.MatcapImage = textures[sphere.Value]?["source"]?.GetValue<int>() ?? -1;
            }

            Materials.Add(material);
        }

        if (Materials.Count == 0)
            Materials.Add(new VrmMaterial { Name = "default" });
    }

    private void ReadPrimitives()
    {
        var meshes = Document.GetArray("meshes");
        var skins = Document.GetArray("skins");

        foreach (var node in Nodes)
        {
            var nodeJson = Document.GetArray("nodes")[node.Index]!.AsObject();
            int? meshIndex = nodeJson["mesh"]?.GetValue<int>();
            if (meshIndex == null)
                continue;

            int? skinIndex = nodeJson["skin"]?.GetValue<int>();
            int[] joints = null;
            Matrix4x4[] skinMatrices = null;

            if (skinIndex.HasValue)
            {
                var skin = skins[skinIndex.Value]!.AsObject();
                joints = skin["joints"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray();
                skinMatrices = new Matrix4x4[joints.Length];

                Matrix4x4[] inverseBinds = null;
                if (skin["inverseBindMatrices"] != null)
                {
                    var values = Document.ReadFloats(skin["inverseBindMatrices"]!.GetValue<int>(), out _);
                    inverseBinds = Enumerable.Range(0, joints.Length).Select(i => GltfDocument.ReadMatrix(values, i)).ToArray();
                }

                for (int i = 0; i < joints.Length; i++)
                    skinMatrices[i] = (inverseBinds?[i] ?? Matrix4x4.Identity) * Nodes[joints[i]].World;
            }

            var mesh = meshes[meshIndex.Value]!.AsObject();
            var primitives = mesh["primitives"]!.AsArray();

            for (int p = 0; p < primitives.Count; p++)
            {
                var prim = primitives[p]!.AsObject();
                int mode = prim["mode"]?.GetValue<int>() ?? 4;
                if (mode != 4)
                    continue; // triangles only

                var attributes = prim["attributes"]!.AsObject();
                if (attributes["POSITION"] == null)
                    continue;

                var positions = ToVector3(Document.ReadFloats(attributes["POSITION"]!.GetValue<int>(), out _));
                int count = positions.Length;

                var normals = attributes["NORMAL"] != null
                    ? ToVector3(Document.ReadFloats(attributes["NORMAL"]!.GetValue<int>(), out _))
                    : null;
                var texCoords = attributes["TEXCOORD_0"] != null
                    ? ToVector2(Document.ReadFloats(attributes["TEXCOORD_0"]!.GetValue<int>(), out _))
                    : new Vector2[count];

                Vector4[] colors = null;
                if (attributes["COLOR_0"] != null)
                {
                    var c = Document.ReadFloats(attributes["COLOR_0"]!.GetValue<int>(), out int components);
                    colors = new Vector4[count];
                    for (int i = 0; i < count; i++)
                    {
                        colors[i] = new Vector4(c[i * components], c[i * components + 1], c[i * components + 2],
                            components == 4 ? c[i * components + 3] : 1);
                    }
                }

                uint[] indices;
                if (prim["indices"] != null)
                    indices = Document.ReadInts(prim["indices"]!.GetValue<int>(), out _).Select(x => (uint)x).ToArray();
                else
                    indices = Enumerable.Range(0, count).Select(x => (uint)x).ToArray();

                var primitive = new VrmPrimitive
                {
                    Mesh = meshIndex.Value,
                    PrimitiveIndex = p,
                    Node = node.Index,
                    Name = mesh["name"]?.GetValue<string>() ?? node.Name,
                    Material = prim["material"]?.GetValue<int>() ?? 0,
                    TexCoords = texCoords,
                    Colors = colors,
                    Indices = indices,
                    Joints = new int[count * 4],
                    Weights = new float[count * 4]
                };

                Array.Fill(primitive.Joints, -1);

                // Per-vertex skinning matrix (rest pose), used to bring positions, normals and
                // morph deltas into rest-pose world space.
                var vertexMatrices = new Matrix4x4[count];

                if (joints != null && attributes["JOINTS_0"] != null && attributes["WEIGHTS_0"] != null)
                {
                    var j = Document.ReadInts(attributes["JOINTS_0"]!.GetValue<int>(), out _);
                    var w = Document.ReadFloats(attributes["WEIGHTS_0"]!.GetValue<int>(), out _);

                    for (int v = 0; v < count; v++)
                    {
                        float sum = 0;
                        for (int k = 0; k < 4; k++)
                            sum += Math.Max(0, w[v * 4 + k]);

                        var m = new Matrix4x4();
                        for (int k = 0; k < 4; k++)
                        {
                            float weight = sum > 0 ? Math.Max(0, w[v * 4 + k]) / sum : 0;
                            int joint = j[v * 4 + k];
                            if (weight <= 0 || joint < 0 || joint >= joints.Length)
                                continue;

                            primitive.Joints[v * 4 + k] = joints[joint];
                            primitive.Weights[v * 4 + k] = weight;
                            m += skinMatrices[joint] * weight;
                        }

                        if (sum <= 0)
                        {
                            primitive.Joints[v * 4] = node.Index;
                            primitive.Weights[v * 4] = 1;
                            m = node.World;
                        }

                        vertexMatrices[v] = m;
                    }
                }
                else
                {
                    for (int v = 0; v < count; v++)
                    {
                        primitive.Joints[v * 4] = node.Index;
                        primitive.Weights[v * 4] = 1;
                        vertexMatrices[v] = node.World;
                    }
                }

                primitive.Positions = new Vector3[count];
                primitive.Normals = new Vector3[count];
                for (int v = 0; v < count; v++)
                {
                    primitive.Positions[v] = Vector3.Transform(positions[v], vertexMatrices[v]);
                    var n = normals != null ? Vector3.TransformNormal(normals[v], vertexMatrices[v]) : Vector3.UnitY;
                    primitive.Normals[v] = n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : Vector3.UnitY;
                }

                if (prim["targets"] is JsonArray targets)
                {
                    foreach (var target in targets.OfType<JsonObject>())
                    {
                        var deltas = new Vector3[count];
                        if (target["POSITION"] != null)
                        {
                            var d = ToVector3(Document.ReadFloats(target["POSITION"]!.GetValue<int>(), out _));
                            for (int v = 0; v < count; v++)
                                deltas[v] = Vector3.TransformNormal(d[v], vertexMatrices[v]);
                        }

                        primitive.MorphDeltas.Add(deltas);
                    }
                }

                Primitives.Add(primitive);
            }
        }
    }

    private static Vector3[] ToVector3(float[] values)
    {
        var result = new Vector3[values.Length / 3];
        for (int i = 0; i < result.Length; i++)
            result[i] = new Vector3(values[i * 3], values[i * 3 + 1], values[i * 3 + 2]);
        return result;
    }

    private static Vector2[] ToVector2(float[] values)
    {
        var result = new Vector2[values.Length / 2];
        for (int i = 0; i < result.Length; i++)
            result[i] = new Vector2(values[i * 2], values[i * 2 + 1]);
        return result;
    }

    // VRM 0.x preset names → VRM 1.0 expression names.
    private static readonly Dictionary<string, string> sVrm0Presets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["a"] = "aa", ["i"] = "ih", ["u"] = "ou", ["e"] = "ee", ["o"] = "oh",
        ["blink"] = "blink", ["blink_l"] = "blinkLeft", ["blink_r"] = "blinkRight",
        ["joy"] = "happy", ["angry"] = "angry", ["sorrow"] = "sad", ["fun"] = "relaxed"
    };

    private void ReadExpressions(JsonObject extensions)
    {
        if (extensions["VRMC_vrm"]?["expressions"] is JsonObject expressions1)
        {
            foreach (string group in new[] { "preset", "custom" })
            {
                if (expressions1[group] is not JsonObject set)
                    continue;

                foreach (var (name, value) in set)
                {
                    var binds = new List<MorphBind>();
                    foreach (var bind in (value?["morphTargetBinds"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                    {
                        int node = bind["node"]?.GetValue<int>() ?? -1;
                        int? mesh = node >= 0 ? Document.GetArray("nodes")[node]?["mesh"]?.GetValue<int>() : null;
                        if (mesh == null)
                            continue;

                        binds.Add(new MorphBind
                        {
                            Mesh = mesh.Value,
                            MorphIndex = bind["index"]?.GetValue<int>() ?? 0,
                            Weight = bind["weight"]?.GetValue<float>() ?? 1
                        });
                    }

                    Expressions.TryAdd(name, binds);
                }
            }
        }
        else if (extensions["VRM"]?["blendShapeMaster"]?["blendShapeGroups"] is JsonArray groups)
        {
            foreach (var group in groups.OfType<JsonObject>())
            {
                string preset = group["presetName"]?.GetValue<string>() ?? "unknown";
                string name = sVrm0Presets.TryGetValue(preset, out string mapped)
                    ? mapped
                    : group["name"]?.GetValue<string>() ?? preset;

                var binds = new List<MorphBind>();
                foreach (var bind in (group["binds"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    binds.Add(new MorphBind
                    {
                        Mesh = bind["mesh"]?.GetValue<int>() ?? 0,
                        MorphIndex = bind["index"]?.GetValue<int>() ?? 0,
                        Weight = (bind["weight"]?.GetValue<float>() ?? 100) / 100f // VRM 0.x weights are 0..100
                    });
                }

                Expressions.TryAdd(name, binds);
            }
        }
    }

    private void ReadSprings(JsonObject extensions)
    {
        if (extensions["VRMC_springBone"] is JsonObject spring1)
            ReadSprings1(spring1);
        else if (extensions["VRM"]?["secondaryAnimation"] is JsonObject secondary)
            ReadSprings0(secondary);
    }

    private void ReadSprings1(JsonObject ext)
    {
        var colliders = new List<SpringCollider>();
        foreach (var c in (ext["colliders"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var collider = new SpringCollider { Node = c["node"]?.GetValue<int>() ?? -1 };
            if (c["shape"]?["sphere"] is JsonObject sphere)
            {
                collider.Offset = ReadVector3(sphere["offset"] as JsonArray, Vector3.Zero);
                collider.Radius = sphere["radius"]?.GetValue<float>() ?? 0;
            }
            else if (c["shape"]?["capsule"] is JsonObject capsule)
            {
                collider.IsCapsule = true;
                collider.Offset = ReadVector3(capsule["offset"] as JsonArray, Vector3.Zero);
                collider.Tail = ReadVector3(capsule["tail"] as JsonArray, Vector3.Zero);
                collider.Radius = capsule["radius"]?.GetValue<float>() ?? 0;
            }

            colliders.Add(collider);
        }

        var groups = (ext["colliderGroups"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Select(g => (g["colliders"] as JsonArray ?? new JsonArray()).Select(x => x!.GetValue<int>()).ToList())
            .ToList();

        int springIndex = 0;
        foreach (var spring in (ext["springs"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var chain = new SpringChain { Name = spring["name"]?.GetValue<string>() ?? $"spring{springIndex}" };
            springIndex++;

            foreach (var joint in (spring["joints"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                chain.Joints.Add(new SpringJoint
                {
                    Node = joint["node"]?.GetValue<int>() ?? -1,
                    Stiffness = joint["stiffness"]?.GetValue<float>() ?? 1,
                    GravityPower = joint["gravityPower"]?.GetValue<float>() ?? 0,
                    GravityDir = ReadVector3(joint["gravityDir"] as JsonArray, new Vector3(0, -1, 0)),
                    DragForce = joint["dragForce"]?.GetValue<float>() ?? 0.5f,
                    HitRadius = joint["hitRadius"]?.GetValue<float>() ?? 0
                });
            }

            foreach (int group in (spring["colliderGroups"] as JsonArray ?? new JsonArray()).Select(x => x!.GetValue<int>()))
            {
                if (group >= 0 && group < groups.Count)
                    chain.Colliders.AddRange(groups[group].Where(i => i >= 0 && i < colliders.Count).Select(i => colliders[i]));
            }

            chain.Joints.RemoveAll(x => x.Node < 0 || x.Node >= Nodes.Count);
            if (chain.Joints.Count > 0)
                SpringChains.Add(chain);
        }
    }

    private void ReadSprings0(JsonObject secondary)
    {
        var colliderGroups = new List<List<SpringCollider>>();
        foreach (var g in (secondary["colliderGroups"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            int node = g["node"]?.GetValue<int>() ?? -1;
            var list = new List<SpringCollider>();
            foreach (var c in (g["colliders"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                // VRM 0.x stores collider offsets in Unity's left-handed space (X flipped).
                var offset = ReadVector3Object(c["offset"], Vector3.Zero);
                list.Add(new SpringCollider
                {
                    Node = node,
                    Offset = new Vector3(-offset.X, offset.Y, offset.Z),
                    Radius = c["radius"]?.GetValue<float>() ?? 0
                });
            }

            colliderGroups.Add(list);
        }

        int groupIndex = 0;
        foreach (var group in (secondary["boneGroups"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var gravityDir = ReadVector3Object(group["gravityDir"], new Vector3(0, -1, 0));
            var template = new SpringJoint
            {
                Stiffness = group["stiffiness"]?.GetValue<float>() ?? group["stiffness"]?.GetValue<float>() ?? 1,
                GravityPower = group["gravityPower"]?.GetValue<float>() ?? 0,
                GravityDir = new Vector3(-gravityDir.X, gravityDir.Y, gravityDir.Z),
                DragForce = group["dragForce"]?.GetValue<float>() ?? 0.4f,
                HitRadius = group["hitRadius"]?.GetValue<float>() ?? 0.02f
            };

            var colliders = new List<SpringCollider>();
            foreach (int g in (group["colliderGroups"] as JsonArray ?? new JsonArray()).Select(x => x!.GetValue<int>()))
            {
                if (g >= 0 && g < colliderGroups.Count)
                    colliders.AddRange(colliderGroups[g]);
            }

            string groupName = group["comment"]?.GetValue<string>();
            int chainIndex = 0;

            foreach (int root in (group["bones"] as JsonArray ?? new JsonArray()).Select(x => x!.GetValue<int>()))
            {
                if (root < 0 || root >= Nodes.Count)
                    continue;

                // Split the hierarchy below the root into linear chains: a branching node ends
                // the current chain and each child starts a new one.
                var starts = new Stack<int>();
                starts.Push(root);
                while (starts.Count > 0)
                {
                    var chain = new SpringChain
                    {
                        Name = $"{groupName ?? "group" + groupIndex}_{chainIndex++}",
                        Colliders = colliders
                    };

                    int current = starts.Pop();
                    while (true)
                    {
                        chain.Joints.Add(new SpringJoint
                        {
                            Node = current,
                            Stiffness = template.Stiffness,
                            GravityPower = template.GravityPower,
                            GravityDir = template.GravityDir,
                            DragForce = template.DragForce,
                            HitRadius = template.HitRadius
                        });

                        var children = Nodes[current].Children;
                        if (children.Count == 1)
                        {
                            current = children[0];
                            continue;
                        }

                        foreach (int child in children)
                            starts.Push(child);
                        break;
                    }

                    SpringChains.Add(chain);
                }
            }

            groupIndex++;
        }
    }
}
