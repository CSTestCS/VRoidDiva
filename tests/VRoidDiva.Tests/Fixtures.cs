using System.Numerics;
using MikuMikuLibrary.Extensions;
using MikuMikuLibrary.Objects;
using MikuMikuLibrary.Objects.Extra.Blocks;
using VRoidDiva.Game;
using DivaObject = MikuMikuLibrary.Objects.Object;

namespace VRoidDiva.Tests;

/// <summary>
/// A synthetic stand-in for the stock character (no game data is available in tests).
/// Bone rest orientations are deliberately arbitrary, so the converter cannot rely on them
/// being identity.
/// </summary>
public static class SyntheticGame
{
    public static readonly (string Name, Vector3 Position, string Parent)[] Bones =
    {
        ("kl_kosi_etc_wj", new(0, 0.95f, 0), null),
        ("kl_mune_b_wj", new(0, 1.15f, 0), "kl_kosi_etc_wj"),
        ("kl_kubi", new(0, 1.36f, 0), "kl_mune_b_wj"),
        ("j_kao_wj", new(0, 1.44f, 0), "kl_kubi"),
        ("kl_ago_wj", new(0, 1.43f, 0.03f), "j_kao_wj"),
        ("kl_eye_l_wj", new(0.03f, 1.49f, 0.07f), "j_kao_wj"),
        ("kl_eye_r_wj", new(-0.03f, 1.49f, 0.07f), "j_kao_wj"),
        ("tl_eyelid_l_a_wj", new(0.03f, 1.5f, 0.08f), "j_kao_wj"),
        ("tl_eyelid_r_a_wj", new(-0.03f, 1.5f, 0.08f), "j_kao_wj"),
        ("tl_mayu_l_wj", new(0.03f, 1.52f, 0.085f), "j_kao_wj"),
        ("tl_mayu_r_wj", new(-0.03f, 1.52f, 0.085f), "j_kao_wj"),
        ("tl_kuti_u_wj", new(0, 1.415f, 0.095f), "j_kao_wj"),
        ("tl_kuti_d_wj", new(0, 1.411f, 0.095f), "j_kao_wj"),
        ("tl_kuti_l_wj", new(0.02f, 1.413f, 0.09f), "j_kao_wj"),
        ("tl_kuti_r_wj", new(-0.02f, 1.413f, 0.09f), "j_kao_wj"),
        ("kl_waki_l_wj", new(0.02f, 1.33f, 0), "kl_mune_b_wj"),
        ("j_kata_l_wj_cu", new(0.12f, 1.32f, 0), "kl_waki_l_wj"),
        ("j_ude_l_wj", new(0.34f, 1.2f, 0), "j_kata_l_wj_cu"),
        ("kl_te_l_wj", new(0.54f, 1.09f, 0), "j_ude_l_wj"),
        ("kl_waki_r_wj", new(-0.02f, 1.33f, 0), "kl_mune_b_wj"),
        ("j_kata_r_wj_cu", new(-0.12f, 1.32f, 0), "kl_waki_r_wj"),
        ("j_ude_r_wj", new(-0.34f, 1.2f, 0), "j_kata_r_wj_cu"),
        ("kl_te_r_wj", new(-0.54f, 1.09f, 0), "j_ude_r_wj"),
        ("j_momo_l_wj", new(0.08f, 0.9f, 0), "kl_kosi_etc_wj"),
        ("j_sune_l_wj", new(0.08f, 0.5f, 0), "j_momo_l_wj"),
        ("kl_asi_l_wj_co", new(0.08f, 0.08f, 0), "j_sune_l_wj"),
        ("kl_toe_l_wj", new(0.08f, 0.02f, 0.1f), "kl_asi_l_wj_co"),
        ("j_momo_r_wj", new(-0.08f, 0.9f, 0), "kl_kosi_etc_wj"),
        ("j_sune_r_wj", new(-0.08f, 0.5f, 0), "j_momo_r_wj"),
        ("kl_asi_r_wj_co", new(-0.08f, 0.08f, 0), "j_sune_r_wj"),
        ("kl_toe_r_wj", new(-0.08f, 0.02f, 0.1f), "kl_asi_r_wj_co")
    };

    public static Quaternion RestRotation(string name)
    {
        // Deterministic arbitrary orientation per bone.
        var random = new Random(name.GetHashCode() & 0x7FFFFFFF ^ name.Length * 7919);
        var axis = Vector3.Normalize(new Vector3((float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.5f,
            (float)random.NextDouble() - 0.5f) + new Vector3(0.01f));
        return Quaternion.CreateFromAxisAngle(axis, (float)(random.NextDouble() * Math.PI));
    }

    public static Matrix4x4 Bind(string name, Vector3 position) =>
        Matrix4x4.CreateFromQuaternion(RestRotation(name)) * Matrix4x4.CreateTranslation(position);

    public static ObjectSet CreateReferenceSet()
    {
        var body = new DivaObject { Name = "MIKITM301_BODY", Id = 1, Skin = new Skin() };
        var head = new DivaObject { Name = "MIKITM001_HEAD", Id = 2, Skin = new Skin() };
        uint id = 0;

        foreach (var (name, position, parent) in Bones)
        {
            Matrix4x4.Invert(Bind(name, position), out var inverse);
            var info = new BoneInfo { Name = name, Id = id++, InverseBindPoseMatrix = inverse };
            var target = name is "j_kao_wj" or "kl_ago_wj" or "kl_eye_l_wj" or "kl_eye_r_wj" || name.StartsWith("tl_") ? head : body;
            target.Skin.Bones.Add(info);
            if (name == "j_kao_wj")
                body.Skin.Bones.Add(new BoneInfo { Name = name, Id = info.Id, InverseBindPoseMatrix = inverse });
        }

        // A stock EX helper bone (spine twist) defined by a constraint, to exercise EX copying.
        var exPosition = new Vector3(0, 1.05f, 0);
        Matrix4x4.Invert(Bind("kl_mune_b_wj", exPosition), out var exInverse);
        body.Skin.Bones.Add(new BoneInfo { Name = "n_hara_b_wj_ex", IsEx = true, InverseBindPoseMatrix = exInverse });
        var kosi = Bind("kl_kosi_etc_wj", new Vector3(0, 0.95f, 0));
        Matrix4x4.Invert(kosi, out var kosiInverse);
        body.Skin.Blocks.Add(new ConstraintBlock
        {
            Name = "n_hara_b_wj_ex",
            ParentName = "kl_kosi_etc_wj",
            Position = Vector3.Transform(exPosition, kosiInverse),
            Scale = Vector3.One,
            Coupling = Coupling.Rigid,
            SourceNodeName = "kl_mune_b_wj",
            Data = new OrientationConstraintData()
        });

        var set = new ObjectSet();
        set.Objects.Add(head);
        set.Objects.Add(body);
        return set;
    }

    public static TextTable ItemTable() => TextTable.Parse(string.Join("\n",
        "cos.0.id=0", "cos.0.item.0=1", "cos.0.item.1=301", "cos.0.item.length=2", "cos.length=1",
        "item.0.attr=1", "item.0.data.obj.0.rpk=1", "item.0.data.obj.0.uid=MIKITM001_HEAD", "item.0.data.obj.length=1",
        "item.0.des_id=0", "item.0.flag=0", "item.0.name=HEAD", "item.0.no=1", "item.0.objset.0=MIKITM001",
        "item.0.objset.length=1", "item.0.org_itm=0", "item.0.sub_id=0", "item.0.type=0",
        "item.1.attr=1", "item.1.data.obj.0.rpk=3", "item.1.data.obj.0.uid=MIKITM301_BODY",
        "item.1.data.obj.1.rpk=4", "item.1.data.obj.1.uid=MIKITM301_BODY", "item.1.data.obj.length=2",
        "item.1.des_id=0", "item.1.flag=0", "item.1.name=BODY", "item.1.no=301", "item.1.objset.0=MIKITM301",
        "item.1.objset.length=1", "item.1.org_itm=0", "item.1.sub_id=1", "item.1.type=1",
        "item.length=2"));

    public static TextTable ModuleTable() => TextTable.Parse(string.Join("\n",
        "module.0.attr=0", "module.0.chara=MIKU", "module.0.cos=COS_001", "module.0.id=0", "module.0.name=MIKU",
        "module.0.ng=0", "module.0.shop_price=0", "module.0.sort_index=0",
        "module.1.attr=0", "module.1.chara=RIN", "module.1.cos=COS_001", "module.1.id=1", "module.1.name=RIN",
        "module.data_list.length=2"));

    public static GameData Create(MikuMikuLibrary.Objects.Extra.Parameters.OsageSkinParameter osageTemplate = null) =>
        GameData.FromParts(Character.Find("MIKU"), new[] { CreateReferenceSet() }, ItemTable(), ModuleTable(), osageTemplate);
}

/// <summary>
/// Evaluates bone world matrices the way the game is expected to: skeleton bones come from the
/// pose, EX constraint nodes take their position from the parent and their orientation from the
/// source, plain EX nodes follow their parent, and osage chains extend along each node's X axis.
/// </summary>
public sealed class GameSimulator
{
    private readonly Skin mSkin;
    private readonly Dictionary<string, Matrix4x4> mPose;
    private readonly Dictionary<string, Matrix4x4> mWorld = new(StringComparer.OrdinalIgnoreCase);

    public GameSimulator(Skin skin, Dictionary<string, Matrix4x4> pose)
    {
        mSkin = skin;
        mPose = pose;

        foreach (var block in skin.Blocks)
        {
            switch (block)
            {
                case ConstraintBlock constraint:
                {
                    var parent = World(constraint.ParentName);
                    var position = Vector3.Transform(constraint.Position, parent);
                    Matrix4x4.Decompose(World(constraint.SourceNodeName), out _, out var rotation, out _);
                    mWorld[constraint.Name] = Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(position);
                    break;
                }

                case ExpressionBlock expression:
                    mWorld[expression.Name] = Local(expression.Position, expression.Rotation) * World(expression.ParentName);
                    break;

                case OsageBlock osage:
                {
                    var root = Local(osage.Position, osage.Rotation) * World(osage.ParentName);
                    mWorld[osage.Name] = root;
                    var previous = root;
                    float previousLength = 0;
                    for (int i = 0; i < osage.Nodes.Count; i++)
                    {
                        var node = osage.Nodes[i];
                        var current = Euler(node.Rotation) * Matrix4x4.CreateTranslation(previousLength, 0, 0) * previous;
                        mWorld[node.Name] = current;
                        previous = current;
                        previousLength = node.Length;
                    }

                    break;
                }
            }
        }
    }

    public static Matrix4x4 Euler(Vector3 e)
    {
        // X applied first, then Y, then Z (the convention MikuMikuLibrary's ToEulerAngles inverts).
        var q = Quaternion.Concatenate(Quaternion.Concatenate(Quaternion.CreateFromAxisAngle(Vector3.UnitX, e.X),
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, e.Y)), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, e.Z));
        return Matrix4x4.CreateFromQuaternion(q);
    }

    private static Matrix4x4 Local(Vector3 position, Vector3 rotation) => Euler(rotation) * Matrix4x4.CreateTranslation(position);

    public Matrix4x4 World(string name)
    {
        if (mWorld.TryGetValue(name, out var world))
            return world;
        if (mPose.TryGetValue(name, out world))
            return world;
        throw new KeyNotFoundException($"Bone '{name}' is not defined.");
    }

    /// <summary>Skinning matrix of a skin bone: inverse bind × current world.</summary>
    public Matrix4x4 SkinMatrix(BoneInfo bone) => bone.InverseBindPoseMatrix * World(bone.Name);
}
