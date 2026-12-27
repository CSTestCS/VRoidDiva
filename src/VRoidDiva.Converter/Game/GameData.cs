using System.Numerics;
using System.Text;
using MikuMikuLibrary.Archives;
using MikuMikuLibrary.Archives.CriMw;
using MikuMikuLibrary.IO;
using MikuMikuLibrary.Objects;
using MikuMikuLibrary.Objects.Extra.Blocks;
using MikuMikuLibrary.Objects.Extra.Parameters;

namespace VRoidDiva.Game;

public sealed class Character
{
    public string Name; // module "chara" value, e.g. MIKU
    public string Prefix; // item / object prefix, e.g. MIK

    public string ItemTableFileName => $"{Prefix.ToLowerInvariant()}itm_tbl.txt";
    public string ObjectSetPrefix => $"{Prefix}ITM";

    public static readonly IReadOnlyList<Character> All = new[]
    {
        new Character { Name = "MIKU", Prefix = "MIK" }, new Character { Name = "RIN", Prefix = "RIN" },
        new Character { Name = "LEN", Prefix = "LEN" }, new Character { Name = "LUKA", Prefix = "LUK" },
        new Character { Name = "NERU", Prefix = "NER" }, new Character { Name = "HAKU", Prefix = "HAK" },
        new Character { Name = "KAITO", Prefix = "KAI" }, new Character { Name = "MEIKO", Prefix = "MEI" },
        new Character { Name = "SAKINE", Prefix = "SAK" }, new Character { Name = "TETO", Prefix = "TET" }
    };

    public static Character Find(string name) =>
        All.FirstOrDefault(x => x.Name.Equals(name?.Trim(), StringComparison.OrdinalIgnoreCase) ||
                                x.Prefix.Equals(name?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? All[0];
}

/// <summary>A bone of the stock character, in the game's bind pose.</summary>
public sealed class ReferenceBone
{
    public string Name;
    public uint Id;
    public bool IsEx;
    public Matrix4x4 InverseBindPose;
    public Matrix4x4 BindPose; // world transform at bind pose (row-vector convention)
    public string ParentName;

    public Vector3 Position => BindPose.Translation;

    public Quaternion Rotation
    {
        get
        {
            Matrix4x4.Decompose(BindPose, out _, out var rotation, out _);
            return Quaternion.Normalize(rotation);
        }
    }
}

/// <summary>
/// Everything the converter takes from the user's own game files: the stock character's
/// skeleton (bone IDs and bind pose), its EX nodes, the item and module tables used as
/// templates, and a stock osage skin parameter set used as the physics baseline.
/// No game data is shipped with the mod.
/// </summary>
public sealed class GameData : IDisposable
{
    private readonly List<CpkArchive> mCpks = new();
    private readonly Dictionary<string, (CpkArchive Cpk, string Entry)> mFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> mFileRanks = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, ReferenceBone> Bones { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>EX node definitions (constraints / expressions) of the stock objects, by node name.</summary>
    public Dictionary<string, NodeBlock> ExBlocks { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> ReferenceObjects { get; } = new();

    /// <summary>The stock skinned objects of the default costume (templates for materials and vertex layout).</summary>
    public List<MikuMikuLibrary.Objects.Object> StockObjects { get; } = new();

    /// <summary>Stock objects that are skinned to the hips (the costume's body), largest first.</summary>
    public List<string> BodyObjects { get; } = new();
    public OsageSkinParameter OsageTemplate { get; private set; }
    public TextTable ItemTable { get; private set; }
    public string ItemTableEntryName { get; private set; }
    public TextTable ModuleTable { get; private set; }
    public string ModuleTableEntryName { get; private set; }

    /// <summary>The stock module table is DIVAFILE-encrypted; the mod's table is written the same way.</summary>
    public bool ModuleTableEncrypted { get; private set; }
    public Character Character { get; private set; }

    /// <summary>Rpk values of every object of the character's default costume (the parts a module replaces).</summary>
    public List<int> DefaultCostumeRpks { get; } = new();

    /// <summary>Items of the default costume, as "item.N" key prefixes of <see cref="ItemTable"/>.</summary>
    public List<string> DefaultCostumeItems { get; } = new();

    /// <summary>
    /// The character's head (face) item, sub_id 24 (HEAD), as an "item.N" prefix, and the item slots
    /// (rpk) its objects fill. Costumes carry the head separately from the body.
    /// </summary>
    public string HeadItem { get; private set; }
    public List<int> HeadRpks { get; } = new();

    public const int SubIdHead = 24;
    public const int RpkAtama = 1;

    public static GameData Load(string gameDirectory, Character character, Action<string> log)
    {
        var data = new GameData { Character = character };

        var cpkPaths = Directory.GetFiles(gameDirectory, "*.cpk", SearchOption.TopDirectoryOnly)
            .OrderBy(x => Path.GetFileName(x).Equals("diva_main.cpk", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (cpkPaths.Count == 0)
            throw new FileNotFoundException($"No .cpk archives were found in '{gameDirectory}'. Is this the Mega Mix+ folder?");

        foreach (string path in cpkPaths)
        {
            try
            {
                var cpk = BinaryFile.Load<CpkArchive>(path);
                data.mCpks.Add(cpk);
                int count = 0;
                foreach (string entry in cpk.FileNames)
                {
                    data.AddFile(entry, cpk);
                    count++;
                }

                log?.Invoke($"Read {Path.GetFileName(path)} ({count} files)");
            }
            catch (Exception e)
            {
                log?.Invoke($"Skipped {Path.GetFileName(path)}: {e.Message}");
            }
        }

        data.LoadTables(log);
        data.LoadReferenceObjects(log);
        return data;
    }

    /// <summary>
    /// Mega Mix+ keeps its files in platform folders inside the archives: "rom_steam/rom/...",
    /// "rom_steam_region/rom/...", "rom_steam_dlc/rom/..." (and leftovers such as "rom_ps4").
    /// Every file is indexed by its path from "rom/" on, which is also how mods address it.
    /// When several folders have the same file, the one the Steam game uses wins.
    /// </summary>
    internal void AddFile(string entry, CpkArchive cpk)
    {
        string path = entry.Replace('\\', '/').TrimStart('/');
        mFiles.TryAdd(path, (cpk, entry));

        int slash = path.IndexOf('/');
        if (slash <= 0)
            return;

        string root = path[..slash];
        string rest = path[(slash + 1)..];
        if (!root.StartsWith("rom", StringComparison.OrdinalIgnoreCase) || root.Equals("rom", StringComparison.OrdinalIgnoreCase))
            return;

        // "rom_steam/rom/x" → "rom/x"; "rom_steam/x" (no inner rom folder) → "rom/x".
        string key = rest.StartsWith("rom/", StringComparison.OrdinalIgnoreCase) ? rest : "rom/" + rest;
        int rank = RootRank(root);
        if (mFileRanks.TryGetValue(key, out int existing) && existing <= rank)
            return;
        if (!mFileRanks.ContainsKey(key) && mFiles.ContainsKey(key))
            return; // a plain "rom/x" entry exists

        mFiles[key] = (cpk, entry);
        mFileRanks[key] = rank;
    }

    internal static int RootRank(string root) => root.ToLowerInvariant() switch
    {
        "rom_steam_region" => 0,
        "rom_steam" => 1,
        "rom_steam_dlc" => 2,
        var r when r.StartsWith("rom_steam_region") => 3,
        var r when r.StartsWith("rom_steam") => 4,
        "rom_switch" or "rom_ps4" => 8,
        _ => 6
    };

    /// <summary>Builds game data directly from already loaded pieces (used by tests).</summary>
    public static GameData FromParts(Character character, IEnumerable<ObjectSet> referenceSets, TextTable itemTable,
        TextTable moduleTable, OsageSkinParameter osageTemplate = null)
    {
        var data = new GameData
        {
            Character = character,
            ItemTable = itemTable,
            ItemTableEntryName = character.ItemTableFileName,
            ModuleTable = moduleTable,
            ModuleTableEntryName = "gm_module_id.bin",
            OsageTemplate = osageTemplate
        };

        data.FindDefaultCostume();
        foreach (var set in referenceSets)
            data.AddObjectSet(set, "test");
        return data;
    }

    public bool HasFile(string romPath) => mFiles.ContainsKey(romPath);

    /// <summary>Every file in the game archives whose name ends with the suffix, as (entry, bytes).</summary>
    public IEnumerable<(string Name, byte[] Bytes)> ArchiveFiles(string suffix)
    {
        var files = mFiles.Values.GroupBy(x => x.Entry).Select(x => x.First())
            .Where(x => x.Entry.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var file in files)
        {
            using var stream = file.Cpk.Open(file.Entry, EntryStreamMode.MemoryStream);
            var memory = new MemoryStream();
            stream.Source.Seek(0, SeekOrigin.Begin);
            stream.Source.CopyTo(memory);
            yield return (file.Entry, Unwrap(memory.ToArray()));
        }
    }

    /// <summary>
    /// Every table of the given kind in the game archives (stock and DLC), e.g. all
    /// "*gm_module_tbl.farc" archives, as (farc entry name, table bytes) pairs.
    /// </summary>
    public IEnumerable<(string Name, byte[] Bytes)> ArchiveTables(string farcSuffix)
    {
        var files = mFiles.Values.GroupBy(x => x.Entry).Select(x => x.First())
            .Where(x => x.Entry.EndsWith(farcSuffix, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var file in files)
        {
            byte[] farcBytes;
            using (var stream = file.Cpk.Open(file.Entry, EntryStreamMode.MemoryStream))
            {
                var memory = new MemoryStream();
                stream.Source.Seek(0, SeekOrigin.Begin);
                stream.Source.CopyTo(memory);
                farcBytes = memory.ToArray();
            }

            foreach (var table in FarcTables(farcBytes))
                yield return table;
        }
    }

    /// <summary>The text tables inside a farc archive (DIVAFILE-wrapped ones decrypted); unreadable ones are skipped.</summary>
    public static List<(string Name, byte[] Bytes)> FarcTables(byte[] farcBytes)
    {
        var tables = new List<(string, byte[])>();
        try
        {
            using var farc = OpenFarc(Unwrap(farcBytes));
            foreach (string name in farc.FileNames)
            {
                var bytes = ReadEntry(farc, name);
                if (TextTable.LooksLikeText(bytes))
                    tables.Add((name, bytes));
            }
        }
        catch
        {
            // Not a readable archive: nothing to report.
        }

        return tables;
    }

    internal string EntryOf(string romPath) => mFiles.TryGetValue(romPath, out var file) ? file.Entry : null;

    /// <summary>
    /// Where the game keeps a file (e.g. "tex_db.bin" → "rom/objset/tex_db.bin"), so mod files are
    /// written next to the stock ones. Falls back to <paramref name="fallback"/>.
    /// </summary>
    public string FindRomPath(string fileName, string fallback)
    {
        if (mFiles.Count == 0)
            return fallback;

        return mFiles.Keys
            .Where(x => x.StartsWith("rom/", StringComparison.OrdinalIgnoreCase) &&
                        (x.Equals("rom/" + fileName, StringComparison.OrdinalIgnoreCase) ||
                         x.EndsWith("/" + fileName, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(x => x.Length)
            .FirstOrDefault() ?? fallback;
    }

    /// <summary>For error messages: archive entries whose name contains the text, and the top folders.</summary>
    private string Describe(string text)
    {
        var matches = mFiles.Values.Select(x => x.Entry).Distinct()
            .Where(x => x.Contains(text, StringComparison.OrdinalIgnoreCase)).Take(10).ToList();
        var roots = mFiles.Values.Select(x => x.Entry.Replace('\\', '/').TrimStart('/'))
            .Select(x => x.Contains('/') ? x[..x.IndexOf('/')] : "(root)").Distinct().Take(20);
        return $"Matching entries: {(matches.Count > 0 ? string.Join(", ", matches) : "none")}. " +
               $"Top folders: {string.Join(", ", roots)}.";
    }

    /// <summary>One file inside a farc archive of the game (DIVAFILE-wrapped ones decrypted), or null.</summary>
    public byte[] ReadArchiveEntry(string romPath, string entryName)
    {
        var bytes = ReadFile(romPath);
        if (bytes == null)
            return null;
        using var farc = OpenFarc(bytes);
        string name = farc.FileNames.FirstOrDefault(x => x.Equals(entryName, StringComparison.OrdinalIgnoreCase));
        return name == null ? null : ReadEntry(farc, name);
    }

    public byte[] ReadFile(string romPath)
    {
        if (!mFiles.TryGetValue(romPath, out var file))
            return null;

        using var stream = file.Cpk.Open(file.Entry, EntryStreamMode.MemoryStream);
        var memory = new MemoryStream();
        stream.Source.Seek(0, SeekOrigin.Begin);
        stream.Source.CopyTo(memory);
        return Unwrap(memory.ToArray());
    }

    private static FarcArchive OpenFarc(byte[] bytes) => BinaryFile.Load<FarcArchive>(new MemoryStream(bytes));

    private static byte[] ReadEntry(FarcArchive farc, string name) => Unwrap(ReadRawEntry(farc, name));

    private static byte[] ReadRawEntry(FarcArchive farc, string name)
    {
        using var stream = farc.Open(name, EntryStreamMode.MemoryStream);
        var memory = new MemoryStream();
        stream.Source.Seek(0, SeekOrigin.Begin);
        stream.Source.CopyTo(memory);
        return memory.ToArray();
    }

    internal static bool IsWrapped(byte[] bytes) => bytes.Length >= 16 && Encoding.ASCII.GetString(bytes, 0, 8) == "DIVAFILE";

    /// <summary>Encrypts bytes into the DIVAFILE wrapper, the inverse of <see cref="Unwrap"/>.</summary>
    internal static byte[] Wrap(byte[] plain)
    {
        using var aes = System.Security.Cryptography.Aes.Create();
        aes.Key = Encoding.ASCII.GetBytes("file access deny");
        int padded = (plain.Length + 15) / 16 * 16;
        var block = new byte[padded];
        plain.CopyTo(block, 0);
        var encrypted = aes.EncryptEcb(block, System.Security.Cryptography.PaddingMode.None);

        var output = new byte[16 + encrypted.Length];
        Encoding.ASCII.GetBytes("DIVAFILE").CopyTo(output, 0);
        BitConverter.GetBytes((uint)encrypted.Length).CopyTo(output, 8);
        BitConverter.GetBytes((uint)plain.Length).CopyTo(output, 12);
        encrypted.CopyTo(output, 16);
        return output;
    }

    /// <summary>
    /// Mega Mix+ keeps some tables (e.g. gm_module_id.bin) in the PS4 "DIVAFILE" encrypted wrapper:
    /// "DIVAFILE", encrypted size, plain size, then AES-128-ECB data. Returns the plain bytes.
    /// </summary>
    internal static byte[] Unwrap(byte[] bytes)
    {
        if (!IsWrapped(bytes))
            return bytes;

        int plainSize = (int)BitConverter.ToUInt32(bytes, 12);
        using var decrypted = MikuMikuLibrary.Cryptography.DivafileDecryptor.DecryptToMemoryStream(new MemoryStream(bytes));
        var plain = decrypted.ToArray();
        return plainSize > 0 && plainSize <= plain.Length ? plain[..plainSize] : plain;
    }

    /// <summary>For error messages: the first bytes of a file in hex and as text.</summary>
    internal static string Preview(byte[] bytes)
    {
        var head = bytes.Take(48).ToArray();
        string text = new string(head.Select(b => b >= 32 && b < 127 ? (char)b : '.').ToArray());
        return $"{bytes.Length} bytes, starts with {System.Convert.ToHexString(head)} ({text})";
    }

    private void LoadTables(Action<string> log)
    {
        // Character item table (rom/chritm_prop.farc → mikitm_tbl.txt etc.).
        var chritm = ReadFile("rom/chritm_prop.farc")
                     ?? throw new FileNotFoundException("rom/chritm_prop.farc was not found in the game archives. " + Describe("chritm"));
        using (var farc = OpenFarc(chritm))
        {
            string entry = farc.FileNames.FirstOrDefault(x =>
                               x.Equals(Character.ItemTableFileName, StringComparison.OrdinalIgnoreCase))
                           ?? farc.FileNames.FirstOrDefault(x =>
                               x.StartsWith(Character.Prefix.ToLowerInvariant() + "itm_tbl", StringComparison.OrdinalIgnoreCase))
                           ?? throw new InvalidDataException(
                               $"chritm_prop.farc has no item table for {Character.Name}. Entries: {string.Join(", ", farc.FileNames)}");

            byte[] bytes = ReadEntry(farc, entry);
            if (!TextTable.LooksLikeText(bytes))
                throw new InvalidDataException($"{entry} is not a text table; this game version is not supported. {Preview(bytes)}");

            ItemTableEntryName = entry;
            ItemTable = TextTable.Parse(bytes);
            log?.Invoke($"Item table: {entry} ({ItemTable.GetInt("item.length")} items)");
        }

        // Module table (rom/gm_module_tbl.farc → gm_module_id.bin).
        var gmModule = ReadFile("rom/gm_module_tbl.farc")
                       ?? throw new FileNotFoundException("rom/gm_module_tbl.farc was not found in the game archives. " + Describe("module"));
        using (var farc = OpenFarc(gmModule))
        {
            string entry = farc.FileNames.FirstOrDefault(x => x.StartsWith("gm_module_id", StringComparison.OrdinalIgnoreCase))
                           ?? farc.FileNames.First();
            byte[] raw = ReadRawEntry(farc, entry);
            ModuleTableEncrypted = IsWrapped(raw);
            byte[] bytes = Unwrap(raw);
            if (!TextTable.LooksLikeText(bytes))
                throw new InvalidDataException($"{entry} is not a text table; this game version is not supported. {Preview(raw)}");

            ModuleTableEntryName = entry;
            ModuleTable = TextTable.Parse(bytes);
            log?.Invoke($"Module table: {entry} ({ModuleTable.GetInt("module.data_list.length")} modules)");
        }

        FindDefaultCostume();
    }

    private void FindDefaultCostume()
    {
        // The costume used by the character's first stock module (normally cos.0 = COS_001).
        int cosIndex = ItemTable.IndexWhere("cos", i => ItemTable.GetInt($"cos.{i}.id") == 0);
        if (cosIndex < 0)
            cosIndex = 0;

        int itemCount = ItemTable.GetInt($"cos.{cosIndex}.item.length");
        var itemNumbers = Enumerable.Range(0, itemCount).Select(i => ItemTable.GetInt($"cos.{cosIndex}.item.{i}")).ToHashSet();

        for (int i = 0; i < ItemTable.GetInt("item.length"); i++)
        {
            if (!itemNumbers.Contains(ItemTable.GetInt($"item.{i}.no")))
                continue;

            DefaultCostumeItems.Add($"item.{i}");
            if (HeadItem == null && ItemTable.GetInt($"item.{i}.sub_id", -1) == SubIdHead)
                HeadItem = $"item.{i}";
            for (int o = 0; o < ItemTable.GetInt($"item.{i}.data.obj.length"); o++)
            {
                int rpk = ItemTable.GetInt($"item.{i}.data.obj.{o}.rpk", -1);
                if (rpk >= 0 && !DefaultCostumeRpks.Contains(rpk))
                    DefaultCostumeRpks.Add(rpk);
            }
        }

        // The costume's own head item, or else the character's first head item.
        if (HeadItem == null)
        {
            int best = int.MaxValue;
            for (int i = 0; i < ItemTable.GetInt("item.length"); i++)
            {
                int no = ItemTable.GetInt($"item.{i}.no", int.MaxValue);
                if (ItemTable.GetInt($"item.{i}.sub_id", -1) == SubIdHead && no < best)
                {
                    best = no;
                    HeadItem = $"item.{i}";
                }
            }
        }

        if (HeadItem != null)
        {
            for (int o = 0; o < ItemTable.GetInt($"{HeadItem}.data.obj.length"); o++)
            {
                int rpk = ItemTable.GetInt($"{HeadItem}.data.obj.{o}.rpk", -1);
                if (rpk >= 0 && !HeadRpks.Contains(rpk))
                    HeadRpks.Add(rpk);
            }
        }

        if (!HeadRpks.Contains(RpkAtama))
            HeadRpks.Add(RpkAtama);
        DefaultCostumeRpks.Remove(RpkAtama);
    }

    private void LoadReferenceObjects(Action<string> log)
    {
        var objsetNames = new List<string>();
        foreach (string item in DefaultCostumeItems)
        {
            for (int s = 0; s < ItemTable.GetInt($"{item}.objset.length"); s++)
            {
                string name = ItemTable.Get($"{item}.objset.{s}");
                if (!string.IsNullOrEmpty(name) && !objsetNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                    objsetNames.Add(name);
            }
        }

        foreach (string name in objsetNames)
        {
            var bytes = ReadFile($"rom/objset/{name.ToLowerInvariant()}.farc");
            if (bytes == null)
            {
                log?.Invoke($"  {name}.farc not found, skipped");
                continue;
            }

            using var farc = OpenFarc(bytes);
            foreach (string entry in farc.FileNames.Where(x => x.EndsWith("_obj.bin", StringComparison.OrdinalIgnoreCase)))
            {
                var set = BinaryFile.Load<ObjectSet>(new MemoryStream(ReadEntry(farc, entry)));
                AddObjectSet(set, name);
            }
        }

        log?.Invoke($"Reference skeleton: {Bones.Count(x => !x.Value.IsEx)} bones, {ExBlocks.Count} EX nodes " +
                    $"from {ReferenceObjects.Count} objects");

        // The face (head item) is not part of the costume: its bones (eyes, eyelids, brows, lips)
        // and EX nodes are added as reference only, without replacing any costume bone.
        if (HeadItem != null)
        {
            // Also when the head item's object set is part of the costume: only its reference
            // objects were read then, not the face.
            foreach (string name in ObjectSetsOf(ItemTable, HeadItem))
            {
                foreach (var set in LoadObjectSets(name))
                    FaceBones.AddRange(AddMissingBones(set, null));
            }
        }

        log?.Invoke($"Face bones: {FaceBones.Count} from the face object ({string.Join(", ", FaceBones.Take(40))})" +
                    $" (eyes: {string.Join(", ", FaceBones.Where(x => x.Contains("eye", StringComparison.OrdinalIgnoreCase) && !x.Contains("lid") && !x.Contains("lash")).DefaultIfEmpty("none"))})");

        LoadSkeleton(log);
        BorrowMissingBones(log);

        foreach (var obj in StockObjects)
        {
            var mesh = obj.Meshes.FirstOrDefault();
            log?.Invoke($"  stock {obj.Name}: {obj.Meshes.Count} meshes" + (mesh == null ? "" :
                $", vertex data: {(mesh.Normals != null ? "normal " : "")}{(mesh.Tangents != null ? "tangent " : "")}" +
                $"{(mesh.TexCoords0 != null ? "uv0 " : "")}{(mesh.TexCoords1 != null ? "uv1 " : "")}" +
                $"{(mesh.Colors0 != null ? "color " : "")}{(mesh.BlendWeights != null ? "skin" : "")}") +
                $"; shaders: {string.Join(", ", obj.Materials.Select(x => x.ShaderName).Distinct())}");
        }

        // A stock skirt chain as the physics baseline: from the default costume if it has one,
        // otherwise from any other module of the character (Rin's default costume has no skirt
        // chain: its first chain is a belt).
        string prefix = $"rom/skin_param/ext_skp_{Character.Prefix.ToLowerInvariant()}itm";
        var files = ReferenceObjects.Select(x => $"rom/skin_param/ext_skp_{x.ToLowerInvariant()}.txt")
            .Concat(mFiles.Keys.Where(x => x.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        int read = 0;

        IEnumerable<(string File, List<OsageSkinParameter> Parameters)> Sets()
        {
            foreach (string file in files)
            {
                var bytes = ReadFile(file);
                if (bytes == null)
                    continue;
                List<OsageSkinParameter> parameters = null;
                try
                {
                    parameters = BinaryFile.Load<OsageSkinParameterSet>(new MemoryStream(bytes)).Parameters;
                }
                catch (Exception e)
                {
                    log?.Invoke($"  {Path.GetFileName(file)} could not be read: {e.Message}");
                }
                if (parameters == null)
                    continue;
                read++;
                yield return (file, parameters);
            }
        }

        var (template, source) = ChooseOsageBaseline(Sets());
        OsageTemplate = template;
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        log?.Invoke(template != null
            ? FormattableString.Invariant(
                  $"Physics baseline: {template.Name} from {Path.GetFileName(source)} ({(IsSkirt(template.Name) ? "skirt" : "no skirt found")}, {read} stock physics files read): force {template.Force:0.####} air {template.AirResistance:0.###} friction {template.Friction:0.###} stiffness {template.Stiffness:0.###} weights ") +
              string.Join("/", template.Nodes.Select(n => n.Weight.ToString("0.##", invariant)))
            : $"Physics baseline: built-in defaults ({read} stock physics files read, no usable chain)");
    }

    /// <summary>
    /// The first skirt chain (the longest of its file) in the files, read in order; when no file has
    /// one, the first ordinary chain that is not a belt, tie or ribbon.
    /// </summary>
    internal static (OsageSkinParameter Parameter, string File) ChooseOsageBaseline(
        IEnumerable<(string File, List<OsageSkinParameter> Parameters)> sets)
    {
        (OsageSkinParameter, string) fallback = (null, null);
        foreach (var (file, parameters) in sets)
        {
            var skirt = parameters.Where(x => IsSkirt(x.Name) && IsUsableOsage(x)).OrderByDescending(x => x.Nodes.Count).FirstOrDefault();
            if (skirt != null)
                return (skirt, file);
            if (fallback.Item1 == null)
            {
                var other = parameters.FirstOrDefault(x => IsPlausibleOsage(x) && !IsBeltLike(x.Name));
                if (other != null)
                    fallback = (other, file);
            }
        }
        return fallback;
    }

    private static bool IsSkirt(string name)
    {
        string n = (name ?? "").ToLowerInvariant();
        return n.Contains("skirt") || n.Contains("skt");
    }

    private static bool IsBeltLike(string name)
    {
        string n = (name ?? "").ToLowerInvariant();
        return n.Contains("belt") || n.Contains("tie") || n.Contains("ribbon") || n.Contains("chain") || n.Contains("strap");
    }

    /// <summary>A chain whose numbers can be used at all (finite, several nodes, positive weights).</summary>
    private static bool IsUsableOsage(OsageSkinParameter p) =>
        p.Nodes.Count > 1 && p.Nodes.All(n => n.Weight > 0 && float.IsFinite(n.Weight)) &&
        float.IsFinite(p.Force + p.ForceGain + p.AirResistance + p.Friction + p.Stiffness + p.MoveCancel + p.HingeY + p.HingeZ);

    /// <summary>Values a normal hanging chain has; anything else is not used as a baseline.</summary>
    internal static bool IsPlausibleOsage(OsageSkinParameter p) =>
        p.Nodes.Count > 1 && p.Force > 0 && p.Force <= 0.1f && p.AirResistance > 0 && p.AirResistance <= 1 &&
        p.Friction >= 0 && p.Friction <= 1 && p.MoveCancel >= 0 && p.MoveCancel <= 1 && p.Stiffness >= 0 && p.Stiffness <= 1 &&
        p.Nodes.All(n => n.Weight > 0.1f && n.Weight <= 5 && n.InertialCancel >= 0 && n.InertialCancel <= 1) &&
        float.IsFinite(p.Force + p.ForceGain + p.AirResistance + p.RotationY + p.RotationZ + p.HingeY + p.HingeZ);

    /// <summary>Bones taken from the face object (eyes, eyelids, brows, lips).</summary>
    public List<string> FaceBones { get; } = new();

    /// <summary>Skeleton bones the costume does not skin, taken from other items: "bone (from object)".</summary>
    public List<string> BorrowedBones { get; } = new();

    /// <summary>Object bone names of the game's skeleton (rom/bone_data.bin): what a constraint can follow. Empty if unknown.</summary>
    public HashSet<string> SkeletonBones { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The plain skeleton bones the retargeting needs (first choices of every humanoid bone).</summary>
    public static readonly string[] RequiredSkeletonBones =
    {
        "kl_kosi_etc_wj", "kl_mune_b_wj", "kl_kubi", "j_kao_wj",
        "kl_waki_l_wj", "j_kata_l_wj_cu", "j_ude_l_wj", "kl_te_l_wj", "j_momo_l_wj", "j_sune_l_wj", "kl_asi_l_wj_co", "kl_toe_l_wj",
        "kl_waki_r_wj", "j_kata_r_wj_cu", "j_ude_r_wj", "kl_te_r_wj", "j_momo_r_wj", "j_sune_r_wj", "kl_asi_r_wj_co", "kl_toe_r_wj"
    };

    private static IEnumerable<string> ObjectSetsOf(TextTable table, string item)
    {
        for (int s = 0; s < table.GetInt($"{item}.objset.length"); s++)
        {
            string name = table.Get($"{item}.objset.{s}");
            if (!string.IsNullOrEmpty(name))
                yield return name;
        }
    }

    private IEnumerable<ObjectSet> LoadObjectSets(string name)
    {
        var bytes = ReadFile($"rom/objset/{name.ToLowerInvariant()}.farc");
        if (bytes == null)
            yield break;
        var sets = new List<ObjectSet>();
        try
        {
            using var farc = OpenFarc(bytes);
            foreach (string entry in farc.FileNames.Where(x => x.EndsWith("_obj.bin", StringComparison.OrdinalIgnoreCase)))
                sets.Add(BinaryFile.Load<ObjectSet>(new MemoryStream(ReadEntry(farc, entry))));
        }
        catch (Exception)
        {
            // An unreadable set is simply not used as a reference.
        }

        foreach (var set in sets)
            yield return set;
    }

    /// <summary>
    /// Adds the skin bones (and EX nodes) of a set that are not known yet, without replacing any.
    /// With <paramref name="only"/>, only those bone names. Returns the names added.
    /// </summary>
    public List<string> AddMissingBones(ObjectSet objectSet, ICollection<string> only)
    {
        var added = new List<string>();
        foreach (var obj in objectSet.Objects.Where(x => x.Skin != null))
        {
            if (only == null)
            {
                foreach (var block in obj.Skin.Blocks.OfType<NodeBlock>())
                {
                    if (block is ConstraintBlock or ExpressionBlock && !string.IsNullOrEmpty(block.Name))
                        ExBlocks.TryAdd(block.Name, block);
                }
            }

            foreach (var bone in obj.Skin.Bones)
            {
                if (Bones.ContainsKey(bone.Name) || (only != null && !only.Contains(bone.Name)) ||
                    !Matrix4x4.Invert(bone.InverseBindPoseMatrix, out var bindPose))
                    continue;
                Bones[bone.Name] = new ReferenceBone
                {
                    Name = bone.Name,
                    Id = bone.Id,
                    IsEx = bone.IsEx,
                    InverseBindPose = bone.InverseBindPoseMatrix,
                    BindPose = bindPose,
                    ParentName = bone.Parent?.Name
                };
                added.Add(bone.Name);
            }
        }

        return added;
    }

    /// <summary>Reads the skeleton's bone names from rom/bone_data.bin (diagnostics and source checks).</summary>
    private void LoadSkeleton(Action<string> log)
    {
        try
        {
            var bytes = ReadFile("rom/bone_data.bin");
            if (bytes == null)
                return;
            var boneData = BinaryFile.Load<MikuMikuLibrary.Bones.BoneData>(new MemoryStream(bytes));
            var skeleton = boneData.Skeletons.FirstOrDefault(x => x.Name.Equals("CMN", StringComparison.OrdinalIgnoreCase)) ??
                           boneData.Skeletons.FirstOrDefault();
            if (skeleton == null)
                return;
            foreach (string name in skeleton.ObjectBoneNames.Concat(skeleton.MotionBoneNames))
                SkeletonBones.Add(name);
            string[] probe = { "kl_eye_l", "kl_eye_l_wj", "n_eye_l_wj_ex", "j_momo_l_wj", "j_sune_l_wj", "kl_asi_l_wj_co" };
            log?.Invoke($"Game skeleton {skeleton.Name}: {skeleton.ObjectBoneNames.Count} object bones; " +
                        string.Join(", ", probe.Select(x => $"{x} {(SkeletonBones.Contains(x) ? "yes" : "no")}")));
        }
        catch (Exception e)
        {
            log?.Invoke($"rom/bone_data.bin could not be read ({e.Message}); bone names are not checked");
        }
    }

    /// <summary>
    /// A costume may not skin every skeleton bone (a long dress has no leg bones, for example); the
    /// bind pose of a missing one is taken from the character's other items, then from Miku's
    /// default costume. Without it the avatar's limb would not follow the motion at all.
    /// </summary>
    private void BorrowMissingBones(Action<string> log)
    {
        var missing = RequiredSkeletonBones.Where(x => !Bones.ContainsKey(x)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (missing.Count == 0)
            return;
        log?.Invoke($"The costume does not have {string.Join(", ", missing)}; looking in other items");

        var tables = new List<(TextTable Table, string Label)> { (ItemTable, Character.Name) };
        if (Character.Name != "MIKU")
        {
            try
            {
                var chritm = ReadFile("rom/chritm_prop.farc");
                using var farc = OpenFarc(chritm);
                string entry = farc.FileNames.FirstOrDefault(x => x.StartsWith("mikitm_tbl", StringComparison.OrdinalIgnoreCase));
                if (entry != null)
                    tables.Add((TextTable.Parse(ReadEntry(farc, entry)), "MIKU"));
            }
            catch (Exception)
            {
                // Miku's table is only a fallback.
            }
        }

        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int loaded = 0;
        foreach (var (table, label) in tables)
        {
            for (int i = 0; i < table.GetInt("item.length") && missing.Count > 0 && loaded < 60; i++)
            {
                foreach (string name in ObjectSetsOf(table, $"item.{i}"))
                {
                    if (missing.Count == 0 || !tried.Add(name))
                        continue;
                    loaded++;
                    foreach (var set in LoadObjectSets(name))
                    {
                        foreach (string bone in AddMissingBones(set, missing))
                        {
                            missing.Remove(bone);
                            BorrowedBones.Add($"{bone} (from {name}, {label})");
                        }
                    }
                }
            }
        }

        if (BorrowedBones.Count > 0)
            log?.Invoke($"  borrowed: {string.Join(", ", BorrowedBones)}");
        if (missing.Count > 0)
            log?.Invoke($"  still missing: {string.Join(", ", missing)}");
    }

    public void AddObjectSet(ObjectSet objectSet, string label)
    {
        foreach (var obj in objectSet.Objects.Where(x => x.Skin != null))
        {
            ReferenceObjects.Add(obj.Name);
            StockObjects.Add(obj);
            if (obj.Skin.Bones.Any(x => x.Name.Equals("kl_kosi_etc_wj", StringComparison.OrdinalIgnoreCase)))
                BodyObjects.Add(obj.Name);

            foreach (var block in obj.Skin.Blocks.OfType<NodeBlock>())
            {
                if (block is ConstraintBlock or ExpressionBlock && !string.IsNullOrEmpty(block.Name))
                    ExBlocks.TryAdd(block.Name, block);
            }

            foreach (var bone in obj.Skin.Bones)
            {
                if (Bones.ContainsKey(bone.Name) || !Matrix4x4.Invert(bone.InverseBindPoseMatrix, out var bindPose))
                    continue;

                Bones[bone.Name] = new ReferenceBone
                {
                    Name = bone.Name,
                    Id = bone.Id,
                    IsEx = bone.IsEx,
                    InverseBindPose = bone.InverseBindPoseMatrix,
                    BindPose = bindPose,
                    ParentName = bone.Parent?.Name
                };
            }
        }
    }

    public void Dispose()
    {
        foreach (var cpk in mCpks)
            cpk.Dispose();
        mCpks.Clear();
    }
}

/// <summary>
/// The game's "key=value" text tables (item tables, module table). Keys keep their original
/// spelling; output is sorted like the stock files.
/// </summary>
public sealed class TextTable
{
    private readonly SortedDictionary<string, string> mValues = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, string> Values => mValues;

    /// <summary>
    /// True for a "key=value" text table. Stock tables may open with a long "#----" comment
    /// header, so the whole file is searched for a key line, not just its start.
    /// </summary>
    public static bool LooksLikeText(byte[] bytes)
    {
        int sample = Math.Min(bytes.Length, 4096);
        for (int i = 0; i < sample; i++)
        {
            if (bytes[i] == 0)
                return false;
        }

        int lineStart = 0;
        for (int i = 0; i <= bytes.Length; i++)
        {
            if (i < bytes.Length && bytes[i] != '\n')
                continue;
            int start = lineStart;
            while (start < i && (bytes[start] == ' ' || bytes[start] == '\t' || bytes[start] == 0xEF || bytes[start] == 0xBB || bytes[start] == 0xBF))
                start++;
            if (start < i && bytes[start] != '#' && Array.IndexOf(bytes, (byte)'=', start, i - start) > start)
                return true;
            lineStart = i + 1;
        }

        return false;
    }

    public static TextTable Parse(byte[] bytes) => Parse(Encoding.UTF8.GetString(bytes));

    public static TextTable Parse(string text)
    {
        var table = new TextTable();
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r').TrimStart('\uFEFF');
            if (line.Length == 0 || line[0] == '#')
                continue;
            int equals = line.IndexOf('=');
            if (equals > 0)
                table.mValues[line[..equals]] = line[(equals + 1)..];
        }

        return table;
    }

    public string Get(string key, string fallback = null) => mValues.TryGetValue(key, out string value) ? value : fallback;

    public int GetInt(string key, int fallback = 0) =>
        mValues.TryGetValue(key, out string value) && int.TryParse(value, out int result) ? result : fallback;

    public void Set(string key, string value) => mValues[key] = value;
    public void Set(string key, int value) => mValues[key] = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public void Remove(string key) => mValues.Remove(key);

    /// <summary>All keys below "prefix." with the prefix removed.</summary>
    public IEnumerable<(string Key, string Value)> Subtree(string prefix)
    {
        string dotted = prefix + ".";
        foreach (var (key, value) in mValues)
        {
            if (key.StartsWith(dotted, StringComparison.Ordinal))
                yield return (key[dotted.Length..], value);
        }
    }

    public int IndexWhere(string listName, Func<int, bool> predicate)
    {
        int length = GetInt($"{listName}.length");
        for (int i = 0; i < length; i++)
        {
            if (predicate(i))
                return i;
        }

        return -1;
    }

    public byte[] ToBytes()
    {
        var builder = new StringBuilder();
        foreach (var (key, value) in mValues)
            builder.Append(key).Append('=').Append(value).Append('\n');
        return new UTF8Encoding(false).GetBytes(builder.ToString());
    }
}
