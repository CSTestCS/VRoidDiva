using System.Text;
using System.Text.Json;
using MikuMikuLibrary.Archives;
using MikuMikuLibrary.Databases;
using MikuMikuLibrary.Hashes;
using MikuMikuLibrary.IO;
using MikuMikuLibrary.Objects;
using MikuMikuLibrary.Textures;
using VRoidDiva.Convert;
using VRoidDiva.Game;

namespace VRoidDiva.Mod;

public sealed class NamedId
{
    public string Name { get; set; }
    public uint Id { get; set; }
}

/// <summary>
/// Everything needed to (re)write the shared mod databases for one converted avatar, stored in
/// cache/&lt;avatar&gt;.json so unchanged avatars are not converted again at every game start.
/// </summary>
public sealed class AvatarManifest
{
    public int Version { get; set; }
    public string Fingerprint { get; set; }
    public string SourceFile { get; set; }
    public string DisplayName { get; set; }
    public string Character { get; set; }
    public int Slot { get; set; }
    public int ModuleId { get; set; }
    public int ItemNumber { get; set; }
    public int CostumeId { get; set; }
    public string ObjectSetName { get; set; }
    public uint ObjectSetId { get; set; }
    public List<NamedId> Objects { get; set; } = new();
    public List<NamedId> Textures { get; set; } = new();
    public List<string> Files { get; set; } = new(); // relative to the mod folder

    // Templates taken from the stock tables (sub-keys without the "module.N." / "item.N." prefix).
    public Dictionary<string, string> ModuleTemplate { get; set; } = new();
    public Dictionary<string, string> ItemTemplate { get; set; } = new();
    public string ModuleLengthKey { get; set; }
    public string ItemTableEntryName { get; set; }
    public string ModuleTableEntryName { get; set; }
    public bool ModuleTableEncrypted { get; set; }
    public int BodyRpk { get; set; }

    /// <summary>
    /// The default costume's other items (head, arms...), mirrored so the avatar's costume fills the
    /// same slots, each holding only the invisible placeholder object.
    /// </summary>
    public List<CoverItem> CoverItems { get; set; } = new();

    /// <summary>Diagnostic: object shown in the body's place (null: the body), and objects shown by the placeholder item that fills the most slots.</summary>
    public string BodyObjectName { get; set; }
    public List<string> TestObjectNames { get; set; } = new();
    public List<int> HiddenRpks { get; set; } = new();

    /// <summary>The module select image made from avatars/&lt;model&gt;.png (null: none).</summary>
    public ModuleImageInfo ModuleImage { get; set; }

    // Where the stock game keeps each database.
    public string ObjDbPath { get; set; }
    public string TexDbPath { get; set; }
    public string ChritmPath { get; set; }
    public string ModuleTablePath { get; set; }
    public string StrArrayDirectory { get; set; }
}

public sealed class CoverItem
{
    public int Number { get; set; }
    public string Source { get; set; } // stock item name, for the log
    public Dictionary<string, string> Template { get; set; } = new();
    public List<int> Rpks { get; set; } = new(); // one per stock object
}

public static class ModOutput
{
    public const int ManifestVersion = 29; // 2: blend shape lip sync; 3: module IDs below 2000; 4: small object/texture IDs; 5: head item, stock-based materials; 6-7: costume items; 8: stock-copy diagnostic; 9: runtime retargeting; 10: retargeting off, diagnostic variants; 11: triangle strips; 12: material settings; 13: limb rest alignment, skirt physics, lip sync buffers; 14: module images, fewer collisions; 15: eye bones, draped skirts; 16: VRM colliders, face expressions; 17: eye vertices, face objects for every character; 18: bust physics, transparency, texture folders; 19: safe physics baseline; 20: skirt baseline from any module; 21: physics node limit; 22: stock slots keep alpha; 23: auto cutout, transparent sub-meshes; 24: opacity from the model; 25: breast collisions, draped ties, skirt follow; 26: signed faces, texture versions; 27: texture swaps in the game; 28: collisions on stock bones; 29: opacity in the texture alpha

    private static readonly JsonSerializerOptions sJson = new() { WriteIndented = true };

    public static string ManifestPath(string modDirectory, string avatarStem) =>
        Path.Combine(modDirectory, "cache", avatarStem + ".json");

    public static AvatarManifest LoadManifest(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<AvatarManifest>(File.ReadAllText(path)) : null;
        }
        catch
        {
            return null;
        }
    }

    public static void SaveManifest(string path, AvatarManifest manifest)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(manifest, sJson));
    }

    /// <summary>Fills the parts of the manifest that come from the stock tables.</summary>
    public static void FillTemplates(AvatarManifest manifest, GameData game)
    {
        var character = game.Character;

        // Module template: the character's first stock module.
        var modules = new List<(int Index, int Id)>();
        foreach (var (key, value) in game.ModuleTable.Values)
        {
            var parts = key.Split('.');
            if (parts.Length == 3 && parts[0] == "module" && parts[2] == "chara" && int.TryParse(parts[1], out int index) &&
                value.Equals(character.Name, StringComparison.OrdinalIgnoreCase))
            {
                modules.Add((index, game.ModuleTable.GetInt($"module.{index}.id", int.MaxValue)));
            }
        }

        if (modules.Count == 0)
            throw new InvalidDataException($"The module table has no {character.Name} module to use as a template.");

        int moduleIndex = modules.OrderBy(x => x.Id).First().Index;
        manifest.ModuleTemplate = game.ModuleTable.Subtree($"module.{moduleIndex}").ToDictionary(x => x.Key, x => x.Value);
        manifest.ModuleLengthKey = game.ModuleTable.Values.Keys.FirstOrDefault(x =>
            x.StartsWith("module.", StringComparison.Ordinal) && x.EndsWith("length", StringComparison.Ordinal) &&
            !x.Split('.').Any(p => p.All(char.IsDigit))) ?? "module.data_list.length";

        // Item template: the default costume's item that carries the body.
        string bodyItem = null;
        int bodyRpk = -1;
        foreach (string item in game.DefaultCostumeItems)
        {
            for (int o = 0; o < game.ItemTable.GetInt($"{item}.data.obj.length"); o++)
            {
                string uid = game.ItemTable.Get($"{item}.data.obj.{o}.uid");
                if (uid != null && game.BodyObjects.Contains(uid, StringComparer.OrdinalIgnoreCase))
                {
                    bodyItem = item;
                    bodyRpk = game.ItemTable.GetInt($"{item}.data.obj.{o}.rpk");
                    break;
                }
            }

            if (bodyItem != null)
                break;
        }

        if (bodyItem == null)
        {
            bodyItem = game.DefaultCostumeItems.FirstOrDefault()
                       ?? throw new InvalidDataException($"The default {character.Name} costume has no items.");
            bodyRpk = game.ItemTable.GetInt($"{bodyItem}.data.obj.0.rpk");
        }

        manifest.ItemTemplate = game.ItemTable.Subtree(bodyItem).ToDictionary(x => x.Key, x => x.Value);
        manifest.BodyRpk = bodyRpk;
        manifest.HiddenRpks = game.DefaultCostumeRpks.Where(x => x != bodyRpk).ToList();

        // Every other item of the default costume gets a placeholder counterpart (same item type, so
        // the same slots), which replaces e.g. the stock head and hands.
        manifest.CoverItems = game.DefaultCostumeItems.Where(x => x != bodyItem).Select(item => new CoverItem
        {
            Source = game.ItemTable.Get($"{item}.name") ?? item,
            Template = game.ItemTable.Subtree(item).ToDictionary(x => x.Key, x => x.Value),
            Rpks = Enumerable.Range(0, Math.Max(1, game.ItemTable.GetInt($"{item}.data.obj.length")))
                .Select(o => game.ItemTable.GetInt($"{item}.data.obj.{o}.rpk", -1)).ToList()
        }).ToList();
        manifest.ItemTableEntryName = game.ItemTableEntryName;
        manifest.ModuleTableEntryName = game.ModuleTableEntryName;
        manifest.ModuleTableEncrypted = game.ModuleTableEncrypted;

        manifest.ObjDbPath = ModPath(game.FindRomPath("obj_db.bin", "rom/objset/obj_db.bin"));
        manifest.TexDbPath = ModPath(game.FindRomPath("tex_db.bin", "rom/objset/tex_db.bin"));
        manifest.ChritmPath = ModPath(game.FindRomPath("chritm_prop.farc", "rom/chritm_prop.farc"));
        manifest.ModuleTablePath = ModPath(game.FindRomPath("gm_module_tbl.farc", "rom/gm_module_tbl.farc"));
        manifest.StrArrayDirectory = "rom/lang2";
    }

    /// <summary>"rom/objset/obj_db.bin" → "rom/objset/mod_obj_db.bin" (DIVA Mod Loader mod database).</summary>
    private static string ModPath(string romPath)
    {
        string directory = Path.GetDirectoryName(romPath)!.Replace('\\', '/');
        return $"{directory}/mod_{Path.GetFileName(romPath)}";
    }

    /// <summary>Writes the avatar's object set archive and osage parameters.</summary>
    public static void WriteAvatarFiles(string modDirectory, AvatarManifest manifest, ConvertResult result)
    {
        manifest.Files.Clear();

        string baseName = manifest.ObjectSetName.ToLowerInvariant();
        string objFileName = $"{baseName}_obj.bin";
        string texFileName = $"{baseName}_tex.bin";

        var objectSet = result.ObjectSet;
        objectSet.Format = BinaryFormat.FT;
        objectSet.TextureSet.Format = BinaryFormat.FT;

        var objStream = new MemoryStream();
        objectSet.Save(objStream, null, null, null, true);
        var texStream = new MemoryStream();
        objectSet.TextureSet.Save(texStream, true);

        string farcRelative = $"rom/objset/{baseName}.farc";
        WriteFarc(Path.Combine(modDirectory, farcRelative), (objFileName, objStream), (texFileName, texStream));
        manifest.Files.Add(farcRelative);

        if (result.SkinParameters.Parameters.Count > 0)
        {
            string skpRelative = $"rom/skin_param/ext_skp_{result.Body.Name.ToLowerInvariant()}.txt";
            string skpPath = Path.Combine(modDirectory, skpRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(skpPath)!);
            result.SkinParameters.Format = BinaryFormat.DT; // classic text format
            using (var stream = File.Create(skpPath))
                result.SkinParameters.Save(stream, true);
            manifest.Files.Add(skpRelative);
        }

        if (result.TextureSwaps.Count > 0)
        {
            string swapRelative = TextureSwapPath(manifest);
            WriteTextureSwaps(Path.Combine(modDirectory, swapRelative), result.TextureSwaps);
            manifest.Files.Add(swapRelative);
        }

        // Always written: it carries the runtime retargeting as well as the blend shapes.
        {
            string morphRelative = MorphPath(manifest);
            WriteMorphs(Path.Combine(modDirectory, morphRelative), manifest, result);
            manifest.Files.Add(morphRelative);
        }

        manifest.Objects = objectSet.Objects.Select(x => new NamedId { Name = x.Name, Id = x.Id }).ToList();
        manifest.BodyObjectName = result.Variants.Count > 0 ? result.Variants[0].Name : null;
        manifest.TestObjectNames = result.Variants.Skip(1).Select(x => x.Name).ToList();
        manifest.Textures = objectSet.TextureSet.Textures.Select(x => new NamedId { Name = x.Name, Id = x.Id }).ToList();
    }

    public static string TextureSwapPath(AvatarManifest manifest) => $"texswap/{manifest.ObjectSetName.ToLowerInvariant()}.vdt";

    /// <summary>FNV-1a over every mip of the texture, as VRoidDiva.dll hashes what the game uploads.</summary>
    public static ulong TextureHash(Texture texture)
    {
        ulong hash = 14695981039346656037ul;
        for (int mip = 0; mip < texture.MipMapCount; mip++)
        {
            foreach (byte b in texture[mip].Data)
            {
                hash ^= b;
                hash *= 1099511628211ul;
            }
        }
        return hash;
    }

    /// <summary>
    /// texswap/&lt;set&gt;.vdt: the avatar's textures that have other pictures, each recognised by the
    /// hash of its data, with the other pictures encoded exactly like it.
    /// </summary>
    public static void WriteTextureSwaps(string path, IReadOnlyList<TextureSwap> swaps)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(Encoding.ASCII.GetBytes("VDTX"));
        writer.Write(1u);
        writer.Write((uint)swaps.Count);
        foreach (var swap in swaps)
        {
            var t = swap.Base;
            int bytes = Enumerable.Range(0, t.MipMapCount).Sum(m => t[m].Data.Length);
            writer.Write(TextureHash(t));
            writer.Write(t.Format == TextureFormat.DXT5 ? 3u : 1u); // BC3 or BC1
            writer.Write((uint)t.Width);
            writer.Write((uint)t.Height);
            writer.Write((uint)t.MipMapCount);
            writer.Write((uint)swap.Alternatives.Count);
            writer.Write((uint)bytes);
            WriteName(writer, swap.Key);
            foreach (string file in swap.Files)
                WriteName(writer, file);
            foreach (var other in swap.Alternatives)
            {
                if (other.Width != t.Width || other.Height != t.Height || other.Format != t.Format || other.MipMapCount != t.MipMapCount)
                    throw new InvalidOperationException($"a picture of texture {swap.Key} was not encoded like the texture");
                for (int m = 0; m < other.MipMapCount; m++)
                    writer.Write(other[m].Data);
            }
        }

        static void WriteName(BinaryWriter writer, string name)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(name ?? "");
            writer.Write((ushort)Math.Min(utf8.Length, 255));
            writer.Write(utf8, 0, Math.Min(utf8.Length, 255));
        }
    }

    public static string MorphPath(AvatarManifest manifest) => $"morph/{manifest.ObjectSetName.ToLowerInvariant()}.vdm";

    public const uint MorphMagic = 0x4D445256; // "VRDM"
    public const int MorphVersion = 5;

    /// <summary>
    /// Writes the blend shape file VRoidDiva.dll reads (little endian):
    /// "VRDM", version 4, item number, chara index, rest lip gap, rest lip width, object set ID,
    /// shape count, world up, forward and left in the head bone's frame (3 × float3), whether eye
    /// vertices turn, the head bone's rest rotation (9 floats, rows), the eye centres (2 × float3),
    /// then the stock face at rest:
    /// bone count and per bone its game bone index and its matrix in the head's frame (12 floats:
    /// three axis rows and the position row); then mesh count and per mesh: vertex count, positions
    /// (float3 × count), morphed vertex count, morphed vertex indices, a bit mask of the shapes it
    /// has and, per shape present (in MorphMesh.Shapes order), float3 deltas × morphed count, then
    /// the eye vertices (count; morphed vertex slot, side 0/1, weight); then
    /// the body object ID, the EX matrix table size and 0 (retargeted bones, no longer used).
    /// </summary>
    public static void WriteMorphs(string path, AvatarManifest manifest, ConvertResult result)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(MorphMagic);
        writer.Write(MorphVersion);
        writer.Write(manifest.ItemNumber);
        writer.Write(Math.Max(0, Character.All.ToList().FindIndex(x => x.Name == manifest.Character)));
        writer.Write(result.MouthRestGap);
        writer.Write(result.MouthRestWidth);
        writer.Write(manifest.ObjectSetId);
        writer.Write(MorphMesh.ShapeCount);
        foreach (var v in new[] { result.HeadUp, result.HeadForward, result.HeadLeft })
        {
            writer.Write(v.X);
            writer.Write(v.Y);
            writer.Write(v.Z);
        }

        writer.Write(result.HasEyeVertices ? 1 : 0);
        foreach (float f in result.HeadRotation)
            writer.Write(f);
        foreach (var c in result.EyeCenters)
        {
            writer.Write(c.X);
            writer.Write(c.Y);
            writer.Write(c.Z);
        }

        writer.Write(result.FaceRest.Count);
        foreach (var bone in result.FaceRest)
        {
            var m = bone.Relative;
            writer.Write(bone.MotionIndex);
            foreach (float f in new[] { m.M11, m.M12, m.M13, m.M21, m.M22, m.M23, m.M31, m.M32, m.M33, m.M41, m.M42, m.M43 })
                writer.Write(f);
        }

        var morphs = result.LipSync ? result.Morphs : new List<MorphMesh>();
        writer.Write(morphs.Count);
        foreach (var morph in morphs)
        {
            writer.Write(morph.Positions.Length);
            foreach (var p in morph.Positions)
            {
                writer.Write(p.X);
                writer.Write(p.Y);
                writer.Write(p.Z);
            }

            writer.Write(morph.Vertices.Length);
            foreach (int v in morph.Vertices)
                writer.Write(v);

            uint mask = 0;
            for (int k = 0; k < MorphMesh.ShapeCount; k++)
            {
                if (morph.Deltas[k] != null)
                    mask |= 1u << k;
            }
            writer.Write(mask);

            for (int k = 0; k < MorphMesh.ShapeCount; k++)
            {
                if (morph.Deltas[k] == null)
                    continue;
                foreach (var d in morph.Deltas[k])
                {
                    writer.Write(d.X);
                    writer.Write(d.Y);
                    writer.Write(d.Z);
                }
            }

            writer.Write(morph.Eyes.Count);
            foreach (var (slot, side, weight) in morph.Eyes)
            {
                writer.Write(slot);
                writer.Write(side);
                writer.Write(weight);
            }
        }

        writer.Write(result.Body.Id);
        writer.Write(result.ExTableCount);
        writer.Write(0);
    }

    public static string ObjectSetFileName(AvatarManifest manifest) => $"{manifest.ObjectSetName.ToLowerInvariant()}_obj.bin";

    /// <summary>Paths of the shared files written by <see cref="WriteShared"/>, for cleanup.</summary>
    public static IEnumerable<string> SharedFiles(IEnumerable<AvatarManifest> manifests)
    {
        foreach (var m in manifests)
        {
            yield return m.ObjDbPath;
            yield return m.TexDbPath;
            yield return m.ChritmPath;
            yield return m.ModuleTablePath;
            yield return $"{m.StrArrayDirectory}/mod_str_array.toml";
            if (m.ModuleImage != null)
                yield return m.ModuleImage.SprDbPath;
        }
    }

    /// <summary>
    /// Writes the DIVA Mod Loader "mod_" databases shared by all avatars: object and texture
    /// databases, item tables, module table and module names.
    /// </summary>
    public static List<string> WriteShared(string modDirectory, IReadOnlyList<AvatarManifest> manifests)
    {
        var written = new List<string>();

        if (manifests.Count == 0)
            return written;

        foreach (var group in manifests.Where(x => x.ModuleImage != null).GroupBy(x => x.ModuleImage.SprDbPath))
        {
            ModuleImage.WriteDatabase(Path.Combine(modDirectory, group.Key), group.Select(x => x.ModuleImage));
            written.Add(group.Key);
        }

        foreach (var group in manifests.GroupBy(x => x.ObjDbPath))
        {
            var database = new ObjectDatabase { Format = BinaryFormat.FT };
            foreach (var m in group)
            {
                var set = new ObjectSetInfo
                {
                    Name = m.ObjectSetName,
                    Id = m.ObjectSetId,
                    FileName = ObjectSetFileName(m),
                    TextureFileName = $"{m.ObjectSetName.ToLowerInvariant()}_tex.bin",
                    ArchiveFileName = $"{m.ObjectSetName.ToLowerInvariant()}.farc"
                };
                set.Objects.AddRange(m.Objects.Select(x => new ObjectInfo { Name = x.Name, Id = x.Id }));
                database.ObjectSets.Add(set);
            }

            written.Add(SaveBinary(database, Path.Combine(modDirectory, group.Key)));
        }

        foreach (var group in manifests.GroupBy(x => x.TexDbPath))
        {
            var database = new TextureDatabase { Format = BinaryFormat.FT };
            foreach (var texture in group.SelectMany(x => x.Textures))
                database.Textures.Add(new TextureInfo { Name = texture.Name, Id = texture.Id });
            written.Add(SaveBinary(database, Path.Combine(modDirectory, group.Key)));
        }

        // Character item tables, one per character, in one archive.
        foreach (var group in manifests.GroupBy(x => x.ChritmPath))
        {
            var entries = new List<(string, MemoryStream)>();
            foreach (var character in group.GroupBy(x => x.ItemTableEntryName))
            {
                var table = new TextTable();
                int index = 0;
                int itemIndex = 0;
                foreach (var m in character.OrderBy(x => x.Slot))
                {
                    WriteItem(table, itemIndex++, m);
                    table.Set($"cos.{index}.id", m.CostumeId);
                    table.Set($"cos.{index}.item.0", m.ItemNumber);
                    int costumeItems = 1;
                    foreach (var cover in m.CoverItems.Where(x => x.Number > 0))
                    {
                        WriteCoverItem(table, itemIndex++, m, cover);
                        table.Set($"cos.{index}.item.{costumeItems++}", cover.Number);
                    }

                    table.Set($"cos.{index}.item.length", costumeItems);
                    index++;
                }

                table.Set("cos.length", index);
                table.Set("item.length", itemIndex);
                entries.Add((character.Key, new MemoryStream(table.ToBytes())));
            }

            string path = Path.Combine(modDirectory, group.Key);
            WriteFarc(path, entries.ToArray());
            written.Add(path);
        }

        // Module table.
        foreach (var group in manifests.GroupBy(x => x.ModuleTablePath))
        {
            var table = new TextTable();
            int index = 0;
            foreach (var m in group.OrderBy(x => x.Slot))
            {
                foreach (var (key, value) in m.ModuleTemplate)
                    table.Set($"module.{index}.{key}", value);

                table.Set($"module.{index}.id", m.ModuleId);
                table.Set($"module.{index}.name", AsciiName(m));
                table.Set($"module.{index}.chara", m.Character);
                table.Set($"module.{index}.cos", $"COS_{m.CostumeId + 1:D3}");
                table.Set($"module.{index}.sort_index", m.ModuleId);
                if (m.ModuleTemplate.ContainsKey("shop_price"))
                    table.Set($"module.{index}.shop_price", 0);
                index++;
            }

            table.Set(group.First().ModuleLengthKey ?? "module.data_list.length", index);

            string path = Path.Combine(modDirectory, group.Key);
            // Written in the same form as the stock table (DIVAFILE-encrypted on Mega Mix+).
            byte[] moduleBytes = table.ToBytes();
            if (group.First().ModuleTableEncrypted)
                moduleBytes = GameData.Wrap(moduleBytes);
            WriteFarc(path, (group.First().ModuleTableEntryName ?? "gm_module_id.bin", new MemoryStream(moduleBytes)));
            written.Add(path);
        }

        // Module names (DIVA Mod Loader grouped string array format).
        foreach (var group in manifests.GroupBy(x => x.StrArrayDirectory))
        {
            var builder = new StringBuilder();
            builder.AppendLine("# Generated by VRoidDiva. Module names shown in the game.");
            foreach (var m in group.OrderBy(x => x.Slot))
                builder.AppendLine($"module.{m.ModuleId} = \"{EscapeToml(m.DisplayName)}\"");

            string path = Path.Combine(modDirectory, group.Key, "mod_str_array.toml");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, builder.ToString(), new UTF8Encoding(false));
            written.Add(path);
        }

        return written;
    }

    private static void WriteItem(TextTable table, int index, AvatarManifest m)
    {
        string prefix = $"item.{index}";
        foreach (var (key, value) in m.ItemTemplate)
        {
            // Object list and object sets are rebuilt below.
            if (key.StartsWith("data.obj.", StringComparison.Ordinal) || key.StartsWith("objset.", StringComparison.Ordinal))
                continue;
            table.Set($"{prefix}.{key}", value);
        }

        table.Set($"{prefix}.no", m.ItemNumber);
        table.Set($"{prefix}.name", AsciiName(m));
        table.Set($"{prefix}.objset.0", m.ObjectSetName);
        table.Set($"{prefix}.objset.length", 1);
        if (m.ItemTemplate.ContainsKey("org_itm"))
            table.Set($"{prefix}.org_itm", 0);

        string body = m.BodyObjectName ?? m.Objects[0].Name;
        string hide = m.Objects.Count > 1 ? m.Objects[1].Name : body;

        int o = 0;
        table.Set($"{prefix}.data.obj.{o}.rpk", m.BodyRpk);
        table.Set($"{prefix}.data.obj.{o}.uid", body);
        o++;
        foreach (int rpk in m.HiddenRpks)
        {
            table.Set($"{prefix}.data.obj.{o}.rpk", rpk);
            table.Set($"{prefix}.data.obj.{o}.uid", hide);
            o++;
        }

        table.Set($"{prefix}.data.obj.length", o);
    }

    /// <summary>The placeholder item that shows the diagnostic object: the one filling the most slots.</summary>
    public static CoverItem TestCover(AvatarManifest m) =>
        m.CoverItems.Where(x => x.Number > 0).OrderByDescending(x => x.Rpks.Count).FirstOrDefault();

    /// <summary>A costume item that keeps a stock item's settings but holds only the invisible placeholder.</summary>
    private static void WriteCoverItem(TextTable table, int index, AvatarManifest m, CoverItem cover)
    {
        string prefix = $"item.{index}";
        foreach (var (key, value) in cover.Template)
        {
            if (key.StartsWith("data.", StringComparison.Ordinal) || key.StartsWith("objset.", StringComparison.Ordinal))
                continue; // stock objects, textures and colors are not used
            table.Set($"{prefix}.{key}", value);
        }

        table.Set($"{prefix}.no", cover.Number);
        table.Set($"{prefix}.name", $"{AsciiName(m)} {index}");
        table.Set($"{prefix}.objset.0", m.ObjectSetName);
        table.Set($"{prefix}.objset.length", 1);
        if (cover.Template.ContainsKey("org_itm"))
            table.Set($"{prefix}.org_itm", 0);

        string hide = m.Objects.Count > 1 ? m.Objects[1].Name : m.Objects[0].Name;
        for (int o = 0; o < cover.Rpks.Count; o++)
        {
            table.Set($"{prefix}.data.obj.{o}.rpk", cover.Rpks[o]);
            table.Set($"{prefix}.data.obj.{o}.uid", cover == TestCover(m) && o < m.TestObjectNames.Count ? m.TestObjectNames[o] : hide);
        }

        table.Set($"{prefix}.data.obj.length", cover.Rpks.Count);
    }

    /// <summary>Table names are ASCII; the real (Unicode) name goes to the string array.</summary>
    private static string AsciiName(AvatarManifest m)
    {
        var chars = m.DisplayName.Select(c => c < 128 && !char.IsControl(c) && c != '=' ? c : '_').ToArray();
        string name = new string(chars).Trim();
        return string.IsNullOrWhiteSpace(name.Replace("_", "")) ? $"VRoid {m.Slot}" : name;
    }

    private static string EscapeToml(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ").Replace("\r", " ");

    private static string SaveBinary(BinaryFile file, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var stream = File.Create(path))
            file.Save(stream, true);
        return path;
    }

    internal static void WriteFarc(string path, params (string Name, MemoryStream Data)[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var farc = new FarcArchive { IsCompressed = true, Alignment = 16 };
        foreach (var (name, data) in entries)
        {
            data.Seek(0, SeekOrigin.Begin);
            farc.Add(name, data, false, ConflictPolicy.Replace);
        }

        using var stream = File.Create(path);
        farc.Save(stream, true);
    }

    public static uint IdFor(string name) => MurmurHash.Calculate(name);
}
