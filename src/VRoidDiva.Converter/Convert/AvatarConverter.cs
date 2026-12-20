using System.Numerics;
using System.Text.RegularExpressions;
using MikuMikuLibrary.Extensions;
using MikuMikuLibrary.Hashes;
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

    /// <summary>Multiplies the jaw weights solved from the "A" blend shape (0 disables lip sync).</summary>
    public float LipSyncStrength = 1.0f;
}

public sealed class ConvertResult
{
    public ObjectSet ObjectSet;
    public DivaObject Body;
    public DivaObject Dummy;
    public OsageSkinParameterSet SkinParameters;
    public float Scale;
    public bool Mirrored;
    public bool Rotated180;
    public int MappedBones;
    public int OsageChains;
    public bool LipSync;
    public List<string> Notes = new();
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
/// Lip sync: a jaw EX node copies the stock jaw bone (which the game drives from the song's
/// lip sync data). Its skin weights are solved from the avatar's own "A" mouth blend shape,
/// so the mouth opens the way the avatar's blend shape does.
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
    private readonly List<OsageBlock> mOsageBlocks = new();
    private readonly List<OsageSkinParameter> mOsageParameters = new();

    // Lip sync: per primitive, per vertex jaw weight.
    private ExBone mJaw;
    private readonly Dictionary<VrmPrimitive, float[]> mJawWeights = new();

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
        objectSet.TextureIds.AddRange(objectSet.TextureSet.Textures.Select(x => x.Id));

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

    private ReferenceBone Ref(string name) => mGame.Bones.TryGetValue(name, out var bone) ? bone : null;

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
                return candidate;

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
                    ex.Rotation = reference.Rotation;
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

    private void BuildOsage()
    {
        int chainIndex = 0;
        var used = new HashSet<int>(mExByNode.Keys);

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

            var frames = new List<Quaternion>();
            var frame = parent.Rotation;
            for (int i = 0; i < filtered.Count; i++)
            {
                var direction = i + 1 < filtered.Count ? positions[i + 1] - positions[i] : tailDirection;
                frame = AlignX(frame, direction);
                frames.Add(frame);

                float length = i + 1 < filtered.Count ? Vector3.Distance(positions[i], positions[i + 1]) : tailLength;
                var rotation = i == 0 ? Vector3.Zero : (Quaternion.Inverse(frames[i - 1]) * frame).ToEulerAngles();

                string nodeName = $"{id}_{i:000}_wj";
                block.Nodes.Add(new OsageNode { Name = nodeName, Length = length, Rotation = rotation });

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
            block.Rotation = (Quaternion.Inverse(parent.Rotation) * frames[0]).ToEulerAngles();

            mOsageBlocks.Add(block);
            mOsageParameters.Add(CreateOsageParameter(block, filtered, chain));
            chainIndex++;
        }

        mLog($"Physics: {mOsageBlocks.Count} osage chains from {mModel.SpringChains.Count} spring bone chains");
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

    private OsageSkinParameter CreateOsageParameter(OsageBlock block, List<SpringJoint> joints, SpringChain chain)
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

        var templateNode = template?.Nodes.FirstOrDefault();
        for (int i = 0; i < block.Nodes.Count; i++)
        {
            parameter.Nodes.Add(new OsageNodeParameter
            {
                Radius = Math.Max(0.005f, joints[i].HitRadius * mResult.Scale),
                Weight = templateNode?.Weight ?? 1.0f,
                InertialCancel = templateNode?.InertialCancel ?? 0,
                HingeYMin = templateNode?.HingeYMin ?? -90,
                HingeYMax = templateNode?.HingeYMax ?? 90,
                HingeZMin = templateNode?.HingeZMin ?? -90,
                HingeZMax = templateNode?.HingeZMax ?? 90
            });
        }

        // Collisions: the avatar's own colliders, closest to the chain first (max 12).
        var chainCenter = joints.Select(x => DivaPosition(x.Node)).Aggregate(Vector3.Zero, (a, b) => a + b) / joints.Count;
        var collisions = new List<(float Distance, OsageCollisionParameter Collision)>();

        foreach (var collider in chain.Colliders.Distinct())
        {
            if (collider.Node < 0 || collider.Node >= mModel.Nodes.Count || collider.Radius <= 0)
                continue;

            var owner = NearestEx(collider.Node);
            var world = mModel.Nodes[collider.Node].World;
            var head = ToDiva(Vector3.Transform(collider.Offset, world));
            var tail = collider.IsCapsule ? ToDiva(Vector3.Transform(collider.Tail, world)) : head;

            var collision = new OsageCollisionParameter
            {
                Type = collider.IsCapsule ? 2u : 1u,
                Radius = collider.Radius * mResult.Scale
            };
            collision.Bone0.Name = owner.Name;
            collision.Bone0.Position = Vector3.Transform(head - owner.Position, Quaternion.Inverse(owner.Rotation));
            collision.Bone1.Name = owner.Name;
            collision.Bone1.Position = Vector3.Transform(tail - owner.Position, Quaternion.Inverse(owner.Rotation));
            collisions.Add((Vector3.Distance(head, chainCenter), collision));
        }

        parameter.Collisions.AddRange(collisions.OrderBy(x => x.Distance).Take(12).Select(x => x.Collision));
        return parameter;
    }

    // ------------------------------------------------------------------ lip sync

    private void BuildLipSync()
    {
        int headNode = mModel.Human("head");
        if (!mExByNode.TryGetValue(headNode, out var head))
            return;

        if (mOptions.LipSyncStrength <= 0)
        {
            mResult.Notes.Add("Lip sync is turned off in the avatar's settings.");
            return;
        }

        string jawSource = PickSource("jaw");
        if (jawSource == null)
        {
            mResult.Notes.Add("The stock skeleton has no jaw bone; lip sync is disabled.");
            return;
        }

        if (!mModel.Expressions.TryGetValue("aa", out var binds) || binds.Count == 0)
        {
            mResult.Notes.Add("The avatar has no 'A' mouth blend shape; lip sync is disabled.");
            return;
        }

        // Rest-pose displacement of the "A" blend shape, in DIVA space, per primitive.
        var displacement = new Dictionary<VrmPrimitive, Vector3[]>();
        foreach (var primitive in mModel.Primitives)
        {
            Vector3[] total = null;
            foreach (var bind in binds.Where(x => x.Mesh == primitive.Mesh && x.MorphIndex < primitive.MorphDeltas.Count))
            {
                total ??= new Vector3[primitive.Positions.Length];
                var deltas = primitive.MorphDeltas[bind.MorphIndex];
                for (int v = 0; v < total.Length; v++)
                    total[v] += ToDivaDirection(deltas[v]) * bind.Weight;
            }

            if (total != null)
                displacement[primitive] = total;
        }

        float max = displacement.Values.SelectMany(x => x).Select(x => x.Length()).DefaultIfEmpty(0).Max();
        if (max < 1e-5f)
        {
            mResult.Notes.Add("The avatar's 'A' blend shape does not move any vertex; lip sync is disabled.");
            return;
        }

        // Fit a rotation about the left-right (X) axis to the vertices that move most (the chin):
        //   d.y = -θ (v.z - c.z),  d.z = θ (v.y - c.y)  → linear in (θ, θc.z, θc.y).
        var ata = new double[3, 3];
        var atb = new double[3];
        var chin = Vector3.Zero;
        int chinCount = 0;

        foreach (var (primitive, deltas) in displacement)
        {
            for (int v = 0; v < deltas.Length; v++)
            {
                if (deltas[v].Length() < 0.6f * max)
                    continue;

                var p = ToDiva(primitive.Positions[v]);
                chin += p;
                chinCount++;
                Accumulate(new double[] { -p.Z, 1, 0 }, deltas[v].Y);
                Accumulate(new double[] { p.Y, 0, -1 }, deltas[v].Z);
            }
        }

        void Accumulate(double[] row, double value)
        {
            for (int i = 0; i < 3; i++)
            {
                atb[i] += row[i] * value;
                for (int j = 0; j < 3; j++)
                    ata[i, j] += row[i] * row[j];
            }
        }

        chin /= Math.Max(1, chinCount);
        var solution = Solve3(ata, atb);
        Vector3 pivot;
        float theta;

        if (solution != null && Math.Abs(solution[0]) > 1e-3)
        {
            theta = (float)solution[0];
            pivot = new Vector3(head.Position.X, (float)(solution[2] / solution[0]), (float)(solution[1] / solution[0]));
        }
        else
        {
            pivot = new Vector3(head.Position.X, chin.Y + 0.035f * mResult.Scale, (chin.Z + head.Position.Z) * 0.5f);
            theta = 0;
        }

        // The pivot must sit inside the head, between the chin and the head joint.
        float headSize = Math.Max(0.05f, Vector3.Distance(head.Position, chin));
        if (theta == 0 || Vector3.Distance(pivot, head.Position) > 2.0f * headSize || Vector3.Distance(pivot, chin) < 0.01f)
        {
            pivot = new Vector3(head.Position.X, chin.Y + 0.035f * mResult.Scale, (chin.Z + head.Position.Z) * 0.5f);
            var arm = chin - pivot;
            var unit = Vector3.Cross(Vector3.UnitX, arm);
            float chinDelta = displacement.Values.SelectMany(x => x).Where(x => x.Length() >= 0.6f * max)
                .Select(x => Vector3.Dot(x, Vector3.Normalize(unit))).DefaultIfEmpty(max).Average();
            theta = chinDelta / Math.Max(1e-4f, unit.Length());
        }

        // Per-vertex jaw weight: how much of the full rotation reproduces the blend shape there.
        int moved = 0;
        foreach (var (primitive, deltas) in displacement)
        {
            var weights = new float[deltas.Length];
            for (int v = 0; v < deltas.Length; v++)
            {
                if (deltas[v].Length() < 0.02f * max)
                    continue;

                var u = theta * Vector3.Cross(Vector3.UnitX, ToDiva(primitive.Positions[v]) - pivot);
                float uu = u.LengthSquared();
                if (uu < 1e-12f)
                    continue;

                weights[v] = Math.Clamp(Vector3.Dot(deltas[v], u) / uu * mOptions.LipSyncStrength, 0, 1);
                if (weights[v] > 0.01f)
                    moved++;
            }

            mJawWeights[primitive] = weights;
        }

        var reference = Ref(jawSource);
        if (!reference.IsEx)
            mRealBones.Add(jawSource);

        mJaw = AddEx(new ExBone
        {
            Name = "vrd_jaw",
            ParentName = head.Name,
            Position = pivot,
            Rotation = reference.Rotation,
            Block = new ConstraintBlock
            {
                Name = "vrd_jaw",
                ParentName = head.Name,
                Coupling = Coupling.Rigid,
                SourceNodeName = jawSource,
                Data = new OrientationConstraintData { Offset = Vector3.Zero },
                Position = Vector3.Transform(pivot - head.Position, Quaternion.Inverse(head.Rotation)),
                Rotation = Vector3.Zero,
                Scale = Vector3.One
            }
        });

        mResult.LipSync = true;
        mLog($"Lip sync: jaw follows {jawSource}, {moved} vertices weighted from the 'A' blend shape " +
             $"(opening {theta * 180 / MathF.PI:F1}° at full A)");
    }

    private static double[] Solve3(double[,] a, double[] b)
    {
        var m = new double[3, 4];
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++)
                m[i, j] = a[i, j];
            m[i, 3] = b[i];
        }

        for (int col = 0; col < 3; col++)
        {
            int pivot = col;
            for (int row = col + 1; row < 3; row++)
            {
                if (Math.Abs(m[row, col]) > Math.Abs(m[pivot, col]))
                    pivot = row;
            }

            if (Math.Abs(m[pivot, col]) < 1e-12)
                return null;

            for (int j = 0; j < 4; j++)
                (m[col, j], m[pivot, j]) = (m[pivot, j], m[col, j]);

            for (int row = 0; row < 3; row++)
            {
                if (row == col)
                    continue;
                double factor = m[row, col] / m[col, col];
                for (int j = 0; j < 4; j++)
                    m[row, j] -= factor * m[col, j];
            }
        }

        return new[] { m[0, 3] / m[0, 0], m[1, 3] / m[1, 1], m[2, 3] / m[2, 2] };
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

        if (body.Meshes.Count == 0)
            throw new InvalidDataException("The VRM contains no triangle geometry.");

        AabbCalculator.Calculate(body);
        return body;
    }

    private const int MaxVerticesPerMesh = 0xFFFE;
    private const int MaxBonesPerSubMesh = 0x40;

    private IEnumerable<Mesh> BuildMeshes(VrmPrimitive primitive, uint materialIndex, Dictionary<string, int> boneIndices)
    {
        int count = primitive.Positions.Length;

        // Final influences per vertex (skin bone index, weight), max 4.
        var influences = new (int Bone, float Weight)[count][];
        mJawWeights.TryGetValue(primitive, out var jawWeights);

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

            float jaw = jawWeights?[v] ?? 0;
            if (jaw > 0.001f && mJaw != null)
            {
                foreach (int key in list.Keys.ToList())
                    list[key] *= 1 - jaw;
                int jawBone = boneIndices[mJaw.Name];
                list[jawBone] = list.GetValueOrDefault(jawBone) + jaw;
            }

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

    private Material CreateMaterial(VrmMaterial source, TextureSet textureSet, Dictionary<(int, Vector4), Texture> cache)
    {
        string name = source.Name.ToUpperInvariant();
        bool skin = (name.Contains("SKIN") || name.Contains("FACE_") || name.Contains("_FACE") || name.Contains("BODY_") ||
                     name.Contains("_BODY")) && !name.Contains("CLOTH");

        var material = new Material
        {
            Name = Truncate(source.Name, 63),
            ShaderName = skin ? "SKIN" : "CLOTH",
            Diffuse = new Vector4(1, 1, 1, source.BaseColor.W),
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
            var tint = source.BaseColor;
            if (!cache.TryGetValue((source.BaseColorImage, tint), out var texture))
            {
                var (data, _, _) = mModel.Document.GetImage(source.BaseColorImage);
                var image = RgbaImage.Decode(data).Tinted(tint.X, tint.Y, tint.Z, tint.W);
                string textureName = $"{mOptions.ObjectSetName}_TEX{cache.Count:D2}";
                bool alpha = source.AlphaMode != AlphaMode.Opaque && image.HasTransparency();
                texture = TextureBuilder.Build(image, textureName, MurmurHash.Calculate(textureName), mOptions.MaxTextureSize, alpha);
                textureSet.Textures.Add(texture);
                cache[(source.BaseColorImage, tint)] = texture;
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
            material.Diffuse = source.BaseColor;
        }

        switch (source.AlphaMode)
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

        material.SortMaterialTextures();
        return material;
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
        dummy.Meshes.Add(mesh);
        AabbCalculator.Calculate(dummy);
        return dummy;
    }

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];
}
