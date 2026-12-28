using System.Numerics;
using System.Text.RegularExpressions;
using MikuMikuLibrary.Extensions;
using MikuMikuLibrary.Hashes;
using MikuMikuLibrary.IO;
using MikuMikuLibrary.Materials;
using MikuMikuLibrary.Misc;
using MikuMikuLibrary.Objects;
using MikuMikuLibrary.Objects.Extra;
using MikuMikuLibrary.Objects.Extra.Blocks;
using MikuMikuLibrary.Objects.Extra.Parameters;
using MikuMikuLibrary.Objects.Processing;
using MikuMikuLibrary.Textures;
using VRoidDiva.Game;
using VRoidDiva.Vrm;
using DivaObject = MikuMikuLibrary.Objects.Object;
using Vector4Int = MikuMikuLibrary.Numerics.Vector4Int;

namespace VRoidDiva.Convert;

public sealed class ConvertOptions
{
    public string ObjectSetName; // e.g. MIKITM8123
    public int MaxTextureSize = 2048;

    /// <summary>Multiplies the avatar's mouth blend shapes when the game applies them (0 disables lip sync).</summary>
    public float LipSyncStrength = 1.0f;

    /// <summary>Strength of the facial expressions (happy, angry, sad, relaxed, surprised) the game's face shows; 0 disables.</summary>
    public float ExpressionStrength = 1.0f;

    /// <summary>Strength of blinking (and closed eyes); 0 disables.</summary>
    public float BlinkStrength = 1.0f;

    /// <summary>
    /// Diagnostic: adds variants of the body (stock material; rigid hip skinning; both) that the
    /// costume shows in place of the body, to find which part keeps the body from being visible.
    /// </summary>
    public bool DiagnosticVariants;

    /// <summary>Physics multipliers from the avatar's settings (1 = the converter's defaults).</summary>
    public PhysicsSettings Physics = new();

    /// <summary>Per-texture look settings (avatars/&lt;model&gt;.materials.txt).</summary>
    public MaterialSettings Materials = new();

    /// <summary>Pictures picked from the avatar's texture folders, by image index (replacing the model's own).</summary>
    public Dictionary<int, TextureChoice> TextureChoices = new();
    /// <summary>Other pictures per image, swapped in by VRoidDiva.dll when the game loads the avatar.</summary>
    public Dictionary<int, List<TextureChoice>> TextureAlternatives = new();

    /// <summary>
    /// Most physics nodes one avatar may have. Avatars with up to 207 work in the game; one with
    /// 269 had hair and skirts stretching to the floor, a missing model and crashes.
    /// </summary>
    public int MaxPhysicsNodes = 200;

}

public sealed class PhysicsSettings
{
    // Hair defaults: lighter and looser than the VRM's own springs, closer to how the game's hair moves.
    public float HairWeight = 0.3f, HairStiffness = 0;
    public float SkirtWeight = 1, SkirtStiffness = 1;
    public float OtherWeight = 1, OtherStiffness = 1;
    public float BustWeight = 1, BustStiffness = 1, BustRange = 15; // range: largest swing, degrees
    public float CollisionSize = 1;
    public float SkirtFlare; // extra outward angle of the skirt's rest shape, degrees

    public override string ToString() => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"{HairWeight},{HairStiffness},{SkirtWeight},{SkirtStiffness},{OtherWeight},{OtherStiffness},{BustWeight},{BustStiffness},{BustRange},{CollisionSize},{SkirtFlare}");

    public string Describe() => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"skirt weight {SkirtWeight:0.##} stiffness {SkirtStiffness:0.##}, hair weight {HairWeight:0.##} stiffness {HairStiffness:0.##}, " +
        $"other weight {OtherWeight:0.##} stiffness {OtherStiffness:0.##}, bust weight {BustWeight:0.##} stiffness {BustStiffness:0.##} " +
        $"range {BustRange:0.#} degrees, collision size {CollisionSize:0.##}, skirt flare {SkirtFlare:0.#} degrees");
}

/// <summary>A texture of the avatar and its other pictures, encoded the same way (same size, format, mips).</summary>
public sealed class TextureSwap
{
    public string Key;
    public Texture Base;
    public List<Texture> Alternatives = new();
    public List<string> Files = new();
}

public sealed class ConvertResult
{
    public List<TextureSwap> TextureSwaps = new();
    public ObjectSet ObjectSet;
    public DivaObject Body;
    public DivaObject Dummy;
    public List<DivaObject> Variants = new(); // diagnostic body variants: centre (body slot), then the two side ones
    /// <summary>Size of the body's EX matrix table (written to the .vdm for the DLL's diagnostics).</summary>
    public int ExTableCount;
    public OsageSkinParameterSet SkinParameters;
    public float Scale;
    public bool Mirrored;
    public bool Rotated180;
    public int MappedBones;
    public int OsageChains;
    public bool LipSync;

    /// <summary>The avatar's mouth, eye and expression blend shapes per DIVA mesh, applied at runtime by VRoidDiva.dll.</summary>
    public List<MorphMesh> Morphs = new();

    /// <summary>Stock face bones at rest (neutral face) in the head bone's frame, for the runtime's expression reading.</summary>
    public List<FaceRestBone> FaceRest = new();

    /// <summary>Which shapes (MorphMesh.Shapes) the avatar has, as bits.</summary>
    public uint ShapeMask;

    /// <summary>World up, the stock character's forward and its left side, in the head bone's frame.</summary>
    public Vector3 HeadUp = Vector3.UnitY, HeadForward = Vector3.UnitZ, HeadLeft = Vector3.UnitX;

    /// <summary>The game head bone's rotation at rest (rows), the avatar's eye centres, and whether eye vertices turn.</summary>
    public float[] HeadRotation = { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
    public Vector3[] EyeCenters = new Vector3[2];
    public bool HasEyeVertices;

    /// <summary>Stock lip bones at bind pose (mouth closed): upper-lower lip gap and corner-to-corner width.</summary>
    public float MouthRestGap;
    public float MouthRestWidth;

    public List<string> Notes = new();

    /// <summary>Skirt physics rest shapes (joint positions, DIVA world) and the body capsules they drape over.</summary>
    public List<List<Vector3>> SkirtRest = new();
    public List<List<(Vector3 A, Vector3 B, float Radius)>> SkirtShapes = new(); // per SkirtRest chain
    public List<(Vector3 A, Vector3 B, float Radius)> BodyCapsules = new();
    public List<(Vector3 Center, float Radius)> BustSpheres = new(); // collisions fitted to the breasts
    public int DrapedSegments;
}

/// <summary>
/// The blend shape data of one DIVA mesh. Positions are exactly what the object file holds (bind
/// space), so the runtime can recognise the mesh's vertex buffer, and Deltas[viseme][k] is the
/// displacement of vertex Vertices[k] for viseme A, I, U, E, O.
/// </summary>
public sealed class MorphMesh
{
    public const int VisemeCount = 5;
    public static readonly string[] Visemes = { "aa", "ih", "ou", "ee", "oh" };

    /// <summary>Every shape the runtime can apply, in file order (A I U E O first).</summary>
    public static readonly string[] Shapes =
    {
        "aa", "ih", "ou", "ee", "oh", "blink", "blinkLeft", "blinkRight", "happy", "angry", "sad", "relaxed", "surprised",
        "lookUp", "lookDown", "lookLeft", "lookRight"
    };

    public static int ShapeCount => Shapes.Length;

    public string Name;
    public Vector3[] Positions;
    public int[] Vertices;
    public Vector3[][] Deltas; // [shape][morphed vertex], null when the avatar lacks the shape
    public List<(int Slot, int Side, float Weight)> Eyes = new(); // morphed vertices that turn with an eye
}

/// <summary>A stock face bone at rest: its game bone index and its matrix in the head bone's frame (row vectors).</summary>
public sealed class FaceRestBone
{
    public int MotionIndex;
    public string Name;
    public Matrix4x4 Relative;
}

/// <summary>
/// Converts a VRM avatar into a DIVA object that the game animates with its own motions.
///
/// Retargeting: every VRM humanoid bone becomes an EX constraint node that copies the world
/// orientation of the matching stock skeleton bone, but stays at the avatar's own joint
/// position (parented to the avatar's own parent joint). The avatar therefore keeps its own
/// proportions while every rotation comes from the game's motion. Bind matrices are computed
/// from the stock bones' bind orientation, so the skin delta is exactly the stock bone's
/// world rotation delta applied around the avatar's joint.
///
/// Physics: VRM spring bone chains become osage chains (DIVA's hair/cloth physics) with
/// parameters derived from the VRM spring settings and the stock character's own hair
/// parameters. VRM colliders become osage collisions.
///
/// Lip sync: the avatar's own mouth blend shapes (A, I, U, E, O) are exported next to the object.
/// VRoidDiva.dll morphs the face mesh with them every frame, choosing the shape and its timing
/// from the stock character's lip bones, which the game animates from the song's mouth data.
/// No bone is added to the face.
/// </summary>
public sealed class AvatarConverter
{
    private sealed class ExBone
    {
        public string Name;
        public int VrmNode = -1;
        public string ParentName;
        public Vector3 Position; // DIVA world, bind pose
        public Quaternion Rotation; // DIVA world, bind pose
        public NodeBlock Block;
        public bool Skinned = true;

        public Matrix4x4 InverseBind
        {
            get
            {
                Matrix4x4.Invert(Matrix4x4.CreateFromQuaternion(Rotation) * Matrix4x4.CreateTranslation(Position),
                    out var inverse);
                return inverse;
            }
        }
    }

    private readonly VrmModel mModel;
    private readonly GameData mGame;
    private readonly ConvertOptions mOptions;
    private readonly Action<string> mLog;

    private Matrix4x4 mConversion; // VRM world → DIVA world (row vector)
    private readonly ConvertResult mResult = new();

    private readonly List<ExBone> mExBones = new();
    private readonly Dictionary<int, ExBone> mExByNode = new();
    private readonly Dictionary<string, ExBone> mExByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, string> mHumanByNode = new();
    private readonly List<NodeBlock> mCopiedBlocks = new();
    private readonly HashSet<string> mRealBones = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Key, MaterialLook Look)> mMaterialLooks = new(); // per body material
    private readonly List<OsageBlock> mOsageBlocks = new();
    private readonly List<OsageSkinParameter> mOsageParameters = new();

    // Lip sync: per primitive, [viseme][vertex] displacement in DIVA space (null entries: none).
    private readonly Dictionary<VrmPrimitive, Vector3[][]> mVisemeDeltas = new();

    /// <summary>Per primitive vertex: which eye it turns with (0 left, 1 right, -1 none) and how much.</summary>
    private readonly Dictionary<VrmPrimitive, (int Side, float Weight)[]> mEyeWeights = new();

    public AvatarConverter(VrmModel model, GameData game, ConvertOptions options, Action<string> log = null)
    {
        mModel = model;
        mGame = game;
        mOptions = options;
        mLog = log ?? (_ => { });
    }

    public ConvertResult Convert()
    {
        foreach (var (name, node) in mModel.HumanBones)
            mHumanByNode.TryAdd(node, name);

        ComputeConversion();
        BuildHumanoidSkeleton();
        BuildOsage();
        BuildLipSync();

        var objectSet = new ObjectSet { TextureSet = new TextureSet() };
        var body = BuildBody(objectSet.TextureSet);
        var dummy = BuildDummy();
        objectSet.Objects.Add(body);
        objectSet.Objects.Add(dummy);
        if (mOptions.DiagnosticVariants)
        {
            mResult.Variants.AddRange(BuildVariants(body));
            objectSet.Objects.AddRange(mResult.Variants);
        }
        objectSet.TextureIds.AddRange(objectSet.TextureSet.Textures.Select(x => x.Id));

        BuildRetargetTable(body);
        mResult.ObjectSet = objectSet;
        mResult.Body = body;
        mResult.Dummy = dummy;
        mResult.SkinParameters = new OsageSkinParameterSet();
        mResult.SkinParameters.Parameters.AddRange(mOsageParameters);
        mResult.MappedBones = mExBones.Count(x => x.Block is ConstraintBlock && x.VrmNode >= 0);
        mResult.OsageChains = mOsageBlocks.Count;
        return mResult;
    }

    // ------------------------------------------------------------------ coordinates & scale

    private Vector3 VrmWorld(int node) => mModel.Nodes[node].World.Translation;
    private Vector3 ToDiva(Vector3 v) => Vector3.Transform(v, mConversion);
    private Vector3 ToDivaDirection(Vector3 v) => Vector3.TransformNormal(v, mConversion);
    private Vector3 DivaPosition(int node) => ToDiva(VrmWorld(node));

    private ReferenceBone Ref(string name) => name != null && mGame.Bones.TryGetValue(name, out var bone) ? bone : null;

    private void ComputeConversion()
    {
        // Facing direction of the stock character (+Z or -Z), from toe vs ankle.
        float divaFacing = Facing(Ref("kl_toe_l_wj")?.Position, Ref("kl_asi_l_wj_co")?.Position ?? Ref("kl_asi_l_wj")?.Position, 1);

        int vrmToe = mModel.Human("leftToes");
        int vrmFoot = mModel.Human("leftFoot");
        float vrmFacing = Facing(vrmToe >= 0 ? VrmWorld(vrmToe) : null, vrmFoot >= 0 ? VrmWorld(vrmFoot) : null,
            mModel.IsVrm0 ? -1 : 1);

        bool rotate = Math.Sign(divaFacing) != Math.Sign(vrmFacing);
        var rotation = rotate ? Matrix4x4.CreateRotationY(MathF.PI) : Matrix4x4.Identity;

        // Left side check: after facing alignment, the avatar's left arm must be on the same side
        // as the stock character's left arm; otherwise the geometry is mirrored.
        float divaLeft = (Ref("kl_te_l_wj") ?? Ref("kl_waki_l_wj"))?.Position.X ?? 1;
        float vrmLeft = Vector3.Transform(VrmWorld(mModel.Human("leftUpperArm")), rotation).X;
        bool mirror = Math.Sign(divaLeft) != Math.Sign(vrmLeft) && Math.Abs(vrmLeft) > 1e-4f;
        var mirrorMatrix = mirror ? Matrix4x4.CreateScale(-1, 1, 1) : Matrix4x4.Identity;

        // Height: scale so the head joint is at the stock character's head joint height.
        float vrmHead = VrmWorld(mModel.Human("head")).Y;
        float divaHead = (Ref("j_kao_wj") ?? Ref("kl_kao") ?? Ref("cl_kao"))?.Position.Y ?? 0;
        float scale = 1;
        if (vrmHead > 0.1f && divaHead > 0.1f)
            scale = divaHead / vrmHead;
        else
            mResult.Notes.Add("Head height could not be compared; the avatar keeps its original size.");

        mConversion = Matrix4x4.CreateScale(scale) * rotation * mirrorMatrix;
        mResult.Scale = scale;
        mResult.Mirrored = mirror;
        mResult.Rotated180 = rotate;
        mLog($"Scale {scale:F3} (avatar head {vrmHead:F3} m → {divaHead:F3} m), rotated {(rotate ? 180 : 0)}°{(mirror ? ", mirrored" : "")}");
    }

    private static float Facing(Vector3? toe, Vector3? ankle, float fallback)
    {
        if (toe.HasValue && ankle.HasValue)
        {
            float dz = toe.Value.Z - ankle.Value.Z;
            if (Math.Abs(dz) > 1e-3f)
                return Math.Sign(dz);
        }

        return fallback;
    }

    // ------------------------------------------------------------------ humanoid retarget

    private ExBone AddEx(ExBone bone)
    {
        mExBones.Add(bone);
        mExByName[bone.Name] = bone;
        if (bone.VrmNode >= 0)
            mExByNode[bone.VrmNode] = bone;
        return bone;
    }

    private string PickSource(string humanBone)
    {
        foreach (string candidate in BoneMap.For(humanBone, mModel.IsVrm0))
        {
            var reference = Ref(candidate);
            if (reference == null)
                continue;

            if (!reference.IsEx)
            {
                // A constraint can only follow a bone the game's skeleton has (when that is known).
                if (mGame.SkeletonBones.Count == 0 || mGame.SkeletonBones.Contains(candidate))
                    return candidate;
                continue;
            }

            if (TryCopyExDependencies(candidate))
                return candidate;
        }

        return null;
    }

    private void BuildHumanoidSkeleton()
    {
        int hips = mModel.Human("hips");
        string hipsSource = PickSource("hips");
        if (hipsSource == null)
            throw new InvalidDataException("The stock skeleton has no hip bone (kl_kosi_etc_wj); the game files could not be read correctly.");

        var hipsRef = Ref(hipsSource);
        mRealBones.Add(hipsSource);

        Visit(hips, null);

        void Visit(int node, ExBone parent)
        {
            var current = parent;

            if (mHumanByNode.TryGetValue(node, out string human))
            {
                string source = node == hips ? hipsSource : PickSource(human);
                var position = DivaPosition(node);

                var ex = new ExBone
                {
                    Name = "vrd_" + human,
                    VrmNode = node,
                    Position = position,
                    ParentName = parent?.Name ?? hipsSource
                };

                Vector3 local;
                if (parent == null)
                    local = Vector3.Transform(position, hipsRef.InverseBindPose);
                else
                    local = Vector3.Transform(position - parent.Position, Quaternion.Inverse(parent.Rotation));

                if (source != null)
                {
                    var reference = Ref(source);
                    // Limbs: the rest pose differs (VRoid T-pose, stock arms lowered). Turning the bind
                    // frame by the arc from the avatar's limb direction to the stock one makes the limb
                    // point where the stock limb points, instead of adding the motion to a T-pose.
                    var align = LimbAlignment(human, node, reference, parent);
                    ex.Rotation = Quaternion.Normalize(Quaternion.Inverse(align) * reference.Rotation);
                    mAlignment[human] = align;
                    ex.Block = new ConstraintBlock
                    {
                        Coupling = Coupling.Rigid,
                        SourceNodeName = source,
                        Data = new OrientationConstraintData { Offset = Vector3.Zero }
                    };

                    if (!reference.IsEx)
                        mRealBones.Add(source);
                }
                else
                {
                    // No stock equivalent: rigidly follows its parent.
                    ex.Rotation = parent?.Rotation ?? hipsRef.Rotation;
                    mAlignment[human] = Quaternion.Identity;
                    ex.Block = new ExpressionBlock();
                    mResult.Notes.Add($"'{human}' has no stock equivalent and follows its parent bone.");
                }

                ex.Block.Name = ex.Name;
                ex.Block.ParentName = ex.ParentName;
                ex.Block.Position = local;
                ex.Block.Rotation = Vector3.Zero;
                ex.Block.Scale = Vector3.One;

                current = AddEx(ex);
            }

            foreach (int child in mModel.Nodes[node].Children)
                Visit(child, current);
        }

        mLog($"Retargeted {mExBones.Count} humanoid bones ({mExBones.Count(x => x.Block is ConstraintBlock)} follow stock bones)");
        foreach (string side in new[] { "left", "right" })
        {
            foreach (string part in new[] { "UpperArm", "LowerArm", "Hand", "UpperLeg", "LowerLeg", "Foot", "Toes", "Eye" })
            {
                string limb = side + part;
                if (!mExByName.TryGetValue("vrd_" + limb, out var ex))
                    continue;
                string source = ex.Block is ConstraintBlock c ? c.SourceNodeName : "(follows its parent)";
                float angle = mAlignment.TryGetValue(limb, out var q) ? 2 * MathF.Acos(Math.Clamp(MathF.Abs(q.W), 0, 1)) * 180 / MathF.PI : 0;
                mLog(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"  {limb} follows {source}, turned {angle:0.0} degrees to the stock rest direction"));
            }
        }
    }

    private readonly Dictionary<string, Quaternion> mAlignment = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The next joint along each limb, which gives the limb's direction.</summary>
    private static string LimbChild(string human, bool isVrm0)
    {
        string side = human.StartsWith("left") ? "left" : human.StartsWith("right") ? "right" : null;
        if (side == null)
            return null;
        string part = human[side.Length..];
        switch (part)
        {
            case "Shoulder": return side + "UpperArm";
            case "UpperArm": return side + "LowerArm";
            case "LowerArm": return side + "Hand";
            case "Hand": return side + "MiddleProximal";
            case "UpperLeg": return side + "LowerLeg";
            case "LowerLeg": return side + "Foot";
        }

        foreach (string finger in new[] { "Index", "Middle", "Ring", "Little" })
        {
            if (part == finger + "Proximal") return side + finger + "Intermediate";
            if (part == finger + "Intermediate") return side + finger + "Distal";
        }

        if (isVrm0)
        {
            if (part == "ThumbProximal") return side + "ThumbIntermediate";
            if (part == "ThumbIntermediate") return side + "ThumbDistal";
        }
        else
        {
            if (part == "ThumbMetacarpal") return side + "ThumbProximal";
            if (part == "ThumbProximal") return side + "ThumbDistal";
        }

        return null;
    }

    /// <summary>
    /// World rotation taking the avatar's rest direction of a limb segment onto the stock rest
    /// direction (shortest arc, so the twist around the limb is kept). Segments without a next
    /// joint (finger tips, toes) and the shoulders reuse their parent's turn; the spine, neck and
    /// head are left as they are.
    /// </summary>
    private Quaternion LimbAlignment(string human, int node, ReferenceBone reference, ExBone parent)
    {
        bool limb = human.Contains("Arm") || human.Contains("Hand") || human.Contains("Leg") || human.Contains("Foot") ||
                    human.Contains("Toes") || human.Contains("Thumb") || human.Contains("Index") || human.Contains("Middle") ||
                    human.Contains("Ring") || human.Contains("Little") || human.Contains("Shoulder");
        if (!limb)
            return Quaternion.Identity;

        Quaternion Inherited()
        {
            string parentHuman = parent?.Name.StartsWith("vrd_") == true ? parent.Name[4..] : null;
            return parentHuman != null && mAlignment.TryGetValue(parentHuman, out var q) ? q : Quaternion.Identity;
        }

        // The shoulder is short and its stock joint sits elsewhere: keep it as it is.
        if (human.Contains("Shoulder"))
            return Quaternion.Identity;

        string childHuman = LimbChild(human, mModel.IsVrm0);
        int childNode = childHuman != null ? mModel.Human(childHuman) : -1;
        ReferenceBone childRef = null;
        if (childHuman != null)
        {
            foreach (string candidate in BoneMap.For(childHuman, mModel.IsVrm0))
            {
                childRef = Ref(candidate);
                if (childRef != null)
                    break;
            }
        }

        if (childNode < 0 || childRef == null)
            return Inherited();

        var avatarDirection = DivaPosition(childNode) - DivaPosition(node);
        var stockDirection = childRef.Position - reference.Position;
        if (avatarDirection.LengthSquared() < 1e-10f || stockDirection.LengthSquared() < 1e-10f)
            return Inherited();

        return ShortestArc(Vector3.Normalize(avatarDirection), Vector3.Normalize(stockDirection));
    }

    private static Quaternion ShortestArc(Vector3 from, Vector3 to)
    {
        float dot = Math.Clamp(Vector3.Dot(from, to), -1, 1);
        if (dot > 0.999999f)
            return Quaternion.Identity;
        if (dot < -0.999999f)
        {
            var axis = Vector3.Cross(from, Vector3.UnitY);
            if (axis.LengthSquared() < 1e-6f)
                axis = Vector3.Cross(from, Vector3.UnitZ);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.PI);
        }

        return Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(from, to)), MathF.Acos(dot)));
    }

    /// <summary>
    /// Copies the stock EX definition of <paramref name="name"/> and everything it references,
    /// so it can be used as a constraint source. Fails for osage/unknown dependencies.
    /// </summary>
    private bool TryCopyExDependencies(string name)
    {
        var pending = new List<NodeBlock>();
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool Collect(string node)
        {
            if (string.IsNullOrEmpty(node) || mCopiedBlocks.Any(x => x.Name.Equals(node, StringComparison.OrdinalIgnoreCase)))
                return true;

            var reference = Ref(node);
            if (!mGame.ExBlocks.TryGetValue(node, out var block))
                return reference is { IsEx: false } || IsSkeletonName(node);

            if (!visiting.Add(node))
                return true;

            foreach (string dependency in Dependencies(block))
            {
                if (!Collect(dependency))
                    return false;
            }

            if (!pending.Contains(block))
                pending.Add(block);
            return true;
        }

        if (!Collect(name))
            return false;

        foreach (var block in pending)
        {
            mCopiedBlocks.Add(block);
            foreach (string dependency in Dependencies(block))
            {
                var reference = Ref(dependency);
                if (reference is { IsEx: false })
                    mRealBones.Add(dependency);
            }
        }

        return true;
    }

    private static bool IsSkeletonName(string name) =>
        Regex.IsMatch(name, @"^(n_|kl_|j_|cl_|e_|c_|kg_|tl_|nl_|face_root)", RegexOptions.IgnoreCase) &&
        !name.EndsWith("_ex", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Dependencies(NodeBlock block)
    {
        yield return block.ParentName;

        switch (block)
        {
            case ConstraintBlock constraint:
                yield return constraint.SourceNodeName;
                switch (constraint.Data)
                {
                    case DirectionConstraintData d:
                        yield return d.UpVector.Name;
                        break;
                    case PositionConstraintData p:
                        yield return p.UpVector.Name;
                        break;
                    case DistanceConstraintData ds:
                        yield return ds.UpVector.Name;
                        break;
                }

                break;

            case ExpressionBlock expression:
                foreach (string text in expression.Expressions)
                {
                    foreach (Match match in Regex.Matches(text ?? "", @"v\s+[0-8]\.([A-Za-z0-9_]+)"))
                        yield return match.Groups[1].Value;
                }

                break;
        }
    }

    // ------------------------------------------------------------------ physics (osage)

    private ExBone NearestEx(int node)
    {
        for (int n = node; n >= 0; n = mModel.Nodes[n].Parent)
        {
            if (mExByNode.TryGetValue(n, out var ex))
                return ex;
        }

        return mExByNode[mModel.Human("hips")];
    }

    private enum ChainType { Hair, Skirt, Other, Bust }


    /// <summary>The longest a chain may be so that all chains together have at most mOptions.MaxPhysicsNodes nodes.</summary>
    private int PhysicsNodeCap(HashSet<int> humanoid)
    {
        var counts = new List<int>();
        var used = new HashSet<int>(humanoid);
        foreach (var chain in mModel.SpringChains)
        {
            int count = 0;
            foreach (var joint in chain.Joints)
            {
                if (!used.Add(joint.Node))
                    break;
                count++;
            }
            if (count > 0)
                counts.Add(count);
        }

        int total = counts.Sum();
        if (total <= mOptions.MaxPhysicsNodes)
            return int.MaxValue;
        int cap = counts.Max();
        while (cap > 1 && counts.Sum(c => Math.Min(c, cap)) > mOptions.MaxPhysicsNodes)
            cap--;
        mLog($"Physics: {total} physics nodes is more than the game handles ({mOptions.MaxPhysicsNodes}); " +
             $"chains longer than {cap} nodes get {cap} longer segments ({counts.Sum(c => Math.Min(c, cap))} nodes kept)");
        return cap;
    }

    private void BuildOsage()
    {
        var kinds = new Dictionary<ChainType, int> { [ChainType.Hair] = 0, [ChainType.Skirt] = 0, [ChainType.Other] = 0, [ChainType.Bust] = 0 };
        int chainIndex = 0;
        var used = new HashSet<int>(mExByNode.Keys);

        // The game breaks on objects with too many physics nodes (hair and skirts stretching to
        // the floor, the model missing, crashes): the longest chains get fewer, longer segments
        // until the total fits.
        int cap = PhysicsNodeCap(used);

        foreach (var chain in mModel.SpringChains)
        {
            // Joints already driven by the humanoid skeleton or another chain end the chain.
            var joints = new List<SpringJoint>();
            foreach (var joint in chain.Joints)
            {
                if (used.Contains(joint.Node))
                    break;
                joints.Add(joint);
            }

            // Drop zero-length segments (duplicated joints).
            var filtered = new List<SpringJoint>();
            foreach (var joint in joints)
            {
                if (filtered.Count > 0 && Vector3.Distance(DivaPosition(filtered[^1].Node), DivaPosition(joint.Node)) < 1e-4f)
                    continue;
                filtered.Add(joint);
            }

            if (filtered.Count == 0)
                continue;
            if (filtered.Count > cap)
            {
                // Evenly spaced joints along the whole chain (first and last kept), so it still
                // swings to its tip; the mesh of a dropped joint moves with the joint above it.
                var all = filtered;
                filtered = Enumerable.Range(0, cap)
                    .Select(i => all[cap == 1 ? 0 : (int)MathF.Round(i * (all.Count - 1) / (float)(cap - 1))])
                    .Distinct().ToList();
            }

            var parent = NearestEx(mModel.Nodes[filtered[0].Node].Parent);
            var positions = filtered.Select(x => DivaPosition(x.Node)).ToList();

            // Length past the last joint: its child (VRoid "_end" bone) or the previous segment.
            var lastNode = mModel.Nodes[filtered[^1].Node];
            float tailLength = lastNode.Children.Count > 0
                ? Vector3.Distance(positions[^1], DivaPosition(lastNode.Children[0]))
                : positions.Count > 1 ? Vector3.Distance(positions[^2], positions[^1]) : 0.05f * mResult.Scale;
            Vector3 tailDirection = lastNode.Children.Count > 0
                ? DivaPosition(lastNode.Children[0]) - positions[^1]
                : positions.Count > 1 ? positions[^1] - positions[^2] : -Vector3.UnitY;
            if (tailLength < 1e-4f)
            {
                tailLength = 0.02f;
                tailDirection = positions.Count > 1 ? positions[^1] - positions[^2] : -Vector3.UnitY;
            }

            string id = $"vrd_s{chainIndex:00}";
            var block = new OsageBlock
            {
                Name = $"e_{id}",
                ExternalName = $"c_{id}_osg",
                ParentName = parent.Name,
                Scale = Vector3.One
            };

            var kind = ChainKind(chain, filtered, parent);

            // Segment directions and lengths as modelled (the mesh is bound to these)...
            var directions = new List<Vector3>();
            var lengths = new List<float>();
            for (int i = 0; i < filtered.Count; i++)
            {
                directions.Add(i + 1 < filtered.Count ? positions[i + 1] - positions[i] : tailDirection);
                lengths.Add(i + 1 < filtered.Count ? Vector3.Distance(positions[i], positions[i + 1]) : tailLength);
            }

            // ...and the rest shape the physics springs back to: skirts are draped over the hips and
            // legs, so they never start inside a collision shape (the game ignores those).
            var restDirections = kind is ChainType.Skirt or ChainType.Other
                ? DrapeSkirt(chain, filtered, positions[0], directions, lengths, kind)
                : directions;

            var frames = new List<Quaternion>();     // bind frames (skinning)
            var restFrames = new List<Quaternion>(); // physics rest frames
            var frame = parent.Rotation;
            var restFrame = parent.Rotation;
            for (int i = 0; i < filtered.Count; i++)
            {
                frame = AlignX(frame, directions[i]);
                frames.Add(frame);
                restFrame = AlignX(restFrame, restDirections[i]);
                restFrames.Add(restFrame);

                var rotation = i == 0 ? Vector3.Zero : (Quaternion.Inverse(restFrames[i - 1]) * restFrame).ToEulerAngles();

                string nodeName = $"{id}_{i:000}_wj";
                block.Nodes.Add(new OsageNode { Name = nodeName, Length = lengths[i], Rotation = rotation });

                var ex = AddEx(new ExBone
                {
                    Name = nodeName,
                    VrmNode = filtered[i].Node,
                    ParentName = i == 0 ? block.Name : block.Nodes[i - 1].Name,
                    Position = positions[i],
                    Rotation = frame
                });
                used.Add(ex.VrmNode);
            }

            block.Position = Vector3.Transform(positions[0] - parent.Position, Quaternion.Inverse(parent.Rotation));
            block.Rotation = (Quaternion.Inverse(parent.Rotation) * restFrames[0]).ToEulerAngles();

            kinds[kind]++;
            mOsageBlocks.Add(block);
            mOsageParameters.Add(CreateOsageParameter(block, filtered, chain, kind));
            chainIndex++;
        }

        mLog($"Physics: {mOsageBlocks.Count} osage chains from {mModel.SpringChains.Count} spring bone chains " +
             $"({kinds[ChainType.Hair]} hair, {kinds[ChainType.Skirt]} skirt, {kinds[ChainType.Bust]} bust, {kinds[ChainType.Other]} other); " +
             $"{BodyCapsules().Count} body collision capsules from the mesh; {mCollisionCount} collision shapes in all " +
             $"({mOsageBlocks.Sum(x => x.Nodes.Count)} physics nodes)");
        if (mCollisionBones.Count > 0)
            mLog($"  collisions follow the stock bones: {string.Join(", ", mCollisionBones)}");
        if (kinds[ChainType.Skirt] > 0)
            mLog(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"  skirt draped over the body: {mDrapedSegments} of {mSkirtSegments} segments turned outward (up to {mDrapeMaxAngle:0} degrees)"));
        foreach (var capsule in BodyCapsules())
            mLog(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"  {capsule.Owner}: radius {capsule.Radius:0.000} m (mesh {capsule.MeshRadius:0.000} m)"));
    }

    /// <summary>Rotates frame <paramref name="frame"/> by the shortest arc so its X axis points along <paramref name="direction"/>.</summary>
    private static Quaternion AlignX(Quaternion frame, Vector3 direction)
    {
        if (direction.LengthSquared() < 1e-12f)
            return frame;

        var from = Vector3.Normalize(Vector3.Transform(Vector3.UnitX, frame));
        var to = Vector3.Normalize(direction);
        float dot = Math.Clamp(Vector3.Dot(from, to), -1, 1);

        Quaternion arc;
        if (dot > 0.999999f)
        {
            arc = Quaternion.Identity;
        }
        else if (dot < -0.999999f)
        {
            var axis = Vector3.Cross(from, Vector3.UnitY);
            if (axis.LengthSquared() < 1e-6f)
                axis = Vector3.Cross(from, Vector3.UnitZ);
            arc = Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.PI);
        }
        else
        {
            arc = Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(from, to)), MathF.Acos(dot));
        }

        return Quaternion.Normalize(arc * frame);
    }

    /// <summary>Hair, skirt or other (bust, ribbons...), from the bone names and where the chain hangs.</summary>
    private ChainType ChainKind(SpringChain chain, List<SpringJoint> joints, ExBone parent)
    {
        string names = (chain.Name + " " + string.Join(" ", joints.Take(2).Select(x => mModel.Nodes[x.Node].Name))).ToUpperInvariant();
        // Whatever the avatar calls a skirt (skirts, shirt and coat tails) gets skirt physics, wherever it hangs.
        if (names.Contains("SKIRT") || names.Contains("SKT"))
            return ChainType.Skirt;
        if (names.Contains("HAIR") || names.Contains("BANG") || names.Contains("PONY") || names.Contains("TAIL"))
            return ChainType.Hair;
        if (names.Contains("BUST") || names.Contains("BREAST") || names.Contains("OPPAI") || names.Contains("MUNE"))
            return ChainType.Bust;
        if (parent != null && (parent.Name is "vrd_hips" or "vrd_leftUpperLeg" or "vrd_rightUpperLeg") &&
            !names.Contains("BUST") && !names.Contains("BREAST"))
            return ChainType.Skirt;
        if (parent != null && parent.Name == "vrd_head")
            return ChainType.Hair;
        return ChainType.Other;
    }

    private sealed class BodyCapsule
    {
        public string Owner;
        public Vector3 A, B; // DIVA world, bind pose
        public float Radius, MeshRadius;
    }

    private const float MaxDrapeDegrees = 50;
    private int mDrapedSegments, mSkirtSegments;
    private float mDrapeMaxAngle;

    /// <summary>A collision shape in DIVA world space at bind pose, attached to one of the avatar's bones.</summary>
    private sealed class Shape
    {
        public string Owner;
        public Vector3 A, B;
        public float Radius;
        public bool Capsule;
        public bool FromVrm;
        public SpringChain Source; // a breast sphere: the breast chain it was fitted to
    }

    private readonly Dictionary<SpringChain, List<Shape>> mChainShapes = new();

    /// <summary>
    /// The chain's collision shapes: the VRM's own colliders, recreated as they are (sphere or
    /// capsule, same place and size; times collision_size). A skirt also gets a capsule fitted to
    /// the hips or a leg, but only for a part the VRM gives it no collider on.
    /// </summary>
    private List<Shape> ChainShapes(SpringChain chain, ChainType kind)
    {
        if (mChainShapes.TryGetValue(chain, out var cached))
            return cached;

        float size = mOptions.Physics.CollisionSize;
        var shapes = new List<Shape>();
        foreach (var collider in chain.Colliders.Distinct())
        {
            if (collider.Node < 0 || collider.Node >= mModel.Nodes.Count || collider.Radius <= 0)
                continue;
            var world = mModel.Nodes[collider.Node].World;
            var head = ToDiva(Vector3.Transform(collider.Offset, world));
            var tail = collider.IsCapsule ? ToDiva(Vector3.Transform(collider.Tail, world)) : head;
            shapes.Add(new Shape
            {
                Owner = NearestEx(collider.Node).Name, A = head, B = tail, Radius = collider.Radius * mResult.Scale * size,
                Capsule = collider.IsCapsule, FromVrm = true
            });
        }

        if (kind == ChainType.Skirt)
        {
            var covered = shapes.Select(x => x.Owner).ToHashSet();
            foreach (var capsule in BodyCapsules().Where(c => !covered.Contains(c.Owner)))
                shapes.Add(new Shape { Owner = capsule.Owner, A = capsule.A, B = capsule.B, Radius = capsule.Radius, Capsule = true });
        }

        // Ties, ribbons and hair lying on the chest: the breasts (the VRM's colliders sit on the
        // chest bones and leave them out).
        if (kind is ChainType.Other or ChainType.Hair)
        {
            // Never a chain's own breast (a breast never collides with itself).
            var own = chain.Joints.Select(j => j.Node).ToHashSet();
            foreach (var bust in BustShapes().Where(b => !b.Source.Joints.Any(j => own.Contains(j.Node))))
                shapes.Add(new Shape { Owner = bust.Owner, A = bust.A, B = bust.B, Radius = bust.Radius * size, Capsule = false });
        }

        mChainShapes[chain] = shapes;
        return shapes;
    }

    private List<Shape> mBustShapes;

    /// <summary>A sphere fitted to each breast, attached to the bone the breast hangs from.</summary>
    private List<Shape> BustShapes()
    {
        if (mBustShapes != null)
            return mBustShapes;
        mBustShapes = new List<Shape>();
        foreach (var chain in mModel.SpringChains)
        {
            string names = string.Join(" ", chain.Joints.Select(j => mModel.Nodes[j.Node].Name)).ToUpperInvariant();
            if (!(names.Contains("BUST") || names.Contains("BREAST") || names.Contains("OPPAI") || names.Contains("MUNE")) ||
                chain.Joints.Count == 0)
                continue;

            var joints = chain.Joints.Select(j => j.Node).ToHashSet();
            var points = new List<Vector3>();
            foreach (var primitive in mModel.Primitives)
            {
                if (primitive.Joints == null || primitive.Weights == null)
                    continue;
                for (int v = 0; v < primitive.Positions.Length; v++)
                {
                    float w = 0;
                    for (int k = 0; k < 4; k++)
                    {
                        if (joints.Contains(primitive.Joints[v * 4 + k]))
                            w += primitive.Weights[v * 4 + k];
                    }
                    if (w >= 0.5f)
                        points.Add(ToDiva(primitive.Positions[v]));
                }
            }
            if (points.Count < 20)
                continue;

            var center = points.Aggregate(Vector3.Zero, (a, b) => a + b) / points.Count;
            var distances = points.Select(p => Vector3.Distance(p, center)).OrderBy(x => x).ToList();
            float radius = distances[(int)(distances.Count * 0.8f)];
            mBustShapes.Add(new Shape
            {
                Owner = NearestEx(mModel.Nodes[chain.Joints[0].Node].Parent).Name, A = center, B = center, Radius = radius,
                Source = chain
            });
        }
        mResult.BustSpheres = mBustShapes.Select(x => (x.A, x.Radius * mOptions.Physics.CollisionSize)).ToList();
        return mBustShapes;
    }

    private static float SegmentDistance(Vector3 point, Vector3 a, Vector3 b)
    {
        var ab = b - a;
        float t = ab.LengthSquared() > 1e-10f ? Math.Clamp(Vector3.Dot(point - a, ab) / ab.LengthSquared(), 0, 1) : 0;
        return Vector3.Distance(point, a + t * ab);
    }

    /// <summary>
    /// The skirt's physics rest shape: walking down the chain, every segment that would pass through
    /// the hips, the legs or one of the VRM's colliders is turned outward (away from the body's
    /// centre line) just far enough to clear it, plus the optional skirt_flare. Later segments keep
    /// their modelled direction, so the skirt hangs from where it clears the body.
    /// </summary>
    private List<Vector3> DrapeSkirt(SpringChain chain, List<SpringJoint> joints, Vector3 root, List<Vector3> directions, List<float> lengths,
        ChainType kind = ChainType.Skirt)
    {
        bool skirt = kind == ChainType.Skirt;
        var shapes = ChainShapes(chain, kind);
        int hips = mModel.Human("hips");
        var axis = hips >= 0 ? DivaPosition(hips) : root;
        float flare = skirt ? mOptions.Physics.SkirtFlare * MathF.PI / 180 : 0;
        var result = new List<Vector3>();
        var start = root;
        var rest = new List<Vector3> { root };

        for (int i = 0; i < directions.Count; i++)
        {
            var direction = directions[i].LengthSquared() > 1e-12f ? Vector3.Normalize(directions[i]) : -Vector3.UnitY;
            float margin = Math.Max(0.005f, joints[Math.Min(i + 1, joints.Count - 1)].HitRadius * mResult.Scale) + 0.01f * mResult.Scale;

            var outward = start - axis;
            outward.Y = 0;
            if (outward.LengthSquared() < 1e-8f)
                outward = new Vector3(direction.X, 0, direction.Z);
            outward = outward.LengthSquared() > 1e-8f ? Vector3.Normalize(outward) : Vector3.UnitZ;

            var turnAxis = Vector3.Cross(direction, outward);
            bool canTurn = turnAxis.LengthSquared() > 1e-8f;
            if (canTurn)
                turnAxis = Vector3.Normalize(turnAxis);

            Vector3 Turned(float angle) => canTurn ? Vector3.Normalize(Vector3.Transform(direction, Quaternion.CreateFromAxisAngle(turnAxis, angle))) : direction;

            // A shape the segment already starts in cannot be cleared by turning it (the game pushes
            // the joint out instead); only the others count.
            var segmentStart = start;
            var relevant = shapes.Where(x => SegmentDistance(segmentStart, x.A, x.B) >= x.Radius).ToList();
            float Clearance(Vector3 d)
            {
                float worst = float.MaxValue;
                foreach (float t in new[] { 0.5f, 1.0f })
                {
                    var point = start + d * lengths[i] * t;
                    foreach (var shape in relevant)
                        worst = MathF.Min(worst, SegmentDistance(point, shape.A, shape.B) - shape.Radius - margin);
                }
                return worst;
            }

            float chosen = 0;
            if (Clearance(Turned(0)) < 0)
            {
                // The smallest turn that clears every shape; if none within the limit, the turn with
                // the most room (never a flat disc).
                float best = Clearance(Turned(0)), bestAngle = 0;
                chosen = -1;
                for (float angle = 2.5f; angle <= MaxDrapeDegrees; angle += 2.5f)
                {
                    float clearance = Clearance(Turned(angle * MathF.PI / 180));
                    if (clearance >= 0)
                    {
                        chosen = angle * MathF.PI / 180;
                        break;
                    }
                    if (clearance > best + 1e-4f)
                    {
                        best = clearance;
                        bestAngle = angle;
                    }
                }
                if (chosen < 0)
                    chosen = bestAngle * MathF.PI / 180;
                if (chosen > 0 && skirt)
                    mDrapedSegments++;
            }

            if (i == 0)
                chosen += flare;
            if (skirt)
            {
                mDrapeMaxAngle = MathF.Max(mDrapeMaxAngle, chosen * 180 / MathF.PI);
                mSkirtSegments++;
            }

            var restDirection = Turned(chosen);
            result.Add(restDirection * directions[i].Length());
            start += restDirection * lengths[i];
            rest.Add(start);
        }

        if (!skirt)
            return result;
        mResult.SkirtRest.Add(rest);
        mResult.SkirtShapes.Add(shapes.Select(x => (x.A, x.B, x.Radius)).ToList());
        mResult.DrapedSegments = mDrapedSegments;
        return result;
    }
    private List<BodyCapsule> mBodyCapsules;

    /// <summary>
    /// Collision capsules fitted to the avatar's hips and legs from its own mesh: each covers 90% of
    /// the vertices that mostly follow that bone, so skirts slide over the hips and thighs instead
    /// of passing through them. The skirt's rest shape is draped over them (see DrapeSkirt).
    /// </summary>
    private List<BodyCapsule> BodyCapsules()
    {
        if (mBodyCapsules != null)
            return mBodyCapsules;
        mBodyCapsules = new List<BodyCapsule>();

        int Node(string human) => mModel.Human(human);
        var targets = new Dictionary<int, List<Vector3>>();
        foreach (string human in new[] { "hips", "spine", "leftUpperLeg", "rightUpperLeg", "leftLowerLeg", "rightLowerLeg" })
        {
            int node = Node(human);
            if (node >= 0)
                targets[node] = new List<Vector3>();
        }

        foreach (var primitive in mModel.Primitives)
        {
            if (primitive.Joints == null || primitive.Weights == null)
                continue;
            for (int v = 0; v < primitive.Positions.Length; v++)
            {
                int best = -1;
                float weight = 0;
                for (int k = 0; k < 4; k++)
                {
                    if (primitive.Weights[v * 4 + k] > weight)
                    {
                        weight = primitive.Weights[v * 4 + k];
                        best = primitive.Joints[v * 4 + k];
                    }
                }

                if (weight >= 0.5f && best >= 0 && targets.TryGetValue(best, out var list))
                    list.Add(ToDiva(primitive.Positions[v]));
            }
        }

        void Add(string ownerHuman, Vector3 a, Vector3 b, IEnumerable<Vector3> points, bool clampToSegment, float tMax = 1)
        {
            if (!mExByName.TryGetValue("vrd_" + ownerHuman, out _))
                return;
            var distances = new List<float>();
            foreach (var p in points)
            {
                var ab = b - a;
                float t = ab.LengthSquared() > 1e-10f ? Vector3.Dot(p - a, ab) / ab.LengthSquared() : 0;
                if (clampToSegment && (t < 0 || t > tMax))
                    continue;
                distances.Add(Vector3.Distance(p, a + Math.Clamp(t, 0, 1) * ab));
            }

            if (distances.Count < 20)
                return;
            distances.Sort();
            // 90% of the vertices, but no more than 1.3 x the median: flared clothes and shoes don't count.
            float meshRadius = MathF.Min(distances[(int)(distances.Count * 0.9f)], 1.3f * distances[distances.Count / 2]);
            AddFitted(ownerHuman, a, b, meshRadius);
        }

        void AddFitted(string ownerHuman, Vector3 a, Vector3 b, float meshRadius)
        {
            if (!mExByName.ContainsKey("vrd_" + ownerHuman))
                return;
            float radius = meshRadius * mOptions.Physics.CollisionSize;
            if (radius > 0.01f * mResult.Scale)
                mBodyCapsules.Add(new BodyCapsule { Owner = "vrd_" + ownerHuman, A = a, B = b, Radius = radius, MeshRadius = meshRadius });
        }

        mResult.BodyCapsules = null; // filled below
        int hips = Node("hips"), leftLeg = Node("leftUpperLeg"), rightLeg = Node("rightUpperLeg");
        if (hips >= 0 && leftLeg >= 0 && rightLeg >= 0)
        {
            // Hips: a side-to-side capsule in the middle of the pelvis (the seat is behind the leg
            // joints), as wide as the hips themselves: like the three hip spheres VRoid makes.
            var a = DivaPosition(leftLeg);
            var b = DivaPosition(rightLeg);
            var mid = (a + b) / 2;
            float legY = mid.Y;
            var points = targets[hips].Where(p => p.Y > legY - 0.12f * mResult.Scale && p.Y < legY + 0.14f * mResult.Scale).ToList();
            if (points.Count >= 20)
            {
                var center = points.Aggregate(Vector3.Zero, (x, y) => x + y) / points.Count;
                center.X = mid.X;
                center.Y = Math.Clamp(center.Y, legY, legY + 0.08f * mResult.Scale);
                var sides = points.Select(p => MathF.Abs(p.X - center.X)).OrderBy(x => x).ToList();
                var across = points.Select(p => new Vector2(p.Y - center.Y, p.Z - center.Z).Length()).OrderBy(x => x).ToList();
                float halfWidth = sides[(int)(sides.Count * 0.9f)];
                float depth = MathF.Min(across[(int)(across.Count * 0.9f)], 1.3f * across[across.Count / 2]);
                float half = MathF.Max(0, halfWidth - depth);
                var side = Vector3.Normalize(new Vector3(b.X - a.X, 0, b.Z - a.Z));
                AddFitted("hips", center - side * half, center + side * half, depth);
            }
        }

        foreach (string side in new[] { "left", "right" })
        {
            int upper = Node(side + "UpperLeg"), lower = Node(side + "LowerLeg"), foot = Node(side + "Foot");
            if (upper >= 0 && lower >= 0)
                Add(side + "UpperLeg", DivaPosition(upper), DivaPosition(lower), targets[upper], true);
            if (lower >= 0 && foot >= 0)
                Add(side + "LowerLeg", DivaPosition(lower), DivaPosition(foot), targets[lower], true, 0.8f); // not the shoes
        }

        mResult.BodyCapsules = mBodyCapsules.Select(c => (c.A, c.B, c.Radius)).ToList();
        return mBodyCapsules;
    }

    private const int MaxCollisionsPerChain = 12;
    private const float SkirtMoveCancel = 0.5f;
    private int mCollisionCount;
    private readonly List<float> mMaterialOpacities = new(); // per material, as mMaterialLooks

    /// <summary>
    /// The bone a collision is attached to. The game moves a collision with the matrix of the bone
    /// it names, and the matrices of constraint EX nodes (the vrd_* bones that follow the stock
    /// bones) stay unmoved in the list it reads: collisions on them stayed where the body is at
    /// rest, so skirts and hair passed through a moving body. So a collision on a vrd_* bone (or on
    /// a bone that rigidly follows one) is attached to the stock bone that bone follows, as the
    /// game's own costumes attach theirs, in that bone's rest frame. The vrd_* bone turns with it,
    /// so the shape keeps its place on the body.
    /// </summary>
    private (string Name, Vector3 Position, Quaternion Rotation) CollisionFrame(ExBone owner)
    {
        for (var bone = owner; bone != null;)
        {
            if (bone.Block is ConstraintBlock constraint)
            {
                // A stock EX node (n_hara_b_wj_ex for the spine) has the same trouble: its nearest
                // real ancestor is used.
                var reference = Ref(constraint.SourceNodeName);
                for (int guard = 0; reference is { IsEx: true } && guard < 16; guard++)
                    reference = Ref(reference.ParentName);
                if (reference is { IsEx: false })
                    return (reference.Name, reference.Position, reference.Rotation);
                // Otherwise the stock bone the parent follows.
            }
            else if (bone.Block is not ExpressionBlock)
                break;
            string parentName = bone.ParentName;
            if (parentName == null || !mExByName.TryGetValue(parentName, out bone))
            {
                // The parent is a stock bone itself (vrd_hips hangs from the hips' stock bone).
                var stock = Ref(parentName);
                if (stock is { IsEx: false })
                    return (stock.Name, stock.Position, stock.Rotation);
                break;
            }
        }
        return (owner.Name, owner.Position, owner.Rotation);
    }

    /// <summary>A shape as a DIVA osage collision: type 1 ball (sphere), 2 cylinder (capsule), in its bone's frame.</summary>
    private OsageCollisionParameter ShapeCollision(Shape shape)
    {
        var (name, position, rotation) = CollisionFrame(mExByName[shape.Owner]);
        if (name != shape.Owner)
            mCollisionBones.Add($"{shape.Owner} → {name}");
        bool capsule = shape.Capsule && Vector3.DistanceSquared(shape.A, shape.B) > 1e-10f;
        var collision = new OsageCollisionParameter { Type = capsule ? 2u : 1u, Radius = shape.Radius };
        collision.Bone0.Name = name;
        collision.Bone0.Position = Vector3.Transform(shape.A - position, Quaternion.Inverse(rotation));
        collision.Bone1.Name = name;
        collision.Bone1.Position = Vector3.Transform((capsule ? shape.B : shape.A) - position, Quaternion.Inverse(rotation));
        return collision;
    }

    private readonly SortedSet<string> mCollisionBones = new();

    private OsageSkinParameter CreateOsageParameter(OsageBlock block, List<SpringJoint> joints, SpringChain chain, ChainType kind)
    {
        var template = mGame.OsageTemplate;
        float stiffness = joints.Average(x => x.Stiffness);
        float drag = joints.Average(x => x.DragForce);
        float gravity = joints.Average(x => x.GravityPower);

        var parameter = new OsageSkinParameter
        {
            Name = block.ExternalName,
            Force = template?.Force ?? 0.01f,
            ForceGain = template?.ForceGain ?? 0.3f,
            // VRM drag 0..1 (VRoid default 0.4) scales the stock air resistance.
            AirResistance = Math.Clamp((template?.AirResistance ?? 0.5f) * (0.5f + 1.25f * drag), 0.05f, 1.0f),
            RotationY = template?.RotationY ?? 0,
            RotationZ = template?.RotationZ ?? 0,
            InitRotationY = 0,
            InitRotationZ = 0,
            Friction = template?.Friction ?? 1.0f,
            WindAffection = template?.WindAffection ?? 0.5f,
            CollisionType = template?.CollisionType ?? 0,
            HingeY = template?.HingeY ?? 90,
            HingeZ = template?.HingeZ ?? 90,
            CollisionRadius = template?.CollisionRadius ?? 0,
            // VRM stiffness (VRoid default 1.0, range ~0-4) → DIVA stiffness (0..1).
            Stiffness = Math.Clamp((template?.Stiffness > 0 ? template.Stiffness : 0.1f) * stiffness, 0, 0.8f),
            MoveCancel = template?.MoveCancel ?? 0
        };

        // Gravity: VRoid usually keeps hair up with stiffness instead of gravity; reduce the
        // downward force accordingly when the VRM uses no gravity at all.
        if (gravity <= 0.001f)
            parameter.Force *= 0.5f;

        // Skirts: the stock baseline is hair, which made skirts hang heavy and swing slowly.
        var physics = mOptions.Physics;
        var (weightScale, stiffnessScale) = kind switch
        {
            ChainType.Skirt => (0.6f * physics.SkirtWeight, 1.3f * physics.SkirtStiffness),
            ChainType.Hair => (physics.HairWeight, physics.HairStiffness),
            // Breasts: firmer and lighter than other parts; their swing is also limited below.
            ChainType.Bust => (0.5f * physics.BustWeight, 3.0f * physics.BustStiffness),
            // Ties, ribbons, coat tails: they keep their modelled shape (draped over the chest)
            // instead of hanging straight through it.
            _ => (physics.OtherWeight, 3.0f * physics.OtherStiffness)
        };
        parameter.Force *= weightScale;
        parameter.Stiffness = Math.Clamp(parameter.Stiffness * stiffnessScale, 0, 0.9f);
        if (kind == ChainType.Skirt)
        {
            parameter.AirResistance = Math.Clamp(parameter.AirResistance * 0.75f, 0.05f, 1.0f);
            // Skirts follow the body's own movement: with none of it, walking forward left the
            // skirt behind, straight through the legs.
            parameter.MoveCancel = Math.Clamp(Math.Max(parameter.MoveCancel, SkirtMoveCancel), 0, 1);
        }

        var templateNode = template?.Nodes.FirstOrDefault();
        for (int i = 0; i < block.Nodes.Count; i++)
        {
            parameter.Nodes.Add(new OsageNodeParameter
            {
                // Skirt joints are given some thickness, so the leg collisions catch them.
                Radius = Math.Max(kind == ChainType.Skirt ? 0.025f * mResult.Scale : 0.005f, joints[i].HitRadius * mResult.Scale),
                Weight = templateNode?.Weight ?? 1.0f,
                InertialCancel = templateNode?.InertialCancel ?? 0,
                HingeYMin = templateNode?.HingeYMin ?? -90,
                HingeYMax = templateNode?.HingeYMax ?? 90,
                HingeZMin = templateNode?.HingeZMin ?? -90,
                HingeZMax = templateNode?.HingeZMax ?? 90
            });
        }

        // Breasts may move, but never far enough to warp the clothes over them.
        if (kind == ChainType.Bust)
        {
            float range = Math.Clamp(physics.BustRange, 1, 90);
            parameter.HingeY = range;
            parameter.HingeZ = range;
            foreach (var node in parameter.Nodes)
            {
                node.HingeYMin = -range;
                node.HingeYMax = range;
                node.HingeZMin = -range;
                node.HingeZMax = range;
            }
        }

        // Collisions: the VRM's own colliders (plus fitted hips/legs where a skirt has none), only
        // the ones the chain can reach, nearest first: every node is tested against every shape.
        var jointPositions = joints.Select(x => DivaPosition(x.Node)).ToList();
        var root = jointPositions[0];
        float reach = block.Nodes.Sum(x => x.Length) + 0.03f * mResult.Scale;
        var ordered = ChainShapes(chain, kind)
            .Where(x => SegmentDistance(root, x.A, x.B) <= reach + x.Radius)
            .OrderBy(x => jointPositions.Min(p => SegmentDistance(p, x.A, x.B) - x.Radius))
            .Select(ShapeCollision)
            .ToList();
        parameter.Collisions.AddRange(ordered.Take(MaxCollisionsPerChain));
        mCollisionCount += parameter.Collisions.Count;
        return parameter;
    }

    // ------------------------------------------------------------------ lip sync

    /// <summary>
    /// Eyes the game cannot turn through a bone (the stock face has no eye bone the avatar's eyes
    /// could follow) are turned by VRoidDiva.dll: the vertices skinned to the avatar's eye bones
    /// turn about the eye's centre by as much as the game's eye bone turns, which is what the eye
    /// bone itself would do. Avatars whose eyes look with blend shapes use those instead.
    /// </summary>
    private void BuildEyeVertices()
    {
        if (mModel.LooksWithExpressions)
            return;
        var eyes = new[] { mModel.Human("leftEye"), mModel.Human("rightEye") };
        var found = new int[2];
        for (int side = 0; side < 2; side++)
        {
            if (eyes[side] < 0)
                continue;
            // An eye bone that already follows a stock eye bone turns by itself.
            if (mExByName.TryGetValue(side == 0 ? "vrd_leftEye" : "vrd_rightEye", out var ex) && ex.Block is ConstraintBlock)
                eyes[side] = -1;
            else
                mResult.EyeCenters[side] = ToDiva(VrmWorld(eyes[side]));
        }

        if (eyes[0] < 0 && eyes[1] < 0)
            return;

        // Bones under an eye bone (VRoid has none, other tools sometimes do) turn with it.
        int SideOf(int node)
        {
            for (int n = node, depth = 0; n >= 0 && depth < 64; n = mModel.Nodes[n].Parent, depth++)
            {
                if (n == eyes[0])
                    return 0;
                if (n == eyes[1])
                    return 1;
            }
            return -1;
        }

        foreach (var primitive in mModel.Primitives)
        {
            if (primitive.Joints == null || primitive.Weights == null)
                continue;
            var weights = new (int Side, float Weight)[primitive.Positions.Length];
            bool any = false;
            for (int v = 0; v < weights.Length; v++)
            {
                weights[v] = (-1, 0);
                var sum = new float[2];
                for (int k = 0; k < 4; k++)
                {
                    int joint = primitive.Joints[v * 4 + k];
                    if (joint < 0 || primitive.Weights[v * 4 + k] <= 0)
                        continue;
                    int side = SideOf(joint);
                    if (side >= 0)
                        sum[side] += primitive.Weights[v * 4 + k];
                }
                int best = sum[0] >= sum[1] ? 0 : 1;
                if (sum[best] > 0.01f)
                {
                    weights[v] = (best, Math.Min(1, sum[best]));
                    found[best]++;
                    any = true;
                }
            }
            if (any)
                mEyeWeights[primitive] = weights;
        }

        mResult.HasEyeVertices = mEyeWeights.Count > 0;
        mLog($"Eyes: {found[0]} + {found[1]} vertices turn with the game's eyes" +
             (mEyeWeights.Count == 0 ? " (none found: the eyes stay still)" : ""));
    }

    /// <summary>Game bone indices (mot_bone_index, Mega Mix+) of the face bones the runtime reads.</summary>
    public static readonly (int Index, string[] Names)[] FaceBoneIndices =
    {
        (0x15, new[] { "kl_eye_l", "kl_eye_l_wj", "n_eye_l_wj_ex" }), (0x19, new[] { "kl_eye_r", "kl_eye_r_wj", "n_eye_r_wj_ex" }),
        (0x1D, new[] { "tl_eyelid_l_a_wj" }), (0x1F, new[] { "tl_eyelid_l_b_wj" }),
        (0x21, new[] { "tl_eyelid_r_a_wj" }), (0x23, new[] { "tl_eyelid_r_b_wj" }),
        (0x3F, new[] { "tl_mabu_l_d_b_wj" }), (0x45, new[] { "tl_mabu_l_u_b_wj" }),
        (0x4D, new[] { "tl_mabu_r_d_b_wj" }), (0x53, new[] { "tl_mabu_r_u_b_wj" }),
        (0x59, new[] { "tl_mayu_l_wj" }), (0x5F, new[] { "tl_mayu_r_wj" }),
        (0x2F, new[] { "tl_kuti_l_wj" }), (0x35, new[] { "tl_kuti_r_wj" }),
        (0x37, new[] { "tl_kuti_u_wj" }), (0x25, new[] { "tl_kuti_d_wj" })
    };

    /// <summary>
    /// The avatar's own blend shapes for the mouth (A I U E O), the eyes (blink, look) and the
    /// expressions (happy, angry, sad, relaxed, surprised), plus the stock face at rest: the runtime
    /// compares the game's face bones with it to know how far the eyes close, the brows move and
    /// the mouth corners rise, and blends the avatar's shapes to match. No bone is added to the face.
    /// </summary>
    private void BuildLipSync()
    {
        var aBinds = mModel.Expressions.TryGetValue("aa", out var a) && a.Count > 0 ? a : null;
        if (mOptions.LipSyncStrength <= 0)
            mResult.Notes.Add("Lip sync is turned off in the avatar's settings.");
        else if (aBinds == null)
            mResult.Notes.Add("The avatar has no 'A' mouth blend shape; lip sync is disabled.");

        // Shapes the avatar lacks fall back to a partly opened 'A'.
        var fallbackScale = new Dictionary<string, float> { ["ih"] = 0.3f, ["ou"] = 0.4f, ["ee"] = 0.6f, ["oh"] = 0.8f };
        var missing = new List<string>();
        var present = new HashSet<string>();
        int moved = 0;

        float StrengthOf(string shape) => Array.IndexOf(MorphMesh.Visemes, shape) >= 0
            ? (aBinds == null ? 0 : mOptions.LipSyncStrength)
            : shape.StartsWith("blink") ? mOptions.BlinkStrength
            : shape.StartsWith("look") ? 1
            : mOptions.ExpressionStrength;

        foreach (var primitive in mModel.Primitives)
        {
            var perShape = new Vector3[MorphMesh.ShapeCount][];
            bool any = false;

            for (int i = 0; i < MorphMesh.ShapeCount; i++)
            {
                string shape = MorphMesh.Shapes[i];
                float scale = StrengthOf(shape);
                // Look shapes only where the avatar's eyes have no bones to turn (they would turn twice).
                if (scale <= 0 || (shape.StartsWith("look") && !mModel.LooksWithExpressions))
                    continue;
                if (!mModel.Expressions.TryGetValue(shape, out var binds) || binds.Count == 0)
                {
                    if (i >= MorphMesh.VisemeCount || aBinds == null)
                        continue;
                    binds = aBinds;
                    scale *= fallbackScale[shape];
                    if (primitive == mModel.Primitives[0])
                        missing.Add(shape);
                }

                Vector3[] total = null;
                foreach (var bind in binds.Where(x => x.Mesh == primitive.Mesh && x.MorphIndex < primitive.MorphDeltas.Count))
                {
                    total ??= new Vector3[primitive.Positions.Length];
                    var deltas = primitive.MorphDeltas[bind.MorphIndex];
                    for (int v = 0; v < total.Length; v++)
                        total[v] += ToDivaDirection(deltas[v]) * (bind.Weight * scale);
                }

                if (total != null && total.Any(x => x.LengthSquared() > 1e-12f))
                {
                    perShape[i] = total;
                    present.Add(shape);
                    any = true;
                }
            }

            if (!any)
                continue;

            mVisemeDeltas[primitive] = perShape;
            for (int v = 0; v < primitive.Positions.Length; v++)
            {
                if (perShape.Any(x => x != null && x[v].LengthSquared() > 1e-12f))
                    moved++;
            }
        }

        for (int i = 0; i < MorphMesh.ShapeCount; i++)
        {
            if (present.Contains(MorphMesh.Shapes[i]))
                mResult.ShapeMask |= 1u << i;
        }

        if (mVisemeDeltas.Count == 0)
        {
            mResult.Notes.Add("The avatar's blend shapes do not move any vertex; lip sync and expressions are disabled.");
            return;
        }

        if (missing.Count > 0)
            mResult.Notes.Add($"The avatar has no {string.Join("/", missing.Select(x => x.ToUpperInvariant()))} " +
                              "blend shape; a partly opened 'A' is used for it.");

        // The stock lip bones at bind pose tell the runtime what a closed mouth looks like.
        var upper = Ref("tl_kuti_u_wj");
        var lower = Ref("tl_kuti_d_wj");
        var left = Ref("tl_kuti_l_wj");
        var right = Ref("tl_kuti_r_wj");
        if (upper != null && lower != null)
            mResult.MouthRestGap = Vector3.Distance(upper.Position, lower.Position);
        if (left != null && right != null)
            mResult.MouthRestWidth = Vector3.Distance(left.Position, right.Position);

        // The stock face at rest, in the head's frame (axes normalised), and the head's directions.
        var head = Ref("j_kao_wj") ?? Ref("kl_kao") ?? Ref("cl_kao");
        if (head != null && Matrix4x4.Invert(head.BindPose, out var inverseHead))
        {
            foreach (var (index, names) in FaceBoneIndices)
            {
                var bone = names.Select(Ref).FirstOrDefault(x => x != null);
                if (bone == null)
                    continue;
                var relative = bone.BindPose * inverseHead;
                var x = Vector3.Normalize(new Vector3(relative.M11, relative.M12, relative.M13));
                var y = Vector3.Normalize(new Vector3(relative.M21, relative.M22, relative.M23));
                var z = Vector3.Normalize(new Vector3(relative.M31, relative.M32, relative.M33));
                relative.M11 = x.X; relative.M12 = x.Y; relative.M13 = x.Z;
                relative.M21 = y.X; relative.M22 = y.Y; relative.M23 = y.Z;
                relative.M31 = z.X; relative.M32 = z.Y; relative.M33 = z.Z;
                mResult.FaceRest.Add(new FaceRestBone { MotionIndex = index, Name = bone.Name, Relative = relative });
            }

            float facing = Facing(Ref("kl_toe_l_wj")?.Position, Ref("kl_asi_l_wj_co")?.Position ?? Ref("kl_asi_l_wj")?.Position, 1);
            float leftSide = ((Ref("kl_te_l_wj") ?? Ref("kl_waki_l_wj"))?.Position.X ?? 1) >= 0 ? 1 : -1;
            Vector3 Local(Vector3 world) => Vector3.Normalize(Vector3.TransformNormal(world, inverseHead));
            mResult.HeadUp = Local(Vector3.UnitY);
            mResult.HeadForward = Local(new Vector3(0, 0, facing));
            mResult.HeadLeft = Local(new Vector3(leftSide, 0, 0));

            var hx = Vector3.Normalize(new Vector3(head.BindPose.M11, head.BindPose.M12, head.BindPose.M13));
            var hy = Vector3.Normalize(new Vector3(head.BindPose.M21, head.BindPose.M22, head.BindPose.M23));
            var hz = Vector3.Cross(hx, hy);
            mResult.HeadRotation = new[] { hx.X, hx.Y, hx.Z, hy.X, hy.Y, hy.Z, hz.X, hz.Y, hz.Z };
            BuildEyeVertices();
        }

        mResult.LipSync = true;
        var visemes = MorphMesh.Visemes.Where(present.Contains).ToList();
        var others = MorphMesh.Shapes.Skip(MorphMesh.VisemeCount).Where(present.Contains).ToList();
        mLog($"Face: {moved} vertices; mouth shapes {(visemes.Count > 0 ? string.Join(" ", visemes) : "none")}; " +
             $"eye and expression shapes {(others.Count > 0 ? string.Join(" ", others) : "none")}; " +
             $"stock face bones at rest: {mResult.FaceRest.Count} of {FaceBoneIndices.Length}" +
             (mResult.FaceRest.Count < FaceBoneIndices.Length
                 ? $" (missing {string.Join(", ", FaceBoneIndices.Where(f => mResult.FaceRest.All(r => r.MotionIndex != f.Index)).Select(f => f.Names[0]))})"
                 : ""));
    }

    // ------------------------------------------------------------------ object building

    private Skin BuildSkin(out Dictionary<string, int> boneIndicesResult)
    {
        var skin = new Skin();
        var boneIndices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        boneIndicesResult = boneIndices;
        var infos = new Dictionary<string, BoneInfo>(StringComparer.OrdinalIgnoreCase);

        void Add(BoneInfo info)
        {
            if (infos.ContainsKey(info.Name))
                return;
            infos[info.Name] = info;
            boneIndices[info.Name] = skin.Bones.Count;
            skin.Bones.Add(info);
        }

        foreach (string name in mRealBones)
        {
            var reference = Ref(name);
            if (reference != null)
                Add(new BoneInfo { Name = name, Id = reference.Id, InverseBindPoseMatrix = reference.InverseBindPose });
        }

        foreach (var block in mCopiedBlocks)
        {
            var reference = Ref(block.Name);
            if (reference != null)
                Add(new BoneInfo { Name = block.Name, IsEx = true, InverseBindPoseMatrix = reference.InverseBindPose });
        }

        foreach (var ex in mExBones.Where(x => x.Skinned))
            Add(new BoneInfo { Name = ex.Name, IsEx = true, InverseBindPoseMatrix = ex.InverseBind });

        foreach (var info in skin.Bones)
        {
            string parent = mExByName.TryGetValue(info.Name, out var ex)
                ? ex.ParentName
                : mCopiedBlocks.FirstOrDefault(x => x.Name.Equals(info.Name, StringComparison.OrdinalIgnoreCase))?.ParentName
                  ?? Ref(info.Name)?.ParentName;

            if (parent != null && infos.TryGetValue(parent, out var parentInfo) && parentInfo != info)
                info.Parent = parentInfo;
        }

        // EX definitions, parents before children.
        skin.Blocks.AddRange(mCopiedBlocks.Select(Clone));
        skin.Blocks.AddRange(mExBones.Where(x => x.Block != null).Select(x => x.Block));
        skin.Blocks.AddRange(mOsageBlocks);
        return skin;
    }

    private static NodeBlock Clone(NodeBlock block)
    {
        // Blocks are written as-is; sharing the instance with the reference set is fine because
        // the reference set is never saved. A shallow copy keeps the two independent anyway.
        return (NodeBlock)block.GetType().GetMethod("MemberwiseClone",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(block, null);
    }

    private string BoneFor(int vrmNode)
    {
        for (int n = vrmNode; n >= 0; n = mModel.Nodes[n].Parent)
        {
            if (mExByNode.TryGetValue(n, out var ex))
                return ex.Name;
        }

        return mExByNode[mModel.Human("hips")].Name;
    }

    private DivaObject BuildBody(TextureSet textureSet)
    {
        var body = new DivaObject
        {
            Name = $"{mOptions.ObjectSetName}_VRD_BODY",
            Id = MurmurHash.Calculate($"{mOptions.ObjectSetName}_VRD_BODY"),
            Skin = BuildSkin(out var boneIndices)
        };

        var materialIndices = new Dictionary<int, int>();
        var textureCache = new Dictionary<(int, Vector4), Texture>();

        foreach (var primitive in mModel.Primitives)
        {
            int source = Math.Clamp(primitive.Material, 0, mModel.Materials.Count - 1);
            if (!materialIndices.TryGetValue(source, out int materialIndex))
            {
                materialIndex = body.Materials.Count;
                materialIndices[source] = materialIndex;
                body.Materials.Add(CreateMaterial(mModel.Materials[source], textureSet, textureCache));
            }

            foreach (var mesh in BuildMeshes(primitive, (uint)materialIndex, boneIndices))
                body.Meshes.Add(mesh);
        }

        // Look like the game's own meshes: tangents, the stock vertex attributes and stock-based materials.
        var stockObjects = mGame.StockObjects;
        var stockMesh = stockObjects.Where(x => mGame.BodyObjects.Contains(x.Name)).SelectMany(x => x.Meshes).FirstOrDefault()
                        ?? stockObjects.SelectMany(x => x.Meshes).FirstOrDefault();
        var stockSubMesh = stockMesh?.SubMeshes.FirstOrDefault();
        foreach (var mesh in body.Meshes)
        {
            MeshFinisher.GenerateTangents(mesh);
            MeshFinisher.MatchStockAttributes(mesh, stockMesh);
            if (stockMesh != null)
                mesh.Flags = stockMesh.Flags;
            foreach (var subMesh in mesh.SubMeshes)
            {
                MeshFinisher.ToTriangleStrip(subMesh);
                MeshFinisher.MatchStockSubMesh(subMesh, stockSubMesh);
            }
        }

        if (stockSubMesh != null)
            mLog($"Stock sub-mesh: {MeshFinisher.Describe(stockMesh, stockSubMesh)}");
        if (body.Meshes.Count > 0)
            mLog($"Avatar sub-mesh: {MeshFinisher.Describe(body.Meshes[0], body.Meshes[0].SubMeshes[0])}");

        var stockMaterials = stockObjects.SelectMany(x => x.Materials).ToList();
        var stockSkin = stockMaterials.FirstOrDefault(x => x.ShaderName == "SKIN");
        var stockCloth = stockMaterials.FirstOrDefault(x => x.ShaderName == "CLOTH") ??
                         stockMaterials.FirstOrDefault(x => x.ShaderName is not ("SKIN" or "EYEBALL" or "EYELENS" or "HAIR" or "TIGHTS"));
        var summary = new List<string>();
        for (int i = 0; i < body.Materials.Count; i++)
        {
            var material = body.Materials[i];
            string shader = material.ShaderName;
            var template = stockMaterials.FirstOrDefault(x => x.ShaderName == shader) ??
                           (shader == "SKIN" ? stockSkin ?? stockCloth : stockCloth ?? stockSkin);
            var finished = MeshFinisher.FromStock(template, material);

            // Look settings: stock materials limit highlights with specular textures VRoid models lack,
            // so the highlight strength is set here (much lower than stock by default).
            var (key, look) = i < mMaterialLooks.Count ? mMaterialLooks[i] : ("", new MaterialLook());
            float gloss = look.Gloss >= 0 ? look.Gloss : MaterialLook.DefaultGloss(finished.ShaderName);
            finished.Specular = new Vector4(gloss, gloss, gloss, 1);
            finished.Shininess = MathF.Pow(2, 1 + 7 * look.Sharpness);
            var diffuse = finished.Diffuse;
            finished.Diffuse = new Vector4(diffuse.X * look.Brightness, diffuse.Y * look.Brightness, diffuse.Z * look.Brightness, diffuse.W);
            body.Materials[i] = finished;
            summary.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{key}: {finished.ShaderName.ToLowerInvariant()} gloss {gloss:0.##} sharpness {look.Sharpness:0.##} brightness {look.Brightness:0.##}" +
                $" {(finished.AlphaTexture || finished.AlphaMaterial ? "blend" : finished.PunchThrough ? "cutout" : "opaque")}" +
                $"{(look.Transparency != "auto" ? " (set)" : "")}{(i < mMaterialOpacities.Count && mMaterialOpacities[i] < 1 ? $" opacity {mMaterialOpacities[i]:0.##}" : "")}"));
        }

        if (stockMaterials.Count > 0)
            mLog($"Materials based on stock {stockSkin?.Name ?? "-"} (skin) and {stockCloth?.Name ?? "-"} (cloth); " +
                 $"vertex data matches {(stockMesh != null ? "the stock body" : "defaults")}");
        // Blended materials: the game draws a sub-mesh in its see-through pass only when it is marked so.
        foreach (var mesh in body.Meshes)
        foreach (var subMesh in mesh.SubMeshes)
        {
            var m = body.Materials[(int)subMesh.MaterialIndex];
            if (m.AlphaTexture || m.AlphaMaterial)
                subMesh.Flags |= SubMeshFlags.Transparent;
            else
                subMesh.Flags &= ~SubMeshFlags.Transparent;
        }

        foreach (string line in summary.Distinct())
            mLog("  material " + line);

        if (body.Meshes.Count == 0)
            throw new InvalidDataException("The VRM contains no triangle geometry.");

        AabbCalculator.Calculate(body);
        var sphere = body.BoundingSphere;
        mLog($"Body: {body.Meshes.Count} meshes, {body.Meshes.Sum(x => x.Positions.Length)} vertices, " +
             $"{body.Skin.Bones.Count} skin bones; bounds centre ({sphere.Center.X:0.00}, {sphere.Center.Y:0.00}, {sphere.Center.Z:0.00}) " +
             $"radius {sphere.Radius:0.00}");
        if (body.Skin.Bones.Count > 320)
            mLog($"  warning: {body.Skin.Bones.Count} skin bones; avatars known to work in the game have had up to 313");
        return body;
    }

    private const int MaxVerticesPerMesh = 0xFFFE;
    private const int MaxBonesPerSubMesh = 0x40;

    private IEnumerable<Mesh> BuildMeshes(VrmPrimitive primitive, uint materialIndex, Dictionary<string, int> boneIndices)
    {
        int count = primitive.Positions.Length;

        // Final influences per vertex (skin bone index, weight), max 4.
        var influences = new (int Bone, float Weight)[count][];
        mVisemeDeltas.TryGetValue(primitive, out var visemeDeltas);
        mEyeWeights.TryGetValue(primitive, out var eyeWeights);

        for (int v = 0; v < count; v++)
        {
            var list = new Dictionary<int, float>();
            for (int k = 0; k < 4; k++)
            {
                int joint = primitive.Joints[v * 4 + k];
                float weight = primitive.Weights[v * 4 + k];
                if (joint < 0 || weight <= 0)
                    continue;
                int bone = boneIndices[BoneFor(joint)];
                list[bone] = list.GetValueOrDefault(bone) + weight;
            }

            if (list.Count == 0)
                list[boneIndices[BoneFor(mModel.Human("hips"))]] = 1;

            var top = list.OrderByDescending(x => x.Value).Take(4).ToArray();
            float sum = top.Sum(x => x.Value);
            influences[v] = top.Select(x => (x.Key, x.Value / sum)).ToArray();
        }

        var indices = primitive.Indices;
        bool flip = mResult.Mirrored;
        int triangleCount = indices.Length / 3;
        int triangle = 0;
        int part = 0;

        while (triangle < triangleCount)
        {
            var vertexRemap = new Dictionary<uint, ushort>();
            var vertexOrder = new List<uint>();
            var boneRemap = new Dictionary<int, ushort>();
            var boneOrder = new List<int>();
            var meshIndices = new List<uint>();

            for (; triangle < triangleCount; triangle++)
            {
                int newVertices = 0;
                var newBones = new HashSet<int>();
                for (int corner = 0; corner < 3; corner++)
                {
                    uint index = indices[triangle * 3 + corner];
                    if (vertexRemap.ContainsKey(index))
                        continue;
                    newVertices++;
                    foreach (var (bone, _) in influences[index])
                    {
                        if (!boneRemap.ContainsKey(bone))
                            newBones.Add(bone);
                    }
                }

                if (vertexOrder.Count + newVertices > MaxVerticesPerMesh ||
                    boneOrder.Count + newBones.Count > MaxBonesPerSubMesh)
                    break;

                for (int c = 0; c < 3; c++)
                {
                    int corner = flip ? 2 - c : c;
                    uint index = indices[triangle * 3 + corner];
                    if (!vertexRemap.TryGetValue(index, out ushort local))
                    {
                        local = (ushort)vertexOrder.Count;
                        vertexRemap[index] = local;
                        vertexOrder.Add(index);
                        foreach (var (bone, _) in influences[index])
                        {
                            if (!boneRemap.ContainsKey(bone))
                            {
                                boneRemap[bone] = (ushort)boneOrder.Count;
                                boneOrder.Add(bone);
                            }
                        }
                    }

                    meshIndices.Add(local);
                }
            }

            if (meshIndices.Count == 0)
                throw new InvalidDataException("A triangle references more bones than a DIVA sub-mesh allows.");

            int n = vertexOrder.Count;
            var mesh = new Mesh
            {
                Name = part == 0 ? primitive.Name : $"{primitive.Name}_{part}",
                Positions = new Vector3[n],
                Normals = new Vector3[n],
                TexCoords0 = new Vector2[n],
                BlendWeights = new Vector4[n],
                BlendIndices = new Vector4Int[n]
            };

            if (primitive.Colors != null)
                mesh.Colors0 = new Vector4[n];

            for (int i = 0; i < n; i++)
            {
                uint v = vertexOrder[i];
                mesh.Positions[i] = ToDiva(primitive.Positions[v]);
                var normal = ToDivaDirection(primitive.Normals[v]);
                mesh.Normals[i] = normal.LengthSquared() > 1e-12f ? Vector3.Normalize(normal) : Vector3.UnitY;
                mesh.TexCoords0[i] = primitive.TexCoords[v];
                if (mesh.Colors0 != null)
                    mesh.Colors0[i] = primitive.Colors[v];

                var w = new float[4];
                var b = new int[] { -1, -1, -1, -1 };
                var list = influences[v];
                for (int k = 0; k < list.Length; k++)
                {
                    b[k] = boneRemap[list[k].Bone];
                    w[k] = list[k].Weight;
                }

                mesh.BlendWeights[i] = new Vector4(w[0], w[1], w[2], w[3]);
                mesh.BlendIndices[i] = new Vector4Int(b[0], b[1], b[2], b[3]);
            }

            if (visemeDeltas != null || eyeWeights != null)
                AddMorphMesh(mesh, vertexOrder, visemeDeltas, eyeWeights);

            mesh.SubMeshes.Add(new SubMesh
            {
                MaterialIndex = materialIndex,
                PrimitiveType = PrimitiveType.Triangles,
                IndexFormat = IndexFormat.UInt16,
                Indices = meshIndices.ToArray(),
                BoneIndices = boneOrder.Select(x => (ushort)x).ToArray(),
                BonesPerVertex = 4
            });

            yield return mesh;
            part++;
        }
    }

    /// <summary>
    /// Makes the avatar's face meshes tell apart from every other avatar's: VRoidDiva.dll finds a
    /// face by its exact vertex positions, and two avatars made from the same VRoid base face
    /// otherwise share them (one then got the other's blend shapes and the other none). The lowest
    /// mantissa bits of the first two vertices take the signature (the object set ID, unique to
    /// the avatar): a change far below a micrometre.
    /// </summary>
    /// <summary>
    /// Makes every texture with alternatives tell apart from every other texture (of this or
    /// another avatar, which may share the picture): VRoidDiva.dll finds the texture by its exact
    /// data when the game loads it. The signature goes into the 1x1 mip's block, in the indices of
    /// pixels that block only pads (a 1x1 picture uses one of its 16 pixels): nothing visible changes.
    /// </summary>
    public static void SignTextures(ConvertResult result, uint signature)
    {
        for (int g = 0; g < result.TextureSwaps.Count; g++)
        {
            var texture = result.TextureSwaps[g].Base;
            var last = texture[texture.MipMapCount - 1];
            if (last.Width > 1 || last.Height > 1)
                continue; // never: the mip chains go down to 1x1
            int color = texture.Format == TextureFormat.DXT5 ? 8 : 0; // the colour block
            uint value = (signature & 0xFFFF) | ((uint)g << 16);
            last.Data[color + 5] = (byte)value;
            last.Data[color + 6] = (byte)(value >> 8);
            last.Data[color + 7] = (byte)(value >> 16);
            last.Data[color + 4] &= 0x03; // pixels 1-3: padding too
        }
    }

    /// <summary>
    /// Makes the avatar's face meshes tell apart from every other avatar's: VRoidDiva.dll finds a
    /// face by its exact vertex positions, and two avatars made from the same VRoid base face
    /// otherwise share them (one then got the other's blend shapes and the other none). The lowest
    /// mantissa bits of the first two vertices take the signature (the object set ID, unique to
    /// the avatar): a change far below a micrometre.
    /// </summary>

    public static void SignFaces(ConvertResult result, uint signature)
    {
        var done = new HashSet<Vector3[]>(ReferenceEqualityComparer.Instance);
        foreach (var morph in result.Morphs)
        {
            var positions = morph.Positions;
            if (positions.Length < 2 || !done.Add(positions))
                continue;
            uint bits = signature;
            for (int v = 0; v < 2; v++)
            {
                var p = positions[v];
                p.X = WithLowBits(p.X, ref bits);
                p.Y = WithLowBits(p.Y, ref bits);
                p.Z = WithLowBits(p.Z, ref bits);
                positions[v] = p;
            }
        }
    }

    private static float WithLowBits(float value, ref uint bits)
    {
        int raw = BitConverter.SingleToInt32Bits(value);
        raw = (raw & ~0x3F) | (int)(bits & 0x3F);
        bits >>= 6;
        return BitConverter.Int32BitsToSingle(raw);
    }

    private void AddMorphMesh(Mesh mesh, List<uint> vertexOrder, Vector3[][] visemeDeltas, (int Side, float Weight)[] eyeWeights)
    {
        var vertices = new List<int>();
        for (int i = 0; i < vertexOrder.Count; i++)
        {
            uint v = vertexOrder[i];
            if ((visemeDeltas != null && visemeDeltas.Any(x => x != null && x[v].LengthSquared() > 1e-12f)) ||
                (eyeWeights != null && eyeWeights[v].Side >= 0))
                vertices.Add(i);
        }

        if (vertices.Count == 0)
            return;

        var morph = new MorphMesh
        {
            Name = mesh.Name,
            Positions = mesh.Positions,
            Vertices = vertices.ToArray(),
            Deltas = new Vector3[MorphMesh.ShapeCount][]
        };

        for (int k = 0; k < MorphMesh.ShapeCount; k++)
        {
            if (visemeDeltas?[k] == null)
                continue;
            morph.Deltas[k] = new Vector3[vertices.Count];
            for (int j = 0; j < vertices.Count; j++)
                morph.Deltas[k][j] = visemeDeltas[k][vertexOrder[vertices[j]]];
        }

        if (eyeWeights != null)
        {
            for (int j = 0; j < vertices.Count; j++)
            {
                var (side, weight) = eyeWeights[vertexOrder[vertices[j]]];
                if (side >= 0)
                    morph.Eyes.Add((j, side, weight));
            }
        }

        mResult.Morphs.Add(morph);
    }

    /// <summary>
    /// "auto" transparency: VRoid marks eyebrows, lashes, hair and more as blended, which the game
    /// draws unreliably (with some characters' stock materials the cut-out parts show as solid
    /// boxes). Those are drawn as cutouts; blending is kept only for textures that are really
    /// see-through, such as glasses lenses.
    /// </summary>
    private AlphaMode AutoAlphaMode(VrmMaterial source)
    {
        if (source.AlphaMode != AlphaMode.Blend)
            return source.AlphaMode;
        if (source.BaseColorImage < 0)
            return AlphaMode.Mask;
        if (!mAutoAlpha.TryGetValue(source.BaseColorImage, out var mode))
        {
            var image = RgbaImage.Decode(mModel.Document.GetImage(source.BaseColorImage).Data);
            double share = image.SeeThroughShare();
            mode = share > SeeThroughForBlend ? AlphaMode.Blend : AlphaMode.Mask;
            mAutoAlpha[source.BaseColorImage] = mode;
            mLog(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"  {MaterialSettings.KeyFor(mModel, source)}: blended in the model, {share * 100:0}% partly see-through → " +
                $"{(mode == AlphaMode.Blend ? "blend" : "cutout")}"));
        }
        return mode;
    }

    private readonly Dictionary<int, AlphaMode> mAutoAlpha = new();
    private const double SeeThroughForBlend = 0.8;

    private Material CreateMaterial(VrmMaterial source, TextureSet textureSet, Dictionary<(int, Vector4), Texture> cache)
    {
        var look = mOptions.Materials.For(MaterialSettings.KeyFor(mModel, source));
        TextureChoice choice = null;
        if (source.BaseColorImage >= 0 && mOptions.TextureChoices.TryGetValue(source.BaseColorImage, out choice) && choice.Look != null)
            look = choice.Look;
        string shader = look.Shader == "auto" ? MaterialSettings.AutoShader(source.Name) : look.Shader.ToUpperInvariant();
        mMaterialLooks.Add((MaterialSettings.KeyFor(mModel, source), look));
        var alphaMode = look.Transparency switch
        {
            "opaque" => AlphaMode.Opaque,
            "cutout" => AlphaMode.Mask,
            "blend" => AlphaMode.Blend,
            _ => AutoAlphaMode(source)
        };
        // Opacity: the setting when the file gives one, otherwise the model's base colour alpha.
        float opacity = look.OpacitySet ? look.Opacity : Math.Clamp(source.BaseColor.W, 0, 1);
        mMaterialOpacities.Add(opacity);
        if (opacity < 1 && alphaMode == AlphaMode.Mask)
            alphaMode = AlphaMode.Blend;

        var material = new Material
        {
            Name = Truncate(source.Name, 63),
            ShaderName = shader,
            Diffuse = Vector4.One,
            Ambient = Vector4.One,
            Specular = new Vector4(0, 0, 0, 1),
            Emission = new Vector4(0, 0, 0, 1),
            Shininess = 1,
            DoubleSided = source.DoubleSided,
            CastShadow = true,
            ReceiveShadow = true
        };

        if (source.BaseColorImage >= 0)
        {
            // Opacity goes into the texture's alpha: the game's shaders take the texture's alpha but
            // not the material's (a material alpha of 0.5 left the part solid but for the picture's
            // own see-through edges).
            var tint = new Vector4(source.BaseColor.X, source.BaseColor.Y, source.BaseColor.Z, opacity < 1 ? opacity : 1);
            // The cache key tells transparency apart too: an opaque setting drops the texture's alpha.
            var cacheTint = new Vector4(tint.X, tint.Y, tint.Z, alphaMode == AlphaMode.Opaque ? -1 - tint.W : tint.W);
            if (!cache.TryGetValue((source.BaseColorImage, cacheTint), out var texture))
            {
                var data = choice?.Data ?? mModel.Document.GetImage(source.BaseColorImage).Data;
                RgbaImage decoded;
                try
                {
                    decoded = RgbaImage.Decode(data);
                }
                catch (Exception e) when (choice != null)
                {
                    mLog($"texture {choice.Key}: {Path.GetFileName(choice.File)} could not be read ({e.Message}); the model's own is used");
                    decoded = RgbaImage.Decode(mModel.Document.GetImage(source.BaseColorImage).Data);
                }
                // "opaque" with an opacity: the picture's own alpha is dropped, the opacity kept.
                bool solid = alphaMode == AlphaMode.Opaque && opacity < 1;
                if (solid)
                    decoded = decoded.Solid();
                var image = decoded.Tinted(tint.X, tint.Y, tint.Z, tint.W);
                string textureName = $"{mOptions.ObjectSetName}_TEX{cache.Count:D2}";

                // Other pictures: the size of the first, tinted the same.
                var others = new List<(TextureChoice Choice, RgbaImage Image)>();
                if (mOptions.TextureAlternatives.TryGetValue(source.BaseColorImage, out var alternatives))
                {
                    foreach (var other in alternatives)
                    {
                        try
                        {
                            var picture = RgbaImage.Decode(other.Data);
                            if (picture.Width != decoded.Width || picture.Height != decoded.Height)
                                picture = picture.Resized(decoded.Width, decoded.Height);
                            if (solid)
                                picture = picture.Solid();
                            others.Add((other, picture.Tinted(tint.X, tint.Y, tint.Z, tint.W)));
                        }
                        catch (Exception e)
                        {
                            mLog($"texture {other.Key}: {Path.GetFileName(other.File)} could not be read ({e.Message}); left out");
                        }
                    }
                }

                bool alpha = (alphaMode != AlphaMode.Opaque || solid) && (image.HasTransparency() || others.Any(x => x.Image.HasTransparency()));
                texture = TextureBuilder.Build(image, textureName, MurmurHash.Calculate(textureName), mOptions.MaxTextureSize, alpha);
                textureSet.Textures.Add(texture);
                cache[(source.BaseColorImage, cacheTint)] = texture;

                if (others.Count > 0)
                {
                    var swap = new TextureSwap { Key = others[0].Choice.Key, Base = texture };
                    foreach (var (other, picture) in others)
                    {
                        swap.Alternatives.Add(TextureBuilder.Build(picture, textureName, texture.Id, mOptions.MaxTextureSize, alpha));
                        swap.Files.Add(Path.GetFileName(other.File));
                    }
                    mResult.TextureSwaps.Add(swap);
                }
            }

            material.Diffuse = Vector4.One;
            material.MaterialTextures[0] = new MaterialTexture
            {
                Type = MaterialTextureType.Color,
                TextureId = texture.Id,
                RepeatU = true,
                RepeatV = true,
                Blend = 7,
                Filter = 2,
                MipMap = 2,
                TextureCoordinateTranslationType = MaterialTextureCoordinateTranslationType.UV
            };
            material.Flags |= MaterialFlags.Color;
            if (texture.Format == TextureFormat.DXT5)
                material.Flags |= MaterialFlags.ColorAlpha;
        }
        else
        {
            material.Diffuse = new Vector4(source.BaseColor.X, source.BaseColor.Y, source.BaseColor.Z, 1);
        }

        switch (alphaMode)
        {
            case AlphaMode.Mask:
                material.PunchThrough = true;
                break;
            case AlphaMode.Blend:
                material.AlphaTexture = true;
                material.SrcBlendFactor = BlendFactor.SrcAlpha;
                material.DstBlendFactor = BlendFactor.InverseSrcAlpha;
                break;
        }

        // Opacity below 1: the whole material is see-through, blended. With a texture the opacity is
        // in its alpha (above); without one, the material's alpha is all there is.
        if (opacity < 1)
        {
            material.AlphaMaterial = true;
            material.AlphaTexture = source.BaseColorImage >= 0;
            material.PunchThrough = false;
            material.SrcBlendFactor = BlendFactor.SrcAlpha;
            material.DstBlendFactor = BlendFactor.InverseSrcAlpha;
            if (source.BaseColorImage < 0)
            {
                var d = material.Diffuse;
                material.Diffuse = new Vector4(d.X, d.Y, d.Z, d.W * opacity);
            }
        }

        material.SortMaterialTextures();
        return material;
    }

    /// <summary>Size of the object's EX matrix table (one entry per name in the skin's string set).</summary>
    private void BuildRetargetTable(DivaObject body)
    {
        mResult.ExTableCount = new MikuMikuLibrary.Objects.Extra.StringSet(body.Skin).Strings.Count();
    }

    /// <summary>
    /// Diagnostic body variants: T1 = the body with the stock material (pink without stock textures),
    /// T2 = the body rigidly on the hip bone with its own materials, moved 0.7 m to the avatar's left,
    /// T3 = rigid with the stock material, moved 0.7 m to the right.
    /// </summary>
    private IEnumerable<DivaObject> BuildVariants(DivaObject body)
    {
        var stockMaterial = mGame.StockObjects.SelectMany(x => x.Materials).FirstOrDefault(x => x.ShaderName == "CLOTH")
                            ?? mGame.StockObjects.SelectMany(x => x.Materials).FirstOrDefault();

        var t1 = new DivaObject { Name = $"{mOptions.ObjectSetName}_VRD_T1", Skin = body.Skin, BoundingSphere = body.BoundingSphere };
        t1.Id = MurmurHash.Calculate(t1.Name);
        t1.Meshes.AddRange(body.Meshes);
        foreach (var material in body.Materials)
            t1.Materials.Add(stockMaterial != null ? MeshFinisher.Clone(stockMaterial) : material);
        yield return t1;
        yield return Rigid("T2", false, 0.7f);
        yield return Rigid("T3", true, -0.7f);
        mLog($"Diagnostic variants: T1 (stock material {stockMaterial?.Name ?? "-"}), T2 (rigid, own materials), T3 (rigid, stock material)");

        DivaObject Rigid(string tag, bool useStockMaterial, float offsetX)
        {
            string hipsSource = mExByNode[mModel.Human("hips")].ParentName;
            var hips = Ref(hipsSource);
            var skin = new Skin();
            skin.Bones.Add(new BoneInfo { Name = hipsSource, Id = hips.Id, InverseBindPoseMatrix = hips.InverseBindPose });
            var obj = new DivaObject { Name = $"{mOptions.ObjectSetName}_VRD_{tag}", Skin = skin };
            obj.Id = MurmurHash.Calculate(obj.Name);
            if (useStockMaterial && stockMaterial != null)
                obj.Materials.Add(MeshFinisher.Clone(stockMaterial));
            else
                obj.Materials.AddRange(body.Materials);

            foreach (var source in body.Meshes)
            {
                int n = source.Positions.Length;
                var mesh = new Mesh
                {
                    Name = source.Name,
                    Positions = source.Positions.Select(p => p + new Vector3(offsetX, 0, 0)).ToArray(),
                    Normals = source.Normals,
                    Tangents = source.Tangents,
                    TexCoords0 = source.TexCoords0,
                    TexCoords1 = source.TexCoords1,
                    Colors0 = source.Colors0,
                    BlendWeights = Enumerable.Repeat(new Vector4(1, 0, 0, 0), n).ToArray(),
                    BlendIndices = Enumerable.Repeat(new Vector4Int(0, -1, -1, -1), n).ToArray()
                };
                foreach (var sub in source.SubMeshes)
                {
                    mesh.SubMeshes.Add(new SubMesh
                    {
                        MaterialIndex = useStockMaterial ? 0 : sub.MaterialIndex,
                        PrimitiveType = sub.PrimitiveType,
                        IndexFormat = sub.IndexFormat,
                        Indices = sub.Indices,
                        BoneIndices = new ushort[] { 0 },
                        BonesPerVertex = 4
                    });
                }
                obj.Meshes.Add(mesh);
            }

            AabbCalculator.Calculate(obj);
            return obj;
        }
    }

    private DivaObject BuildDummy()
    {
        // One degenerate triangle on the hip bone: renders nothing, hides the stock parts.
        string hipsSource = mExByNode[mModel.Human("hips")].ParentName;
        var reference = Ref(hipsSource);
        var position = reference.Position;

        var skin = new Skin();
        skin.Bones.Add(new BoneInfo { Name = hipsSource, Id = reference.Id, InverseBindPoseMatrix = reference.InverseBindPose });

        var dummy = new DivaObject
        {
            Name = $"{mOptions.ObjectSetName}_VRD_HIDE",
            Id = MurmurHash.Calculate($"{mOptions.ObjectSetName}_VRD_HIDE"),
            Skin = skin
        };
        dummy.Materials.Add(new Material { Name = "hide", ShaderName = "BLINN" });

        var mesh = new Mesh
        {
            Name = "hide",
            Positions = new[] { position, position, position },
            Normals = new[] { Vector3.UnitY, Vector3.UnitY, Vector3.UnitY },
            TexCoords0 = new Vector2[3],
            BlendWeights = new[] { new Vector4(1, 0, 0, 0), new Vector4(1, 0, 0, 0), new Vector4(1, 0, 0, 0) },
            BlendIndices = new[] { new Vector4Int(0, -1, -1, -1), new Vector4Int(0, -1, -1, -1), new Vector4Int(0, -1, -1, -1) }
        };
        mesh.SubMeshes.Add(new SubMesh
        {
            MaterialIndex = 0,
            PrimitiveType = PrimitiveType.Triangles,
            IndexFormat = IndexFormat.UInt16,
            Indices = new uint[] { 0, 1, 2 },
            BoneIndices = new ushort[] { 0 },
            BonesPerVertex = 4
        });
        MeshFinisher.ToTriangleStrip(mesh.SubMeshes[0]);
        dummy.Meshes.Add(mesh);
        AabbCalculator.Calculate(dummy);
        return dummy;
    }

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];
}
